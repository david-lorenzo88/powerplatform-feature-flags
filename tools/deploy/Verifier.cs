using System.Diagnostics;
using System.Text;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

/// <summary>Checks the deployed prototype through the real APIs and restores the flag state afterwards.</summary>
sealed class Verifier(ServiceClient c)
{
    int _failed;

    Entity One(string table, string column, object value, params string[] columns)
    {
        var q = new QueryExpression(table) { ColumnSet = new(columns), TopCount = 1 };
        q.Criteria.AddCondition(column, ConditionOperator.Equal, value);
        return c.RetrieveMultiple(q).Entities.Single();
    }

    public void Set(int version)
    {
        var f = One("pdw_feature", "pdw_key", "sample.order-form");
        var update = new Entity("pdw_feature", f.Id) { ["pdw_isenabled"] = version > 0 };
        if (version > 0) update["pdw_activeversionid"] = One("pdw_featureversion", "pdw_name", $"Order form v{version}").ToEntityReference();
        c.Update(update);
    }

    void Check(string name, object expected, object actual)
    {
        var ok = Equals(expected, actual);
        if (!ok) _failed++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: {actual}{(ok ? "" : $" (expected {expected})")}");
    }

    string Get(string key)
    {
        var r = c.Execute(new OrganizationRequest("pdw_GetFeature") { ["FeatureKey"] = key }).Results;
        return $"{r["IsEnabled"]}/{r["ActiveVersion"]}/{r["Reason"]}";
    }

    string Probe()
    {
        var id = c.Create(new Entity("pdw_sampleorder") { ["pdw_name"] = "probe-uncached" });
        try
        {
            return c.Retrieve("pdw_sampleorder", id, new ColumnSet("pdw_processedby")).GetAttributeValue<string>("pdw_processedby")
                ?? throw new InvalidOperationException("The sample plug-in did not run.");
        }
        finally { c.Delete("pdw_sampleorder", id); }
    }

    public int Run()
    {
        var before = One("pdw_feature", "pdw_key", "sample.order-form", "pdw_isenabled", "pdw_activeversionid");
        var module = One("pdw_module", "pdw_key", "sample", "pdw_isenabled");
        try
        {
            Set(0);
            Check("off", "False/0/FeatureDisabled", Get("sample.order-form"));
            Check("plugin sees off", "off", Probe().Split(' ')[0]);
            Check("unknown key", "False/0/NotFound", Get("sample.typo"));
            Set(1);
            Check("v1", "True/1/Enabled", Get("Sample.Order-Form"));
            Check("plugin sees v1", "v1", Probe().Split(' ')[0]);
            Set(2);
            Check("v2", "True/2/Enabled", Get("sample.order-form"));
            Check("plugin sees v2", "v2", Probe().Split(' ')[0]);
            Check("module API", "[{\"key\":\"sample.order-form\",\"isEnabled\":true,\"activeVersion\":2,\"reason\":\"Enabled\"}]",
                c.Execute(new OrganizationRequest("pdw_GetFeatures") { ["ModuleKey"] = "sample" }).Results["FeaturesJson"]);
            c.Update(new Entity("pdw_module", module.Id) { ["pdw_isenabled"] = false });
            Check("module off", "False/0/ModuleDisabled", Get("sample.order-form"));
            c.Update(new Entity("pdw_module", module.Id) { ["pdw_isenabled"] = true });

            var manifest = One("webresource", "name", "pdw_/featureflags/sample.manifest.js", "content");
            using var json = System.Text.Json.JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String((string)manifest["content"])));
            Check("JSON manifest survives import", "sample", json.RootElement.GetProperty("module").GetProperty("key").GetString());

            // Server-side cost of an uncached check, measured inside the plugin.
            var ms = new List<int>();
            var watch = Stopwatch.StartNew();
            while (ms.Count < 50 && watch.Elapsed.TotalSeconds < 45) ms.Add(int.Parse(Probe().Split('(', ' ')[2]));
            ms.Sort();
            Console.WriteLine($"INFO uncached check in plugin, n={ms.Count}: median {ms[ms.Count / 2]} ms (target < 50), p90 {ms[ms.Count * 9 / 10]} ms (target < 100), max {ms[^1]} ms");
        }
        finally
        {
            // Probe rows are created only by this tool.
            var probes = new QueryExpression("pdw_sampleorder");
            probes.Criteria.AddCondition("pdw_name", ConditionOperator.Equal, "probe-uncached");
            foreach (var row in c.RetrieveMultiple(probes).Entities) c.Delete(row.LogicalName, row.Id);
            c.Update(new Entity("pdw_module", module.Id) { ["pdw_isenabled"] = module["pdw_isenabled"] });
            c.Update(new Entity("pdw_feature", before.Id)
            {
                ["pdw_isenabled"] = before["pdw_isenabled"],
                ["pdw_activeversionid"] = before.GetAttributeValue<EntityReference>("pdw_activeversionid")
            });
        }
        Console.WriteLine(_failed == 0 ? "All checks passed" : $"{_failed} checks failed");
        return _failed == 0 ? 0 : 1;
    }
}
