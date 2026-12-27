# Power Platform Feature Flags: design spec

Status: draft for review, 2026-12-22

## 1. Goal

Deploy features dark, then enable or disable them per module in each environment without a new deployment. One Dataverse solution provides the flag store, the evaluation API, client libraries and an admin app.

### Decisions

| Topic | Decision |
|---|---|
| Versioning | A feature has numbered versions (1, 2, 3...). Each environment selects one active version. |
| Targeting | Environment only: everyone in an environment gets the same result. |
| Enforcement | Every check lives in code or inside the component. The exceptions are cloud flows and views that the manifest assigns to a feature: the flag turns those on and off, because they cannot check it in time. See "Components that follow a flag". |
| Values | Definitions and defaults ship with each module. On/off and active version are local and never overwritten by a deployment. |
| New version shipped | The environment stays on its current version until an admin changes it. |
| Missing or unreadable flag | Off, and logged. |
| Admin UI | Model-driven app only. |
| Views | Turned on and off with the flag if the manifest assigns them to a feature. Otherwise gated by the forms, buttons, scripts and pages that open them. |
| Prefix | `pdw` |
| Extras | Module master switch, dependencies, auditing, lifecycle and expiry. |

### Out of scope for the first release

User, team or percentage targeting; scheduled activation; central multi-environment management; custom history and rollback beyond Dataverse auditing.

## 2. Concepts

- **Module**: a deployable business area, normally one solution. Key: `sales`.
- **Feature**: a capability in a module. Key: `sales.quote-approval` (lowercase, stable forever).
- **Feature version**: an integer identifying one implementation. It is not the solution version.

A feature is **on** when it exists, its module is enabled, it is enabled, and it has an active version. The API returns `ActiveVersion = 0` whenever the feature is off, so callers can branch on that single number.

## 3. Data model

All tables are organization-owned. "Shipped" columns are written only by manifest sync; "Local" columns only by admins, apart from their initial values.

### `pdw_module`

| Column | Source | Notes |
|---|---|---|
| `pdw_key` | Shipped | Alternate key |
| `pdw_name`, `pdw_solutionname` | Shipped | |
| `pdw_manifesthash`, `pdw_lastsyncedon` | Sync | Skips unchanged manifests |
| `pdw_environmentid` | Sync | The environment the flags were last confirmed for |
| `pdw_componentsrequestedon` | Sync | Writing it starts a check of the module's flows and views |
| `pdw_isenabled` | **Local** | Master switch; initially on |

### `pdw_feature`

| Column | Source | Notes |
|---|---|---|
| `pdw_key` | Shipped | Alternate key, full `module.feature` |
| `pdw_moduleid`, `pdw_name`, `pdw_description` | Shipped | |
| `pdw_defaultenabled`, `pdw_defaultversion` | Shipped | Used only when the feature is first created |
| `pdw_ownername`, `pdw_plannedremovaldate` | Shipped | |
| `pdw_lifecycle` | Shipped | In development, Released, Retired |
| `pdw_components` | Shipped | JSON list of the flows and views that follow the flag |
| `pdw_componentstatus` | Component switch | Result of its last check |
| `pdw_isenabled` | **Local** | |
| `pdw_activeversionid` | **Local** | Lookup to a version of the same feature |

### `pdw_featureversion`

`pdw_featureid`, `pdw_number` (unique per feature), `pdw_description`, `pdw_isavailable`. All shipped.

### `pdw_featuredependency`

`pdw_featureid` (the dependent), `pdw_requiredfeatureid`, `pdw_minimumversion`. All shipped.

## 4. How definitions reach an environment

Dataverse solutions carry components, not table rows. Each module solution therefore includes a **manifest web resource**, and a sync operation turns it into rows.

Name: `<prefix>_/featureflags/<module>.manifest.js`. The content is JSON; `.js` is used because web resources have no JSON type.

