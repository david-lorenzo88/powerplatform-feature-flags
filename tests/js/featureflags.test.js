const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const read = (p) => fs.readFileSync(path.join(__dirname, "../..", p), "utf8");
const lib = read("src/sdk-js/featureflags.js");
const sample = read("samples/js/sampleorder.js");
const FORM = (n) => `b1f00000-0f1a-4c5e-9a00-00000000000${n}`;

function setup({ version = 0, execute, openForm, sampleFirst } = {}) {
  const env = { calls: 0, opened: [], warnings: [], errors: [], now: 1000 };
  const store = new Map();
  const features = [{ key: "sample.order-form", isEnabled: version > 0, activeVersion: version, reason: "x" }];
  const window = {
    sessionStorage: { getItem: (k) => store.get(k) ?? null, setItem: (k, v) => store.set(k, v) },
    Xrm: {
      Utility: { getGlobalContext: () => ({ getClientUrl: () => "https://x" }) },
      WebApi: { online: { execute: async (r) => {
        env.calls++;
        env.request = r;
        if (execute) return execute(r);
        return { ok: true, json: async () => ({ FeaturesJson: JSON.stringify(features) }) };
      } } },
      Navigation: { openForm: async (o) => { env.opened.push({ ...o }); if (openForm) return openForm(o); } }
    }
  };
  const context = vm.createContext({
    window, Date: { now: () => env.now },
    console: { warn: (...a) => env.warnings.push(a), error: (...a) => env.errors.push(a) }
  });
  if (sampleFirst) vm.runInContext(sample, context);
  vm.runInContext(lib, context);
  if (!sampleFirst) vm.runInContext(sample, context);
  return Object.assign(env, { flags: window.pdw.FeatureFlags, router: window.pdw.FormRouter, sample: window.PdwSample });
}

function formContext(current, available = [0, 1, 2]) {
  const navigated = [];
  const item = (n) => ({ getId: () => `{${FORM(n).toUpperCase()}}`, navigate: () => navigated.push(n) });
  return {
    navigated,
    getFormContext: () => ({
      data: { entity: { getEntityName: () => "pdw_sampleorder" } },
      ui: { formSelector: {
        getCurrentItem: () => (current === null ? null : item(current)),
        items: { get: () => available.map(item) }
      } }
    })
  };
}

const row = { Id: "{AAAAAAAA-0000-0000-0000-000000000001}", TypeName: "pdw_sampleorder" };

test("get returns the flag and calls the module action", async () => {
  const e = setup({ version: 2 });
  const f = await e.flags.get(" Sample.Order-Form ");
  assert.equal(f.isEnabled, true);
  assert.equal(f.activeVersion, 2);
  assert.equal(e.request.ModuleKey, "sample");
  assert.equal(e.request.getMetadata().operationType, 0);
});

test("concurrent and repeated reads share one call until the cache expires", async () => {
  const e = setup({ version: 1 });
  await Promise.all([e.flags.get("sample.order-form"), e.flags.isEnabled("sample.order-form")]);
  await e.flags.get("sample.order-form");
  assert.equal(e.calls, 1);
  e.now += 5 * 60 * 1000 + 1;
  await e.flags.get("sample.order-form");
  assert.equal(e.calls, 2);
  await e.flags.get("sample.order-form", { bypassCache: true });
  assert.equal(e.calls, 3);
});

test("failures and unknown keys are off, and failures are not cached", async () => {
  const e = setup({ execute: () => { throw new Error("offline"); } });
  assert.equal((await e.flags.get("sample.order-form")).reason, "Error");
  assert.equal(await e.flags.isEnabled("sample.order-form"), false);
  assert.equal(e.calls, 2);
  assert.equal(e.warnings.length, 2);

  const unknown = await setup().flags.get("sample.constructor");
  assert.equal(unknown.isEnabled, false);
  assert.equal(unknown.reason, "NotFound");
});

for (const [version, form] of [[0, 0], [1, 1], [2, 2], [7, 2]]) {
  test(`double-click with version ${version} opens form ${form}`, async () => {
    const e = setup({ version });
    await e.sample.openRecord([row]);
    assert.deepEqual(e.opened, [{
      entityName: "pdw_sampleorder", entityId: "aaaaaaaa-0000-0000-0000-000000000001", formId: FORM(form)
    }]);
  });
}

test("double-click still opens a record when the flag cannot be read", async () => {
  const e = setup({ execute: () => { throw new Error("offline"); } });
  await e.sample.openRecord([row]);
  assert.equal(e.opened[0].formId, FORM(0));
});

test("double-click falls back to the default form if the target fails", async () => {
  const e = setup({ version: 1, openForm: (o) => { if (o.formId) throw new Error("no access"); } });
  await e.sample.openRecord([row]);
  assert.equal(e.opened.length, 2);
  assert.equal("formId" in e.opened[1], false);
});

test("guard redirects only from the wrong form", async () => {
  const e = setup({ version: 2 });
  const wrong = formContext(1);
  assert.equal(await e.sample.onLoad(wrong), true);
  assert.deepEqual(wrong.navigated, [2]);
  const right = formContext(2);
  assert.equal(await e.sample.onLoad(right), false);
  assert.deepEqual(right.navigated, []);
});

test("guard stays put when the target form is unavailable or there is one form", async () => {
  const e = setup({ version: 2 });
  assert.equal(await e.sample.onLoad(formContext(0, [0, 1])), false);
  assert.equal(e.warnings.length, 1);
  assert.equal(await e.sample.onLoad(formContext(null)), false);
});

test("a table can be routed by one feature only", () => {
  const e = setup();
  e.router.register("pdw_sampleorder", { feature: "sample.order-form", forms: { 0: "x" } });
  assert.equal(e.router.register("pdw_sampleorder", { feature: "sample.other", forms: { 0: "x" } }), false);
  assert.equal(e.errors.length, 1);
  assert.throws(() => e.router.register("t", { feature: "a.b", forms: { 1: "x" } }));
});

test("works when the sample script loads before the library", async () => {
  const e = setup({ version: 2, sampleFirst: true });
  await e.sample.openRecord([row]);
  assert.equal(e.opened[0].formId, FORM(2));
});
