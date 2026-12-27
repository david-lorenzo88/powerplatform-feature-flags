// pdw_/featureflags/admin.js: form script and Sync command of the Feature Flags admin app.
var pdw = window.pdw || {};
window.pdw = pdw;

(function (root) {
  "use strict";
  if (root.FlagAdmin) return;

  const RETIRED = 721000002;
  const xrm = () => window.Xrm;
  const bare = (id) => String(id || "").replace(/[{}]/g, "").toLowerCase();

  /** Notifications for a feature. `state` holds plain values, so this can be tested without a form. */
  function describe(state) {
    const notes = [];
    const add = (id, level, text) => notes.push({ id, level, text });
    if (state.isOn && !state.moduleOn) add("module", "WARNING", `The module "${state.moduleName}" is off, so this feature is off too.`);
    const active = state.versions.find((v) => v.id === state.activeVersionId);
    if (active && !active.isAvailable) add("unavailable", "WARNING", `Version ${active.number} is no longer available. Choose another version.`);
    const newest = Math.max(0, ...state.versions.filter((v) => v.isAvailable).map((v) => v.number));
    if (active && newest > active.number) add("newer", "INFO", `Version ${newest} is available. This environment uses version ${active.number}.`);
    if (state.lifecycle === RETIRED) {
      add("retired", state.isOn ? "WARNING" : "INFO", `This feature is no longer in its module's manifest${state.isOn ? ", but it is still on" : ""}.`);
    } else if (state.plannedRemoval && startOfDay(state.plannedRemoval) < startOfDay(state.now)) {
      add("removal", "WARNING", "The planned removal date has passed.");
    }
    return notes;
  }
  const startOfDay = (d) => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime();

  async function showNotes(form) {
    const value = (name) => form.getAttribute(name)?.getValue();
    const module = value("pdw_moduleid")?.[0];
    const [versions, moduleRow] = await Promise.all([
      xrm().WebApi.retrieveMultipleRecords("pdw_featureversion", `?$select=pdw_number,pdw_isavailable&$filter=_pdw_featureid_value eq ${bare(form.data.entity.getId())}`),
      module ? xrm().WebApi.retrieveRecord("pdw_module", bare(module.id), "?$select=pdw_isenabled") : { pdw_isenabled: false },
    ]);
    const notes = describe({
      isOn: !!value("pdw_isenabled"),
      moduleOn: moduleRow.pdw_isenabled,
      moduleName: module?.name,
      activeVersionId: bare(value("pdw_activeversionid")?.[0]?.id),
      versions: versions.entities.map((v) => ({ id: bare(v.pdw_featureversionid), number: v.pdw_number, isAvailable: v.pdw_isavailable })),
      lifecycle: value("pdw_lifecycle"),
      plannedRemoval: value("pdw_plannedremovaldate"),
      now: new Date(),
    });
    for (const id of ["module", "unavailable", "newer", "retired", "removal"]) form.ui.clearFormNotification(id);
    for (const n of notes) form.ui.setFormNotification(n.text, n.level, n.id);
  }

  /** Warns when the environment does not audit: changes to flags would leave no history. */
  async function showAuditNote(form) {
    try {
      const id = bare(xrm().Utility.getGlobalContext().organizationSettings.organizationId);
      const environment = await xrm().WebApi.retrieveRecord("organization", id, "?$select=isauditenabled");
      // Only an explicit false: a missing value must not raise a false alarm.
      if (environment.isauditenabled === false) {
        form.ui.setFormNotification("Auditing is off in this environment, so changes to flags are not recorded.", "WARNING", "audit");
      } else form.ui.clearFormNotification("audit");
    } catch (e) {
      console.warn("The audit setting could not be read", e);
    }
  }

  /** The Power Platform environment this app runs in; the same value that the sync stores. */
  async function currentEnvironment() {
    const url = xrm().Utility.getGlobalContext().getClientUrl() +
      "/api/data/v9.2/RetrieveCurrentOrganization(AccessType=Microsoft.Dynamics.CRM.EndpointAccessType'Default')";
    const response = await window.fetch(url, { headers: { Accept: "application/json" } });
    if (!response.ok) throw new Error("RetrieveCurrentOrganization returned " + response.status);
    return bare((await response.json()).Detail?.EnvironmentId);
  }

  /** Whether a module's flags came from another environment. Unknown values must not raise a false alarm. */
  const isCopied = (stored, current) => !!stored && !!current && bare(stored) !== bare(current);

  /** Copied modules: the one given, or any. */
  async function findCopied(moduleKey) {
    const filter = moduleKey ? `&$filter=pdw_key eq '${moduleKey}'` : "";
    const [rows, current] = await Promise.all([
      xrm().WebApi.retrieveMultipleRecords("pdw_module", `?$select=pdw_key,pdw_environmentid${filter}`),
      currentEnvironment(),
    ]);
    return rows.entities.filter((m) => isCopied(m.pdw_environmentid, current)).map((m) => m.pdw_key);
  }

  /** Warns when the environment was copied and nobody has confirmed its flags yet. */
  async function showCopyNote(form, moduleId) {
    try {
      const [row, current] = await Promise.all([
        xrm().WebApi.retrieveRecord("pdw_module", bare(moduleId), "?$select=pdw_environmentid"),
        currentEnvironment(),
      ]);
      if (isCopied(row.pdw_environmentid, current)) {
        form.ui.setFormNotification("These flags were copied from another environment. Check them, then select Sync on the module to confirm them.", "WARNING", "copied");
      } else form.ui.clearFormNotification("copied");
    } catch (e) {
      console.warn("The environment of the flags could not be checked", e);
    }
  }

  function onModuleLoad(context) {
    const form = context.getFormContext();
    return Promise.all([showAuditNote(form), showCopyNote(form, form.data.entity.getId())]);
  }

  function onFeatureLoad(context) {
    const form = context.getFormContext();
    const refresh = () => showNotes(form).catch((e) => console.warn("Feature flag notes could not be loaded", e));
    const picker = form.getControl("pdw_activeversionid");
    // Load can run again after a data refresh; register the handlers once.
    if (picker && !picker.pdwFiltered) {
      picker.pdwFiltered = true;
      picker.addPreSearch(() => picker.addCustomFilter(
        `<filter type="and"><condition attribute="pdw_featureid" operator="eq" value="${bare(form.data.entity.getId())}" />` +
        '<condition attribute="pdw_isavailable" operator="eq" value="1" /></filter>', "pdw_featureversion"));
      form.data.entity.addOnPostSave?.(refresh);
    }
    const module = form.getAttribute("pdw_moduleid")?.getValue()?.[0];
    return Promise.all([refresh(), showAuditNote(form), module && showCopyNote(form, module.id)]);
  }

  /** Text for the dialog shown after a sync. */
  function summarize(result) {
    const lines = result.modules.map((m) => `${m.key}: ${m.status.toLowerCase()}${m.errors.map((e) => `\n  • ${e}`).join("")}`);
    if (!lines.length) lines.push("No manifests were found.");
    if (result.warnings.length) lines.push("", "Warnings:", ...result.warnings.map((w) => `• ${w}`));
    return lines.join("\n");
  }

  /** Returns true when the user confirms copied flags. Not being able to check never blocks the sync. */
  async function askToConfirm(moduleKey) {
    let copied;
    try { copied = await findCopied(moduleKey); } catch (e) {
      console.warn("The environment of the flags could not be checked", e);
      return false;
    }
    if (!copied.length) return false;
    const answer = await xrm().Navigation.openConfirmDialog({
      title: "Flags copied from another environment",
      text: `The flags of ${copied.join(", ")} came with a copy of another environment. Have you checked that they are right for this one?`,
      confirmButtonLabel: "Yes, confirm them",
      cancelButtonLabel: "Not yet, only sync",
    }, { width: 520, height: 260 });
    return answer.confirmed;
  }

  async function run(moduleKey, confirm) {
    const parameterTypes = {};
    if (moduleKey) parameterTypes.ModuleKey = { typeName: "Edm.String", structuralProperty: 1 };
    if (confirm) parameterTypes.ConfirmEnvironment = { typeName: "Edm.Boolean", structuralProperty: 1 };
    const request = {
      getMetadata: () => ({
        boundParameter: null,
        operationType: 0,
        operationName: "pdw_SyncFeatureManifests",
        parameterTypes,
      }),
    };
    if (moduleKey) request.ModuleKey = moduleKey;
    if (confirm) request.ConfirmEnvironment = true;
    const response = await xrm().WebApi.online.execute(request);
    const body = await response.json();
    return { succeeded: body.Succeeded, ...JSON.parse(body.ResultJson) };
  }

  /** Command action. `control` is the grid (all modules) or the module form (that module only). */
  async function sync(control) {
    const form = control?.data?.entity ? control : null;
    // A blocked save shows its own message; do not discard the user's changes.
    if (form?.data.entity.getIsDirty()) {
      try { await form.data.save(); } catch { return; }
    }
    const moduleKey = form?.getAttribute("pdw_key").getValue();
    const confirm = await askToConfirm(moduleKey);
    let dialog;
    xrm().Utility.showProgressIndicator("Syncing feature flags...");
    try {
      const result = await run(moduleKey, confirm);
      dialog = { title: result.succeeded ? "Sync finished" : "Sync finished with errors", text: summarize(result) };
    } catch (e) {
      dialog = { title: "Sync failed", text: `Nothing was changed. ${e?.message || e}` };
    } finally {
      xrm().Utility.closeProgressIndicator();
    }
    await xrm().Navigation.openAlertDialog(dialog, { width: 520, height: 320 });
    if (form) {
      await form.data.refresh(false);
      if (confirm) await showCopyNote(form, form.data.entity.getId());
      form.getControl("features")?.refresh();
    } else control?.refresh?.();
  }

  root.FlagAdmin = { onFeatureLoad, onModuleLoad, sync, describe, summarize };
})(pdw);
