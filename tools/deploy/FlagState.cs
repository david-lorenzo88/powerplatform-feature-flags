using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Pdw.FeatureFlags.Plugins;
using static Pdw.FeatureFlags.Plugins.FlagGraph;

namespace Pdw.FeatureFlags.State
{
    /// <summary>The settings that belong to one environment. This is the content of a flags file.</summary>
    public sealed class FlagState
    {
        public int Schema { get; set; }
        public SortedDictionary<string, ModuleState> Modules { get; set; }

        private const int Retired = 721000002;

        /// <summary>Everything set in the environment. Retired features are left out unless they are still on.</summary>
        public static FlagState Read(FlagGraph graph)
        {
            var state = new FlagState { Schema = 1, Modules = new SortedDictionary<string, ModuleState>(StringComparer.Ordinal) };
            foreach (var module in graph.Modules)
            {
                var features = new SortedDictionary<string, FeatureState>(StringComparer.Ordinal);
                foreach (var f in graph.Features.Where(f => Ref(f, "pdw_moduleid") == module.Id && (IsOn(f) || f.GetAttributeValue<OptionSetValue>("pdw_lifecycle")?.Value != Retired)))
                {
                    var active = graph.ActiveVersion(f);
                    features[KeyOf(f)] = new FeatureState { Enabled = IsOn(f), Version = active == null ? (int?)null : Number(active) };
                }
                state.Modules[KeyOf(module)] = new ModuleState { Enabled = IsOn(module), Features = features };
            }
            return state;
        }

        /// <summary>Mistakes that can be found without an environment.</summary>
        public List<string> Validate()
        {
            var errors = new List<string>();
            if (Schema != 1) errors.Add($"Unsupported schema '{Schema}'; expected 1.");
            if (Modules == null) { errors.Add("'modules' is missing."); return errors; }
            foreach (var m in Modules)
            {
                if (m.Value?.Enabled == null) errors.Add($"Module '{m.Key}' needs 'enabled'.");
                foreach (var f in m.Value?.Features ?? new SortedDictionary<string, FeatureState>())
                {
                    if (!f.Key.StartsWith(m.Key + ".", StringComparison.Ordinal)) errors.Add($"Feature '{f.Key}' does not belong to module '{m.Key}'.");
                    if (f.Value?.Enabled == null) errors.Add($"Feature '{f.Key}' needs 'enabled'.");
                    else if (f.Value.Enabled == true && f.Value.Version == null) errors.Add($"Feature '{f.Key}' is on, so it needs 'version'.");
                }
            }
            return errors;
        }
    }

    public sealed class ModuleState
    {
        public bool? Enabled { get; set; }
        public SortedDictionary<string, FeatureState> Features { get; set; }
    }

    public sealed class FeatureState
    {
        public bool? Enabled { get; set; }
        /// <summary>Leave out to keep the environment's version. Required when the feature is on.</summary>
        public int? Version { get; set; }
    }

    /// <summary>One row to update, and how to describe it.</summary>
    public sealed class FlagChange
    {
        public Entity Row;
        public string Text;
        internal KeyValuePair<string, object>[] Pairs;

        public Entity ToUpdate()
        {
            var update = new Entity(Row.LogicalName, Row.Id);
            foreach (var p in Pairs) update[p.Key] = p.Value;
            return update;
        }
    }

    /// <summary>
    /// The way from an environment's settings to those of a file. Changes are ordered so that each one passes
    /// the admin rules, which are the same code that the server runs. With errors, nothing should be written.
    /// </summary>
    public sealed class FlagPlan
    {
        public readonly List<FlagChange> Changes = new List<FlagChange>();
        public readonly List<string> Errors = new List<string>();
        /// <summary>Set in the environment but absent from the file. They are left as they are.</summary>
        public readonly List<string> NotInFile = new List<string>();

        public bool IsSame => Changes.Count + Errors.Count + NotInFile.Count == 0;