```json
{
  "schema": 1,
  "module": { "key": "sales", "name": "Sales", "solution": "ContosoSales" },
  "features": [
    {
      "key": "sales.quote-approval",
      "name": "Quote approval",
      "description": "Approval before a quote is activated",
      "owner": "Sales squad",
      "lifecycle": "released",
      "plannedRemoval": "2027-06-30",
      "default": { "enabled": false, "version": 1 },
      "versions": [
        { "number": 1, "description": "Single approver" },
        { "number": 2, "description": "Approval matrix" }
      ],
      "requires": [{ "feature": "core.approvals", "minVersion": 1 }],
      "components": [
        { "type": "flow", "id": "<workflow id>", "name": "Send quote for approval" },
        { "type": "view", "id": "<saved query id>", "name": "Quotes by approver", "minVersion": 2 }
      ]
    }
  ]
}
```

`pdw_SyncFeatureManifests` runs as a **pipeline step after import**. The admin app also has a **Sync** button for manual imports. Importing alone does not register new features; until sync runs, they evaluate as off.

Sync rules:

1. Validate each manifest completely before writing. An invalid manifest leaves that module unchanged.
2. Create missing rows, applying defaults to local columns. If a feature defaults to on but its dependencies are unmet, create it off and warn.
3. Update shipped columns on existing rows. Never touch local columns.
4. Mark features removed from the manifest as Retired and versions as unavailable. Never delete them.
5. Report warnings, for example an active version that is no longer available or a newly unmet dependency.

Running sync twice gives the same result, and an unchanged manifest is skipped.

Details:

- The module key must match the file name. Two manifests for the same module are an error.
- Dependency rows are the exception to rule 4: when a manifest drops a dependency, its row is deleted.
- If a required feature is not installed, sync succeeds with a warning and tries again on the next run. A feature created off for this reason stays off until an admin enables it.
- `Succeeded` is false if any manifest is invalid. Valid modules in the same run are still updated.
- An unexpected Dataverse error fails the call and rolls back the whole run.

## 5. Custom APIs

All are unbound **Actions**. Power Automate's Dataverse connector cannot call Functions, and this cannot be changed after creation.

| API | Input | Output |
|---|---|---|
| `pdw_GetFeature` | `FeatureKey` (String) | `IsEnabled` (Boolean), `ActiveVersion` (Integer), `Reason` (String) |
| `pdw_GetFeatures` | `ModuleKey` (String) | `FeaturesJson` (String): key, enabled, version |
| `pdw_SyncFeatureManifests` | `ModuleKey` (String, optional), `ConfirmEnvironment` (Boolean, optional) | `Succeeded` (Boolean), `ResultJson` (String) |

`Reason` is one of `Enabled`, `FeatureDisabled`, `ModuleDisabled`, `NoActiveVersion`, `NotFound`, `Error`.

- `pdw_GetFeature` is enabled for classic workflows. That setting is also permanent, and the simple types above meet its restrictions.
- The read APIs run their queries as SYSTEM, so app users need no access to the flag tables. They expose only state, never owner or description.
- `pdw_GetFeature` **returns** `NotFound` or `Error` instead of throwing. `pdw_GetFeatures` does throw if it cannot read, so clients can tell a failure from an empty module and avoid caching it. The JavaScript library turns that into off. Both use queries that return zero rows, not retrieves that fail. This matters because a caught Dataverse exception can still invalidate a synchronous plugin's transaction.
- Sync requires write access to the feature table (`prvWritepdw_feature`), so only users who may change flags can run it.

## 6. Using flags in each artifact

