using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Pdw.FeatureFlags.Plugins;
using Xunit;

namespace Pdw.FeatureFlags.Tests
{
    public class ComponentTests
    {
        private readonly FakeStore _store = new FakeStore();
        private readonly List<Guid?> _users = new List<Guid?>();
        private readonly Guid _owner = Guid.NewGuid();
        private DateTime _now = new DateTime(2026, 1, 1, 9, 30, 0);

        private Entity AddView(bool on = true, bool isDefault = false)
        {
            var row = new Entity("savedquery", Guid.NewGuid()) { ["statecode"] = new OptionSetValue(on ? 0 : 1), ["isdefault"] = isDefault };
            _store.Rows.Add(row);
            return row;
        }

        private Entity AddFlow(int state = 0, int category = 5, string ownerTable = "systemuser")
        {
            var row = new Entity("workflow", Guid.NewGuid())
            {
                ["statecode"] = new OptionSetValue(state), ["category"] = new OptionSetValue(category), ["ownerid"] = new EntityReference(ownerTable, _owner)
            };
            _store.Rows.Add(row);
            return row;
        }

        private static int State(Entity row) => row.GetAttributeValue<OptionSetValue>("statecode").Value;
        private static int Status(Entity row) => row.GetAttributeValue<OptionSetValue>("statuscode").Value;
        private static string Use(string type, Guid id, string range = "") => $"{{\"type\":\"{type}\",\"id\":\"{id}\"{range}}}";

