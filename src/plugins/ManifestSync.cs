using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using static Pdw.FeatureFlags.Plugins.FlagGraph;

namespace Pdw.FeatureFlags.Plugins
{
    [DataContract]
    public sealed class SyncResult
    {
        [DataMember(Name = "modules", Order = 0)] public List<ModuleResult> Modules { get; set; } = new List<ModuleResult>();
        [DataMember(Name = "warnings", Order = 1)] public List<string> Warnings { get; set; } = new List<string>();
        public bool Succeeded => Modules.All(m => m.Errors.Count == 0);
    }

    [DataContract]
    public sealed class ModuleResult
    {
        [DataMember(Name = "key", Order = 0)] public string Key { get; set; }
        /// <summary>Created, Updated, Unchanged or Invalid.</summary>
        [DataMember(Name = "status", Order = 1)] public string Status { get; set; }
        [DataMember(Name = "errors", Order = 2)] public List<string> Errors { get; set; } = new List<string>();
    }

    /// <summary>
    /// Turns manifest web resources into flag rows. Columns set by admins (pdw_isenabled and
    /// pdw_activeversionid) are written only when a row is created.
    /// </summary>
    public sealed class ManifestSync
    {
        // Change this prefix when the sync logic changes, so that every manifest is applied again.
        private const string HashPrefix = "2:";
        private const int LifecycleBase = 721000000;
        private const int Retired = LifecycleBase + 2;
        private static readonly Regex ResourceName = new Regex(@"^[a-z0-9]+_/featureflags/(?<module>[a-z0-9-]+)\.manifest\.js$", RegexOptions.IgnoreCase);

        private readonly IOrganizationService _service;
        private readonly DateTime _now;
        private readonly string _environmentId;
        private readonly bool _confirmEnvironment;
        private readonly SyncResult _result = new SyncResult();
        private FlagGraph _graph;

        /// <param name="environmentId">Where this runs. Compared with the one stored on each module to notice a copied environment.</param>
        /// <param name="confirmEnvironment">True when somebody has checked that the flags are right for this environment.</param>
        public ManifestSync(IOrganizationService service, DateTime utcNow, string environmentId = null, bool confirmEnvironment = false)
        {
            _environmentId = environmentId;
            _confirmEnvironment = confirmEnvironment;
            _service = service;
            _now = utcNow;
        }

        private sealed class Source
        {
            public ModuleResult Result;
            public Manifest Manifest;
            public string Hash;
            public bool Valid => Result.Errors.Count == 0;
        }

        public SyncResult Run(string moduleKey = null)
        {
            var only = FlagEvaluator.Normalize(moduleKey);
            var sources = ReadManifests(only);
            if (only.Length > 0 && sources.Count == 0)
            {
                var missing = new ModuleResult { Key = only, Errors = { "No manifest found for this module." } };
                _result.Modules.Add(missing);
                sources.Add(new Source { Result = missing });
            }

            _graph = new FlagGraph(_service);
            RejectCycles(sources);

            // Nothing has been written yet: a module with errors is left exactly as it was.
            var changed = new List<Source>();
            foreach (var source in sources)
            {
                var row = Find(_graph.Modules, source.Result.Key);
                if (!source.Valid) source.Result.Status = "Invalid";
                else if (row != null && row.GetAttributeValue<string>("pdw_manifesthash") == source.Hash) source.Result.Status = "Unchanged";
                else
                {
                    source.Result.Status = row == null ? "Created" : "Updated";
                    changed.Add(source);
                }
            }

            // All features first, so that dependencies can point to modules synced in the same run.
            var enableWhenMet = new List<Entity>();
            foreach (var source in changed) SyncFeatures(source, enableWhenMet);
            foreach (var source in changed)
            {
                var complete = SyncDependencies(source);
                // Without the hash, the next run applies the manifest again and retries missing dependencies.
                Apply(Find(_graph.Modules, source.Result.Key), new Entity { ["pdw_manifesthash"] = complete ? source.Hash : null, ["pdw_lastsyncedon"] = _now });
            }
            EnableDefaults(enableWhenMet);
            RequestComponentCheck(sources);
            CheckEnvironment(sources);
            AddWarnings(sources, only.Length == 0);
            return _result;
        }

        /// <summary>
        /// Importing a solution turns its views on again, whatever the flag says. So every run asks for a
        /// check, even if the manifest did not change. Writing this column starts ComponentSwitchPlugin.
        /// </summary>
        private void RequestComponentCheck(List<Source> sources)
        {
            foreach (var source in sources.Where(s => s.Valid && s.Manifest.Features.Any(f => f.Components?.Count > 0)))
                Apply(Find(_graph.Modules, source.Result.Key), new Entity { ["pdw_componentsrequestedon"] = _now });
        }