| Artifact | Where the check goes |
|---|---|
| Plugin, Custom API, custom workflow activity | C# SDK at the start of `Execute` |
| Cloud flow | "Perform an unbound action" `pdw_GetFeature` first, then Condition or Switch on `ActiveVersion`. Assign the flow to the feature as well if it should not even start while the feature is off |
| Form | JavaScript in OnLoad. New controls are **hidden by default** and shown when on, which avoids flicker and fails safe |
| Form per version, including double-click from a view | Form router: grid open command plus OnLoad guard. See "Opening a form by version" |
| Command button | JavaScript enable rule returning a Promise |
| Web resource, HTML page | JavaScript library |
| PCF control | Host passes state as an input property |
| Code app | Generated service of `pdw_GetFeature`, with [the helper](../samples/code-apps/README.md) for caching and safe failure |
| Custom page, canvas app | Add the `Environment` data source, call `pdw_GetFeature` in `OnVisible`, store the result in a variable and read it with `Coalesce(flag.ActiveVersion, 0)`, because a blank version does not match `0`. Connect at least one Dataverse table too |
| Classic workflow | "Perform Action" step calling `pdw_GetFeature` |
| Business rule | Cannot call an API. Use a form script or plugin when the logic must be flagged |
| Business process flow | Form script controls visibility |
| View | Assign it to the feature in the manifest. The table's default view cannot be turned off |
| Dashboard, sitemap entry | Cannot run a check. Gate the button, form or page that opens it |
| Copilot Studio agent | Call the action, or a flow that checks it |
| Power Pages | Server logic called from Liquid, so that hidden content never reaches the browser. See [the sample](../samples/power-pages/README.md). Check in the plugin or flow behind the page too |
| External integration | Call the API through the Dataverse Web API |
| Table, column, relationship, security role | Not flagged. Ship as additive, backward-compatible changes |

**Known limits**

- A disabled feature's sitemap entry remains visible. It can point to a custom page that shows a "not available" message.
- A view or flow that is not assigned to the feature in the manifest behaves as before: the view stays in the selector, and the flow consumes a run before it checks its flag.
- The JavaScript library always asks the server. Without a connection, for example in mobile offline, features are off once the 5-minute cache expires.
- Hiding UI is not security. Anything that must not happen while a feature is off also needs a server-side check.
- Power Fx commands do not fully support Dataverse actions with parameters, so command buttons use JavaScript.

### Components that follow a flag

A view cannot check a flag, and a flow can only do so once it is running. The manifest can therefore assign both to a feature, and the flag turns them on and off.

| Property | Meaning |
|---|---|
| `type` | `flow` (cloud flow) or `view` (public view) |
| `id` | Its ID, which is the same in every environment the solution goes to |
| `name` | Optional; used in messages |
| `minVersion` | First version that uses it. 1 if missing. **0** means that it is also on while the feature is off |
| `maxVersion` | Last version that uses it. No limit if missing |

A flow that version 1 replaces has `"minVersion": 0, "maxVersion": 0`: it runs until the feature is turned on, and again if it is turned off.

An asynchronous plug-in step does the work after a change of the feature or the module switch, and after every sync:

- **It never blocks a flag.** It runs outside the transaction, so a flow that cannot start does not undo the change. The result is on the feature's form, under **Last check**.
- **Components follow seconds later**, when the system job runs. A flow that must not do something while the feature is off still needs its own check.
- **It reads the current state**, so late or repeated jobs lead to the same result. Components that are already right are not written.
- **The sync repeats the check even if the manifest did not change**, because Dataverse solutions do not carry the state of a view: every import turns it on again.
- **A flow is switched as its owner.** Only a user with access to the flow's connections can turn it on. If a team owns the flow, the system user is used, which probably cannot.
- **The flag owns the state.** A flow turned off by hand is turned on again by the next sync or change. When a component leaves the manifest, or its feature is retired, it stays as it is.
- One feature per component. A manifest that repeats one is invalid; if two modules claim the same one, the sync warns.

Changing the state of a managed component adds an unmanaged layer to it. What that means for later upgrades is listed under "To prove".

### C#

```csharp
var flags = new FeatureFlagClient(serviceProvider);

switch (flags.GetVersion("sales.quote-approval"))
{
    case 0: return;               // off
    case 1: RunSingleApprover(); break;
    default: RunApprovalMatrix(); break;
}
```

