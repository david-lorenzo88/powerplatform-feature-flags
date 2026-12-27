using Microsoft.Crm.Sdk.Messages;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;

/// <summary>Auditing of the tables that hold local settings. The environment-level switch is left to its administrators.</summary>
sealed partial class Deployer
{
    internal static readonly string[] AuditedTables = { "pdw_module", "pdw_feature" };
    // Sync bookkeeping: these would add an entry on every manifest change without saying what changed.
    static readonly string[] NotAudited = { "pdw_manifesthash", "pdw_lastsyncedon", "pdw_environmentid", "pdw_componentsrequestedon", "pdw_components", "pdw_componentstatus" };

    internal static IEnumerable<(AttributeMetadata Column, bool Audited)> AuditColumns(EntityMetadata table) =>
        table.Attributes.Where(a => a.IsCustomAttribute == true && a.AttributeOf == null).Select(a => (a, !NotAudited.Contains(a.LogicalName)));

    internal static bool EnvironmentAudits(ServiceClient c) =>
        c.RetrieveMultiple(new QueryExpression("organization") { ColumnSet = new("isauditenabled") }).Entities[0].GetAttributeValue<bool>("isauditenabled");

    void Auditing()
    {
        foreach (var name in AuditedTables)
        {
            var table = Meta(name);
            // Lookup columns are created with auditing off, so the table setting alone would miss active version changes.
            foreach (var (column, audited) in AuditColumns(table).Where(x => x.Column.IsAuditEnabled.Value != x.Audited).ToList())
            {
                column.IsAuditEnabled = new BooleanManagedProperty(audited);
                c.Execute(new UpdateAttributeRequest { EntityName = name, Attribute = column, SolutionUniqueName = Core });
            }
            if (table.IsAuditEnabled.Value) continue;
            table.IsAuditEnabled = new BooleanManagedProperty(true);
            c.Execute(new UpdateEntityRequest { Entity = table, SolutionUniqueName = Core });
        }
        if (!EnvironmentAudits(c)) Console.WriteLine("  Auditing is off in this environment, so nothing is recorded until an administrator turns it on.");
    }
}

/// <summary>Checks the audit settings and, if the environment audits, that a change records who, when and what.</summary>
sealed class AuditVerifier(ServiceClient c)
{
    int _failed;

    void Check(string name, bool ok, object detail = null)
    {
        if (!ok) _failed++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}{(ok || detail == null ? "" : ": " + detail)}");
    }

    public int Run()
    {
        foreach (var name in Deployer.AuditedTables)
        {
            // Published settings only: unpublished ones have no effect.
            var table = ((RetrieveEntityResponse)c.Execute(new RetrieveEntityRequest
            { LogicalName = name, EntityFilters = EntityFilters.Entity | EntityFilters.Attributes })).EntityMetadata;
            Check($"{name} is audited", table.IsAuditEnabled.Value);
            var wrong = Deployer.AuditColumns(table).Where(x => x.Column.IsAuditEnabled.Value != x.Audited).Select(x => x.Column.LogicalName).ToArray();
            Check($"{name} audits the right columns", wrong.Length == 0, string.Join(", ", wrong));
        }
        if (!Deployer.EnvironmentAudits(c))
        {
            Console.WriteLine("NOT TESTED recorded changes: auditing is off in this environment. Turn it on in the Power Platform admin center, then run this again.");
            return 1;
        }
        Changes();
        Console.WriteLine(_failed == 0 ? "All checks passed" : $"{_failed} checks failed");
        return _failed == 0 ? 0 : 1;
    }

    void Changes()
    {
        var q = new QueryExpression("pdw_feature") { ColumnSet = new("pdw_isenabled", "pdw_activeversionid") };
        q.Criteria.AddCondition("pdw_key", ConditionOperator.Equal, "sample.order-form");
        var feature = c.RetrieveMultiple(q).Entities.Single();
        var me = ((WhoAmIResponse)c.Execute(new WhoAmIRequest())).UserId;
        List<AttributeAuditDetail> History() => ((RetrieveRecordChangeHistoryResponse)c.Execute(
            new RetrieveRecordChangeHistoryRequest { Target = feature.ToEntityReference() })).AuditDetailCollection.AuditDetails.OfType<AttributeAuditDetail>().ToList();
        var old = History().Select(d => d.AuditRecord.Id).ToHashSet();
        var flags = new Verifier(c);
        var changes = new List<AttributeAuditDetail>();
        bool Turned(AttributeAuditDetail d) => d.NewValue?.GetAttributeValue<bool?>("pdw_isenabled") == true && d.OldValue?.GetAttributeValue<bool?>("pdw_isenabled") == false;
        bool Moved(AttributeAuditDetail d) => d.NewValue?.Contains("pdw_activeversionid") == true && d.OldValue?.Contains("pdw_activeversionid") == true;
        try
        {
            // Off, v1, v2 changes both columns whatever the starting point.
            flags.Set(0);
            flags.Set(1);
            flags.Set(2);
            // Entries can appear a little after the change.
            for (var i = 0; i < 12; i++)
            {
                changes = History().Where(d => !old.Contains(d.AuditRecord.Id)).ToList();
                if (changes.Any(Turned) && changes.Any(Moved)) break;
                Thread.Sleep(5000);
            }
        }
        finally
        {
            c.Update(new Entity(feature.LogicalName, feature.Id)
            {
                ["pdw_isenabled"] = feature["pdw_isenabled"],
                ["pdw_activeversionid"] = feature.GetAttributeValue<EntityReference>("pdw_activeversionid")
            });
        }
        if (changes.Count == 0)
            Console.WriteLine("INFO nothing was recorded. If auditing was turned on in this environment only minutes ago, wait a little and run this again.");
        Check("turning a feature on is recorded with old and new value", changes.Any(Turned), $"{changes.Count} new entries");
        Check("changing the active version is recorded with old and new value", changes.Any(Moved), $"{changes.Count} new entries");
        Check("entries name the user who made the change", changes.Count > 0 && changes.All(d => d.AuditRecord.GetAttributeValue<EntityReference>("userid")?.Id == me));
    }
}
