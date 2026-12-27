# Adoption guide

How to put a feature of your own solution behind a flag, take it through your environments and remove the flag afterwards. The reasons behind the design are in [design-spec.md](design-spec.md).

This is a prototype. It has been tested in one development environment and one managed environment, not in production.

## 1. Decide whether you need a flag

| Situation | Use |
|---|---|
| New behaviour that some environments should not run yet | A flag, off by default |
| Replacing behaviour that is already live | A new **version** of the existing flag, or a flag with version 1 as the old behaviour |
| An experiment that may be thrown away | A flag, off by default, with a removal date |
| A URL, threshold, mailbox or other setting | An environment variable |
| One yes/no value read only by form scripts, with no versions or dependencies | A native [setting definition](https://learn.microsoft.com/en-us/power-apps/maker/data-platform/create-edit-configure-settings) may be enough |
| Hiding something from some users | A security role. Flags apply to a whole environment |
| A new table, column or relationship | No flag. Ship it as an additive change that the old behaviour ignores |
| A small fix that everybody should get | No flag |

Every flag adds paths to test and code to remove later. If nobody would ever switch it off, leave it out.

### New version or new feature?

- **New version**: it replaces the previous one, and an environment runs one or the other.
- **New feature**: it can be on at the same time as the existing ones.

If the new feature only works when another one is on, add that one under `requires`.

## 2. Name it

- Module key: one per solution, for example `sales`.
- Feature key: `module.feature`, lowercase, for example `sales.quote-approval`.
- Name the capability, not the project, sprint or ticket.
- Never rename a key or reuse an old one. A renamed key is a new feature, and it starts from its defaults.

## 3. Add it to the manifest

The manifest is a script web resource in **your** solution, named `<prefix>_/featureflags/<module>.manifest.js`. Its content is JSON. The module key must match the file name.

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
      "requires": []
    }
  ]
}
```

`default` is used only the first time an environment sees the feature. Changing it later has no effect where the feature already exists. Keep `enabled` as `false` unless the behaviour is already live everywhere.

### Flows and views

A view cannot check a flag, and a flow can only do so after it has started. List them in the feature, and the flag turns them on and off:

```json
"components": [
  { "type": "flow", "id": "<workflow id>", "name": "Send quote for approval" },
  { "type": "view", "id": "<saved query id>", "name": "Quotes by approver", "minVersion": 2 },
  { "type": "flow", "id": "<workflow id>", "name": "Old approval e-mail", "minVersion": 0, "maxVersion": 0 }
]
```

- Without `minVersion`, a component is on from version 1. `0` includes "feature off", as in the last line: the old flow runs until the feature replaces it.
- The IDs are the same in every environment. Copy them from the unpacked solution: `WorkflowId` for a flow, `savedqueryid` for a view.
- Do not list a table's default view. It cannot be turned off.
- Give the flow an owner who can use its connections; it is turned on as that user.
- From now on the flag decides. If somebody turns the flow off by hand, the next sync turns it on again.

The details are in [the design spec](design-spec.md#components-that-follow-a-flag).

## 4. Add the checks

Check once at the start of an operation and pass the result on, so that one operation never mixes versions. Treat `0` as off, and let an unknown higher version run the newest code you have.

### Plugin

Include the source file in your project:

```xml
<Compile Include="..\path\to\src\sdk-csharp\FeatureFlags.cs" Link="FeatureFlags.cs" />
```

```csharp
using Pdw.FeatureFlags;

var flags = new FeatureFlagClient(serviceProvider);

switch (flags.GetVersion("sales.quote-approval"))
{
    case 0: return;                      // off
    case 1: RunSingleApprover(); break;
    default: RunApprovalMatrix(); break;
}
```

If the call itself fails, the exception is not caught, so the operation fails instead of continuing in a broken transaction.

### Form

Add `pdw_/featureflags/featureflags.js` to the form's libraries. Hide new controls in the form designer and show them from OnLoad, so that a failure leaves the old form:

```javascript
async function onLoad(executionContext) {
  const formContext = executionContext.getFormContext();
  const flag = await pdw.FeatureFlags.get("sales.quote-approval");
  formContext.getControl("new_approver").setVisible(flag.isEnabled);
}
```

Use `pdw` only inside functions, because libraries load in parallel. If each version has its own form, use the form router described in [the design spec](design-spec.md#opening-a-form-by-version) and copy [the sample](../samples/js/sampleorder.js).

### Command button

Use an enable rule that returns a promise:

```javascript
function canApprove() {
  return pdw.FeatureFlags.isEnabled("sales.quote-approval");
}
```

### Cloud flow

Start with **Perform an unbound action**, `pdw_GetFeature`, and then add a Switch on `ActiveVersion`: case 0 ends the run, case 1 has the first version, and the default has the newest. See [the sample flow](../samples/flows/check-flag.json).

If the flow is also [listed in the manifest](#flows-and-views), it does not start while the feature is off. Keep the check anyway: the flow is turned off a few seconds after the flag, and the Switch is what picks the version.

### Custom page

Follow [the sample page](../samples/pages/sample-page.md). Read the version with `Coalesce(flag.ActiveVersion, 0)`, and connect at least one Dataverse table as well as `Environment`.

### Code app and Power Pages

Follow [the code app sample](../samples/code-apps/README.md) or [the Power Pages sample](../samples/power-pages/README.md). Neither has been run against Dataverse yet.

### Server side

Hiding a control or button is not security. If something must not happen while the feature is off, check the flag in the plugin or Custom API too.

## 5. Take it through the environments

Import `PdwFeatureFlags` first, then your solution, then run the sync. Until the sync runs, new features are off. Later deployments never change what is on or which version is active.

```powershell
dotnet run --project tools/deploy -- sync https://yourorg.crm.dynamics.com you@example.com
```

A pipeline runs the same command with its own identity, as described in [the README](../README.md#sign-in-from-a-pipeline). It fails if a manifest is invalid. Import with plug-in and workflow activation on; otherwise new plug-in steps can arrive disabled.

### With an experimental path and a release path

```mermaid
flowchart LR
  DEV --> QA --> TEST
  DEV --> UAT --> PRO
