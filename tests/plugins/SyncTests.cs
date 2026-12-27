using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Pdw.FeatureFlags.Plugins;
using Xunit;

namespace Pdw.FeatureFlags.Tests
{
    /// <summary>In-memory rows; supports the Equal and Like conditions the sync uses.</summary>
    internal sealed class FakeStore : IOrganizationService
    {
        public readonly List<Entity> Rows = new List<Entity>();
        public int Writes;

        public Guid Create(Entity e)
        {
            Writes++;
            var copy = new Entity(e.LogicalName, Guid.NewGuid());
            foreach (var a in e.Attributes) copy[a.Key] = a.Value;
            Rows.Add(copy);
            return copy.Id;
        }
        public void Update(Entity e) { Writes++; var row = Rows.Single(r => r.Id == e.Id); foreach (var a in e.Attributes) row[a.Key] = a.Value; }
        public void Delete(string n, Guid id) { Writes++; Rows.RemoveAll(r => r.Id == id); }
        public EntityCollection RetrieveMultiple(QueryBase query)
        {
            var q = (QueryExpression)query;
            return new EntityCollection(Rows.Where(r => r.LogicalName == q.EntityName && q.Criteria.Conditions.All(c =>
            {
                if (c.Operator == ConditionOperator.Equal && c.Values[0] is Guid id) return r.Id == id;
                var value = r.GetAttributeValue<string>(c.AttributeName) ?? "";
                return c.Operator == ConditionOperator.Like
                    ? Regex.IsMatch(value, "^" + Regex.Escape((string)c.Values[0]).Replace("%", ".*") + "$", RegexOptions.IgnoreCase)
                    : c.Operator == ConditionOperator.Equal ? value == (string)c.Values[0] : throw new NotSupportedException();
            })).Select(r =>
            {
                // Separate copies, like real query results, limited to the requested columns.
                var copy = new Entity(r.LogicalName, r.Id);
                foreach (var a in r.Attributes.Where(a => a.Value != null && q.ColumnSet.Columns.Contains(a.Key))) copy[a.Key] = a.Value;
                return copy;
            }).ToList());
        }
        public Entity Retrieve(string n, Guid id, ColumnSet c) => Rows.Single(r => r.LogicalName == n && r.Id == id);
        public OrganizationResponse Execute(OrganizationRequest r) => throw new NotSupportedException();
        public void Associate(string n, Guid id, Relationship r, EntityReferenceCollection e) => throw new NotSupportedException();
        public void Disassociate(string n, Guid id, Relationship r, EntityReferenceCollection e) => throw new NotSupportedException();
    }

    public class SyncTests
    {
        private readonly FakeStore _store = new FakeStore();

