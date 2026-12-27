using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;

namespace Pdw.FeatureFlags.Plugins
{
    public abstract class FlagApiBase : IPlugin
    {
        public void Execute(IServiceProvider provider)
        {
            var context = (IPluginExecutionContext)provider.GetService(typeof(IPluginExecutionContext));
            var trace = (ITracingService)provider.GetService(typeof(ITracingService));
            var factory = (IOrganizationServiceFactory)provider.GetService(typeof(IOrganizationServiceFactory));
            // null = SYSTEM, so callers need no privileges on the flag tables.
            Run(context, factory.CreateOrganizationService(null), trace);
        }

        protected abstract void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService trace);

        protected static string ToJson<T>(T value)
        {
            using (var stream = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(stream, value);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        protected static string Input(IPluginExecutionContext context, string name) =>
            context.InputParameters.TryGetValue(name, out var value) ? value as string : null;
    }

    /// <summary>Main operation of pdw_GetFeature. Never throws: a failure is reported as off.</summary>
    public sealed class GetFeaturePlugin : FlagApiBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService trace)
        {
            var key = Input(context, "FeatureKey");
            FlagResult result;
            try
            {
                result = new FlagEvaluator(service).Evaluate(key);
                if (result.Reason == "NotFound") trace?.Trace("Feature '{0}' not found; returning off.", key);
            }
            catch (Exception ex)
            {
                trace?.Trace("Feature '{0}' could not be read; returning off. {1}", key, ex);
                result = FlagResult.Off(FlagEvaluator.Normalize(key), "Error");
            }
            context.OutputParameters["IsEnabled"] = result.IsEnabled;
            context.OutputParameters["ActiveVersion"] = result.ActiveVersion;
            context.OutputParameters["Reason"] = result.Reason;
        }
    }

    /// <summary>
    /// Main operation of pdw_GetFeatures. Throws on failure so that clients can tell
    /// "module has no features" from "could not read" and avoid caching the latter.
    /// </summary>
    public sealed class GetFeaturesPlugin : FlagApiBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService trace)
        {
            context.OutputParameters["FeaturesJson"] = ToJson(new FlagEvaluator(service).EvaluateModule(Input(context, "ModuleKey")).ToArray());
        }
    }

    /// <summary>
    /// Main operation of pdw_SyncFeatureManifests. Invalid manifests are reported in the result.
    /// A Dataverse failure is not caught, so the whole run rolls back.
    /// </summary>
    public sealed class SyncFeatureManifestsPlugin : FlagApiBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService trace)
        {
            var confirm = context.InputParameters.TryGetValue("ConfirmEnvironment", out var value) && value is bool confirmed && confirmed;
            var result = new ManifestSync(service, DateTime.UtcNow, EnvironmentId(service), confirm).Run(Input(context, "ModuleKey"));
            var json = ToJson(result);
            trace?.Trace("{0}", json);
            context.OutputParameters["Succeeded"] = result.Succeeded;
            context.OutputParameters["ResultJson"] = json;
        }

        /// <summary>The Power Platform environment. It belongs to the environment itself, so a copy does not bring it along.</summary>
        private static string EnvironmentId(IOrganizationService service)
        {
            var response = (RetrieveCurrentOrganizationResponse)service.Execute(new RetrieveCurrentOrganizationRequest());
            return Convert.ToString(response.Detail.EnvironmentId);
        }
    }
}