Distributed as a source-only NuGet package, so consuming plugins need no assembly merging. It calls `pdw_GetFeature`, keeping the evaluation rules in one place.

### JavaScript

```javascript
const flag = await pdw.FeatureFlags.get("sales.quote-approval");
formContext.getControl("new_approver").setVisible(flag.isEnabled);

// Command button enable rule
function canApprove() {
  return pdw.FeatureFlags.isEnabled("sales.quote-approval");
}
```

Shipped as `pdw_/featureflags/featureflags.js` with TypeScript definitions. If a call fails or the client is offline, it resolves to off and logs a console warning.

### Opening a form by version

Double-clicking a row in a view opens the form that matches the feature's active version. The JavaScript library includes a **form router** with two parts:

1. **Grid open command.** The module defines the command `Mscrm.OpenRecordItem` on the table. The app runs it instead of its default action when a user opens a row, so the router can check the flag and call `Xrm.Navigation.openForm` with the right `formId`. The correct form opens first time.
2. **OnLoad guard.** Every form in the route checks the flag on load and, if it is the wrong form, navigates to the right one. This covers routes that bypass the grid command: lookups, global search, shared links, new records and the form selector. The user may briefly see the first form.

Each module registers its routes in its own script:

```javascript
function router() {
  pdw.FormRouter.register("quote", {
    feature: "sales.quote-approval",
    forms: {
      0: "<form id when off>",
      1: "<form id for v1>",
      2: "<form id for v2>"
    }
  });
  return pdw.FormRouter;
}

// Mscrm.OpenRecordItem command action
function openQuote(selectedItems) {
  return router().open(selectedItems[0]);
}

// OnLoad of every form in the route
function onQuoteLoad(executionContext) {
  return router().guard(executionContext);
}
```

Rules:

- Never use `pdw` at the top level of a script, only inside functions. Form libraries load in parallel, so the shared library may not be ready yet, whatever the order on the form.
- `0` is required. It is used when the feature is off or the flag cannot be read.
- If the active version has no form, use the highest mapped version below it. A version without form changes needs no entry.
- One route per table. Registering a second feature for it is rejected with a console error, because two features cannot both choose the form.
- The guard navigates only when the current form differs from the target, so it cannot loop.
- All forms in a route ship active, are included in the app, and have the same security roles. If the user cannot access the target form, the guard stays on the current form and logs a warning.
- If the router fails, the record still opens in the default form.
- The first open may wait for one flag call. Later ones use the cache, so a toggle can take up to 5 minutes to reach an open browser session.

The button that carries the command must also have the ID `Mscrm.OpenRecordItem`; with any other ID, the prototype button worked but opening a row did not. The command also needs a `SelectionCountRule` for exactly one row. Without it, Power Apps hides the command as soon as a row is selected. The command is defined once per table, in the classic command XML. A table that already customizes `Mscrm.OpenRecordItem` must merge the two behaviours. For grids using the Power Apps grid control, the `OnRecordSelect` event is the documented alternative; it fires on row selection, so use it only if the command does not work there.

### Handling versions

An unknown higher version should run the newest implementation the component has, as in the C# example. Evaluate a flag once per operation and pass the result on, so one operation cannot mix versions.

## 7. Caching

| Caller | Cache | Longest delay after a toggle |
|---|---|---|
| Flows and views in the manifest | None; a system job follows each change | Until the job has run, normally seconds |
| C# SDK | Static, per sandbox worker | 60 seconds |
| JavaScript | Per browser session, loaded by module | 5 minutes |
| Flow, custom page | None by default; one call per run or app start | Next run or app start |

There is no way to clear every worker's cache at once, so toggles are **eventually consistent**. The admin app says so. `Error` results are not cached. Callers can bypass the cache for critical checks.

## 8. Admin rules

Synchronous plugins on the flag tables enforce these for the app, API and imports alike:

