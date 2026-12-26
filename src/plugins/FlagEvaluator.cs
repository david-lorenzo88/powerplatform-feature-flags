using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace Pdw.FeatureFlags.Plugins
{
    /// <summary>The only place that decides whether a feature is on.</summary>
    public sealed class FlagEvaluator
    {
        private readonly IOrganizationService _service;

        public FlagEvaluator(IOrganizationService service) => _service = service;

        public static string Normalize(string key) => (key ?? string.Empty).Trim().ToLowerInvariant();

        public FlagResult Evaluate(string featureKey)
        {
            var key = Normalize(featureKey);
            if (key.Length == 0) return FlagResult.Off(key, "NotFound");

            var query = BuildQuery();
            query.Criteria.AddCondition("pdw_key", ConditionOperator.Equal, key);
            query.TopCount = 1;
            // A query returns zero rows for an unknown key; a Retrieve would throw and
            // could invalidate the calling plug-in's transaction.
            var row = _service.RetrieveMultiple(query).Entities.FirstOrDefault();
            return row == null ? FlagResult.Off(key, "NotFound") : FromRow(row);
        }

        public IList<FlagResult> EvaluateModule(string moduleKey)
        {
            var key = Normalize(moduleKey);
            if (key.Length == 0) return new List<FlagResult>();

            var query = BuildQuery();
            query.LinkEntities[0].LinkCriteria.AddCondition("pdw_key", ConditionOperator.Equal, key);
            query.AddOrder("pdw_key", OrderType.Ascending);
            query.PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 };

            var results = new List<FlagResult>();
            EntityCollection page;
            do
            {
                page = _service.RetrieveMultiple(query);
                results.AddRange(page.Entities.Select(FromRow));
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            } while (page.MoreRecords);
            return results;
        }

        private static QueryExpression BuildQuery()
        {
            var query = new QueryExpression("pdw_feature")
            {
                ColumnSet = new ColumnSet("pdw_key", "pdw_isenabled"),
                NoLock = true
            };
            var module = query.AddLink("pdw_module", "pdw_moduleid", "pdw_moduleid", JoinOperator.Inner);
            module.EntityAlias = "m";
            module.Columns = new ColumnSet("pdw_isenabled");
            var version = query.AddLink("pdw_featureversion", "pdw_activeversionid", "pdw_featureversionid", JoinOperator.LeftOuter);
            version.EntityAlias = "v";
            version.Columns = new ColumnSet("pdw_number");
            return query;
        }

        private static FlagResult FromRow(Entity row)
        {
            var key = row.GetAttributeValue<string>("pdw_key");
            if (!Aliased<bool>(row, "m.pdw_isenabled")) return FlagResult.Off(key, "ModuleDisabled");
            if (!row.GetAttributeValue<bool>("pdw_isenabled")) return FlagResult.Off(key, "FeatureDisabled");
            var version = Aliased<int>(row, "v.pdw_number");
            if (version < 1) return FlagResult.Off(key, "NoActiveVersion");
            return new FlagResult { Key = key, IsEnabled = true, ActiveVersion = version, Reason = "Enabled" };
        }

        private static T Aliased<T>(Entity row, string name) =>
            row.GetAttributeValue<AliasedValue>(name)?.Value is T value ? value : default;
    }
}
