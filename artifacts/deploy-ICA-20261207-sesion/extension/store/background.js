import { OBS_ORIGIN, SALE_PATH, SETTINGS_KEY, SUMMARY_PATH, parseDestination } from "./destination.js";

const TTL_MS = 2 * 60 * 1000;
const CAPTURE_PREFIX = "capture:";
const captureKey = (tabId) => `${CAPTURE_PREFIX}${tabId}`;

chrome.action.onClicked.addListener(() => void chrome.runtime.openOptionsPage());

chrome.tabs.onRemoved.addListener((tabId) => {
  const key = captureKey(tabId);
  void chrome.storage.session.remove(key);
  void chrome.alarms.clear(key);
});

chrome.alarms.onAlarm.addListener(({ name }) => {
  if (name.startsWith(CAPTURE_PREFIX)) void chrome.storage.session.remove(name);
});

async function sendCapture(message, sender) {
  if (!sender.tab?.id || sender.origin !== OBS_ORIGIN) return { ok: false };

  const { [SETTINGS_KEY]: origin } = await chrome.storage.local.get(SETTINGS_KEY);
  if (!origin) {
    await chrome.runtime.openOptionsPage();
    return { ok: false, error: "Configura la direcciÃ³n de SGO antes de enviar la captura." };
  }

  const { match } = parseDestination(origin);
  if (!await chrome.permissions.contains({ origins: [match] })) {
    await chrome.runtime.openOptionsPage();
    return { ok: false, error: "Autoriza el acceso al servidor SGO en la configuraciÃ³n." };
  }

  const summary = message.type === "SGO_DXN_OBS_CAPTURE_SEND";
  if (!Array.isArray(message.payload?.lines) || !message.payload.lines.length ||
      summary !== (message.payload.kind === "obs_summary")) return { ok: false };

  const path = summary ? SUMMARY_PATH : SALE_PATH;
  const tab = await chrome.tabs.create({ url: "about:blank" });
  const key = captureKey(tab.id);
  const expiresAt = Date.now() + TTL_MS;
  try {
    await chrome.storage.session.set({ [key]: { origin, path, expiresAt, payload: message.payload } });
    await chrome.alarms.create(key, { when: expiresAt });
    await chrome.tabs.update(tab.id, { url: origin + path });
  } catch (error) {
    await chrome.storage.session.remove(key);
    await chrome.alarms.clear(key);
    await chrome.tabs.remove(tab.id).catch(() => {});
    throw error;
  }
  return { ok: true };
}

async function takeCapture(message, sender) {
  if (!sender.tab?.id || sender.frameId !== 0 || !sender.url ||
      ![SALE_PATH, SUMMARY_PATH].includes(message.path)) return { ok: false };

  const url = new URL(sender.url);
  const { [SETTINGS_KEY]: origin } = await chrome.storage.local.get(SETTINGS_KEY);
  if (url.origin !== origin || url.pathname.replace(/\/$/, "") !== message.path) return { ok: false };
  if (!await chrome.permissions.contains({ origins: [parseDestination(origin).match] })) return { ok: false };

  const key = captureKey(sender.tab.id);
  const { [key]: capture } = await chrome.storage.session.get(key);
  if (!capture || capture.origin !== url.origin || capture.path !== message.path) return { ok: false };

  await chrome.storage.session.remove(key);
  await chrome.alarms.clear(key);
  return capture.expiresAt > Date.now() ? { ok: true, payload: capture.payload } : { ok: false };
}

chrome.runtime.onMessage.addListener((message, sender, reply) => {
  const handler =
    message?.type === "SGO_DXN_CAPTURE_SEND" || message?.type === "SGO_DXN_OBS_CAPTURE_SEND"
      ? sendCapture
      : message?.type === "SGO_DXN_STORE_TAKE" ? takeCapture : null;
  if (!handler) return false;
  void handler(message, sender).then(reply, () => {
    reply({ ok: false, error: "No se pudo preparar la captura. Revisa la configuraciÃ³n e intÃ©ntalo de nuevo." });
  });
  return true;
});