- A feature can be enabled only with an available active version and all dependencies on at the minimum version.
- A feature or module cannot be turned off, or a version lowered, while an enabled feature elsewhere depends on it. The message names the dependents.
- Turning a module off keeps its features' settings. Turning it back on revalidates their dependencies.
- Circular dependencies are rejected by sync.
- Shipped columns are read-only outside sync, and only sync creates rows. Rows cannot be deactivated.
- Only problems that a change would add are blocked. Existing ones, for example after a new manifest, do not stop other changes.

Deleting rows is not blocked by a rule. The two roles below do not allow it, but a system administrator can do it. Sync does not restore a deleted feature until its manifest changes or the module's `pdw_manifesthash` is cleared.

Dependencies are enforced on change, not on each evaluation. If a new manifest adds an unmet dependency, sync warns and leaves the feature running.

### Model-driven app

- **Modules**: master switch and features subgrid. "Sync all" on the list, "Sync module" on the form.
- **Features**: toggle, version picker limited to available versions, dependencies and dependents. Messages on the form say when the module is off, a newer version is available, the active version is unavailable, the feature is retired or its removal date has passed.
- **Views**: Enabled, Disabled, Newer version available, Past removal date, Retired but still present. Enabled and Disabled take the module switch into account.

The Sync buttons are modern commands, not classic ribbon buttons, so deploying them needs no ribbon rebuild. Everyone who can open the app sees them; users without the administrator role get an error when they click. The app is available to both security roles.

### Security roles

| Role | Access |
|---|---|
| `Feature Flags Administrator` | Read all, change local columns, run sync, see audit history |
| `Feature Flags Reader` | Read all |

Assign them in addition to a normal user role such as Basic User. Neither role can create or delete flag rows; sync does that as SYSTEM. The deployment removes the privileges that Dataverse adds to every new role, such as reading plug-in assemblies. Four cannot be removed: reading, creating and writing SharePoint data, and reading SharePoint documents. Dataverse keeps them on every role, Basic User included, so the flag roles give users nothing extra through them. `verify-rules` compares the complete list and accepts only those four in addition.

Deployment service principals need the administrator role.

### Auditing and lifecycle

Auditing is enabled on the module and feature tables, for every column except those that only the sync and the component switch write. Dataverse creates lookup columns with auditing off, so the deployment turns it on for each column; otherwise changes of active version would not be recorded.

It records changes only if auditing is also on at environment level. The deployment never changes that setting, because it affects other tables and uses log storage. Both forms show a warning while it is off. Changes made before it was turned on cannot be recovered. After switching it on, allow a few minutes: changes made about 30 seconds later were not recorded in the prototype, and new entries can take around 20 seconds to appear. A form can also show the old warning once, until it is loaded again.

Users see who changed what, and when, under **Related > Audit History** on a module or feature. This needs the `prvReadRecordAuditHistory` privilege, which the administrator role includes and the reader role does not: it applies to every audited record the user can read, not only to flags.

Lifecycle status and removal dates are informational and never change evaluation.

To retire a feature: make the new behaviour permanent, remove the checks, remove it from the manifest, sync.

## 9. Solution and ALM

One managed solution, `PdwFeatureFlags`, contains the tables, APIs, plugins, JavaScript library, app and roles.

1. Import `PdwFeatureFlags`.
2. Import module solutions, which depend on it.
3. Run `pdw_SyncFeatureManifests`. Fail the pipeline if `Succeeded` is false.
4. An admin enables features when the business is ready.

Import with **activate plugins and workflows** on (`PublishWorkflows = true`). With it off, the prototype import left a plugin step disabled, so its code silently never ran.

Flag rows are never moved between environments by a deployment. Copying an environment does move them, so that case is detected.

### Copied environments