        private SyncResult Ship(string module, params string[] components)
        {
            var json = $"{{\"schema\":1,\"module\":{{\"key\":\"{module}\",\"name\":\"M\"}},\"features\":[{{\"key\":\"{module}.a\",\"name\":\"A\"," +
                $"\"default\":{{\"enabled\":false,\"version\":1}},\"versions\":[{{\"number\":1}},{{\"number\":2}}],\"components\":[{string.Join(",", components)}]}}]}}";
            var name = $"abc_/featureflags/{module}.manifest.js";
            _store.Rows.RemoveAll(r => r.LogicalName == "webresource" && (string)r["name"] == name);
            _store.Rows.Add(new Entity("webresource", Guid.NewGuid()) { ["name"] = name, ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)) });
            return new ManifestSync(_store, _now).Run();
        }

        private Entity Row(string table) => _store.Rows.Single(r => r.LogicalName == table);
        private string Report => Row("pdw_feature").GetAttributeValue<string>("pdw_componentstatus");

        /// <summary>Sets the flag without the admin rules; 0 turns it off.</summary>
        private void Set(int version)
        {
            var feature = Row("pdw_feature");
            feature["pdw_isenabled"] = version > 0;
            if (version > 0) feature["pdw_activeversionid"] = _store.Rows.Single(r => r.LogicalName == "pdw_featureversion" && (int)r["pdw_number"] == version).ToEntityReference();
            Run(feature);
        }

        private void Run(Entity changed, IOrganizationService asOwner = null) => new ComponentSwitch(user =>
        {
            _users.Add(user);
            return user != null && asOwner != null ? asOwner : _store;
        }, _now, _ => { }).Run(changed.Id);

        [Fact]
        public void A_component_is_on_only_for_its_versions()
        {
            var view = AddView();
            var old = AddView(on: false);
            var flow = AddFlow();
            Assert.True(Ship("sales", Use("view", view.Id, ",\"minVersion\":2"), Use("view", old.Id, ",\"minVersion\":0,\"maxVersion\":0"), Use("flow", flow.Id)).Succeeded);
            Set(0);
            Assert.Equal((1, 0, 0), (State(view), State(old), State(flow)));
            Assert.Equal(2, Status(view));
            Assert.Equal("2026-01-01 09:30 UTC, feature off: all 3 are as they should be.", Report);
            Set(1);
            Assert.Equal((1, 1, 1), (State(view), State(old), State(flow)));
            Assert.Equal(2, Status(flow));
            Set(2);
            Assert.Equal((0, 1, 1), (State(view), State(old), State(flow)));
            Assert.Contains("version 2: all 3", Report);
        }

        [Fact]
        public void Turning_the_module_off_turns_the_components_off()
        {
            var flow = AddFlow();
            Ship("sales", Use("flow", flow.Id));
            Set(1);
            var module = Row("pdw_module");
            module["pdw_isenabled"] = false;
            Run(module);
            Assert.Equal(0, State(flow));
            Assert.Equal(1, Status(flow));
        }

        [Fact]
        public void A_flow_is_switched_as_its_owner()
        {
            Ship("sales", Use("flow", AddFlow().Id));
            Set(1);
            Assert.Contains(_owner, _users.Where(u => u != null).Select(u => u.Value));
        }

        [Fact]
        public void A_team_flow_is_switched_as_the_system()
        {
            Ship("sales", Use("flow", AddFlow(ownerTable: "team").Id));
            Set(1);
            Assert.All(_users, u => Assert.Null(u));
        }

        [Fact]
        public void Nothing_is_written_to_a_component_that_is_already_right()
        {
            Ship("sales", Use("view", AddView(on: false).Id), Use("flow", AddFlow().Id));
            _store.Writes = 0;
            Set(0);
            Assert.Equal(1, _store.Writes); // the report
        }

        [Fact]
        public void One_failure_is_reported_and_does_not_stop_the_rest()
        {
            var flow = AddFlow();
            var view = AddView(on: false);
            var missing = Guid.NewGuid();
            Ship("sales", Use("flow", flow.Id, ",\"name\":\"Send quote\""), Use("view", missing), Use("flow", AddFlow(category: 0).Id), Use("view", view.Id));
            var feature = Row("pdw_feature");
            feature["pdw_isenabled"] = true;
            Run(feature, new FakeService()); // its Update throws
            Assert.Equal(0, State(view));
            Assert.Contains("version 1: 3 of 4 could not be set.", Report);
            Assert.Contains("- flow 'Send quote' should be on: ", Report);
            Assert.Contains($"- view '{missing}' should be on: it is not in this environment.", Report);
            Assert.Contains("it is not a cloud flow.", Report);
        }

        [Fact]
        public void The_default_view_stays_on()
        {
            var view = AddView(isDefault: true);
            Ship("sales", Use("view", view.Id));
            Set(0);
            Assert.Equal(0, State(view));
            Assert.Contains("the default view of a table cannot be turned off.", Report);
        }

        [Fact]
        public void Every_sync_asks_for_a_check_but_only_for_modules_with_components()
        {
            Ship("sales", Use("view", AddView().Id));
            Assert.Equal(_now, Row("pdw_module")["pdw_componentsrequestedon"]);
            _now = _now.AddHours(1);
            Assert.Equal("Unchanged", new ManifestSync(_store, _now).Run().Modules.Single().Status);
            Assert.Equal(_now, Row("pdw_module")["pdw_componentsrequestedon"]);

            _now = _now.AddHours(1);
            Ship("sales");
            Assert.NotEqual(_now, Row("pdw_module")["pdw_componentsrequestedon"]);
        }

        [Fact]
        public void Components_dropped_from_the_manifest_are_left_alone()
        {
            var view = AddView();
            Ship("sales", Use("view", view.Id));
            Set(0);
            Assert.NotNull(Report);
            Ship("sales");
            Assert.Null(Report);
            Set(1);
            Assert.Equal(1, State(view));
            Assert.Null(Report);
        }

        [Fact]
        public void A_component_of_two_modules_gets_a_warning()
        {
            var view = AddView().Id;
            Assert.Empty(Ship("sales", Use("view", view)).Warnings);
            Assert.Contains("controlled by several features: sales.a, stock.a", Ship("stock", Use("view", view)).Warnings.Single());
        }

        [Theory]
        [InlineData("{\"type\":\"report\",\"id\":\"11111111-1111-1111-1111-111111111111\"}", "unknown type")]
        [InlineData("{\"type\":\"view\",\"id\":\"x\"}", "invalid id")]
        [InlineData("{\"type\":\"view\",\"id\":\"11111111-1111-1111-1111-111111111111\",\"minVersion\":2,\"maxVersion\":1}", "invalid version range")]
        [InlineData("{\"type\":\"view\",\"id\":\"11111111-1111-1111-1111-111111111111\",\"minVersion\":0}", "always be on")]
        [InlineData("{\"type\":\"view\",\"id\":\"11111111-1111-1111-1111-111111111111\"},{\"type\":\"view\",\"id\":\"{11111111-1111-1111-1111-111111111111}\"}", "more than once")]
        public void Invalid_components_are_rejected(string components, string expected)
        {
            var result = Ship("sales", components);
            Assert.False(result.Succeeded);
            Assert.Contains(expected, string.Join(" ", result.Modules.Single().Errors));
            Assert.DoesNotContain(_store.Rows, r => r.LogicalName == "pdw_feature");
        }

        [Fact]
        public void The_plugin_checks_the_changed_record()
        {
            var view = AddView();
            Ship("sales", Use("view", view.Id));
            var provider = new FakeProvider { Store = _store };
            provider.Context.InputParameters["Target"] = new Entity("pdw_feature", Row("pdw_feature").Id) { ["pdw_isenabled"] = false };
            new ComponentSwitchPlugin().Execute(provider);
            Assert.Equal(1, State(view));
            Assert.Contains("sales.a", provider.Traces.Single());
        }
    }
}
