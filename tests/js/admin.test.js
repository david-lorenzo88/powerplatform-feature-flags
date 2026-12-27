const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "../../src/sdk-js/admin.js"), "utf8");

function setup(execute) {
  const env = { log: [], requests: [], dialogs: [], audit: true, stored: "ENV-1", current: "env-1", questions: [], answer: true };
  const window = {
    fetch: async (url) => {
      env.url = url;
      if (env.current instanceof Error) throw env.current;
      return { ok: true, json: async () => ({ Detail: { EnvironmentId: env.current } }) };
    },
    Xrm: {
      Utility: { getGlobalContext: () => ({ getClientUrl: () => "https://org.example", organizationSettings: { organizationId: "{ORG}" } }), showProgressIndicator: () => env.log.push("busy"), closeProgressIndicator: () => env.log.push("idle") },
      Navigation: {
        openAlertDialog: async (d) => env.dialogs.push(d),
        openConfirmDialog: async (q) => { env.questions.push(q.text); return { confirmed: env.answer }; },
      },
      WebApi: {
        online: { execute: async (r) => { env.requests.push(r); return execute(r); } },
        retrieveMultipleRecords: async (t, q) => {
          if (t === "pdw_module") { env.moduleQuery = q; return { entities: [{ pdw_key: "sales", pdw_environmentid: env.stored }] }; }
          env.query = q; return { entities: [{ pdw_featureversionid: "V1", pdw_number: 1, pdw_isavailable: true }, { pdw_featureversionid: "V2", pdw_number: 2, pdw_isavailable: true }] }; },
        retrieveRecord: async (table, id) => {
          if (table !== "organization") return { pdw_isenabled: false, pdw_environmentid: env.stored };
          env.organization = id;
          if (env.audit instanceof Error) throw env.audit;
          return { isauditenabled: env.audit };
        },
      },
    },
  };
  vm.runInNewContext(source, { window, console: { warn: (...a) => env.log.push(a[0]) } });
  env.admin = window.pdw.FlagAdmin;
  return env;
}
const ok = (modules, warnings = [], Succeeded = true) => async () => ({ json: async () => ({ Succeeded, ResultJson: JSON.stringify({ modules, warnings }) }) });
const base = { isOn: true, moduleOn: true, moduleName: "Sales", activeVersionId: "a", versions: [{ id: "a", number: 1, isAvailable: true }], now: new Date(2026, 5, 15, 12) };
const ids = (env, change) => Array.from(env.admin.describe({ ...base, ...change }), (n) => `${n.id}:${n.level}`);

function moduleForm({ dirty = false, saveFails = false } = {}) {
  const calls = [];
  return {
    calls,
    data: {
      entity: { getIsDirty: () => dirty, getId: () => "{ID}" },
      save: async () => { calls.push("save"); if (saveFails) throw new Error("blocked"); },
      refresh: async (save) => calls.push("refresh " + save),
    },
    getAttribute: () => ({ getValue: () => "sales" }),
    getControl: () => ({ refresh: () => calls.push("grid") }),
  };
}

test("a healthy feature has no notifications", () => assert.deepEqual(ids(setup(), {}), []));

test("notifications follow module, version, lifecycle and removal date", () => {
  const env = setup();
  assert.deepEqual(ids(env, { moduleOn: false }), ["module:WARNING"]);
  assert.deepEqual(ids(env, { moduleOn: false, isOn: false }), []);
  const v = (n, isAvailable, id = "x") => ({ id, number: n, isAvailable });
  assert.deepEqual(ids(env, { versions: [v(1, true, "a"), v(3, true), v(4, false)] }), ["newer:INFO"]);
  assert.match(env.admin.describe({ ...base, versions: [v(1, true, "a"), v(3, true), v(4, false)] })[0].text, /Version 3 is available/);
  assert.deepEqual(ids(env, { versions: [v(2, false, "a"), v(1, true)] }), ["unavailable:WARNING"]);
  assert.deepEqual(ids(env, { lifecycle: 721000002 }), ["retired:WARNING"]);
  assert.deepEqual(ids(env, { lifecycle: 721000002, isOn: false }), ["retired:INFO"]);
  assert.deepEqual(ids(env, { plannedRemoval: new Date(2026, 5, 14) }), ["removal:WARNING"]);
  assert.deepEqual(ids(env, { plannedRemoval: new Date(2026, 5, 15) }), []);
});

test("grid sync covers all modules and refreshes the grid", async () => {
  const env = setup(ok([{ key: "sales", status: "Updated", errors: [] }], ["Careful"]));
  let refreshed = 0;
  await env.admin.sync({ refresh: () => refreshed++ });
  assert.equal("ModuleKey" in env.requests[0], false);
  assert.equal(env.dialogs[0].title, "Sync finished");
  assert.match(env.dialogs[0].text, /sales: updated[\s\S]*Careful/);
  assert.deepEqual(env.log, ["busy", "idle"]);
  assert.equal(refreshed, 1);
});

test("form sync covers its own module and saves pending changes first", async () => {
  const env = setup(ok([{ key: "sales", status: "Invalid", errors: ["Bad"] }], [], false));
  const form = moduleForm({ dirty: true });
  await env.admin.sync(form);
  assert.equal(env.requests[0].ModuleKey, "sales");
  assert.equal(env.requests[0].getMetadata().parameterTypes.ModuleKey.typeName, "Edm.String");
  assert.equal(env.dialogs[0].title, "Sync finished with errors");
  assert.match(env.dialogs[0].text, /Bad/);
  assert.deepEqual(form.calls, ["save", "refresh false", "grid"]);
});