The sync stores the Power Platform environment ID on each module. The ID belongs to the environment, so after a copy it no longer matches the stored one. From then on the sync warns, and the app shows a message on its forms. An ordinary sync does not clear the warning, because a pipeline would hide it before anybody looked. It is cleared by a sync with `ConfirmEnvironment`, which the app sends after asking, and `flags-apply` after setting the flags from a file. Flags keep working in the meantime.

### Flags files

A flags file holds the local columns of one environment: on or off, and the active version. It is not a second source of truth: nothing reads it until somebody runs `flags-apply`. The tool orders the changes with the same rules as the server, so it can report a problem before it writes anything, and sends them in one transaction.

### Proposed repository layout

```text
docs/                    this spec, usage guides
src/solution/            unpacked Dataverse solution
src/plugins/             evaluation, sync and validation
src/sdk-csharp/          source-only package
src/sdk-js/              TypeScript library
samples/                 sample module using every artifact type
tests/
```

### Command bar changes can arrive late

Two caches can keep an old command bar in use after a deployment:

- **Server**: apps receive a compiled copy, which did not update after import and publish in several prototype runs. "Regenerate ribbon metadata" in the Command checker (add `&ribbondebug=true` to the app address) updated it in 2 minutes. It affects the whole environment, and Power Apps warns that it can take 15 minutes or longer.
- **Browser**: Power Apps saves its own copy per app. Clearing the site's cached data and reopening the app removes it.

The OnLoad guard keeps form routing correct in the meantime.

## 10. Testing

- **Unit**: evaluation reasons, dependency rules, manifest validation, sync preserving local values, cache expiry.
- **Integration**, in a development environment: import, sync, toggle, and check each sample artifact on, off and on v2.
- **Form routing**: open a record by double-click, Enter, link, lookup, search and URL with the feature off, on v1 and on v2.
- **Upgrade**: ship v2 to an environment on v1 and confirm it stays on v1.

## 11. To prove before the full build

These are assumptions, not confirmed in the Microsoft documentation checked:

1. A user with no flag roles can call a Custom API that has no execute privilege set.
2. JSON content is accepted in a script-type web resource through solution import.
3. Custom pages can read all three outputs of `pdw_GetFeature`.
4. The cost of one uncached check inside a synchronous plugin is acceptable. Proposed target: under 50 ms.
5. `Mscrm.OpenRecordItem` covers double-click, Enter and the primary column link on main grids, subgrids and associated grids, with both the read-only and Power Apps grid controls. The documentation shows only a subgrid example.
6. The command receives the clicked record through the `SelectedControlSelectedItemReferences` parameter. The documentation does not say how the record is passed.
7. `openForm` honours `formId` for an existing record, even when the user last used another form.

8. The flow's owner can turn it on through a plug-in that acts as that user.
9. A view that is turned off leaves the view selector without publishing the table. The plug-in does not publish, because that would also publish other people's pending changes.
10. The state of a managed flow or view can be changed this way, and later upgrades still update its definition.
11. A Power Pages visitor who is not signed in can call `pdw_GetFeature` through server logic.

If 8 fails, the deployment tool can switch flows as the signed-in user instead. If 5, 6 or 7 fails, the OnLoad guard alone still opens the right form, with a visible redirect. If 1 fails, the solution adds a minimal "caller" role. If 2 fails, manifests move to an XML web resource.

### Prototype results

Tested from 2026-12-22 to 2026-12-27 in a Dataverse development environment.