        /// <summary>
        /// Flags are rows, so copying an environment brings those of the source. The stored ID keeps the
        /// source's value until somebody confirms the flags; an ordinary sync only warns.
        /// </summary>
        private void CheckEnvironment(List<Source> sources)
        {
            if (string.IsNullOrEmpty(_environmentId)) return;
            foreach (var source in sources.Where(s => s.Valid))
            {
                var module = Find(_graph.Modules, source.Result.Key);
                var stored = module.GetAttributeValue<string>("pdw_environmentid");
                if (string.IsNullOrEmpty(stored) || _confirmEnvironment)
                    Apply(module, new Entity { ["pdw_environmentid"] = _environmentId });
                else if (!string.Equals(stored, _environmentId, StringComparison.OrdinalIgnoreCase))
                    _result.Warnings.Add($"The flags of '{source.Result.Key}' were copied from another environment. Check them, then confirm them.");
            }
        }

        private List<Source> ReadManifests(string only)
        {
            var query = new QueryExpression("webresource") { ColumnSet = new ColumnSet("name", "content") };
            query.Criteria.AddCondition("name", ConditionOperator.Like, "%/featureflags/%.manifest.js");
            var sources = new List<Source>();
            foreach (var group in FlagGraph.LoadAll(_service, query)
                .Select(e => new { Row = e, Match = ResourceName.Match(e.GetAttributeValue<string>("name") ?? "") })
                .Where(x => x.Match.Success)
                .GroupBy(x => x.Match.Groups["module"].Value.ToLowerInvariant())
                .Where(g => only.Length == 0 || g.Key == only)
                .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var source = new Source { Result = new ModuleResult { Key = group.Key } };
                _result.Modules.Add(source.Result);
                sources.Add(source);
                if (group.Count() > 1)
                {
                    source.Result.Errors.Add("Several manifests exist for this module: " +
                        string.Join(", ", group.Select(x => x.Row.GetAttributeValue<string>("name")).OrderBy(n => n, StringComparer.Ordinal)) + ".");
                    continue;
                }
                try
                {
                    var bytes = Convert.FromBase64String(group.Single().Row.GetAttributeValue<string>("content") ?? "");
                    source.Manifest = Manifest.Parse(Encoding.UTF8.GetString(bytes));
                    using (var sha = SHA256.Create()) source.Hash = HashPrefix + Convert.ToBase64String(sha.ComputeHash(bytes));
                }
                catch (Exception ex) when (ex is SerializationException || ex is FormatException)
                {
                    source.Result.Errors.Add("The manifest is not valid JSON: " + ex.Message);
                    continue;
                }
                if (source.Manifest == null) source.Result.Errors.Add("The manifest is empty.");
                else source.Result.Errors.AddRange(source.Manifest.Validate(group.Key));
            }
            return sources;
        }

        private void RejectCycles(List<Source> sources)
        {
            // Rejecting one module brings its stored dependencies back into play, so repeat until stable.
            bool rejected;
            do
            {
                rejected = false;
                var graph = new Dictionary<string, List<string>>();
                var keys = _graph.Features.ToDictionary(f => f.Id, f => f.GetAttributeValue<string>("pdw_key"));
                foreach (var group in _graph.Dependencies.GroupBy(d => Ref(d, "pdw_featureid")))
                    if (keys.TryGetValue(group.Key, out var key))
                        graph[key] = group.Where(d => keys.ContainsKey(Ref(d, "pdw_requiredfeatureid"))).Select(d => keys[Ref(d, "pdw_requiredfeatureid")]).ToList();
                foreach (var feature in sources.Where(s => s.Valid).SelectMany(s => s.Manifest.Features))
                    graph[feature.Key] = (feature.Requires ?? new List<ManifestDependency>()).Select(r => r.Feature).ToList();

                foreach (var source in sources.Where(s => s.Valid).ToList())
                {
                    var looped = source.Manifest.Features.Where(f => Reaches(graph, f.Key, f.Key)).Select(f => f.Key).ToList();
                    if (looped.Count == 0) continue;
                    source.Result.Errors.Add("Circular dependency involving " + string.Join(", ", looped) + ".");
                    rejected = true;
                }
            } while (rejected);
        }

