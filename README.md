# Power Platform Feature Flags (prototype)

Turn features on or off, and choose their version, per Dataverse environment. The design is in [docs/design-spec.md](docs/design-spec.md). To add flags to your own solution, follow [docs/adoption-guide.md](docs/adoption-guide.md).

[Watch the 91-second demo](docs/demo/ship-it-dark-demo.mp4), or read [what it shows](docs/demo/README.md).

| Folder | Contents |
|---|---|
| `src/plugins` | `pdw_GetFeature`, `pdw_GetFeatures`, `pdw_SyncFeatureManifests` and the admin rules |
| `src/sdk-csharp` | Source file to include in your own plugins |
| `src/sdk-js` | JavaScript flag library and form router, and the admin app's script |
| `samples` | Sample table's plugin, form script and manifest |
| `tools/deploy` | Creates and checks the prototype in an environment |

The custom page sample is described in [samples/pages/sample-page.md](samples/pages/sample-page.md).

## Build and test

```powershell
dotnet test tests/plugins
dotnet build samples/plugins
node --test tests/js/featureflags.test.js
```

## Deploy

Run from the repository root after building. Use a development environment: this creates unmanaged tables, plugins and an app.

```powershell
dotnet run --project tools/deploy -- inspect https://yourorg.crm.dynamics.com you@example.com
dotnet run --project tools/deploy -- deploy https://yourorg.crm.dynamics.com you@example.com
dotnet run --project tools/deploy -- verify https://yourorg.crm.dynamics.com you@example.com
dotnet run --project tools/deploy -- set https://yourorg.crm.dynamics.com you@example.com 2
```

### Add your own module

1. Add a script web resource named `<prefix>_/featureflags/<module>.manifest.js` to your solution. Start from [the sample](samples/js/sample.manifest.js).
2. Import and publish the solution.
3. Run the sync. It exits with an error if a manifest is invalid, so a pipeline can stop there.

```powershell
dotnet run --project tools/deploy -- sync https://yourorg.crm.dynamics.com you@example.com
```

Add a module key at the end to sync only that module. `verify-sync` tests the sync, and `verify-rules` the admin rules and security roles. Both use a temporary module and remove it afterwards.

### Move to other environments

```powershell
dotnet run --project tools/deploy -- export https://yourdev.crm.dynamics.com you@example.com 0.2.0.0
dotnet run --project tools/deploy -- import https://yourtest.crm.dynamics.com you@example.com
dotnet run --project tools/deploy -- sync https://yourtest.crm.dynamics.com you@example.com
dotnet run --project tools/deploy -- verify-managed https://yourtest.crm.dynamics.com you@example.com
```

`export` sets the version, writes the zip files to `out/` and unpacks them to `src/solution/`, which needs the Power Platform CLI (`pac`). Git ignores two kinds of file there: plug-in assemblies, which are built from source, and page packages (`.msapp`), because they contain the URL of the source environment and a list of all its actions. `src/solution/` is therefore for reviewing changes, not for building the solution. `import` installs or upgrades the managed solutions, and refuses an environment where they are unmanaged. `verify-managed` uses the sample and a temporary module, so run it in test environments only.

### Admin app

The **Feature Flags** app shows modules and features, and has Sync buttons. `deploy` prints its address; `verify-app` checks the app and its views with a temporary module.

### Auditing

`deploy` turns auditing on for the module and feature tables, but not for the environment. An administrator does that in the Power Platform admin center; until then nothing is recorded and the app shows a warning. Wait a few minutes after turning it on before running `verify-audit`. The history is under **Related > Audit History** on each record.

`verify-audit` checks the settings, then changes the sample feature and confirms that the history shows it. It restores the feature afterwards; its audit entries stay.

### Security roles

Assign these in addition to a normal user role such as Basic User:

- **Feature Flags Administrator**: turns modules and features on or off, picks versions, runs the sync and sees the audit history.
- **Feature Flags Reader**: sees flag records but cannot change them.

`verify-roles` checks both roles, and a user without them, by acting on behalf of an application user. Create it once:

1. In Microsoft Entra, register an app named `pdw-flags-test`. It needs no permissions or secret.
2. In the Power Platform admin center, open the environment's application users and add that app with only the Basic User role.

The check gives that user each flag role in turn and removes it at the end. Add another name at the end of the command to use a different application user.

### Other commands

`inspect` only reads, and so does `ribbon`, which prints the published grid open command. `wait-rebuild` waits for a "Regenerate ribbon metadata" run to finish. To repeat one deployment step, add for example `"only:Web resources"` after the user. `set` accepts `off`, `1` or `2`. Browsers cache flags for 5 minutes; open a new tab to see a change immediately.

`pdw.snk` signs the plugin assemblies. It contains a private key, so decide how to store it before sharing this repository.
