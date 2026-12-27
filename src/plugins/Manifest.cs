using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace Pdw.FeatureFlags.Plugins
{
    [DataContract]
    public sealed class Manifest
    {
        [DataMember(Name = "schema")] public int Schema { get; set; }
        [DataMember(Name = "module")] public ManifestModule Module { get; set; }
        [DataMember(Name = "features")] public List<ManifestFeature> Features { get; set; }

        private const string Part = "[a-z0-9]+(-[a-z0-9]+)*";
        private static readonly Regex ModuleKey = new Regex("^" + Part + "$");
        private static readonly Regex FeatureKey = new Regex("^" + Part + @"\." + Part + "$");
        public static readonly string[] Lifecycles = { "development", "released", "retired" };

        public static Manifest Parse(string json)
        {
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json.TrimStart('\uFEFF'))))
                return (Manifest)new DataContractJsonSerializer(typeof(Manifest)).ReadObject(stream);
        }

        /// <summary>Checks everything that can be checked without reading Dataverse.</summary>
        public List<string> Validate(string expectedModuleKey)
        {
            var errors = new List<string>();
            if (Schema != 1) errors.Add($"Unsupported schema '{Schema}'; expected 1.");
            if (Module == null) { errors.Add("'module' is missing."); return errors; }
            if (!ModuleKey.IsMatch(Module.Key ?? "")) errors.Add($"Invalid module key '{Module.Key}'.");
            else if (Module.Key != expectedModuleKey) errors.Add($"Module key '{Module.Key}' does not match the file name '{expectedModuleKey}'.");
            CheckText(errors, "module name", Module.Name, true, 200);
            CheckText(errors, "module solution", Module.Solution, false, 200);
            if (Features == null) { errors.Add("'features' is missing."); return errors; }

            foreach (var duplicate in Features.Where(f => f != null).GroupBy(f => f.Key).Where(g => g.Count() > 1))
                errors.Add($"Feature '{duplicate.Key}' is listed more than once.");
            foreach (var feature in Features) Validate(feature, errors);
            foreach (var shared in Features.Where(f => f?.Components != null).SelectMany(f => f.Components)
                .Where(c => c != null && c.Key != Guid.Empty).GroupBy(c => c.Key).Where(g => g.Count() > 1))
                errors.Add($"Component '{shared.Key}' is listed more than once.");
            return errors;
        }

        private void Validate(ManifestFeature f, List<string> errors)
        {
            if (f == null) { errors.Add("A feature is empty."); return; }
            if (!FeatureKey.IsMatch(f.Key ?? "") || !f.Key.StartsWith(Module.Key + ".", StringComparison.Ordinal))
                errors.Add($"Invalid feature key '{f.Key}'; expected '{Module.Key}.<name>'.");
            var label = $"Feature '{f.Key}'";
            CheckText(errors, label + " name", f.Name, true, 180); // leaves room for " v<number>"
            CheckText(errors, label + " description", f.Description, false, 2000);
            CheckText(errors, label + " owner", f.Owner, false, 200);
            if (f.Lifecycle != null && !Lifecycles.Contains(f.Lifecycle))
                errors.Add($"{label} has an unknown lifecycle '{f.Lifecycle}'.");
            if (f.PlannedRemoval != null && f.RemovalDate == null)
                errors.Add($"{label} has an invalid plannedRemoval '{f.PlannedRemoval}'; expected yyyy-MM-dd.");

            var versions = f.Versions ?? new List<ManifestVersion>();
            if (versions.Count == 0) errors.Add($"{label} has no versions.");
            foreach (var v in versions)
            {
                if (v == null || v.Number < 1 || v.Number > 10000) errors.Add($"{label} has an invalid version number.");
                else CheckText(errors, $"{label} v{v.Number} description", v.Description, false, 2000);
            }
            foreach (var d in versions.Where(v => v != null).GroupBy(v => v.Number).Where(g => g.Count() > 1))
                errors.Add($"{label} lists version {d.Key} more than once.");
            if (f.Default == null) errors.Add($"{label} has no default.");
            else if (!versions.Any(v => v != null && v.Number == f.Default.Version))
                errors.Add($"{label} defaults to version {f.Default.Version}, which is not listed.");

            var requires = f.Requires ?? new List<ManifestDependency>();
            foreach (var r in requires)
            {
                if (r == null || !FeatureKey.IsMatch(r.Feature ?? "") || r.MinVersion < 1)
                    errors.Add($"{label} has an invalid dependency.");
            }
            foreach (var d in requires.Where(r => r != null).GroupBy(r => r.Feature).Where(g => g.Count() > 1))
                errors.Add($"{label} lists the dependency '{d.Key}' more than once.");

            foreach (var c in f.Components ?? new List<ManifestComponent>())
            {
                if (c == null) { errors.Add($"{label} has an empty component."); continue; }
                var what = $"{label} component '{c.Name ?? c.Id}'";
                CheckText(errors, what + " name", c.Name, false, 200);
                if (!ManifestComponent.Types.Contains(c.Type)) errors.Add($"{what} has an unknown type '{c.Type}'; expected {string.Join(" or ", ManifestComponent.Types)}.");
                if (c.Key == Guid.Empty) errors.Add($"{what} has an invalid id '{c.Id}'.");
                if (c.From < 0 || c.MaxVersion < c.From) errors.Add($"{what} has an invalid version range.");
                else if (c.From == 0 && c.MaxVersion == null) errors.Add($"{what} would always be on; set maxVersion or a minVersion above 0.");
            }
        }

        private static void CheckText(List<string> errors, string what, string value, bool required, int max)
        {
            if (required && string.IsNullOrWhiteSpace(value)) errors.Add($"{what} is missing.");
            else if (value != null && value.Length > max) errors.Add($"{what} is longer than {max} characters.");
        }
    }

    [DataContract]
    public sealed class ManifestModule
    {
        [DataMember(Name = "key")] public string Key { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "solution")] public string Solution { get; set; }
    }

    [DataContract]
    public sealed class ManifestFeature
    {
        [DataMember(Name = "key")] public string Key { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "description")] public string Description { get; set; }
        [DataMember(Name = "owner")] public string Owner { get; set; }
        [DataMember(Name = "lifecycle")] public string Lifecycle { get; set; }
        [DataMember(Name = "plannedRemoval")] public string PlannedRemoval { get; set; }
        [DataMember(Name = "default")] public ManifestDefault Default { get; set; }
        [DataMember(Name = "versions")] public List<ManifestVersion> Versions { get; set; }
        [DataMember(Name = "requires")] public List<ManifestDependency> Requires { get; set; }
        [DataMember(Name = "components")] public List<ManifestComponent> Components { get; set; }

        public DateTime? RemovalDate =>
            DateTime.TryParseExact(PlannedRemoval, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateTime?)null;
    }

    [DataContract]
    public sealed class ManifestDefault
    {
        [DataMember(Name = "enabled")] public bool Enabled { get; set; }
        [DataMember(Name = "version")] public int Version { get; set; }
    }

    [DataContract]
    public sealed class ManifestVersion
    {
        [DataMember(Name = "number")] public int Number { get; set; }
        [DataMember(Name = "description")] public string Description { get; set; }
    }

    /// <summary>A component that cannot check the flag itself, so the flag turns it on and off.</summary>
    [DataContract]
    public sealed class ManifestComponent
    {
        public const string Flow = "flow", View = "view";
        public static readonly string[] Types = { Flow, View };

        [DataMember(Name = "type", Order = 0)] public string Type { get; set; }
        [DataMember(Name = "id", Order = 1)] public string Id { get; set; }
        [DataMember(Name = "name", Order = 2, EmitDefaultValue = false)] public string Name { get; set; }
        /// <summary>The first version that uses it; 1 if missing. 0 means that it is also on while the feature is off.</summary>
        [DataMember(Name = "minVersion", Order = 3, EmitDefaultValue = false)] public int? MinVersion { get; set; }
        /// <summary>The last version that uses it; no limit if missing.</summary>
        [DataMember(Name = "maxVersion", Order = 4, EmitDefaultValue = false)] public int? MaxVersion { get; set; }

        public Guid Key => Guid.TryParse(Id, out var id) ? id : Guid.Empty;
        public int From => MinVersion ?? 1;

        /// <param name="version">The active version, or 0 when the feature is off.</param>
        public bool IsOnFor(int version) => version >= From && (MaxVersion == null || version <= MaxVersion);

        public static List<ManifestComponent> Read(string json)
        {
            if (string.IsNullOrEmpty(json)) return new List<ManifestComponent>();
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                return (List<ManifestComponent>)new DataContractJsonSerializer(typeof(List<ManifestComponent>)).ReadObject(stream);
        }

        /// <summary>The text stored on the feature, or null when it has no components.</summary>
        public static string Write(List<ManifestComponent> components)
        {
            if (components == null || components.Count == 0) return null;
            using (var stream = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(List<ManifestComponent>)).WriteObject(stream, components);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }
    }

    [DataContract]
    public sealed class ManifestDependency
    {
        [DataMember(Name = "feature")] public string Feature { get; set; }
        [DataMember(Name = "minVersion")] public int MinVersion { get; set; }
    }
}
