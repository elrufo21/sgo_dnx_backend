(() => {
  const path = location.pathname.replace(/\/$/, "");
  const readyMessages = {
    "/sales/html_capture/new": ["SGO_DXN_CAPTURE_READY", "SGO_DXN_CAPTURE"],
    "/sales/obs_capture": ["SGO_DXN_OBS_CAPTURE_READY", "SGO_DXN_OBS_CAPTURE"],
  };
  if (!Object.hasOwn(readyMessages, path)) return;
  const [ready, deliver] = readyMessages[path];
  let receiving = false;
  window.addEventListener("message", async (event) => {
    if (event.source !== window || event.origin !== location.origin ||
        event.data?.type !== ready || receiving) return;

    receiving = true;
    try {
      const response = await chrome.runtime.sendMessage({ type: "SGO_DXN_STORE_TAKE", path });
      if (response?.ok) window.postMessage({ type: deliver, payload: response.payload }, location.origin);
    } catch {
      // A reloaded extension can leave an old content script on an open tab.
    } finally {
      receiving = false;
    }
  });
})();

