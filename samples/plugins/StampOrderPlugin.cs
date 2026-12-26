using System;
using System.Diagnostics;
using Microsoft.Xrm.Sdk;

namespace Pdw.FeatureFlags.Sample
{
    /// <summary>Pre-operation, Create of pdw_sampleorder. Records which path ran and the cost of the check.</summary>
    public sealed class StampOrderPlugin : IPlugin
    {
        public void Execute(IServiceProvider provider)
        {
            var context = (IPluginExecutionContext)provider.GetService(typeof(IPluginExecutionContext));
            if (!(context.InputParameters["Target"] is Entity target)) return;

            var watch = Stopwatch.StartNew();
            var version = new FeatureFlagClient(provider).GetVersion("sample.order-form", bypassCache: IsUncachedProbe(target));
            watch.Stop();

            var path = version == 0 ? "off" : version == 1 ? "v1" : "v2";
            target["pdw_processedby"] = $"{path} ({watch.ElapsedMilliseconds} ms)";
        }

        // Lets the verification run measure the cost of an uncached check.
        private static bool IsUncachedProbe(Entity target) =>
            (target.GetAttributeValue<string>("pdw_name") ?? "").StartsWith("probe-uncached", StringComparison.Ordinal);
    }
}
