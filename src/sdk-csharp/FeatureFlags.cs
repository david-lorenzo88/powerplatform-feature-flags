using System;
using System.Collections.Concurrent;
using Microsoft.Xrm.Sdk;

namespace Pdw.FeatureFlags
{
    /// <summary>
    /// Source-only client: include this file in the consuming plug-in project.
    /// Results are cached per sandbox worker for 60 seconds.
    /// </summary>
    internal sealed class FeatureFlagClient
    {
        internal static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(60);
        internal static Func<DateTime> UtcNow = () => DateTime.UtcNow;
        private static readonly ConcurrentDictionary<string, Entry> Cache = new ConcurrentDictionary<string, Entry>();

        private readonly IOrganizationService _service;
        private readonly Guid _organizationId;
        private readonly ITracingService _trace;

        public FeatureFlagClient(IServiceProvider provider)
        {
            var context = (IPluginExecutionContext)provider.GetService(typeof(IPluginExecutionContext));
            var factory = (IOrganizationServiceFactory)provider.GetService(typeof(IOrganizationServiceFactory));
            _service = factory.CreateOrganizationService(context.UserId);
            _organizationId = context.OrganizationId;
            _trace = (ITracingService)provider.GetService(typeof(ITracingService));
        }

        public bool IsEnabled(string featureKey) => GetVersion(featureKey) > 0;

        /// <summary>Returns the active version, or 0 when the feature is off or unknown.</summary>
        public int GetVersion(string featureKey, bool bypassCache = false)
        {
            var key = (featureKey ?? string.Empty).Trim().ToLowerInvariant();
            var cacheKey = _organizationId.ToString("N") + "|" + key;
            if (!bypassCache && Cache.TryGetValue(cacheKey, out var hit) && hit.ExpiresOn > UtcNow())
                return hit.Version;

            // Not caught on purpose: the API reports its own failures as off. If the call itself
            // fails, the surrounding transaction may no longer be usable, so hiding it is unsafe.
            var response = _service.Execute(new OrganizationRequest("pdw_GetFeature") { ["FeatureKey"] = key });
            var version = response.Results.TryGetValue("ActiveVersion", out var v) && v is int number ? number : 0;
            var reason = response.Results.TryGetValue("Reason", out var r) ? r as string : null;

            if (reason == "Error" || reason == "NotFound")
                _trace?.Trace("Feature flag '{0}' returned off: {1}", key, reason);
            if (reason != "Error")
                Cache[cacheKey] = new Entry { Version = version, ExpiresOn = UtcNow() + CacheDuration };
            return version;
        }

        internal static void ClearCache() => Cache.Clear();

        private sealed class Entry
        {
            public int Version;
            public DateTime ExpiresOn;
        }
    }
}