        /// <summary>Changes the rows in `graph` as it goes, so load a new one for each plan.</summary>
        public FlagPlan(FlagState wanted, FlagGraph graph)
        {
            Errors.AddRange(wanted.Validate());
            if (Errors.Count > 0) return;
            var present = FlagState.Read(graph);
            var waiting = new List<FlagChange>();
            foreach (var m in wanted.Modules)
            {
                var module = graph.Modules.FirstOrDefault(x => KeyOf(x) == m.Key);
                if (module == null) { Errors.Add($"Module '{m.Key}' is not in this environment. Import its solution and run the sync first."); continue; }
                if (IsOn(module) != m.Value.Enabled)
                    waiting.Add(new FlagChange { Row = module, Text = $"module {m.Key}: {OnOff(IsOn(module))} -> {OnOff(m.Value.Enabled == true)}", Pairs = new[] { Pair("pdw_isenabled", m.Value.Enabled == true) } });
                foreach (var f in m.Value.Features ?? new SortedDictionary<string, FeatureState>()) AddFeature(graph, f.Key, f.Value, waiting);
            }
            foreach (var m in present.Modules)
            {
                if (!wanted.Modules.TryGetValue(m.Key, out var listed)) { NotInFile.Add($"module {m.Key}"); continue; }
                NotInFile.AddRange(m.Value.Features.Keys.Where(k => listed.Features == null || !listed.Features.ContainsKey(k)));
            }
            if (Errors.Count == 0) Order(graph, waiting);
        }

        private void AddFeature(FlagGraph graph, string key, FeatureState wanted, List<FlagChange> waiting)
        {
            var feature = graph.Features.FirstOrDefault(x => KeyOf(x) == key);
            if (feature == null) { Errors.Add($"Feature '{key}' is not in this environment. Import its solution and run the sync first."); return; }
            var active = graph.ActiveVersion(feature);
            var from = active == null ? 0 : Number(active);
            var pairs = new List<KeyValuePair<string, object>>();
            if (IsOn(feature) != wanted.Enabled) pairs.Add(Pair("pdw_isenabled", wanted.Enabled == true));
            if (wanted.Version != null && wanted.Version != from)
            {
                var version = graph.VersionsOf(feature).FirstOrDefault(v => Number(v) == wanted.Version);
                if (version == null) { Errors.Add($"Feature '{key}' has no version {wanted.Version} in this environment."); return; }
                pairs.Add(Pair("pdw_activeversionid", version.ToEntityReference()));
            }
            if (pairs.Count > 0)
                waiting.Add(new FlagChange { Row = feature, Text = $"{key}: {OnOff(IsOn(feature))} v{from} -> {OnOff(wanted.Enabled == true)} v{wanted.Version ?? from}", Pairs = pairs.ToArray() });
        }

        /// <summary>Takes any change that adds no problem, and repeats, because each one can make room for others.</summary>
        private void Order(FlagGraph graph, List<FlagChange> waiting)
        {
            var blocked = new List<string>();
            bool moved;
            do
            {
                moved = false;
                blocked.Clear();
                foreach (var change in waiting.ToList())
                {
                    var before = new HashSet<string>(graph.ProblemsInEffect(change.Row));
                    var old = change.Pairs.Select(p => Pair(p.Key, change.Row.GetAttributeValue<object>(p.Key))).ToList();
                    foreach (var p in change.Pairs) change.Row[p.Key] = p.Value;
                    var added = graph.ProblemsInEffect(change.Row).Where(p => !before.Contains(p)).ToList();
                    if (added.Count > 0)
                    {
                        foreach (var p in old) change.Row[p.Key] = p.Value;
                        blocked.Add($"{change.Text}: {string.Join(" ", added)}");
                        continue;
                    }
                    waiting.Remove(change);
                    Changes.Add(change);
                    moved = true;
                }
            } while (moved && waiting.Count > 0);
            if (waiting.Count > 0) Errors.AddRange(blocked);
        }

        private static KeyValuePair<string, object> Pair(string column, object value) => new KeyValuePair<string, object>(column, value);
        private static string OnOff(bool on) => on ? "on" : "off";
    }
}