        private void Ship(string module, string json, string prefix = "abc")
        {
            var name = $"{prefix}_/featureflags/{module}.manifest.js";
            _store.Rows.RemoveAll(r => r.LogicalName == "webresource" && (string)r["name"] == name);
            _store.Rows.Add(new Entity("webresource", Guid.NewGuid()) { ["name"] = name, ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)) });
        }

        private static string Json(string module, params string[] features) =>
            $"{{\"schema\":1,\"module\":{{\"key\":\"{module}\",\"name\":\"{module} name\"}},\"features\":[{string.Join(",", features)}]}}";

        private static string Feature(string key, bool on = false, int version = 1, string versions = "1", string requires = "", string extra = "") =>
            $"{{\"key\":\"{key}\",\"name\":\"{key} name\",\"default\":{{\"enabled\":{(on ? "true" : "false")},\"version\":{version}}}," +
            $"\"versions\":[{string.Join(",", versions.Split(',').Select(v => $"{{\"number\":{v}}}"))}]," +
            $"\"requires\":[{string.Join(",", requires.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(r => $"{{\"feature\":\"{r.Split('@')[0]}\",\"minVersion\":{r.Split('@')[1]}}}"))}]{extra}}}";

        private SyncResult Sync(string module = null, string environment = null, bool confirm = false) =>
            new ManifestSync(_store, new DateTime(2026, 1, 1), environment, confirm).Run(module);
        private Entity Row(string table, string key) => _store.Rows.SingleOrDefault(r => r.LogicalName == table && (string)r["pdw_key"] == key);
        private bool On(string key) => Row("pdw_feature", key).GetAttributeValue<bool>("pdw_isenabled");
        private int Active(string key) => (int)Version(key, null)["pdw_number"];
        private Entity Version(string key, int? number)
        {
            var f = Row("pdw_feature", key);
            return _store.Rows.Single(r => r.LogicalName == "pdw_featureversion" && (number == null
                ? r.Id == f.GetAttributeValue<EntityReference>("pdw_activeversionid").Id
                : r.GetAttributeValue<EntityReference>("pdw_featureid").Id == f.Id && (int)r["pdw_number"] == number));
        }
        private static int Lifecycle(Entity f) => f.GetAttributeValue<OptionSetValue>("pdw_lifecycle").Value;

        [Fact]
        public void Creates_rows_with_defaults()
        {
            Ship("sales", Json("sales", Feature("sales.a", true, 2, "1,2", extra: ",\"lifecycle\":\"released\",\"plannedRemoval\":\"2027-06-30\",\"owner\":\"Squad\""), Feature("sales.b")));
            var result = Sync();
            Assert.True(result.Succeeded);
            Assert.Equal("Created", result.Modules.Single().Status);
            Assert.Empty(result.Warnings);
            Assert.True(On("sales.a"));
            Assert.Equal(2, Active("sales.a"));
            Assert.False(On("sales.b"));
            Assert.Equal(1, Active("sales.b"));
            var a = Row("pdw_feature", "sales.a");
            Assert.Equal(721000001, Lifecycle(a));
            Assert.Equal(new DateTime(2027, 6, 30), a["pdw_plannedremovaldate"]);
        }

        [Fact]
        public void A_copied_environment_warns_until_its_flags_are_confirmed()
        {
            string Stored() => Row("pdw_module", "sales").GetAttributeValue<string>("pdw_environmentid");
            Ship("sales", Json("sales", Feature("sales.a", true)));
            Assert.Empty(Sync(environment: "PRO").Warnings);
            Assert.Equal("PRO", Stored());
            Assert.Empty(Sync(environment: "pro").Warnings);

            for (var run = 0; run < 2; run++) // a second sync must not hide the problem
            {
                var copied = Sync(environment: "TEST");
                Assert.True(copied.Succeeded);
                Assert.Contains("'sales' were copied", Assert.Single(copied.Warnings));
                Assert.Equal("PRO", Stored());
            }

            Assert.Empty(Sync(environment: "TEST", confirm: true).Warnings);
            Assert.Equal("TEST", Stored());
            Assert.Empty(Sync(environment: "TEST").Warnings);
        }

        [Fact]
        public void The_first_sync_after_an_upgrade_stores_the_environment()
        {
            Ship("sales", Json("sales", Feature("sales.a")));
            Sync();
            var result = Sync(environment: "PRO");
            Assert.Equal("Unchanged", result.Modules.Single().Status);
            Assert.Empty(result.Warnings);
            Assert.Equal("PRO", Row("pdw_module", "sales")["pdw_environmentid"]);
        }

        [Fact]
        public void Confirming_one_module_leaves_the_others()
        {
            Ship("sales", Json("sales", Feature("sales.a")));
            Ship("core", Json("core", Feature("core.a")));
            Sync(environment: "PRO");
            Sync("sales", "TEST", true);
            Assert.Contains("'core' were copied", Assert.Single(Sync(environment: "TEST").Warnings));
        }

        [Fact]
        public void Second_run_writes_nothing()
        {
            Ship("sales", Json("sales", Feature("sales.a", true)));
            Sync();
            _store.Writes = 0;
            Assert.Equal("Unchanged", Sync().Modules.Single().Status);
            Assert.Equal(0, _store.Writes);
        }

        [Fact]
        public void New_version_keeps_local_settings()
        {
            Ship("sales", Json("sales", Feature("sales.a")));
            Sync();
            Row("pdw_feature", "sales.a")["pdw_isenabled"] = true; // admin turns it on
            Row("pdw_module", "sales")["pdw_isenabled"] = false;   // and the module off
            Ship("sales", Json("sales", Feature("sales.a", false, 2, "1,2")));
            Assert.Equal("Updated", Sync().Modules.Single().Status);
            Assert.True(On("sales.a"));
            Assert.Equal(1, Active("sales.a"));
            Assert.False((bool)Row("pdw_module", "sales")["pdw_isenabled"]);
            Assert.Equal(2, Row("pdw_feature", "sales.a")["pdw_defaultversion"]);
            Assert.True((bool)Version("sales.a", 2)["pdw_isavailable"]);
        }

        [Fact]
        public void Removed_features_and_versions_are_kept_and_reported()
        {
            Ship("sales", Json("sales", Feature("sales.a", true, 1, "1,2"), Feature("sales.b", true)));
            Sync();
            Ship("sales", Json("sales", Feature("sales.a", true, 2, "2")));
            var result = Sync();
            Assert.True(result.Succeeded);
            Assert.False((bool)Version("sales.a", 1)["pdw_isavailable"]);
            Assert.Equal(1, Active("sales.a"));
            Assert.Equal(721000002, Lifecycle(Row("pdw_feature", "sales.b")));
            Assert.True(On("sales.b"));
            Assert.Contains(result.Warnings, w => w.Contains("'sales.a'") && w.Contains("no longer available"));
            Assert.Contains(result.Warnings, w => w.Contains("'sales.b' is retired but still on"));
        }

        [Fact]
        public void Invalid_manifest_changes_nothing_but_others_continue()
        {
            Ship("sales", Json("sales", Feature("sales.a")));
            Sync();
            _store.Writes = 0;
            Ship("sales", Json("sales", Feature("sales.a", false, 9, "1,2"), Feature("sales.new")));
            var result = Sync();
            Assert.False(result.Succeeded);
            Assert.Equal("Invalid", result.Modules.Single().Status);
            Assert.Equal(0, _store.Writes);
            Ship("core", Json("core", Feature("core.x")));
            result = Sync();
            Assert.False(result.Succeeded);
            Assert.NotNull(Row("pdw_feature", "core.x"));
            Assert.Null(Row("pdw_feature", "sales.new"));
        }

        public static IEnumerable<object[]> BadManifests()
        {
            yield return new object[] { "{ not json", "not valid JSON" };
            yield return new object[] { "null", "empty" };
            yield return new object[] { "{}", "schema" };
            yield return new object[] { Json("other"), "does not match the file name" };
            yield return new object[] { Json("sales", Feature("core.a")), "Invalid feature key" };
            yield return new object[] { Json("sales", Feature("sales.A")), "Invalid feature key" };
            yield return new object[] { Json("sales", Feature("sales.a"), Feature("sales.a")), "more than once" };
            yield return new object[] { Json("sales", Feature("sales.a", versions: "1,1")), "more than once" };
            yield return new object[] { Json("sales", Feature("sales.a", versions: "0,1")), "invalid version" };
            yield return new object[] { Json("sales", Feature("sales.a", extra: ",\"lifecycle\":\"old\"")), "lifecycle" };
            yield return new object[] { Json("sales", Feature("sales.a", extra: ",\"plannedRemoval\":\"30/06/2027\"")), "plannedRemoval" };
            yield return new object[] { Json("sales", Feature("sales.a", requires: "sales.a@1")), "Circular" };
            yield return new object[] { Json("sales", Feature("sales.a", requires: "sales.b@1"), Feature("sales.b", requires: "sales.a@1")), "Circular" };
        }

        [Theory]
        [MemberData(nameof(BadManifests))]
        public void Reports_errors_without_writing(string json, string expected)
        {
            Ship("sales", json);
            var result = Sync();
            Assert.False(result.Succeeded);
            Assert.Contains(result.Modules.Single().Errors, e => e.Contains(expected));
            Assert.Equal(0, _store.Writes);
        }

        [Fact]
        public void Default_on_follows_dependency_order_across_modules()
        {
            Ship("aaa", Json("aaa", Feature("aaa.x", true, requires: "core.y@2")));
            Ship("core", Json("core", Feature("core.y", true, 2, "1,2")));
            Assert.Empty(Sync().Warnings);
            Assert.True(On("aaa.x"));
        }

        [Fact]
        public void Default_on_with_unmet_dependency_is_created_off()
        {
            Ship("aaa", Json("aaa", Feature("aaa.x", true, requires: "core.y@2")));
            Ship("core", Json("core", Feature("core.y", true, 1, "1,2")));
            var result = Sync();
            Assert.False(On("aaa.x"));
            Assert.Contains(result.Warnings, w => w.Contains("created off"));
        }

        [Fact]
        public void Missing_dependency_is_retried_when_it_is_installed()
        {
            Ship("sales", Json("sales", Feature("sales.a", true, requires: "core.y@1")));
            var first = Sync();
            Assert.True(first.Succeeded);
            Assert.False(On("sales.a"));
            Assert.Contains(first.Warnings, w => w.Contains("not installed"));
            Ship("core", Json("core", Feature("core.y")));
            Sync();
            Assert.Single(_store.Rows, r => r.LogicalName == "pdw_featuredependency");
            Assert.Equal("Unchanged", Sync().Modules.Single(m => m.Key == "sales").Status);
        }

        [Fact]
        public void New_unmet_dependency_warns_and_leaves_feature_on()
        {
            Ship("sales", Json("sales", Feature("sales.a", true), Feature("sales.b")));
            Sync();
            Ship("sales", Json("sales", Feature("sales.a", true, requires: "sales.b@1"), Feature("sales.b")));
            Assert.Contains(Sync().Warnings, w => w.Contains("'sales.a' is on but requires 'sales.b'"));
            Assert.True(On("sales.a"));
            Ship("sales", Json("sales", Feature("sales.a", true), Feature("sales.b")));
            Assert.Empty(Sync().Warnings);
            Assert.DoesNotContain(_store.Rows, r => r.LogicalName == "pdw_featuredependency");
        }

        [Fact]
        public void Cycle_through_a_module_that_is_not_being_synced_is_rejected()
        {
            Ship("core", Json("core", Feature("core.y")));
            Ship("sales", Json("sales", Feature("sales.a", requires: "core.y@1")));
            Sync();
            Ship("core", Json("core", Feature("core.y", requires: "sales.a@1")));
            Assert.Contains(Sync("core").Modules.Single().Errors, e => e.Contains("Circular"));
        }

        [Fact]
        public void Module_filter_duplicates_and_missing_manifests()
        {
            Ship("sales", Json("sales", Feature("sales.a")));
            Ship("core", Json("core", Feature("core.y")));
            Assert.Equal("sales", Sync(" Sales ").Modules.Single().Key);
            Assert.Null(Row("pdw_module", "core"));
            Assert.False(Sync("nope").Succeeded);
            Ship("sales", Json("sales", Feature("sales.a")), "xyz");
            Assert.Contains(Sync("sales").Modules.Single().Errors, e => e.Contains("Several manifests"));
            _store.Rows.RemoveAll(r => r.LogicalName == "webresource");
            Assert.Contains(Sync().Warnings, w => w.Contains("'sales' has no manifest"));
        }
    }
}
