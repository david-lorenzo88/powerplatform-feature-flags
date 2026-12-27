// pdw_/featureflags/featureflags.js
// Everything resolves to "off" on failure, so new behaviour never appears by accident.
var pdw = window.pdw || {};
window.pdw = pdw;

(function (root) {
  "use strict";
  if (root.FeatureFlags) return; // several forms and commands may load this file

  const TTL_MS = 5 * 60 * 1000;
  const STORE = "pdw.featureflags.";
  const pending = new Map();
  const xrm = () => window.Xrm;
  const off = (reason) => ({ isEnabled: false, activeVersion: 0, reason });
  const normalize = (key) => String(key || "").trim().toLowerCase();

  function storageKey(moduleKey) {
    // Scoped to the environment: one browser tab can visit several.
    return STORE + xrm().Utility.getGlobalContext().getClientUrl() + "|" + moduleKey;
  }

  function readCache(moduleKey) {
    try {
      const entry = JSON.parse(window.sessionStorage.getItem(storageKey(moduleKey)));
      return entry && entry.expires > Date.now() ? entry.features : null;
    } catch (e) {
      return null;
    }
  }

  function writeCache(moduleKey, features) {
    try {
      window.sessionStorage.setItem(storageKey(moduleKey),
        JSON.stringify({ expires: Date.now() + TTL_MS, features }));
    } catch (e) { /* storage blocked or full: work uncached */ }
  }

  async function fetchModule(moduleKey) {
    const request = {
      ModuleKey: moduleKey,
      getMetadata: () => ({
        boundParameter: null,
        operationType: 0, // Action
        operationName: "pdw_GetFeatures",
        parameterTypes: { ModuleKey: { typeName: "Edm.String", structuralProperty: 1 } }
      })
    };
    const response = await xrm().WebApi.online.execute(request);
    if (!response.ok) throw new Error("pdw_GetFeatures returned " + response.status);
    const body = await response.json();
    const features = {};
    JSON.parse(body.FeaturesJson).forEach((f) => { features[f.key] = f; });
    writeCache(moduleKey, features);
    return features;
  }

  function loadModule(moduleKey, bypassCache) {
    const cached = bypassCache ? null : readCache(moduleKey);
    if (cached) return Promise.resolve(cached);
    if (!pending.has(moduleKey)) {
      pending.set(moduleKey, fetchModule(moduleKey).finally(() => pending.delete(moduleKey)));
    }
    return pending.get(moduleKey);
  }

  async function get(featureKey, options) {
    const key = normalize(featureKey);
    try {
      const features = await loadModule(key.split(".")[0], !!(options && options.bypassCache));
      const f = Object.prototype.hasOwnProperty.call(features, key) ? features[key] : null;
      if (f) return { isEnabled: f.isEnabled, activeVersion: f.activeVersion, reason: f.reason };
      console.warn(`[pdw] Feature '${key}' not found; treated as off.`);
      return off("NotFound");
    } catch (e) {
      console.warn(`[pdw] Feature '${key}' could not be read; treated as off.`, e);
      return off("Error");
    }
  }

  root.FeatureFlags = {
    get,
    isEnabled: async (key, options) => (await get(key, options)).isEnabled
  };

  // ---- Form router ----
  const routes = {};
  const formId = (id) => String(id || "").replace(/[{}]/g, "").toLowerCase();

  function register(table, route) {
    if (!route || !route.feature || !route.forms || !route.forms[0]) {
      throw new Error(`[pdw] Route for '${table}' needs a feature and a form for version 0.`);
    }
    const existing = routes[table];
    if (existing && normalize(existing.feature) !== normalize(route.feature)) {
      console.error(`[pdw] '${table}' is already routed by '${existing.feature}'; '${route.feature}' ignored.`);
      return false;
    }
    routes[table] = route;
    return true;
  }

  // The highest mapped version that does not exceed the active one.
  function pickForm(route, version) {
    const best = Object.keys(route.forms).map(Number)
      .filter((v) => v <= version)
      .reduce((a, b) => Math.max(a, b), 0);
    return formId(route.forms[best]);
  }

  async function targetForm(table) {
    const route = routes[table];
    if (!route) return null;
    return pickForm(route, (await get(route.feature)).activeVersion);
  }

  // Action of the Mscrm.OpenRecordItem command.
  async function open(item) {
    const options = { entityName: item.TypeName, entityId: formId(item.Id) };
    const target = await targetForm(item.TypeName);
    if (!target) return xrm().Navigation.openForm(options);
    try {
      return await xrm().Navigation.openForm({ ...options, formId: target });
    } catch (e) {
      console.warn(`[pdw] Form ${target} did not open; using the default form.`, e);
      return xrm().Navigation.openForm(options);
    }
  }

  // OnLoad handler of every form in the route. Returns true when it redirects.
  async function guard(executionContext) {
    const formContext = executionContext.getFormContext();
    const target = await targetForm(formContext.data.entity.getEntityName());
    const selector = formContext.ui.formSelector;
    const current = selector && selector.getCurrentItem(); // null when the user has a single form
    if (!target || !current || formId(current.getId()) === target) return false;

    const item = selector.items.get().find((i) => formId(i.getId()) === target);
    if (!item) {
      console.warn(`[pdw] Form ${target} is not available to this user; staying on the current form.`);
      return false;
    }
    item.navigate();
    return true;
  }

  root.FormRouter = { register, open, guard };
})(pdw);
