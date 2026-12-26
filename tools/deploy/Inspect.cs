using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;

/// <summary>Read-only: shows anything that already uses the names this prototype needs.</summary>
static class Inspect
{
    public static void Run(ServiceClient c)
    {
        var org = c.RetrieveMultiple(new QueryExpression("organization") { ColumnSet = new("languagecode", "isauditenabled") }).Entities[0];
        Console.WriteLine($"Base language {org["languagecode"]}, auditing {org.GetAttributeValue<bool>("isauditenabled")}");
        List(c, "publisher", "customizationprefix", ConditionOperator.Equal, "pdw", "uniquename", "customizationprefix", "customizationoptionvalueprefix");
        List(c, "solution", "uniquename", ConditionOperator.BeginsWith, "Pdw", "uniquename", "version", "ismanaged");
        List(c, "customapi", "uniquename", ConditionOperator.BeginsWith, "pdw_", "uniquename");
        List(c, "webresource", "name", ConditionOperator.BeginsWith, "pdw_", "name");
        List(c, "pluginassembly", "name", ConditionOperator.BeginsWith, "Pdw", "name", "version");
        List(c, "appmodule", "uniquename", ConditionOperator.BeginsWith, "pdw_", "uniquename");
        var tables = ((RetrieveAllEntitiesResponse)c.Execute(new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Entity }))
            .EntityMetadata.Where(e => e.LogicalName.StartsWith("pdw_")).Select(e => e.LogicalName);
        Console.WriteLine("tables: " + string.Join(", ", tables.DefaultIfEmpty("none")));
    }

    static void List(ServiceClient c, string table, string column, ConditionOperator op, string value, params string[] show)
    {
        var q = new QueryExpression(table) { ColumnSet = new(show) };
        q.Criteria.AddCondition(column, op, value);
        var rows = c.RetrieveMultiple(q).Entities.Select(e => string.Join(" / ", show.Select(s => e.Contains(s) ? e[s] : "-")));
        Console.WriteLine($"{table}: " + string.Join("; ", rows.DefaultIfEmpty("none")));
    }
}
