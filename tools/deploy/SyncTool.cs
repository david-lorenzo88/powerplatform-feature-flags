using System.Text;
using System.Text.Json;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

static class SyncTool
{
    /// <summary>Pipeline step: prints the result and reports failure through the exit code.</summary>
    public static bool Sync(ServiceClient c, string module)
    {
        var r = Call(c, module);
        Console.WriteLine(JsonSerializer.Serialize(JsonDocument.Parse(r.Json).RootElement, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(r.Ok ? "Sync succeeded" : "Sync failed");
        return r.Ok;
    }

    public static (bool Ok, string Json) Call(ServiceClient c, string module, bool confirmEnvironment = false)
    {
        var request = new OrganizationRequest("pdw_SyncFeatureManifests");
        if (module != null) request["ModuleKey"] = module;
        // Sent only when needed, so that this tool still works with versions that do not have it.
        if (confirmEnvironment) request["ConfirmEnvironment"] = true;
        var r = c.Execute(request).Results;
        return ((bool)r["Succeeded"], (string)r["ResultJson"]);
    }
}

/// <summary>Checks the sync with a temporary module, then removes everything it created.</summary>
sealed partial class SyncVerifier(ServiceClient c)
{
    const string Module = "pdwsynctest", Resource = "pdw_/featureflags/pdwsynctest.manifest.js";
    int _failed;

    static QueryExpression Where(string table, string column, object value)
    {
        var q = new QueryExpression(table) { ColumnSet = new(true) };
        q.Criteria.AddCondition(column, ConditionOperator.Equal, value);
        return q;
    }
    List<Entity> Rows(string table, string column, object value) => c.RetrieveMultiple(Where(table, column, value)).Entities.ToList();
    Entity Feature(string name) => Rows("pdw_feature", "pdw_key", $"{Module}.{name}").Single();

    void Check(string name, bool ok, object detail = null)
    {
        if (!ok) _failed++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}{(ok || detail == null ? "" : ": " + detail)}");
    }

    void Ship(string features)
    {
        var json = $"{{\"schema\":1,\"module\":{{\"key\":\"{Module}\",\"name\":\"Sync test\"}},\"features\":[{features}]}}";
        var row = new Entity("webresource")
        {
            ["name"] = Resource, ["displayname"] = Resource, ["webresourcetype"] = new OptionSetValue(3),
            ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
        };
        if (_resource == Guid.Empty) _resource = c.Create(row);
        else { row.Id = _resource; c.Update(row); }
        Deployer.PublishXml(c, $"<webresources><webresource>{_resource:B}</webresource></webresources>");
    }
    Guid _resource;

    static string F(string name, string def, string versions, string extra = "") =>
        $"{{\"key\":\"{Module}.{name}\",\"name\":\"{name}\",\"default\":{def},\"versions\":[{string.Join(",", versions.Split(',').Select(v => $"{{\"number\":{v}}}"))}]{extra}}}";
    const string On1 = "{\"enabled\":true,\"version\":1}", Off1 = "{\"enabled\":false,\"version\":1}", Off2 = "{\"enabled\":false,\"version\":2}";

    public int Run() => WithTestModule(SyncChecks);
    public int RunRules() => WithTestModule(RuleChecks);
    public int RunApp() => WithTestModule(AppChecks);

    int WithTestModule(Action checks)
    {
        if (Rows("pdw_module", "pdw_key", Module).Count + Rows("webresource", "name", Resource).Count > 0)
        {
            Console.WriteLine($"'{Module}' already exists here. Stopping so that nothing existing is changed.");
            return 1;
        }
        try
        {
            checks();
        }
        finally { CleanUp(); }
        Check("test module removed", Rows("pdw_module", "pdw_key", Module).Count + Rows("webresource", "name", Resource).Count == 0);
        Console.WriteLine(_failed == 0 ? "All checks passed" : $"{_failed} checks failed");
        return _failed == 0 ? 0 : 1;
    }

    void SyncChecks()
    {
        var needsB = $",\"requires\":[{{\"feature\":\"{Module}.b\",\"minVersion\":1}}],\"plannedRemoval\":\"2027-06-30\",\"lifecycle\":\"released\"";
        Ship(F("a", On1, "1", needsB) + "," + F("b", On1, "1"));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = SyncTool.Call(c, Module);
        Console.WriteLine($"INFO first sync took {watch.ElapsedMilliseconds} ms");
        Check("creates module and features", r.Ok && r.Json.Contains("\"Created\"") && r.Json.Contains("\"warnings\":[]"), r.Json);
        var a = Feature("a");
        Check("default on, in dependency order", a.GetAttributeValue<bool>("pdw_isenabled") && Feature("b").GetAttributeValue<bool>("pdw_isenabled"));
        Check("date and lifecycle stored", a.GetAttributeValue<DateTime>("pdw_plannedremovaldate") == new DateTime(2027, 6, 30)
            && a.GetAttributeValue<OptionSetValue>("pdw_lifecycle")?.Value == 721000001, a.GetAttributeValue<DateTime>("pdw_plannedremovaldate"));
        Check("flag API sees the new feature", (int)c.Execute(new OrganizationRequest("pdw_GetFeature") { ["FeatureKey"] = Module + ".a" }).Results["ActiveVersion"] == 1);

        r = SyncTool.Call(c, Module);
        Check("second run changes nothing", r.Ok && r.Json.Contains("\"Unchanged\"") && Feature("a").RowVersion == a.RowVersion, r.Json);

        Ship(F("a", Off2, "1,2") + "," + F("b", On1, "1"));
        r = SyncTool.Call(c, Module);
        a = Feature("a");
        var active = c.Retrieve("pdw_featureversion", a.GetAttributeValue<EntityReference>("pdw_activeversionid").Id, new ColumnSet("pdw_number"));
        Check("v2 shipped, still on v1", r.Json.Contains("\"Updated\"") && a.GetAttributeValue<bool>("pdw_isenabled") && (int)active["pdw_number"] == 1, r.Json);
        Check("dependency removed", Rows("pdw_featuredependency", "pdw_featureid", a.Id).Count == 0);

        Ship(F("a", "{\"enabled\":false,\"version\":9}", "1,2"));
        r = SyncTool.Call(c, Module);
        Check("invalid manifest rejected, rows untouched", !r.Ok && r.Json.Contains("\"Invalid\"") && Feature("a").RowVersion == a.RowVersion, r.Json);

        Ship(F("a", Off2, "2"));
        r = SyncTool.Call(c, Module);
        Check("removed feature retired, not deleted", Feature("b").GetAttributeValue<OptionSetValue>("pdw_lifecycle")?.Value == 721000002 && r.Json.Contains("retired but still on"), r.Json);
        Check("warns about unavailable active version", r.Json.Contains("no longer available"), r.Json);
    }

    string Error(Action change)
    {
        try { change(); return null; }
        catch (System.ServiceModel.FaultException<OrganizationServiceFault> ex) { return ex.Detail.Message; }
    }

    void RuleChecks()
    {
        Ship(F("a", Off1, "1", $",\"requires\":[{{\"feature\":\"{Module}.b\",\"minVersion\":2}}]") + "," + F("b", Off1, "1,2"));
        var sync = SyncTool.Call(c, Module);
        Check("sync is exempt from the rules", sync.Ok, sync.Json);
        Entity a = Feature("a"), b = Feature("b"), module = Rows("pdw_module", "pdw_key", Module).Single();
        var versions = Rows("pdw_featureversion", "pdw_featureid", b.Id).ToDictionary(v => (int)v["pdw_number"], v => v.ToEntityReference());
        string Set(Entity row, string column, object value) => Error(() => c.Update(new Entity(row.LogicalName, row.Id) { [column] = value }));
        string Turn(Entity row, bool on) => Set(row, "pdw_isenabled", on);
        void Blocked(string name, string error, string expected) => Check("blocks: " + name, error?.Contains(expected) == true, error ?? "was allowed");
        void Allowed(string name, string error) => Check("allows: " + name, error == null, error);

        Blocked("turning on with a dependency off", Turn(a, true), $"'{Module}.a' requires '{Module}.b' version 2");
        Allowed("turning on the dependency (v1)", Turn(b, true));
        Blocked("turning on with a dependency below the minimum version", Turn(a, true), "version 2 or later");
        Allowed("moving the dependency to v2", Set(b, "pdw_activeversionid", versions[2]));
        Allowed("turning on with dependencies met", Turn(a, true));
        Blocked("turning off a required feature", Turn(b, false), $"'{Module}.a' requires");
        Blocked("lowering a required feature", Set(b, "pdw_activeversionid", versions[1]), $"'{Module}.a' requires");
        Blocked("a version of another feature", Set(a, "pdw_activeversionid", versions[1]), "does not belong");
        Blocked("editing a column from the manifest", Set(a, "pdw_name", "x"), "pdw_name");
        Blocked("deactivating a record", Set(a, "statecode", new OptionSetValue(1)), "Enabled column");
        Blocked("creating a record by hand", Error(() => c.Create(new Entity("pdw_feature") { ["pdw_name"] = "x", ["pdw_key"] = Module + ".x" })), "manifest sync");
        Allowed("turning the module off", Turn(module, false));
        Check("module off keeps feature settings", Feature("a").GetAttributeValue<bool>("pdw_isenabled"));
        Allowed("turning the module on again", Turn(module, true));

        foreach (var (name, expected) in Deployer.RolePrivileges)
        {
            var id = Deployer.FindRole(c, name);
            var granted = id == null ? new Microsoft.Crm.Sdk.Messages.RolePrivilege[0] : ((Microsoft.Crm.Sdk.Messages.RetrieveRolePrivilegesRoleResponse)c.Execute(
                new Microsoft.Crm.Sdk.Messages.RetrieveRolePrivilegesRoleRequest { RoleId = id.Value })).RolePrivileges;
            var names = granted.Select(p => p.PrivilegeName).ToArray();
            // Compare every privilege, not only those of the flag tables.
            var missing = expected.Except(names, StringComparer.OrdinalIgnoreCase).ToArray();
            var extra = names.Except(expected.Concat(Deployer.PlatformPrivileges), StringComparer.OrdinalIgnoreCase).ToArray();
            var depth = granted.Where(p => p.Depth != Microsoft.Crm.Sdk.Messages.PrivilegeDepth.Global).Select(p => p.PrivilegeName).ToArray();
            Check($"role '{name}' grants only its {expected.Length} privileges and the platform's own", missing.Length + extra.Length + depth.Length == 0,
                $"missing: {string.Join(", ", missing)}; extra: {string.Join(", ", extra)}; not at organization level: {string.Join(", ", depth)}");
        }
    }

    void AppChecks()
    {
        var q = Where("appmodule", "uniquename", Deployer.AdminApp);
        var app = c.RetrieveMultiple(q).Entities.Single().Id; // published rows only
        var validation = ((Microsoft.Crm.Sdk.Messages.ValidateAppResponse)c.Execute(new Microsoft.Crm.Sdk.Messages.ValidateAppRequest { AppModuleId = app })).AppValidationResponse;
        var issues = validation.ValidationIssueList?.Select(i => $"{i.ErrorType} {i.CRMErrorCode} {i.ComponentType} {i.DisplayName} {i.ComponentId}: {i.Message}").ToArray() ?? new string[0];
        Check("app is valid", validation.ValidationSuccess, string.Join("; ", issues));
        foreach (var issue in issues) Console.WriteLine("INFO " + issue);
        var roles = new QueryExpression("role") { ColumnSet = new("name") };
        roles.AddLink("appmoduleroles", "roleid", "roleid").LinkCriteria.AddCondition("appmoduleid", ConditionOperator.Equal, app);
        var names = c.RetrieveMultiple(roles).Entities.Select(e => (string)e["name"]).OrderBy(n => n).ToArray();
        Check("app is available to both roles", names.Contains(Deployer.AdminRole) && names.Contains(Deployer.ReaderRole), string.Join(", ", names));
        var commands = Rows("appaction", "onclickeventjavascriptfunctionname", "pdw.FlagAdmin.sync");
        Check("both Sync buttons are published", commands.Count == 2 && commands.All(x => x.GetAttributeValue<OptionSetValue>("componentstate").Value == 0),
            string.Join(", ", commands.Select(x => x.GetAttributeValue<OptionSetValue>("componentstate")?.Value)));

        string Removal(int days) => $",\"plannedRemoval\":\"{DateTime.UtcNow.Date.AddDays(days):yyyy-MM-dd}\"";
        var keep = F("newer", On1, "1,2") + "," + F("off", Off1, "1") + "," + F("past", Off1, "1", Removal(-2)) + "," + F("future", Off1, "1", Removal(1)) +
            "," + F("latest", Off2, "1,2");
        Ship(keep + "," + F("gone", On1, "1"));
        SyncTool.Call(c, Module);
        Ship(keep);
        SyncTool.Call(c, Module);
        void View(string name, Guid id, string expected)
        {
            var view = c.Retrieve("savedquery", id, new ColumnSet("fetchxml"));
            var found = c.RetrieveMultiple(new FetchExpression((string)view["fetchxml"])).Entities.Select(e => (string)e["pdw_key"])
                .Where(k => k.StartsWith(Module + ".")).Select(k => k[(Module.Length + 1)..]).OrderBy(k => k, StringComparer.Ordinal);
            var actual = string.Join(" ", found);
            Check($"view '{name}' shows {(expected == "" ? "nothing" : expected)}", actual == expected, actual);
        }
        View("Enabled", Deployer.EnabledView, "gone newer");
        View("Disabled", Deployer.DisabledView, "future latest off past");
        View("Newer version available", Deployer.NewerView, "newer");
        View("Past removal date", Deployer.PastRemovalView, "past");
        View("Retired but still present", Deployer.RetiredView, "gone");
        c.Update(new Entity("pdw_module", Rows("pdw_module", "pdw_key", Module).Single().Id) { ["pdw_isenabled"] = false });
        View("Enabled, module off", Deployer.EnabledView, "");
        View("Disabled, module off", Deployer.DisabledView, "future gone latest newer off past");
    }

    void CleanUp()
    {
        foreach (var module in Rows("pdw_module", "pdw_key", Module))
        {
            var features = Rows("pdw_feature", "pdw_moduleid", module.Id);
            foreach (var f in features)
                foreach (var d in Rows("pdw_featuredependency", "pdw_featureid", f.Id)) c.Delete(d.LogicalName, d.Id);
            foreach (var f in features) c.Update(new Entity(f.LogicalName, f.Id) { ["pdw_isenabled"] = false });
            foreach (var f in features)
            {
                foreach (var v in Rows("pdw_featureversion", "pdw_featureid", f.Id)) c.Delete(v.LogicalName, v.Id);
                c.Delete(f.LogicalName, f.Id);
            }
            c.Delete(module.LogicalName, module.Id);
        }
        if (_resource != Guid.Empty) c.Delete("webresource", _resource);
    }
}