test("a blocked save stops the sync", async () => {
  const env = setup(ok([]));
  await env.admin.sync(moduleForm({ dirty: true, saveFails: true }));
  assert.equal(env.requests.length, 0);
});

test("a failed call is reported and the progress indicator closes", async () => {
  const env = setup(async () => { throw new Error("No privilege"); });
  await env.admin.sync({ refresh() {} });
  assert.equal(env.dialogs[0].title, "Sync failed");
  assert.match(env.dialogs[0].text, /No privilege/);
  assert.deepEqual(env.log, ["busy", "idle"]);
});

test("feature form limits the version picker and registers handlers once", async () => {
  const env = setup();
  const filters = [], notes = [], handlers = [];
  let post = 0;
  const picker = { addPreSearch: (f) => handlers.push(f), addCustomFilter: (x, t) => filters.push([x, t]) };
  const values = { pdw_moduleid: [{ id: "{M}", name: "Sales" }], pdw_isenabled: true, pdw_activeversionid: [{ id: "{V1}" }] };
  const form = {
    getAttribute: (n) => ({ getValue: () => values[n] ?? null }),
    getControl: () => picker,
    data: { entity: { getId: () => "{F1}", addOnPostSave: () => post++ } },
    ui: { clearFormNotification() {}, setFormNotification: (t, l, id) => notes.push(id) },
  };
  const context = { getFormContext: () => form };
  await env.admin.onFeatureLoad(context);
  await env.admin.onFeatureLoad(context);
  assert.equal(handlers.length, 1);
  assert.equal(post, 1);
  handlers[0]();
  assert.match(filters[0][0], /pdw_featureid" operator="eq" value="f1"/);
  assert.match(env.query, /eq f1$/);
  assert.deepEqual(notes.slice(0, 2), ["module", "newer"]);
});

test("module form warns only when the environment does not audit", async () => {
  const env = setup();
  const shown = new Map();
  const context = { getFormContext: () => ({ data: { entity: { getId: () => "{M}" } }, ui: { setFormNotification: (t, l, id) => shown.set(id, `${l}: ${t}`), clearFormNotification: (id) => shown.delete(id) } }) };
  env.audit = false;
  await env.admin.onModuleLoad(context);
  assert.equal(env.organization, "org");
  assert.match(shown.get("audit"), /^WARNING: Auditing is off/);
  env.audit = true;
  await env.admin.onModuleLoad(context);
  assert.equal(shown.size, 0);
  for (const unknown of [undefined, new Error("No access")]) {
    env.audit = unknown;
    await env.admin.onModuleLoad(context);
    assert.equal(shown.size, 0);
  }
  assert.deepEqual(env.log, ["The audit setting could not be read"]);
});

test("feature form shows the audit warning next to its own notes", async () => {
  const env = setup();
  env.audit = false;
  const notes = [];
  const values = { pdw_moduleid: [{ id: "{M}", name: "Sales" }], pdw_isenabled: true, pdw_activeversionid: [{ id: "{V1}" }] };
  await env.admin.onFeatureLoad({ getFormContext: () => ({
    getAttribute: (n) => ({ getValue: () => values[n] ?? null }),
    getControl: () => null,
    data: { entity: { getId: () => "{F1}" } },
    ui: { clearFormNotification() {}, setFormNotification: (t, l, id) => notes.push(id) },
  }) });
  assert.deepEqual(notes.sort(), ["audit", "module", "newer"]);
});

function copyForm() {
  const form = moduleForm();
  form.shown = new Map();
  form.ui = { setFormNotification: (t, l, id) => form.shown.set(id, l), clearFormNotification: (id) => form.shown.delete(id) };
  return form;
}

test("module form warns about flags copied from another environment", async () => {
  const env = setup();
  const form = copyForm();
  const load = () => env.admin.onModuleLoad({ getFormContext: () => form });
  await load();
  assert.equal(form.shown.size, 0);
  assert.match(env.url, /^https:\/\/org\.example\/api\/data\/v9\.2\/RetrieveCurrentOrganization\(/);
  env.stored = "env-2";
  await load();
  assert.equal(form.shown.get("copied"), "WARNING");
  for (const [stored, current] of [[null, "env-1"], ["env-2", undefined]]) {
    Object.assign(env, { stored, current });
    await load();
    assert.equal(form.shown.size, 0);
  }
  env.current = new Error("offline");
  await load();
  assert.equal(form.shown.size, 0);
});

test("sync asks before it confirms copied flags", async () => {
  const env = setup(ok([{ key: "sales", status: "Unchanged", errors: [] }]));
  env.stored = "env-2";
  await env.admin.sync(copyForm());
  assert.match(env.questions[0], /flags of sales/);
  assert.match(env.moduleQuery, /pdw_key eq 'sales'/);
  assert.equal(env.requests[0].ConfirmEnvironment, true);
  assert.equal(env.requests[0].getMetadata().parameterTypes.ConfirmEnvironment.typeName, "Edm.Boolean");

  env.answer = false;
  await env.admin.sync({ refresh() {} });
  assert.equal("ConfirmEnvironment" in env.requests[1], false);
  assert.equal("ConfirmEnvironment" in env.requests[1].getMetadata().parameterTypes, false);
});

test("sync does not ask when nothing was copied or the check fails", async () => {
  const env = setup(ok([]));
  await env.admin.sync({ refresh() {} });
  env.current = new Error("offline");
  await env.admin.sync({ refresh() {} });
  assert.equal(env.questions.length, 0);
  assert.equal(env.requests.length, 2);
});
