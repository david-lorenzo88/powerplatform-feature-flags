using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Pdw.FeatureFlags.Plugins;
using Pdw.FeatureFlags.State;
using Xunit;

namespace Pdw.FeatureFlags.Tests
{
    public class StateTests
    {
        private readonly FakeStore _store = new FakeStore();

        // sales.quote requires core.base version 2, and sales.print requires sales.quote. Everything starts off, on version 1.
        public StateTests()
        {
            Entity core = Add("pdw_module", "core", true), sales = Add("pdw_module", "sales", true);
            Entity basis = AddFeature(core, "core.base"), quote = AddFeature(sales, "sales.quote"), print = AddFeature(sales, "sales.print");
            Require(quote, basis, 2);
            Require(print, quote, 1);
        }

        private Entity Add(string table, string key, bool on)
        {
            var row = new Entity(table, Guid.NewGuid()) { ["pdw_key"] = key, ["pdw_isenabled"] = on };
            _store.Rows.Add(row);
            return row;
        }

        private Entity AddFeature(Entity module, string key)
        {
            var f = Add("pdw_feature", key, false);
            f["pdw_moduleid"] = module.ToEntityReference();
            for (var n = 1; n <= 2; n++)
            {
                var v = new Entity("pdw_featureversion", Guid.NewGuid()) { ["pdw_featureid"] = f.ToEntityReference(), ["pdw_number"] = n, ["pdw_isavailable"] = true };
                _store.Rows.Add(v);
                if (n == 1) f["pdw_activeversionid"] = v.ToEntityReference();
            }
            return f;
        }

        private void Require(Entity feature, Entity required, int version) => _store.Rows.Add(new Entity("pdw_featuredependency", Guid.NewGuid())
        {
            ["pdw_featureid"] = feature.ToEntityReference(), ["pdw_requiredfeatureid"] = required.ToEntityReference(), ["pdw_minimumversion"] = version
        });

        private Entity Row(string key) => _store.Rows.Single(r => r.GetAttributeValue<string>("pdw_key") == key);

        /// <summary>"core+ core.base+2 sales- sales.quote-1": module or feature, on or off, version.</summary>
        private static FlagState State(string text)
        {
            var state = new FlagState { Schema = 1, Modules = new SortedDictionary<string, ModuleState>() };
            foreach (var item in text.Split(' '))
            {
                var at = item.IndexOfAny(new[] { '+', '-' });
                string key = item.Substring(0, at), version = item.Substring(at + 1);
                bool on = item[at] == '+';
                if (!key.Contains(".")) state.Modules[key] = new ModuleState { Enabled = on, Features = new SortedDictionary<string, FeatureState>() };
                else state.Modules[key.Split('.')[0]].Features[key] = new FeatureState { Enabled = on, Version = version == "" ? (int?)null : int.Parse(version) };
            }
            return state;
        }

        private static string Text(FlagState s) => string.Join(" ", s.Modules.Select(m => string.Join(" ",
            new[] { m.Key + (m.Value.Enabled == true ? "+" : "-") }.Concat(m.Value.Features.Select(f => f.Key + (f.Value.Enabled == true ? "+" : "-") + f.Value.Version)))));

        private string Now() => Text(FlagState.Read(new FlagGraph(_store)));

        /// <summary>Sends every change through the real rules, one after another, as the server would.</summary>
        private FlagPlan Apply(string text)
        {
            var plan = new FlagPlan(State(text), new FlagGraph(_store));
            Assert.Empty(plan.Errors);
            foreach (var change in plan.Changes)
            {
                var p = new FakeProvider { Store = _store };
                p.Context.MessageName = "Update";
                p.Context.InputParameters["Target"] = change.ToUpdate();
                new FlagRulesPlugin().Execute(p);
                _store.Update(change.ToUpdate());
            }
            return plan;
        }

        private const string AllOn = "core+ core.base+2 sales+ sales.print+1 sales.quote+1", AllOff = "core+ core.base-1 sales+ sales.print-1 sales.quote-1";

        [Theory]
        [InlineData(AllOn)]
        [InlineData("core- core.base-1 sales- sales.print-1 sales.quote-1")]
        [InlineData("core+ core.base+2 sales- sales.print+1 sales.quote+1")]
        [InlineData("core- core.base+2 sales+ sales.print-1 sales.quote-2")]
        public void Reaches_any_valid_state_from_any_other(string target)
        {
            foreach (var start in new[] { AllOff, AllOn, "core- core.base-2 sales- sales.print-2 sales.quote-2", AllOn })
            {
                Apply(start);
                Assert.Equal(start, Now());
                Apply(target);
                Assert.Equal(target, Now());
                Assert.True(new FlagPlan(State(target), new FlagGraph(_store)).IsSame);
            }
        }

        [Fact]
        public void Turning_on_starts_with_the_required_feature()
        {
            var plan = Apply(AllOn);
            Assert.Equal(new[] { "core.base", "sales.quote", "sales.print" }, plan.Changes.Select(c => FlagGraph.KeyOf(c.Row)));
            Assert.Equal("core.base: off v1 -> on v2", plan.Changes[0].Text);
        }

        [Fact]
        public void A_state_that_breaks_a_dependency_is_an_error()
        {
            var plan = new FlagPlan(State("core+ core.base+1 sales+ sales.print-1 sales.quote+1"), new FlagGraph(_store));
            Assert.Contains("'sales.quote' requires 'core.base' version 2", Assert.Single(plan.Errors));
        }

        [Fact]
        public void Unknown_modules_features_and_versions_are_errors()
        {
            var plan = new FlagPlan(State("core+ core.base+7 core.gone+1 hr+"), new FlagGraph(_store));
            Assert.Equal(3, plan.Errors.Count);
            Assert.Empty(plan.Changes);
        }

        [Fact]
        public void Rows_that_the_file_does_not_mention_are_reported_and_kept()
        {
            Apply(AllOn);
            var plan = Apply("sales+ sales.print-1");
            Assert.Equal(new[] { "module core", "sales.quote" }, plan.NotInFile);
            Assert.False(plan.IsSame);
            Assert.Equal("core+ core.base+2 sales+ sales.print-1 sales.quote+1", Now());
        }

        [Fact]
        public void Without_a_version_the_environment_keeps_its_own()
        {
            Apply("core+ core.base-2");
            Apply("core+ core.base-");
            Assert.Contains("core.base-2", Now());
        }

        [Fact]
        public void Retired_features_are_exported_only_while_they_are_on()
        {
            Row("core.base")["pdw_lifecycle"] = new OptionSetValue(721000002);
            Assert.DoesNotContain("core.base", Now());
            Row("core.base")["pdw_isenabled"] = true;
            Assert.Contains("core.base+1", Now());
        }

        [Fact]
        public void Mistakes_in_a_file_are_found_without_an_environment()
        {
            var state = State("core+ core.base+");
            state.Modules["core"].Features["sales.quote"] = new FeatureState();
            state.Modules["hr"] = new ModuleState();
            Assert.Equal(4, state.Validate().Count);
            Assert.NotEmpty(new FlagState { Schema = 2 }.Validate());
        }
    }
}