```

QA and TEST are for trying things, and what is there may never reach PRO. UAT and PRO are for releases. All of them can receive the same solution:

| Environment | New feature | Replacement of a live feature | Who changes flags |
|---|---|---|---|
| DEV | On | Newest version | Developers |
| QA, TEST | On while the experiment lasts | Newest version | Development team |
| UAT | As PRO will be after the release | As PRO will be after the release | Release manager |
| PRO | Off until it is accepted | Current version until it is accepted | Release manager, on the agreed day |

- **Ship and activate separately.** A fix can go to PRO while the experiment travels with it, switched off.
- **Test UAT with PRO's settings.** With everything on, you would be accepting a combination that PRO will not run.
- **Off is not absent.** Tables, columns and sitemap entries arrive in PRO even if the feature is off. So do its views and flows; those listed in the manifest are turned off by the sync, so run it right after the import. If something must not be in PRO at all, keep it out of the solution.
- **Copying an environment copies its flags**, because they are rows. Before refreshing TEST from PRO, run `flags-export` on TEST; afterwards, run `sync` and `flags-apply`. The app and `sync` warn until the flags are confirmed.
- **Compare UAT and PRO before a release.** Keep one flags file per environment in your repository and use `flags-diff`. The commands are in [the README](../README.md#keep-each-environments-flags-in-a-file).

## 6. Test it

- With the feature **off**, nothing changes. This is what PRO gets first, so test it first.
- Each version works.
- An environment on version 1 stays on version 1 after you deploy version 2.
- Records created in one version still work after switching to the other, in both directions. If they do not, going back is not possible, so say so in the version's description.
- A user with only their normal roles gets the right behaviour. They need no flag role.

## 7. Turn it on

A user with `Feature Flags Administrator` opens the **Feature Flags** app, selects the version and turns the feature on. The app blocks a change that would leave a dependency unmet and names the features involved.

The change can take up to 60 seconds to reach plugins and up to 5 minutes to reach an open browser session. To undo it, change it back; no deployment is needed. With auditing on in the environment, **Related > Audit History** shows who changed it.

## 8. Retire it

Do this when every environment runs the same version and nobody expects to go back.

Its flows and views keep the state they have when the feature leaves the manifest, so check that they are right before you sync.

If the feature stays:

1. Make the chosen behaviour permanent and delete the older versions from the code.
2. Remove the checks from every component.
3. Remove the feature from the manifest.
4. Deploy and sync. The row is kept and marked as retired.

After step 2 the behaviour is on wherever you deploy, including environments where the flag was off. Check them all first.

If the experiment failed, turn it off in every environment, delete its code, and remove it from the manifest. Columns and tables it added need their own removal, after checking whether they hold data worth keeping.

The admin app lists features past their planned removal date. Look at that view at the start of each release.

## Checklist for a pull request

- [ ] The feature is in the manifest with an owner and a planned removal date
- [ ] It is off by default
- [ ] Every entry point has a check, including the server side
- [ ] Its flows and views are listed under `components`
- [ ] Schema changes are additive, and the old behaviour ignores them
- [ ] It was tested off, and on in each version
- [ ] There is a work item for removing the flag

## When something does not work

| What you see | Likely cause |
|---|---|
| `Reason` is `NotFound` | The sync has not run, or the key is misspelled |
| `Reason` is `ModuleDisabled` | The module's master switch is off |
| `Reason` is `NoActiveVersion` | No version is selected |
| The sync reports an invalid manifest | Read the `errors` in its result. That module was left unchanged |
| A change does not show in the browser | The cache lasts up to 5 minutes. Open a new tab |
| A flow or view did not follow the flag | Open the feature and read **Last check**. If it is empty or old, look for a failed or waiting system job |
| A plug-in never runs after an import | Its step arrived disabled. Import with activation on |
| An old command bar is still there | See [Command bar changes can arrive late](design-spec.md#command-bar-changes-can-arrive-late) |
