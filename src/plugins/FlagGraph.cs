using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace Pdw.FeatureFlags.Plugins
{
    /// <summary>All flag rows in memory, with the dependency logic shared by the sync and the admin rules.</summary>
    public sealed class FlagGraph
    {
        public readonly List<Entity> Modules, Features, Versions, Dependencies;

        public FlagGraph(IOrganizationService service)
        {
            Modules = Load(service, "pdw_module", "pdw_key", "pdw_name", "pdw_solutionname", "pdw_manifesthash", "pdw_environmentid", "pdw_isenabled");
            Features = Load(service, "pdw_feature", "pdw_key", "pdw_moduleid", "pdw_name", "pdw_description", "pdw_ownername", "pdw_lifecycle",
                "pdw_plannedremovaldate", "pdw_defaultenabled", "pdw_defaultversion", "pdw_isenabled", "pdw_activeversionid", "pdw_components", "pdw_componentstatus");
            Versions = Load(service, "pdw_featureversion", "pdw_featureid", "pdw_number", "pdw_name", "pdw_description", "pdw_isavailable");
            Dependencies = Load(service, "pdw_featuredependency", "pdw_featureid", "pdw_requiredfeatureid", "pdw_minimumversion");
        }

        public static Guid Ref(Entity row, string column) => row.GetAttributeValue<EntityReference>(column)?.Id ?? Guid.Empty;
        public static int Number(Entity version) => version.GetAttributeValue<int>("pdw_number");
        public static string KeyOf(Entity row) => row.GetAttributeValue<string>("pdw_key");
        public static bool IsOn(Entity row) => row != null && row.GetAttributeValue<bool>("pdw_isenabled");

        public Entity ModuleOf(Entity feature) => Modules.FirstOrDefault(m => m.Id == Ref(feature, "pdw_moduleid"));
        public Entity ActiveVersion(Entity feature) => Versions.FirstOrDefault(v => v.Id == Ref(feature, "pdw_activeversionid"));
        /// <summary>The same answer as FlagEvaluator: the active version, or 0 when the feature is off.</summary>
        public int EffectiveVersion(Entity feature)
        {
            var active = ActiveVersion(feature);
            return IsOn(ModuleOf(feature)) && IsOn(feature) && active != null ? Number(active) : 0;
        }
        public IEnumerable<Entity> VersionsOf(Entity feature) => Versions.Where(v => Ref(v, "pdw_featureid") == feature.Id);
        public IEnumerable<Entity> DependenciesOf(Entity feature) => Dependencies.Where(d => Ref(d, "pdw_featureid") == feature.Id);

        /// <summary>Requirements that are not met. The feature's own module is assumed to be on.</summary>
        public IEnumerable<string> Unmet(Entity feature)
        {
            foreach (var d in DependenciesOf(feature))
            {
                var required = Features.First(f => f.Id == Ref(d, "pdw_requiredfeatureid"));
                var minimum = d.GetAttributeValue<int>("pdw_minimumversion");
                var active = ActiveVersion(required);
                var moduleOn = Ref(required, "pdw_moduleid") == Ref(feature, "pdw_moduleid") || IsOn(ModuleOf(required));
                if (!moduleOn || !IsOn(required) || active == null || Number(active) < minimum)
                    yield return $"'{KeyOf(required)}' version {minimum} or later";
            }
        }

        /// <summary>Everything wrong with one feature, given that it is on.</summary>
        public IEnumerable<string> Problems(Entity feature)
        {
            var active = ActiveVersion(feature);
            if (active == null) yield return $"'{KeyOf(feature)}' has no active version.";
            else if (!active.GetAttributeValue<bool>("pdw_isavailable"))
                yield return $"'{KeyOf(feature)}' uses version {Number(active)}, which is no longer available.";
            foreach (var unmet in Unmet(feature)) yield return $"'{KeyOf(feature)}' requires {unmet}.";
        }

        /// <summary>Problems of every feature in effect, plus the edited feature if its module is off.</summary>
        public List<string> ProblemsInEffect(Entity edited) => Features
            .Where(f => IsOn(f) && (f == edited || IsOn(ModuleOf(f))))
            .SelectMany(Problems).ToList();

        private static List<Entity> Load(IOrganizationService service, string table, params string[] columns) =>
            LoadAll(service, new QueryExpression(table) { ColumnSet = new ColumnSet(columns) });

        public static List<Entity> LoadAll(IOrganizationService service, QueryExpression query)
        {
            query.PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 };
            var rows = new List<Entity>();
            EntityCollection page;
            do
            {
                page = service.RetrieveMultiple(query);
                rows.AddRange(page.Entities);
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            } while (page.MoreRecords);
            return rows;
        }
    }
}