        private static bool Reaches(Dictionary<string, List<string>> graph, string from, string to)
        {
            var seen = new HashSet<string>();
            var pending = new Stack<string>(new[] { from });
            while (pending.Count > 0)
            {
                if (!graph.TryGetValue(pending.Pop(), out var next)) continue;
                foreach (var key in next)
                {
                    if (key == to) return true;
                    if (seen.Add(key)) pending.Push(key);
                }
            }
            return false;
        }

        private void SyncFeatures(Source source, List<Entity> enableWhenMet)
        {
            var m = source.Manifest;
            var shipped = new Entity("pdw_module") { ["pdw_name"] = m.Module.Name, ["pdw_solutionname"] = m.Module.Solution };
            var module = Find(_graph.Modules, m.Module.Key);
            if (module == null)
            {
                shipped["pdw_key"] = m.Module.Key;
                shipped["pdw_isenabled"] = true;
                module = Create(_graph.Modules, shipped);
            }
            else Apply(module, shipped);

            foreach (var f in m.Features)
            {
                var values = new Entity("pdw_feature")
                {
                    ["pdw_moduleid"] = module.ToEntityReference(),
                    ["pdw_name"] = f.Name,
                    ["pdw_description"] = f.Description,
                    ["pdw_ownername"] = f.Owner,
                    ["pdw_lifecycle"] = new OptionSetValue(LifecycleBase + Array.IndexOf(Manifest.Lifecycles, f.Lifecycle ?? "development")),
                    ["pdw_plannedremovaldate"] = f.RemovalDate,
                    ["pdw_defaultenabled"] = f.Default.Enabled,
                    ["pdw_defaultversion"] = f.Default.Version,
                    ["pdw_components"] = ManifestComponent.Write(f.Components)
                };
                if (values["pdw_components"] == null) values["pdw_componentstatus"] = null;
                var feature = Find(_graph.Features, f.Key);
                var isNew = feature == null;
                if (isNew)
                {
                    values["pdw_key"] = f.Key;
                    values["pdw_isenabled"] = false;
                    feature = Create(_graph.Features, values);
                }
                else Apply(feature, values);

                SyncVersions(feature, f);
                if (!isNew) continue;
                Apply(feature, new Entity { ["pdw_activeversionid"] = _graph.VersionsOf(feature).Single(v => Number(v) == f.Default.Version).ToEntityReference() });
                if (f.Default.Enabled) enableWhenMet.Add(feature);
            }

            var listed = new HashSet<string>(m.Features.Select(f => f.Key));
            foreach (var gone in _graph.Features.Where(f => Ref(f, "pdw_moduleid") == module.Id && !listed.Contains(f.GetAttributeValue<string>("pdw_key"))))
                // Its components stay as they are: nothing says any more what they should be.
                Apply(gone, new Entity { ["pdw_lifecycle"] = new OptionSetValue(Retired), ["pdw_components"] = null, ["pdw_componentstatus"] = null });
        }

        private void SyncVersions(Entity feature, ManifestFeature f)
        {
            foreach (var v in f.Versions)
            {
                var values = new Entity("pdw_featureversion")
                {
                    ["pdw_name"] = $"{f.Name} v{v.Number}",
                    ["pdw_description"] = v.Description,
                    ["pdw_isavailable"] = true
                };
                var row = _graph.VersionsOf(feature).FirstOrDefault(x => Number(x) == v.Number);
                if (row != null) { Apply(row, values); continue; }
                values["pdw_featureid"] = feature.ToEntityReference();
                values["pdw_number"] = v.Number;
                Create(_graph.Versions, values);
            }
            foreach (var gone in _graph.VersionsOf(feature).Where(x => f.Versions.All(v => v.Number != Number(x))).ToList())
                Apply(gone, new Entity { ["pdw_isavailable"] = false });
        }

