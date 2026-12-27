using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace Pdw.FeatureFlags.Plugins
{
    /// <summary>
    /// Post-operation, asynchronous, Update of pdw_feature and pdw_module. Asynchronous on purpose:
    /// it runs outside the transaction of the change, so a flow that cannot be turned on neither
    /// blocks the flag nor undoes it.
    /// </summary>
    public sealed class ComponentSwitchPlugin : IPlugin
    {
        public void Execute(IServiceProvider provider)
        {
            var context = (IPluginExecutionContext)provider.GetService(typeof(IPluginExecutionContext));
            if (!(context.InputParameters["Target"] is Entity target)) return;
            var factory = (IOrganizationServiceFactory)provider.GetService(typeof(IOrganizationServiceFactory));
            var trace = (ITracingService)provider.GetService(typeof(ITracingService));
            new ComponentSwitch(factory.CreateOrganizationService, DateTime.UtcNow, text => trace?.Trace("{0}", text)).Run(target.Id);
        }
    }

    /// <summary>Turns the cloud flows and views that a manifest assigns to a feature on or off, to match its flag.</summary>
    public sealed class ComponentSwitch
    {
        private readonly Func<Guid?, IOrganizationService> _serviceFor;
        private readonly IOrganizationService _system;
        private readonly DateTime _now;
        private readonly Action<string> _trace;

        /// <param name="serviceFor">A service that acts as the given user, or as SYSTEM for null.</param>
        public ComponentSwitch(Func<Guid?, IOrganizationService> serviceFor, DateTime utcNow, Action<string> trace)
        {
            _serviceFor = serviceFor;
            _system = serviceFor(null);
            _now = utcNow;
            _trace = trace;
        }

        /// <param name="id">A feature, or a module to check all its features.</param>
        public void Run(Guid id)
        {
            // Reads the flags as they are now, not as they were when the job was queued, so late jobs do no harm.
            var graph = new FlagGraph(_system);
            foreach (var feature in graph.Features.Where(f => f.Id == id || FlagGraph.Ref(f, "pdw_moduleid") == id))
            {
                var components = ManifestComponent.Read(feature.GetAttributeValue<string>("pdw_components"));
                if (components.Count == 0) continue;
                var version = graph.EffectiveVersion(feature);
                var problems = components.Select(c => Set(c, c.IsOnFor(version))).Where(p => p != null).ToList();
                Report(feature, version, components.Count, problems);
            }
        }

        private void Report(Entity feature, int version, int total, List<string> problems)
        {
            var text = _now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC, " + (version == 0 ? "feature off" : "version " + version) + ": " +
                (problems.Count == 0 ? $"all {total} are as they should be." : $"{problems.Count} of {total} could not be set.\n" + string.Join("\n", problems));
            _trace(FlagGraph.KeyOf(feature) + ", " + text);
            _system.Update(new Entity(feature.LogicalName, feature.Id) { ["pdw_componentstatus"] = text.Length <= 2000 ? text : text.Substring(0, 2000) });
        }

        /// <summary>Returns the problem, or null when the component is in the right state.</summary>
        private string Set(ManifestComponent component, bool on)
        {
            var label = $"- {component.Type} '{component.Name ?? component.Id}' should be {(on ? "on" : "off")}: ";
            try
            {
                var problem = component.Type == ManifestComponent.Flow ? SetFlow(component.Key, on) : SetView(component.Key, on);
                return problem == null ? null : label + problem;
            }
            catch (Exception ex) // every failure ends up in the report, and the other components still get their turn
            {
                _trace(label + ex);
                return label + (ex.Message.Length <= 300 ? ex.Message : ex.Message.Substring(0, 300));
            }
        }

        private string SetView(Guid id, bool on)
        {
            var row = Find("savedquery", "savedqueryid", id, "statecode", "isdefault");
            if (row == null) return "it is not in this environment.";
            if (State(row) == (on ? 0 : 1)) return null;
            if (!on && row.GetAttributeValue<bool>("isdefault")) return "the default view of a table cannot be turned off.";
            _system.Update(WithState(row, on ? 0 : 1, on ? 1 : 2));
            return null;
        }

        private string SetFlow(Guid id, bool on)
        {
            const int cloudFlow = 5;
            var row = Find("workflow", "workflowid", id, "statecode", "category", "ownerid");
            if (row == null) return "it is not in this environment.";
            if (row.GetAttributeValue<OptionSetValue>("category")?.Value != cloudFlow) return "it is not a cloud flow.";
            // A suspended flow has state 2: it counts as neither on nor off.
            if (State(row) == (on ? 1 : 0)) return null;
            // Only a user with access to the flow's connections can turn it on. That is normally its owner, never SYSTEM.
            var owner = row.GetAttributeValue<EntityReference>("ownerid");
            var service = owner?.LogicalName == "systemuser" ? _serviceFor(owner.Id) : _system;
            service.Update(WithState(row, on ? 1 : 0, on ? 2 : 1));
            return null;
        }

        private static int? State(Entity row) => row.GetAttributeValue<OptionSetValue>("statecode")?.Value;

        private static Entity WithState(Entity row, int state, int status) => new Entity(row.LogicalName, row.Id)
        {
            ["statecode"] = new OptionSetValue(state),
            ["statuscode"] = new OptionSetValue(status)
        };

        private Entity Find(string table, string key, Guid id, params string[] columns)
        {
            var query = new QueryExpression(table) { ColumnSet = new ColumnSet(columns) };
            query.Criteria.AddCondition(key, ConditionOperator.Equal, id);
            return _system.RetrieveMultiple(query).Entities.FirstOrDefault();
        }
    }
}