| Item | Result |
|---|---|
| 1. Caller with no flag roles | Works: a user with only Basic User can call `pdw_GetFeature` and `pdw_GetFeatures`, but cannot read the flag tables. No caller role is needed |
| 2. JSON manifest in a script web resource | Works through unmanaged and managed imports |
| 3. Custom page reads all outputs | Works with the feature off, on v1 and on v2. The page also needs a Dataverse table as a data source; with `Environment` alone the call was refused |
| 4. Uncached check inside a plugin | Median 28 ms, 90th percentile 73 ms, maximum 381 ms in one run of 60. The query on the flag tables adds about 8 ms to a direct API call; most of the rest is the call itself. Target: median under 50 ms and 90th percentile under 100 ms. Single slow calls are not a target |
| Managed import | Works: 0.2.0.0 imported into a second, clean environment in about 7 minutes. All plug-in steps were enabled, and the flag, sync, rule and app checks pass there. Upgrading to 0.3.0.0 took about 4 minutes, and all the same checks pass after it. Upgrading to 0.3.1.0 took about 2 minutes and also removed privileges from the installed roles. The sample flow and custom page have not been opened in that environment |
| Manifest sync | Works live: creation, defaults in dependency order, unchanged run, v2 shipped while staying on v1, invalid manifest rejected, removed feature retired. First sync of a two-feature module took 1.5 seconds |
| Admin rules | Work live through the API: 8 invalid changes blocked, 5 valid ones allowed, sync exempt |
| Security roles | Work live through the API: `verify-roles` passes for Basic User alone, Reader and Administrator, by acting on behalf of an application user. `verify-rules` confirms the complete privilege list in both environments. The app itself has not been opened by a user with these roles |
| Auditing | Works live (2026-12-27): on, off and version changes record user, old value and new value, and the history shows in the app. All `verify-audit` checks pass. A first run, about 30 seconds after environment auditing was turned on, recorded nothing. Only the administrator role can read the history |
| Admin app | Passes app validation; every view returns the right features live. Tried in Chrome as a system administrator: lists, version picker, messages, a blocked change, and both Sync buttons work |
| 5. Opening a row runs the command | Works on a main view for double-click, Enter and the name link: the right form opens directly. It needed the button ID `Mscrm.OpenRecordItem`. Also works for double-click in subgrids and associated grids, once their button had the same ID and the ribbon metadata was regenerated; before that, the OnLoad guard opened the right form in about one second. The read-only grid control is not tested |
| 6. Clicked record reaches the command | Works, using the "Open by version" button on a main view |
| 7. `openForm` with `formId` | Works: the button opened v2 directly although v1 was the last form used |
| Copied environments, flags files, application sign-in | Covered by automated tests with simulated data. Not yet tried in Dataverse |
| Components that follow a flag, code app helper, Power Pages sample | Covered by automated tests with simulated data. Not yet tried in Dataverse, so 8 to 11 are open. `verify-components` answers 8, and 10 for the change itself |
| Cloud flow | Works: the sample flow checks the flag with "Perform an unbound action" and was run with the feature off, on v1 and on v2. Its connection must be chosen before it can be turned on |
| OnLoad guard | Works after a double-click without the command, and for a link that names the wrong form. After a double-click, the previously used form shows for 1 to 2 seconds before the redirect |

## 12. Platform references

- [Custom API: actions, functions and workflow use](https://learn.microsoft.com/en-us/power-apps/developer/data-platform/custom-api)
- [Custom API columns and permanent settings](https://learn.microsoft.com/en-us/power-apps/developer/data-platform/customapi-table-columns)
- [Dataverse actions in Power Fx](https://learn.microsoft.com/en-us/power-apps/maker/canvas-apps/connections/connection-common-data-service)
- [Command enable rules](https://learn.microsoft.com/en-us/power-apps/developer/model-driven-apps/define-ribbon-enable-rules): a Promise unresolved after 10 seconds counts as false
- [Override how grid rows open](https://learn.microsoft.com/en-us/power-apps/developer/model-driven-apps/override-default-open-behavior-grids)
- [Grid OnRecordSelect event](https://learn.microsoft.com/en-us/power-apps/developer/model-driven-apps/clientapi/reference/events/grid-onrecordselect)
- [openForm](https://learn.microsoft.com/en-us/power-apps/developer/model-driven-apps/clientapi/reference/xrm-navigation/openform) and [form navigate](https://learn.microsoft.com/en-us/power-apps/developer/model-driven-apps/clientapi/reference/formcontext-ui-formselector/navigate)
