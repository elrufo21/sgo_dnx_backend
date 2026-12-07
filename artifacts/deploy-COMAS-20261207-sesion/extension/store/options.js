import { BRIDGE_ID, SALE_PATH, SETTINGS_KEY, SUMMARY_PATH, parseDestination } from "./destination.js";

const form = document.getElementById("settings");
const originInput = document.getElementById("origin");
const consent = document.getElementById("consent");
const save = document.getElementById("save");
const forget = document.getElementById("forget");
const status = document.getElementById("status");
let currentOrigin;

function showStatus(message, error = false) {
  status.textContent = message;
  status.dataset.error = String(error);
}

function setBusy(busy) {
  save.disabled = busy;
  forget.disabled = busy;
}

async function configureBridge(destination) {
  const registered = await chrome.scripting.getRegisteredContentScripts({ ids: [BRIDGE_ID] });
  if (!destination) {
    if (registered.length) await chrome.scripting.unregisterContentScripts({ ids: [BRIDGE_ID] });
    return;
  }
  const host = destination.match.slice(0, -2);
  const script = {
    id: BRIDGE_ID,
    matches: [host + SALE_PATH + "*", host + SUMMARY_PATH + "*"],
    js: ["content-sgo.js"],
    runAt: "document_start",
  };
  if (registered.length) await chrome.scripting.updateContentScripts([script]);
  else await chrome.scripting.registerContentScripts([script]);
}

form.addEventListener("submit", async (event) => {
  event.preventDefault();
  if (!consent.checked) return;
  let destination;
  try {
    destination = parseDestination(originInput.value.trim());
  } catch (error) {
    showStatus(error.message, true);
    return;
  }
  const previous = currentOrigin ? parseDestination(currentOrigin) : null;
  setBusy(true);
  try {
    const allowed = await chrome.permissions.request({ origins: [destination.match] });
    if (!allowed) {
      showStatus("Autoriza el acceso al servidor en Chrome para completar la configuraciÃ³n.", true);
      return;
    }
    await configureBridge(destination);
    await chrome.storage.local.set({ [SETTINGS_KEY]: destination.origin });
    currentOrigin = destination.origin;
    originInput.value = destination.origin;
    forget.hidden = false;
    if (previous && previous.match !== destination.match) {
      await chrome.permissions.remove({ origins: [previous.match] });
    }
    showStatus("Servidor guardado. Ya puedes enviar una captura desde OBS.");
  } catch {
    showStatus("No se pudo terminar la configuraciÃ³n del servidor. IntÃ©ntalo nuevamente.", true);
  } finally {
    setBusy(false);
  }
});

forget.addEventListener("click", async () => {
  if (!currentOrigin) return;
  setBusy(true);
  try {
    const { match } = parseDestination(currentOrigin);
    await chrome.storage.local.remove(SETTINGS_KEY);
    currentOrigin = undefined;
    originInput.value = "";
    consent.checked = false;
    forget.hidden = true;
    await chrome.storage.session.clear();
    await configureBridge(null);
    await chrome.permissions.remove({ origins: [match] });
    showStatus("Servidor quitado.");
  } catch {
    showStatus("No se pudo terminar de quitar el servidor.", true);
  } finally {
    setBusy(false);
  }
});

setBusy(true);
try {
  const { [SETTINGS_KEY]: origin } = await chrome.storage.local.get(SETTINGS_KEY);
  if (origin) {
    currentOrigin = origin;
    originInput.value = origin;
    forget.hidden = false;
  }
} catch {
  showStatus("No se pudo leer la configuraciÃ³n.", true);
} finally {
  setBusy(false);
}

