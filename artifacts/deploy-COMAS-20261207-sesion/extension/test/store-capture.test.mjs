import { after, beforeEach, test } from "node:test";
import assert from "node:assert/strict";
import { OBS_ORIGIN, SALE_PATH, SUMMARY_PATH, parseDestination } from "../store/destination.js";

const origin = "https://sgo.example.test:8443";
const obs = { origin: OBS_ORIGIN, tab: { id: 99 } };
const sale = { type: "SGO_DXN_CAPTURE_SEND", payload: { lines: [{ code: "DEMO" }] } };
const summary = { type: "SGO_DXN_OBS_CAPTURE_SEND", payload: { kind: "obs_summary", lines: [{ amount: 10 }] } };
const session = new Map();
const alarms = new Map();
const opened = [];
let configured;
let allowed;
let showOptions;
let nextTab;
let listener;
let expire;
const event = { addListener() {} };
globalThis.chrome = {
  action: { onClicked: event },
  runtime: {
    onMessage: { addListener(handler) { listener = handler; } },
    async openOptionsPage() { showOptions += 1; },
  },
  permissions: { async contains() { return allowed; } },
  storage: {
    local: { async get(key) { return { [key]: configured }; } },
    session: {
      async get(key) { return { [key]: session.get(key) }; },
      async set(entries) { Object.entries(entries).forEach(([key, value]) => session.set(key, value)); },
      async remove(key) { session.delete(key); },
    },
  },
  tabs: {
    onRemoved: event,
    async create() { return { id: ++nextTab }; },
    async update(id, { url }) { opened.push({ id, url }); },
  },
  alarms: {
    onAlarm: { addListener(handler) { expire = handler; } },
    async create(name, { when }) { alarms.set(name, when); },
    async clear(name) { return alarms.delete(name); },
  },
};
await import("../store/background.js");
after(() => { delete globalThis.chrome; });
beforeEach(() => {
  configured = origin;
  allowed = true;
  showOptions = 0;
  nextTab = 0;
  session.clear();
  alarms.clear();
  opened.length = 0;
});

const message = (payload, sender) => new Promise((resolve) => listener(payload, sender, resolve));
const claim = (id, path, url = origin + path, frameId = 0) =>
  message({ type: "SGO_DXN_STORE_TAKE", path }, { frameId, url, tab: { id } });

test("server configuration accepts local HTTP and HTTPS with optional port", () => {
  assert.deepEqual(parseDestination(origin), { origin, match: "https://sgo.example.test/*" });
  assert.equal(parseDestination("https://192.0.2.8:8443").origin, "https://192.0.2.8:8443");
  assert.deepEqual(parseDestination("http://localhost:5173/"), { origin: "http://localhost:5173", match: "http://localhost/*" });
  assert.deepEqual(parseDestination("http://127.0.0.1:5173"), { origin: "http://127.0.0.1:5173", match: "http://127.0.0.1/*" });
  for (const value of ["http://sgo.example.test", "http://192.168.1.38:8080", "https://sgo.example.test/sales", "https://user:pass@sgo.example.test", OBS_ORIGIN]) {
    assert.throws(() => parseDestination(value));
  }
});

test("a local capture is delivered only to its configured port", async () => {
  configured = "http://localhost:5173";
  assert.equal((await message(sale, obs)).ok, true);
  assert.equal(opened[0].url, configured + SALE_PATH);
  assert.equal((await claim(1, SALE_PATH, "http://localhost:8080" + SALE_PATH)).ok, false);
  assert.deepEqual((await claim(1, SALE_PATH, configured + SALE_PATH)).payload, sale.payload);
});

test("no configuration or permission opens options without reading a target tab", async () => {
  configured = undefined;
  assert.equal((await message(sale, obs)).ok, false);
  configured = origin;
  allowed = false;
  assert.equal((await message(sale, obs)).ok, false);
  assert.equal(showOptions, 2);
  assert.equal(opened.length, 0);
  assert.equal(session.size, 0);
});

test("the issuing portal is required and each capture is bound to its new tab", async () => {
  assert.equal((await message(sale, { ...obs, origin: "https://elsewhere.test" })).ok, false);
  assert.equal((await message(sale, obs)).ok, true);
  assert.equal((await message(summary, obs)).ok, true);
  assert.deepEqual(opened.map(({ url }) => url), [origin + SALE_PATH, origin + SUMMARY_PATH]);
  assert.equal((await claim(2, SALE_PATH)).ok, false);
  assert.equal((await claim(1, SALE_PATH, "https://sgo.example.test" + SALE_PATH)).ok, false);
  assert.equal((await claim(1, SALE_PATH, origin + "/other")).ok, false);
  assert.equal((await claim(1, SALE_PATH, origin + SALE_PATH, 1)).ok, false);
  assert.deepEqual((await claim(2, SUMMARY_PATH)).payload, summary.payload);
  assert.deepEqual((await claim(1, SALE_PATH)).payload, sale.payload);
  assert.equal((await claim(1, SALE_PATH)).ok, false);
  assert.equal(session.size, 0);
});

test("changing the destination and expiration prevent deferred delivery", async () => {
  await message(sale, obs);
  configured = "https://other-sgo.example.test";
  assert.equal((await claim(1, SALE_PATH)).ok, false);
  configured = origin;
  allowed = false;
  assert.equal((await claim(1, SALE_PATH)).ok, false);
  allowed = true;
  const key = [...alarms.keys()][0];
  expire({ name: key });
  assert.equal((await claim(1, SALE_PATH)).ok, false);
  await message(sale, obs);
  [...session.values()][0].expiresAt = Date.now() - 1;
  assert.equal((await claim(2, SALE_PATH)).ok, false);
  assert.equal(session.size, 0);
});
