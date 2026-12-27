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

  const onModuleLoad = (context) => showAuditNote(context.getFormContext());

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
    return Promise.all([refresh(), showAuditNote(form)]);
  }

  /** Text for the dialog shown after a sync. */
  function summarize(result) {
    const lines = result.modules.map((m) => `${m.key}: ${m.status.toLowerCase()}${m.errors.map((e) => `\n  • ${e}`).join("")}`);
    if (!lines.length) lines.push("No manifests were found.");
    if (result.warnings.length) lines.push("", "Warnings:", ...result.warnings.map((w) => `• ${w}`));
    return lines.join("\n");
  }

  async function run(moduleKey) {
    const request = {
      getMetadata: () => ({
        boundParameter: null,
        operationType: 0,
        operationName: "pdw_SyncFeatureManifests",
        parameterTypes: moduleKey ? { ModuleKey: { typeName: "Edm.String", structuralProperty: 1 } } : {},
      }),
    };
    if (moduleKey) request.ModuleKey = moduleKey;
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
    let dialog;
    xrm().Utility.showProgressIndicator("Syncing feature flags...");
    try {
      const result = await run(form?.getAttribute("pdw_key").getValue());
      dialog = { title: result.succeeded ? "Sync finished" : "Sync finished with errors", text: summarize(result) };
    } catch (e) {
      dialog = { title: "Sync failed", text: `Nothing was changed. ${e?.message || e}` };
    } finally {
      xrm().Utility.closeProgressIndicator();
    }
    await xrm().Navigation.openAlertDialog(dialog, { width: 520, height: 320 });
    if (form) {
      await form.data.refresh(false);
      form.getControl("features")?.refresh();
    } else control?.refresh?.();
  }

  root.FlagAdmin = { onFeatureLoad, onModuleLoad, sync, describe, summarize };
})(pdw);
