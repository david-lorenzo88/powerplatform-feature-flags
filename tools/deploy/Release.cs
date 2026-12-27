using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;

/// <summary>Moves the solutions to other environments: export from development, managed import, and checks after it.</summary>
static class Release
{
    static readonly string[] Names = { "PdwFeatureFlags", "PdwFeatureFlagsSample" }; // import order

    static Entity Solution(ServiceClient c, string name)
    {
        var q = new QueryExpression("solution") { ColumnSet = new("uniquename", "version", "ismanaged") };
        q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, name);
        return c.RetrieveMultiple(q).Entities.FirstOrDefault();
    }

    /// <summary>Writes managed and unmanaged zip files to out/ and unpacks the unmanaged ones to src/solution/.</summary>
    public static int Export(ServiceClient c, string root, string version)
    {
        if (version != null && !(Version.TryParse(version, out var v) && v.Revision >= 0)) { Console.Error.WriteLine("The version needs four numbers, for example 0.2.0.0."); return 2; }
        var folder = Path.Combine(root, "out");
        Directory.CreateDirectory(folder);
        foreach (var name in Names)
        {
            var solution = Solution(c, name) ?? throw new InvalidOperationException($"Solution {name} is not here.");
            if (solution.GetAttributeValue<bool>("ismanaged")) { Console.Error.WriteLine($"{name} is managed here. Export from the development environment."); return 1; }
            if (version != null) c.Update(new Entity("solution", solution.Id) { ["version"] = version });
            foreach (var managed in new[] { false, true })
            {
                var file = ((ExportSolutionResponse)c.Execute(new ExportSolutionRequest { SolutionName = name, Managed = managed })).ExportSolutionFile;
                var path = Path.Combine(folder, name + (managed ? "_managed" : "") + ".zip");
                File.WriteAllBytes(path, file);
                Console.WriteLine($"  {Path.GetRelativePath(root, path)} {file.Length / 1024} KB, version {version ?? solution["version"]}");
            }
            if (!Unpack(root, name)) return 1;
        }
        return 0;
    }

    static bool Unpack(string root, string name)
    {
        // pac is a .cmd file in some installations, which only a shell can start.
        var arguments = $"solution unpack --zipfile \"out/{name}.zip\" --folder \"src/solution/{name}\" --packagetype Unmanaged --allowDelete true --allowWrite true --clobber true";
        var start = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe", $"/d /c pac {arguments}") : new ProcessStartInfo("pac", arguments);
        start.WorkingDirectory = root;
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        try
        {
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode == 0) { Console.WriteLine($"  src/solution/{name} updated"); return true; }
            Console.Error.WriteLine($"The zip files are ready, but pac could not unpack {name}: {output}{error.Result}");
        }
        catch (System.ComponentModel.Win32Exception) { Console.Error.WriteLine("The zip files are ready, but the Power Platform CLI (pac) was not found, so src/solution was not updated."); }
        return false;
    }

    /// <summary>Imports the managed zip files from out/. An installed version is upgraded, which also removes components that are gone.</summary>
    public static int Import(ServiceClient c, string root)
    {
        var packages = Names.Select(n => Path.Combine(root, "out", n + "_managed.zip")).Select(p => (Path: p, Info: Read(p))).ToList();
        // Check everything before changing anything.
        foreach (var (path, info) in packages)
        {
            if (!info.Managed) { Console.Error.WriteLine($"{path} is not a managed solution."); return 1; }
            var installed = Solution(c, info.Name);
            if (installed != null && !installed.GetAttributeValue<bool>("ismanaged"))
            {
                Console.Error.WriteLine($"{info.Name} is unmanaged here, so this is a development environment. Nothing was imported.");
                return 1;
            }
        }
        foreach (var (path, info) in packages)
        {
            var installed = Solution(c, info.Name);
            var current = installed == null ? null : Version.Parse((string)installed["version"]);
            if (current != null && current >= info.Version) { Console.WriteLine($"  {info.Name} {current} is already installed; {info.Version} skipped"); continue; }
            Console.WriteLine($"> {info.Name} {current?.ToString() ?? "(new)"} -> {info.Version}");
            var watch = Stopwatch.StartNew();
            var file = File.ReadAllBytes(path);
            var job = Guid.NewGuid();
            // PublishWorkflows also enables plug-in steps. Without it they stay off and their code silently never runs.
            var operation = current == null
                ? ((ImportSolutionAsyncResponse)c.Execute(new ImportSolutionAsyncRequest { CustomizationFile = file, PublishWorkflows = true, OverwriteUnmanagedCustomizations = false, ImportJobId = job })).AsyncOperationId
                : ((StageAndUpgradeAsyncResponse)c.Execute(new StageAndUpgradeAsyncRequest { CustomizationFile = file, PublishWorkflows = true, OverwriteUnmanagedCustomizations = false, ImportJobId = job })).AsyncOperationId;
            if (!Wait(c, operation)) return 1;
            Console.WriteLine($"  done in {watch.Elapsed.TotalSeconds:0}s");
        }
        return 0;
    }

    static (string Name, Version Version, bool Managed) Read(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Run export first.", path);
        using var zip = ZipFile.OpenRead(path);
        using var stream = zip.GetEntry("solution.xml")!.Open();
        var manifest = XDocument.Load(stream).Root!.Element("SolutionManifest")!;
        return ((string)manifest.Element("UniqueName"), Version.Parse((string)manifest.Element("Version")), (string)manifest.Element("Managed") == "1");
    }

    static bool Wait(ServiceClient c, Guid operation)
    {
        for (var watch = Stopwatch.StartNew(); watch.Elapsed < TimeSpan.FromMinutes(40); Thread.Sleep(5000))
        {
            var row = c.Retrieve("asyncoperation", operation, new ColumnSet("statecode", "statuscode", "friendlymessage", "message"));
            if (row.GetAttributeValue<OptionSetValue>("statecode")?.Value != 3) continue; // 3 = completed
            if (row.GetAttributeValue<OptionSetValue>("statuscode")?.Value == 30) return true;
            Console.Error.WriteLine("Import failed: " + (row.GetAttributeValue<string>("friendlymessage") ?? row.GetAttributeValue<string>("message")));
            return false;
        }
        Console.Error.WriteLine("The import is still running after 40 minutes. Check it in the solution history.");
        return false;
    }

    /// <summary>Everything a target environment should pass after an import and a sync.</summary>
    public static int Verify(ServiceClient c)
    {
        var failed = 0;
        void Check(string name, bool ok, object detail = null)
        {
            if (!ok) failed++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}{(ok || detail == null ? "" : ": " + detail)}");
        }
        foreach (var name in Names) Check($"{name} is installed as managed", Solution(c, name)?.GetAttributeValue<bool>("ismanaged") == true);
        var steps = new QueryExpression("sdkmessageprocessingstep") { ColumnSet = new("name", "statecode") };
        steps.Criteria.AddCondition("name", ConditionOperator.BeginsWith, "PDW ");
        var found = c.RetrieveMultiple(steps).Entities;
        var off = found.Where(s => s.GetAttributeValue<OptionSetValue>("statecode").Value != 0).Select(s => (string)s["name"]).ToArray();
        Check("all 11 plug-in steps are installed and enabled", found.Count == 11 && off.Length == 0, $"{found.Count} found, disabled: {string.Join(", ", off)}");
        if (failed > 0) return 1;

        var results = new List<(string Name, int Code)>();
        void Run(string name, Func<int> check) { Console.WriteLine($"== {name}"); results.Add((name, check())); }
        Run("flags", () => new Verifier(c).Run());
        Run("sync", () => new SyncVerifier(c).Run());
        Run("rules", () => new SyncVerifier(c).RunRules());
        Run("state", () => new SyncVerifier(c).RunState());
        Run("components", () => new SyncVerifier(c).RunComponents(null));
        Run("app", () => new SyncVerifier(c).RunApp());
        Console.WriteLine("== summary");
        foreach (var r in results) Console.WriteLine($"{(r.Code == 0 ? "PASS" : "FAIL")} {r.Name}");
        return results.All(r => r.Code == 0) ? 0 : 1;
    }
}
