using System.ServiceModel;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

/// <summary>
/// Checks what each security role can really do, by acting on behalf of an application user that has
/// only Basic User. The caller needs the "Act on Behalf of Another User" privilege; the app needs no secret.
/// </summary>
sealed partial class SyncVerifier
{
    internal const string DefaultTestUser = "pdw-flags-test";
    const int PrivilegeDenied = unchecked((int)0x80040220);

    Guid _testUser;

    public int RunRoles(string name)
    {
        var q = new QueryExpression("systemuser") { ColumnSet = new("fullname", "applicationid") };
        // Dataverse puts "# " in front of an application user's name.
        q.Criteria.AddCondition("fullname", ConditionOperator.In, name, "# " + name);
        q.Criteria.AddCondition("isdisabled", ConditionOperator.Equal, false);
        var users = c.RetrieveMultiple(q).Entities;
        // Roles are added and removed below, so never do this to a person or to an app that is in use.
        if (users.Count != 1 || !users[0].Contains("applicationid"))
        {
            Console.WriteLine($"Expected one enabled application user named '{name}', found {users.Count(u => u.Contains("applicationid"))}. Stopping.");
            return 1;
        }
        _testUser = users[0].Id;
        var others = RolesOfTestUser().Where(r => r.Name is not ("Basic User" or Deployer.AdminRole or Deployer.ReaderRole)).Select(r => r.Name).ToArray();
        if (others.Length > 0)
        {
            Console.WriteLine($"'{name}' also has these roles: {string.Join(", ", others)}. Stopping, because they would change the result.");
            return 1;
        }
        try { return WithTestModule(RoleAccessChecks); }
        finally { UseRole(null); }
    }

    List<(Guid Id, string Name)> RolesOfTestUser()
    {
        var q = new QueryExpression("role") { ColumnSet = new("name") };
        q.AddLink("systemuserroles", "roleid", "roleid").LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, _testUser);
        return c.RetrieveMultiple(q).Entities.Select(e => (e.Id, (string)e["name"])).ToList();
    }

    /// <summary>Leaves the test user with Basic User and, if given, one of the flag roles.</summary>
    void UseRole(string role)
    {
        var link = new Relationship("systemuserroles_association");
        var have = RolesOfTestUser();
        var extra = have.Where(r => r.Name is Deployer.AdminRole or Deployer.ReaderRole && r.Name != role).Select(r => new EntityReference("role", r.Id)).ToList();
        if (extra.Count > 0) c.Disassociate("systemuser", _testUser, link, new EntityReferenceCollection(extra));
        if (role != null && have.All(r => r.Name != role))
            c.Associate("systemuser", _testUser, link, new EntityReferenceCollection { new("role", Deployer.FindRole(c, role)!.Value) });
    }

    /// <summary>Runs one call as the test user. Returns null, or the error.</summary>
    OrganizationServiceFault AsTestUser(Action call)
    {
        c.CallerId = _testUser;
        try { call(); return null; }
        catch (FaultException<OrganizationServiceFault> ex) { return ex.Detail; }
        finally { c.CallerId = Guid.Empty; }
    }

    void RoleAccessChecks()
    {
        Ship(F("a", Off1, "1,2"));
        var sync = SyncTool.Call(c, Module);
        Check("test module created", sync.Ok, sync.Json);
        var feature = Feature("a");
        var module = Rows("pdw_module", "pdw_key", Module).Single();
        var v2 = Rows("pdw_featureversion", "pdw_featureid", feature.Id).Single(v => (int)v["pdw_number"] == 2).ToEntityReference();

        foreach (var role in new[] { null, Deployer.ReaderRole, Deployer.AdminRole })
        {
            var who = role ?? "Basic User only";
            var reads = role != null;
            var admin = role == Deployer.AdminRole;
            Console.WriteLine($"-- {who}");
            UseRole(role);

            void Can(bool expected, string what, Action call)
            {
                var error = AsTestUser(call);
                // Any other error would hide whether the privilege is really missing.
                var ok = expected ? error == null : error?.ErrorCode == PrivilegeDenied;
                Check($"{who} {(expected ? "can" : "cannot")} {what}", ok, error == null ? "was allowed" : $"0x{error.ErrorCode:x8} {error.Message}");
            }
            void Update(Entity row, string column, object value) => c.Update(new Entity(row.LogicalName, row.Id) { [column] = value });

            // Role changes can take a moment to apply.
            for (var i = 0; i < 12 && AsTestUser(() => c.Retrieve("pdw_feature", feature.Id, new ColumnSet("pdw_key"))) == null != reads; i++) Thread.Sleep(5000);

            Can(true, "check a feature through the API", () => c.Execute(new OrganizationRequest("pdw_GetFeature") { ["FeatureKey"] = Module + ".a" }));
            Can(true, "check a module through the API", () => c.Execute(new OrganizationRequest("pdw_GetFeatures") { ["ModuleKey"] = Module }));
            foreach (var table in new[] { "pdw_module", "pdw_feature", "pdw_featureversion", "pdw_featuredependency" })
                Can(reads, "read " + table, () => c.RetrieveMultiple(new QueryExpression(table) { TopCount = 1 }));
            Can(admin, "choose the active version", () => Update(feature, "pdw_activeversionid", v2));
            Can(admin, "turn a feature on", () => Update(feature, "pdw_isenabled", true));
            Can(admin, "turn a module off", () => Update(module, "pdw_isenabled", false));
            Can(admin, "run the sync", () => SyncTool.Call(c, Module));
            Can(admin, "see the audit history", () => c.Execute(new RetrieveRecordChangeHistoryRequest { Target = feature.ToEntityReference() }));
            Can(false, "delete a feature", () => c.Delete("pdw_feature", feature.Id));

            if (!admin) continue;
            var after = Feature("a");
            Check("the administrator's changes were saved", after.GetAttributeValue<bool>("pdw_isenabled")
                && after.GetAttributeValue<EntityReference>("pdw_activeversionid")?.Id == v2.Id
                && !Rows("pdw_module", "pdw_key", Module).Single().GetAttributeValue<bool>("pdw_isenabled"));
        }
    }
}
