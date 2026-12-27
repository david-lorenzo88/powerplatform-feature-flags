# Feature flags in a code app

Not yet run against Dataverse. The helper is tested with simulated answers, and the result it reads (`success`, `data`, `error`) was checked against `@microsoft/power-apps` 1.7.0.

1. Generate the service. It writes files under `src/generated`:

   ```bash
   pa app add dataverse-api --api-name pdw_GetFeature
   ```

2. Copy [featureFlags.ts](featureFlags.ts) into the app and connect it once. Take the names of the class and the method from the generated file:

   ```ts
   import { createFeatureFlags } from "./featureFlags";
   import { pdw_GetFeatureService } from "./generated/services/pdw_GetFeatureService";

   export const flags = createFeatureFlags((key) => pdw_GetFeatureService.pdw_GetFeature(key));
   ```

3. Read the flag before showing the new behaviour. Start with the old one, so that nothing flickers and a failure is safe:

   ```tsx
   const [version, setVersion] = useState(0);
   useEffect(() => { flags.get("sales.quote-approval").then((f) => setVersion(f.activeVersion)); }, []);

   return version >= 2 ? <ApprovalMatrix /> : version === 1 ? <SingleApprover /> : <CurrentQuote />;
   ```

Answers are kept for 5 minutes in memory, like those of the model-driven apps library. Reloading the app reads them again. As everywhere, hiding something is not security: check the flag in the plug-in too.