        /// <summary>Returns false when a required feature is not installed yet.</summary>
        private bool SyncDependencies(Source source)
        {
            var complete = true;
            var module = Find(_graph.Modules, source.Result.Key);
            foreach (var feature in _graph.Features.Where(f => Ref(f, "pdw_moduleid") == module.Id))
            {
                var key = feature.GetAttributeValue<string>("pdw_key");
                var requires = source.Manifest.Features.FirstOrDefault(f => f.Key == key)?.Requires ?? new List<ManifestDependency>();
                var existing = _graph.DependenciesOf(feature).ToList();
                var kept = new HashSet<Guid>();
                foreach (var r in requires)
                {
                    var required = Find(_graph.Features, r.Feature);
                    if (required == null)
                    {
                        complete = false;
                        _result.Warnings.Add($"'{key}' requires '{r.Feature}', which is not installed.");
                        continue;
                    }
                    kept.Add(required.Id);
                    var row = existing.FirstOrDefault(d => Ref(d, "pdw_requiredfeatureid") == required.Id);
                    if (row != null) Apply(row, new Entity { ["pdw_minimumversion"] = r.MinVersion });
                    else Create(_graph.Dependencies, new Entity("pdw_featuredependency")
                    {
                        ["pdw_name"] = Truncate($"{key} > {r.Feature}", 200),
                        ["pdw_featureid"] = feature.ToEntityReference(),
                        ["pdw_requiredfeatureid"] = required.ToEntityReference(),
                        ["pdw_minimumversion"] = r.MinVersion
                    });
                }
                foreach (var gone in existing.Where(d => !kept.Contains(Ref(d, "pdw_requiredfeatureid"))))
                {
                    _service.Delete(gone.LogicalName, gone.Id);
                    _graph.Dependencies.Remove(gone);
                }
                if (requires.Any(r => Find(_graph.Features, r.Feature) == null)) _incomplete.Add(feature.Id);
            }
            return complete;
        }
        private readonly HashSet<Guid> _incomplete = new HashSet<Guid>();

        /// <summary>Turns on new features that default to on, in dependency order.</summary>
        private void EnableDefaults(List<Entity> waiting)
        {
            List<Entity> ready;
            do
            {
                ready = waiting.Where(f => !_incomplete.Contains(f.Id) && !_graph.Unmet(f).Any()).ToList();
                foreach (var feature in ready)
                {
                    Apply(feature, new Entity { ["pdw_isenabled"] = true });
                    waiting.Remove(feature);
                }
            } while (ready.Count > 0);
            foreach (var feature in waiting)
                _result.Warnings.Add($"'{feature.GetAttributeValue<string>("pdw_key")}' defaults to on but was created off because its dependencies are not met.");
        }

        private void AddWarnings(List<Source> sources, bool all)
        {
            var synced = new HashSet<string>(sources.Select(s => s.Result.Key));
            foreach (var shared in _graph.Features
                .SelectMany(f => ManifestComponent.Read(f.GetAttributeValue<string>("pdw_components")).Select(c => new { c.Key, Feature = FlagGraph.KeyOf(f) }))
                .GroupBy(x => x.Key).Where(g => g.Count() > 1))
                _result.Warnings.Add($"Component '{shared.Key}' is controlled by several features: {string.Join(", ", shared.Select(x => x.Feature))}.");
            foreach (var module in _graph.Modules)
            {
                var moduleKey = module.GetAttributeValue<string>("pdw_key");
                if (!synced.Contains(moduleKey))
                {
                    if (all) _result.Warnings.Add($"Module '{moduleKey}' has no manifest.");
                    continue;
                }
                foreach (var feature in _graph.Features.Where(f => Ref(f, "pdw_moduleid") == module.Id && f.GetAttributeValue<bool>("pdw_isenabled")))
                {
                    var key = feature.GetAttributeValue<string>("pdw_key");
                    var active = _graph.ActiveVersion(feature);
                    if (active != null && !active.GetAttributeValue<bool>("pdw_isavailable"))
                        _result.Warnings.Add($"'{key}' is on with version {Number(active)}, which is no longer available.");
                    if (feature.GetAttributeValue<OptionSetValue>("pdw_lifecycle")?.Value == Retired)
                        _result.Warnings.Add($"'{key}' is retired but still on.");
                    foreach (var unmet in _graph.Unmet(feature))
                        _result.Warnings.Add($"'{key}' is on but requires {unmet}.");
                }
            }
        }

        private static Entity Find(List<Entity> rows, string key) => rows.FirstOrDefault(r => r.GetAttributeValue<string>("pdw_key") == key);
        private static string Truncate(string text, int max) => text.Length <= max ? text : text.Substring(0, max);

        private Entity Create(List<Entity> rows, Entity row)
        {
            row.Id = _service.Create(row);
            rows.Add(row);
            return row;
        }

        /// <summary>Writes only the columns that differ.</summary>
        private void Apply(Entity existing, Entity values)
        {
            var update = new Entity(existing.LogicalName, existing.Id);
            foreach (var pair in values.Attributes)
            {
                existing.Attributes.TryGetValue(pair.Key, out var current);
                if (Same(current, pair.Value)) continue;
                update[pair.Key] = pair.Value;
                existing[pair.Key] = pair.Value;
            }
            if (update.Attributes.Count > 0) _service.Update(update);
        }

        // Dataverse stores empty text as null.
        internal static bool Same(object a, object b) => Equals(a as string == "" ? null : a, b as string == "" ? null : b);
    }
}
