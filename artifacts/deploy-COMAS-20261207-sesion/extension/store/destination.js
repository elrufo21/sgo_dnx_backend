export const SETTINGS_KEY = "sgoDestination";
export const BRIDGE_ID = "sgo-destination-bridge";
export const SALE_PATH = "/sales/html_capture/new";
export const SUMMARY_PATH = "/sales/obs_capture";
export const OBS_ORIGIN = "https://obs6.dxn2u.com";

export function parseDestination(value) {
  let url;
  try {
    url = new URL(value);
  } catch {
    throw new Error("Ingresa una direcciÃ³n vÃ¡lida, por ejemplo http://localhost:5173 o una direcciÃ³n HTTPS.");
  }
  const localHttp = url.protocol === "http:" && ["localhost", "127.0.0.1"].includes(url.hostname);
  if ((url.protocol !== "https:" && !localHttp) || url.username || url.password ||
      url.pathname !== "/" || url.search || url.hash || url.origin === OBS_ORIGIN ||
      url.hostname.endsWith(".dxn2u.com") || url.hostname === "dxn2u.com") {
    throw new Error("Usa HTTP para localhost o 127.0.0.1, o HTTPS para otros servidores. Ingresa la direcciÃ³n sin usuario, contraseÃ±a ni ruta.");
  }
  // Chrome grants access by host. Delivery checks the full origin, including its port.
  return { origin: url.origin, match: `${url.protocol}//${url.hostname}/*` };
}

