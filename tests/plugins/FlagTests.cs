using System;
using Microsoft.Xrm.Sdk;
using Pdw.FeatureFlags.Plugins;
using Xunit;

namespace Pdw.FeatureFlags.Tests
{
    public class ApiTests
    {
        private static Entity Row(bool module, bool feature, int? version, string key = "sales.quote")
        {
            var row = new Entity("pdw_feature") { ["pdw_key"] = key, ["pdw_isenabled"] = feature };
            row["m.pdw_isenabled"] = new AliasedValue("pdw_module", "pdw_isenabled", module);
            if (version != null) row["v.pdw_number"] = new AliasedValue("pdw_featureversion", "pdw_number", version.Value);
            return row;
        }

        private static FakeProvider RunGetFeature(string key, Func<EntityCollection> rows)
        {
            var p = new FakeProvider();
            p.Context.InputParameters["FeatureKey"] = key;
            p.Service.OnQuery = _ => rows();
            new GetFeaturePlugin().Execute(p);
            return p;
        }

        [Theory]
        [InlineData(true, true, 2, true, 2, "Enabled")]
        [InlineData(true, false, 2, false, 0, "FeatureDisabled")]
        [InlineData(false, true, 2, false, 0, "ModuleDisabled")]
        [InlineData(true, true, null, false, 0, "NoActiveVersion")]
        public void Evaluates_state(bool module, bool feature, int? version, bool on, int active, string reason)
        {
            var o = RunGetFeature("sales.quote", () => new EntityCollection(new[] { Row(module, feature, version) })).Context.OutputParameters;
            Assert.Equal(on, o["IsEnabled"]);
            Assert.Equal(active, o["ActiveVersion"]);
            Assert.Equal(reason, o["Reason"]);
        }

        [Theory]
        [InlineData("sales.typo")]
        [InlineData("")]
        [InlineData(null)]
        public void Unknown_key_is_off_and_traced(string key)
        {
            var p = RunGetFeature(key, () => new EntityCollection());
            Assert.Equal(false, p.Context.OutputParameters["IsEnabled"]);
            Assert.Equal("NotFound", p.Context.OutputParameters["Reason"]);
            Assert.Single(p.Traces);
        }

        [Fact]
        public void Read_failure_is_off_and_traced()
        {
            var p = RunGetFeature("sales.quote", () => throw new InvalidOperationException("boom"));
            Assert.Equal(0, p.Context.OutputParameters["ActiveVersion"]);
            Assert.Equal("Error", p.Context.OutputParameters["Reason"]);
            Assert.Contains("boom", Assert.Single(p.Traces));
        }

        [Fact]
        public void Reads_as_system_with_normalized_key()
        {
            var p = new FakeProvider();
            object asked = null;
            p.Context.InputParameters["FeatureKey"] = "  Sales.Quote ";
            p.Service.OnQuery = q => { asked = q.Criteria.Conditions[0].Values[0]; return new EntityCollection(); };
            new GetFeaturePlugin().Execute(p);
            Assert.Equal("sales.quote", asked);
            Assert.Null(Assert.Single(p.ServiceUsers));
        }

        [Fact]
        public void Module_api_returns_json()
        {
            var p = new FakeProvider();
            p.Context.InputParameters["ModuleKey"] = "sales";
            p.Service.OnQuery = _ => new EntityCollection(new[] { Row(true, true, 1, "sales.a"), Row(true, false, 1, "sales.b") });
            new GetFeaturesPlugin().Execute(p);
            Assert.Equal(
                "[{\"key\":\"sales.a\",\"isEnabled\":true,\"activeVersion\":1,\"reason\":\"Enabled\"}," +
                "{\"key\":\"sales.b\",\"isEnabled\":false,\"activeVersion\":0,\"reason\":\"FeatureDisabled\"}]",
                p.Context.OutputParameters["FeaturesJson"]);
        }
    }

    public class ClientTests : IDisposable
    {
        private DateTime _now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public ClientTests() { FeatureFlagClient.ClearCache(); FeatureFlagClient.UtcNow = () => _now; }
        public void Dispose() => FeatureFlagClient.UtcNow = () => DateTime.UtcNow;

        private static FakeProvider Provider(int version, string reason = "Enabled")
        {
            var p = new FakeProvider();
            p.Service.OnExecute = _ =>
            {
                var r = new OrganizationResponse();
                r.Results["ActiveVersion"] = version;
                r.Results["Reason"] = reason;
                return r;
            };
            return p;
        }

        [Fact]
        public void Caches_for_sixty_seconds()
        {
            var p = Provider(2);
            var client = new FeatureFlagClient(p);
            Assert.Equal(2, client.GetVersion("sales.quote"));
            _now = _now.AddSeconds(59);
            client.GetVersion("SALES.quote");
            Assert.Equal(1, p.Service.Executions);
            _now = _now.AddSeconds(2);
            client.GetVersion("sales.quote");
            Assert.Equal(2, p.Service.Executions);
        }

        [Fact]
        public void Does_not_cache_errors()
        {
            var p = Provider(0, "Error");
            var client = new FeatureFlagClient(p);
            Assert.False(client.IsEnabled("sales.quote"));
            Assert.False(client.IsEnabled("sales.quote"));
            Assert.Equal(2, p.Service.Executions);
        }

        [Fact]
        public void Bypass_and_other_organizations_skip_the_cache()
        {
            var a = Provider(1);
            new FeatureFlagClient(a).GetVersion("sales.quote");
            new FeatureFlagClient(a).GetVersion("sales.quote", bypassCache: true);
            Assert.Equal(2, a.Service.Executions);
            Assert.Equal(3, new FeatureFlagClient(Provider(3)).GetVersion("sales.quote"));
        }
    }
}
