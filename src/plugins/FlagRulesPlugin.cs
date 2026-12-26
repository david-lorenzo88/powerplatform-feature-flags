using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace Pdw.FeatureFlags.Plugins
{
    /// <summary>
    /// Pre-operation, synchronous, Create and Update of the four flag tables. Admins may change only
    /// the on/off and active version columns, and only to a valid combination. The sync is exempt.
    /// </summary>
    public sealed class FlagRulesPlugin : IPlugin
    {
        public const string SyncMessage = "pdw_SyncFeatureManifests";

        private static readonly Dictionary<string, string[]> LocalColumns = new Dictionary<string, string[]>
        {
            ["pdw_module"] = new[] { "pdw_isenabled" },
            ["pdw_feature"] = new[] { "pdw_isenabled", "pdw_activeversionid" },
            ["pdw_featureversion"] = new string[0],
            ["pdw_featuredependency"] = new string[0]
        };

        public void Execute(IServiceProvider provider)
        {
            var context = (IPluginExecutionContext)provider.GetService(typeof(IPluginExecutionContext));
            if (!(context.InputParameters["Target"] is Entity target) || !LocalColumns.TryGetValue(target.LogicalName, out var local)) return;
            // Only the sync's own message can appear here, so callers cannot fake it.
            for (var parent = context.ParentContext; parent != null; parent = parent.ParentContext)
                if (parent.MessageName == SyncMessage) return;

            if (context.MessageName == "Create")
                throw new InvalidPluginExecutionException("Feature flag records are created by the manifest sync. Add the item to the module's manifest and run the sync.");

            var factory = (IOrganizationServiceFactory)provider.GetService(typeof(IOrganizationServiceFactory));
            var service = factory.CreateOrganizationService(null); // the rules must see every row
            RejectShippedColumns(service, target, local);
            if (target.Attributes.Keys.Any(local.Contains)) RejectNewProblems(new FlagGraph(service), target);
        }

        private static void RejectShippedColumns(IOrganizationService service, Entity target, string[] local)
        {
            var columns = target.Attributes.Keys
                .Where(c => (c.StartsWith("pdw_", StringComparison.Ordinal) && c != target.LogicalName + "id" && !local.Contains(c)) || c == "statecode")
                .ToArray();
            if (columns.Length == 0) return;
            var current = service.Retrieve(target.LogicalName, target.Id, new ColumnSet(columns));
            // Some clients send unchanged values back; those are fine.
            var changed = columns.Where(c => !ManifestSync.Same(current.GetAttributeValue<object>(c), target[c])).ToList();
            if (changed.Contains("statecode"))
                throw new InvalidPluginExecutionException("Feature flag records cannot be activated or deactivated. Use the Enabled column instead.");
            if (changed.Count > 0)
                throw new InvalidPluginExecutionException($"These columns come from the module's manifest and cannot be edited here: {string.Join(", ", changed)}.");
        }

        private static void RejectNewProblems(FlagGraph graph, Entity target)
        {
            var row = (target.LogicalName == "pdw_module" ? graph.Modules : graph.Features).First(r => r.Id == target.Id);
            var before = new HashSet<string>(Problems(graph, row));
            foreach (var column in LocalColumns[target.LogicalName].Where(target.Contains)) row[column] = target[column];

            if (target.Contains("pdw_activeversionid"))
            {
                var version = FlagGraph.Ref(row, "pdw_activeversionid");
                if (version != Guid.Empty && graph.VersionsOf(row).All(v => v.Id != version))
                    throw new InvalidPluginExecutionException($"The selected version does not belong to '{FlagGraph.KeyOf(row)}'.");
            }

            // Problems that already existed, for example after a new manifest, must not block other changes.
            var added = Problems(graph, row).Where(p => !before.Contains(p)).ToList();
            if (added.Count > 0)
                throw new InvalidPluginExecutionException("This change cannot be saved. " + string.Join(" ", added));
        }

        /// <summary>Problems of every feature in effect, plus the edited feature if its module is off.</summary>
        private static List<string> Problems(FlagGraph graph, Entity edited) => graph.Features
            .Where(f => FlagGraph.IsOn(f) && (f == edited || FlagGraph.IsOn(graph.ModuleOf(f))))
            .SelectMany(graph.Problems).ToList();
    }
}
