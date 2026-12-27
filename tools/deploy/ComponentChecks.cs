using System.Diagnostics;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

/// <summary>Checks that flags turn views and flows on and off, with temporary views and, if given, an existing flow.</summary>
sealed partial class SyncVerifier
{
    /// <param name="flowId">A cloud flow that may be turned on and off during the check, or null.</param>
    public int RunComponents(string flowId)
    {
        Entity flow = null;
        if (flowId != null)
        {
            flow = Guid.TryParse(flowId, out var id) ? Rows("workflow", "workflowid", id).SingleOrDefault() : null;
            if (flow?.GetAttributeValue<OptionSetValue>("category")?.Value != 5) { Console.Error.WriteLine($"'{flowId}' is not a cloud flow here."); return 2; }
        }
        return WithTestModule(() => ComponentChecks(flow));
    }

    static string Use(string type, Guid id, string range) => $"{{\"type\":\"{type}\",\"id\":\"{id}\"{range}}}";
    static int State(Entity row) => row.GetAttributeValue<OptionSetValue>("statecode").Value;
    int State(string table, Guid id) => State(c.Retrieve(table, id, new ColumnSet("statecode")));
    string Status(string feature) => Feature(feature).GetAttributeValue<string>("pdw_componentstatus") ?? "";

    /// <summary>The components follow in a system job, a little after the flag.</summary>
    void Eventually(string name, Func<bool> ok, Func<object> detail)
    {
        var watch = Stopwatch.StartNew();
        while (!ok() && watch.Elapsed.TotalSeconds < 120) Thread.Sleep(2000);
        var passed = ok();
        Check(name, passed, detail());
        if (passed) Console.WriteLine($"INFO took {watch.Elapsed.TotalSeconds:0}s");
    }

    Guid TestView(string name) => c.Create(new Entity("savedquery")
    {
        ["name"] = name, ["returnedtypecode"] = "pdw_feature", ["querytype"] = 0,
        ["fetchxml"] = "<fetch version=\"1.0\" mapping=\"logical\"><entity name=\"pdw_feature\"><attribute name=\"pdw_featureid\" /><attribute name=\"pdw_name\" /></entity></fetch>",
        ["layoutxml"] = "<grid name=\"resultset\" jump=\"pdw_name\" select=\"1\" icon=\"1\" preview=\"1\"><row name=\"result\" id=\"pdw_featureid\"><cell name=\"pdw_name\" width=\"200\" /></row></grid>"
    });

    void ComponentChecks(Entity flow)
    {
        var views = new List<Guid>();
        try
        {
            views.Add(TestView("PDW component test: new"));
            views.Add(TestView("PDW component test: old"));
            var (newer, older) = (views[0], views[1]);
            var q = Where("savedquery", "returnedtypecode", "pdw_feature");
            q.Criteria.AddCondition("querytype", ConditionOperator.Equal, 0);
            q.Criteria.AddCondition("isdefault", ConditionOperator.Equal, true);
            var standard = c.RetrieveMultiple(q).Entities.Single().Id;

            string List(params string[] items) => $",\"components\":[{string.Join(",", items)}]";
            var manifest = F("a", Off1, "1,2", List(Use("view", newer, ",\"minVersion\":2"), Use("view", older, ",\"minVersion\":0,\"maxVersion\":1"))) +
                "," + F("b", Off1, "1", List(Use("view", standard, "")));
            if (flow != null) manifest += "," + F("c", Off1, "1", List(Use("flow", flow.Id, "")));
            Ship(manifest);
            var r = SyncTool.Call(c, Module);
            Check("sync accepts components", r.Ok, r.Json);

            string Now() => $"new {State("savedquery", newer)}, old {State("savedquery", older)} (0 = on, 1 = off); {Status("a")}";
            void Views(string when, int newState, int oldState) => Eventually($"{when}: the new view is {(newState == 0 ? "on" : "off")} and the old one {(oldState == 0 ? "on" : "off")}",
                () => State("savedquery", newer) == newState && State("savedquery", older) == oldState, Now);
            Views("after the sync, feature off", 1, 0);
            Eventually("the feature reports the result", () => Status("a").Contains("feature off: all 2"), () => Status("a"));
            Eventually("a view that cannot be turned off is reported", () => Status("b").Contains("default view"), () => Status("b"));

            var a = Feature("a");
            var versions = Rows("pdw_featureversion", "pdw_featureid", a.Id).ToDictionary(v => (int)v["pdw_number"], v => v.ToEntityReference());
            c.Update(new Entity(a.LogicalName, a.Id) { ["pdw_isenabled"] = true, ["pdw_activeversionid"] = versions[2] });
            Views("version 2", 0, 1);
            var module = Rows("pdw_module", "pdw_key", Module).Single();
            c.Update(new Entity(module.LogicalName, module.Id) { ["pdw_isenabled"] = false });
            Views("module off", 1, 0);
            // Importing a solution turns its views on again; the sync has to put them back.
            c.Update(new Entity("savedquery", newer) { ["statecode"] = new OptionSetValue(0), ["statuscode"] = new OptionSetValue(1) });
            SyncTool.Call(c, Module);
            Views("turned on by hand, then synced", 1, 0);
            c.Update(new Entity(module.LogicalName, module.Id) { ["pdw_isenabled"] = true });

            if (flow == null) Console.WriteLine("NOT TESTED flows: add the ID of a cloud flow to turn it on and off during the check.");
            else FlowChecks(flow);
        }
        finally
        {
            // Without components in the manifest, nothing that is still queued can touch them.
            Ship(F("a", Off1, "1,2") + "," + F("b", Off1, "1") + "," + F("c", Off1, "1"));
            SyncTool.Call(c, Module);
            foreach (var view in views) c.Delete("savedquery", view);
            if (flow != null && State("workflow", flow.Id) != State(flow))
                try { c.Update(new Entity("workflow", flow.Id) { ["statecode"] = flow["statecode"], ["statuscode"] = flow["statuscode"] }); }
                catch (Exception ex) { Console.WriteLine($"The flow could not be set back to its state before the check ({State(flow)}; 0 = off, 1 = on). Do it by hand. {ex.Message}"); }
        }
    }

    void FlowChecks(Entity flow)
    {
        var feature = Feature("c");
        foreach (var on in new[] { true, false })
        {
            c.Update(new Entity(feature.LogicalName, feature.Id) { ["pdw_isenabled"] = on });
            Eventually($"feature {(on ? "on" : "off")}: the flow is {(on ? "on" : "off")}", () => State("workflow", flow.Id) == (on ? 1 : 0), () => Status("c"));
        }
    }
}
