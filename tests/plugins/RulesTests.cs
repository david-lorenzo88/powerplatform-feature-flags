using System;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Pdw.FeatureFlags.Plugins;
using Xunit;

namespace Pdw.FeatureFlags.Tests
{
    public class RulesTests
    {
        private readonly FakeStore _store = new FakeStore();
        private readonly Entity _core, _sales, _base, _quote;

        // sales.quote requires core.base version 2. Everything starts off, on version 1.
        public RulesTests()
        {
            _core = Add("pdw_module", "core", true);
            _sales = Add("pdw_module", "sales", true);
            _base = AddFeature(_core, "core.base");
            _quote = AddFeature(_sales, "sales.quote");
            _store.Rows.Add(new Entity("pdw_featuredependency", Guid.NewGuid())
            {
                ["pdw_featureid"] = _quote.ToEntityReference(), ["pdw_requiredfeatureid"] = _base.ToEntityReference(), ["pdw_minimumversion"] = 2
            });
        }

        private Entity Add(string table, string key, bool on)
        {
            var row = new Entity(table, Guid.NewGuid()) { ["pdw_key"] = key, ["pdw_name"] = key, ["pdw_isenabled"] = on, ["statecode"] = new OptionSetValue(0) };
            _store.Rows.Add(row);
            return row;
        }

        private Entity AddFeature(Entity module, string key)
        {
            var f = Add("pdw_feature", key, false);
            f["pdw_moduleid"] = module.ToEntityReference();
            for (var n = 1; n <= 3; n++)
                _store.Rows.Add(new Entity("pdw_featureversion", Guid.NewGuid()) { ["pdw_featureid"] = f.ToEntityReference(), ["pdw_number"] = n, ["pdw_isavailable"] = n < 3 });
            f["pdw_activeversionid"] = V(f, 1);
            return f;
        }

        private Entity VersionRow(Entity f, int n) => _store.Rows.Single(r => r.LogicalName == "pdw_featureversion"
            && r.GetAttributeValue<EntityReference>("pdw_featureid").Id == f.Id && (int)r["pdw_number"] == n);
        private EntityReference V(Entity f, int n) => VersionRow(f, n).ToEntityReference();

        /// <summary>Runs the rules and, if they pass, applies the change. Returns the error or null.</summary>
        private string Save(Entity row, string column, object value, string message = "Update", string parentMessage = null)
        {
            var target = new Entity(row.LogicalName, row.Id) { [column] = value };
            var p = new FakeProvider { Store = _store };
            p.Context.MessageName = message;
            p.Context.InputParameters["Target"] = target;
            if (parentMessage != null)
                p.Context.ParentContext = new FakeContext { MessageName = "Update", ParentContext = new FakeContext { MessageName = parentMessage } };
            try { new FlagRulesPlugin().Execute(p); }
            catch (InvalidPluginExecutionException ex) { return ex.Message; }
            _store.Update(target);
            return null;
        }
        private string Turn(Entity row, bool on) => Save(row, "pdw_isenabled", on);
        private string Use(Entity f, int version) => Save(f, "pdw_activeversionid", V(f, version));

        private void EverythingOn()
        {
            Assert.Null(Use(_base, 2));
            Assert.Null(Turn(_base, true));
            Assert.Null(Turn(_quote, true));
        }

        [Fact]
        public void Enabling_needs_dependencies_at_the_minimum_version()
        {
            Assert.Contains("'sales.quote' requires 'core.base' version 2", Turn(_quote, true));
            Assert.Null(Turn(_base, true));
            Assert.Contains("version 2 or later", Turn(_quote, true));
            Assert.Null(Use(_base, 2));
            Assert.Null(Turn(_quote, true));
        }

        [Fact]
        public void Enabling_needs_an_available_active_version()
        {
            Assert.Null(Save(_base, "pdw_activeversionid", null));
            Assert.Contains("no active version", Turn(_base, true));
            Assert.Null(Use(_base, 3));
            Assert.Contains("no longer available", Turn(_base, true));
        }

        [Fact]
        public void Required_feature_cannot_be_turned_off_lowered_or_cleared()
        {
            EverythingOn();
            Assert.Contains("'sales.quote'", Turn(_base, false));
            Assert.Contains("'sales.quote'", Use(_base, 1));
            Assert.Contains("'core.base' has no active version", Save(_base, "pdw_activeversionid", null));
            Assert.Null(Turn(_quote, false));
            Assert.Null(Turn(_base, false));
        }

        [Fact]
        public void Module_with_dependents_elsewhere_cannot_be_turned_off()
        {
            EverythingOn();
            Assert.Contains("'sales.quote'", Turn(_core, false));
            Assert.Null(Turn(_sales, false));
            Assert.Null(Turn(_core, false));
        }

        [Fact]
        public void Module_keeps_settings_and_is_checked_again_when_turned_on()
        {
            EverythingOn();
            Assert.Null(Turn(_sales, false));
            Assert.True((bool)_quote["pdw_isenabled"]);
            Assert.Null(Turn(_base, false)); // its only dependent is not in effect
            Assert.Contains("'sales.quote' requires", Turn(_sales, true));
            Assert.Null(Turn(_base, true));
            Assert.Null(Turn(_sales, true));
        }

        [Fact]
        public void Enabling_inside_a_module_that_is_off_is_still_checked()
        {
            Assert.Null(Turn(_sales, false));
            Assert.Contains("requires", Turn(_quote, true));
        }

        [Fact]
        public void Existing_problems_do_not_block_other_changes()
        {
            EverythingOn();
            VersionRow(_base, 2)["pdw_isavailable"] = false; // a new manifest dropped v2
            var other = AddFeature(_core, "core.other");
            Assert.Null(Turn(other, true));
            Assert.Null(Turn(_quote, false));
        }

        [Fact]
        public void Version_must_belong_to_the_feature() =>
            Assert.Contains("does not belong", Save(_base, "pdw_activeversionid", V(_quote, 1)));

        [Fact]
        public void Shipped_columns_are_read_only()
        {
            Assert.Contains("pdw_name", Save(_base, "pdw_name", "New"));
            Assert.Null(Save(_base, "pdw_name", "core.base")); // unchanged value
            Assert.Contains("pdw_number", Save(VersionRow(_base, 1), "pdw_number", 9));
            Assert.Contains("pdw_featureid", Save(VersionRow(_base, 1), "pdw_featureid", _quote.ToEntityReference()));
            Assert.Contains("Enabled column", Save(_base, "statecode", new OptionSetValue(1)));
            Assert.Null(Save(_base, "pdw_featureid", _base.Id)); // the row's own id
            Assert.Contains("pdw_components", Save(_base, "pdw_components", "[]"));
            Assert.Null(Save(_base, "pdw_componentstatus", "checked")); // written by the component switch
        }

        [Fact]
        public void Only_the_sync_creates_rows_or_changes_shipped_columns()
        {
            Assert.Contains("manifest sync", Save(_base, "pdw_name", "x", "Create"));
            Assert.Null(Save(_base, "pdw_name", "New", parentMessage: "pdw_SyncFeatureManifests"));
            Assert.Contains("pdw_name", Save(_base, "pdw_name", "Newer", parentMessage: "pdw_Other"));
        }
    }
}
