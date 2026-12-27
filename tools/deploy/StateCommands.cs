using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Pdw.FeatureFlags.Plugins;
using Pdw.FeatureFlags.State;

/// <summary>Keeps each environment's flags in a file, so that they can be reviewed, compared and restored.</summary>
static class StateCommands
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow // a misspelled property must not be ignored
    };

    internal static string Serialize(FlagState state) => JsonSerializer.Serialize(state, Json) + "\n";
    internal static FlagState Parse(string json) => JsonSerializer.Deserialize<FlagState>(json, Json) ?? throw new JsonException("The file is empty.");

    static FlagState Load(string path)
    {
        try
        {
            var state = Parse(File.ReadAllText(path));
            var errors = state.Validate();
            foreach (var e in errors) Console.Error.WriteLine("  " + e);
            if (errors.Count == 0) return state;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { Console.Error.WriteLine("  " + ex.Message); }
        Console.Error.WriteLine($"{path} is not a valid flags file.");
        return null;
    }

    public static int CheckFile(string path)
    {
        if (Load(path) == null) return 1;
        Console.WriteLine($"{path} is valid");
        return 0;
    }

    public static int Export(ServiceClient c, string path)
    {
        var state = FlagState.Read(new FlagGraph(c));
        File.WriteAllText(path, Serialize(state));
        Console.WriteLine($"{path}: {state.Modules.Count} modules, {state.Modules.Sum(m => m.Value.Features.Count)} features");
        WarnIfCopied(c);
        return 0;
    }

    /// <summary>Exit code 0 when the environment matches the file.</summary>
    public static int Diff(ServiceClient c, string path)
    {
        var wanted = Load(path);
        if (wanted == null) return 2;
        var plan = new FlagPlan(wanted, new FlagGraph(c));
        Print(plan);
        WarnIfCopied(c);
        Console.WriteLine(plan.IsSame ? "Same flags" : "The flags differ");
        return plan.IsSame ? 0 : 1;
    }

    /// <summary>All or nothing: the changes run in one transaction.</summary>
    public static int Apply(ServiceClient c, string path)
    {
        var wanted = Load(path);
        if (wanted == null) return 2;
        var plan = new FlagPlan(wanted, new FlagGraph(c));
        Print(plan);
        if (plan.Errors.Count > 0) { Console.Error.WriteLine("Nothing was changed."); return 1; }
        Write(c, plan);
        Console.WriteLine(plan.Changes.Count == 0 ? "Nothing to change" : $"{plan.Changes.Count} changes applied");

        // The file says what is right here, so modules that it covers completely need no further check.
        var copied = Copied(c);
        var ok = true;
        foreach (var key in copied.Where(k => wanted.Modules.ContainsKey(k)))
        {
            if (plan.NotInFile.Any(f => f.StartsWith(key + "."))) continue;
            var sync = SyncTool.Call(c, key, confirmEnvironment: true);
            Console.WriteLine(sync.Ok ? $"The flags of {key} are confirmed for this environment" : $"{key} could not be confirmed: {sync.Json}");
            ok &= sync.Ok;
        }
        WarnIfCopied(c);
        return ok ? 0 : 1;
    }

    internal static void Write(ServiceClient c, FlagPlan plan)
    {
        if (plan.Changes.Count == 0) return;
        var requests = new OrganizationRequestCollection();
        requests.AddRange(plan.Changes.Select(x => new UpdateRequest { Target = x.ToUpdate() }));
        c.Execute(new ExecuteTransactionRequest { Requests = requests, ReturnResponses = false });
    }

    static void Print(FlagPlan plan)
    {
        foreach (var x in plan.Changes) Console.WriteLine("  " + x.Text);
        foreach (var x in plan.NotInFile) Console.WriteLine($"  {x}: not in the file, left as it is");
        foreach (var x in plan.Errors) Console.Error.WriteLine("  ERROR " + x);
    }

    internal static string EnvironmentId(ServiceClient c) =>
        Convert.ToString(((RetrieveCurrentOrganizationResponse)c.Execute(new RetrieveCurrentOrganizationRequest())).Detail.EnvironmentId);

    /// <summary>Modules whose flags came with a copy of another environment.</summary>
    static List<string> Copied(ServiceClient c)
    {
        var here = EnvironmentId(c);
        return new FlagGraph(c).Modules
            .Where(m => m.GetAttributeValue<string>("pdw_environmentid") is { Length: > 0 } stored && !stored.Equals(here, StringComparison.OrdinalIgnoreCase))
            .Select(FlagGraph.KeyOf).ToList();
    }

    static void WarnIfCopied(ServiceClient c)
    {
        var copied = Copied(c);
        if (copied.Count > 0) Console.WriteLine($"WARNING The flags of {string.Join(", ", copied)} were copied from another environment and are not confirmed yet.");
    }
}

sealed partial class SyncVerifier
{
    public int RunState() => WithTestModule(StateChecks);

    void StateChecks()
    {
        Ship(F("a", Off1, "1", $",\"requires\":[{{\"feature\":\"{Module}.b\",\"minVersion\":2}}]") + "," + F("b", Off1, "1,2"));
        var sync = SyncTool.Call(c, Module);
        Check("test module created", sync.Ok, sync.Json);
        string Stored() => Rows("pdw_module", "pdw_key", Module).Single().GetAttributeValue<string>("pdw_environmentid");
        var here = StateCommands.EnvironmentId(c);
        Check("the sync stores the environment", here.Length > 0 && Stored() == here, $"stored '{Stored()}', here '{here}'");

        // Only the test module: the environment's own flags must not change.
        FlagState Wanted(bool module, bool a, bool b, int version) => StateCommands.Parse(
            $"{{\"schema\":1,\"modules\":{{\"{Module}\":{{\"enabled\":{(module ? "true" : "false")},\"features\":{{" +
            $"\"{Module}.a\":{{\"enabled\":{(a ? "true" : "false")},\"version\":1}},\"{Module}.b\":{{\"enabled\":{(b ? "true" : "false")},\"version\":{version}}}}}}}}}}}");
        void Moves(string name, FlagState wanted, int changes)
        {
            var plan = new FlagPlan(wanted, new FlagGraph(c));
            var error = Error(() => StateCommands.Write(c, plan));
            var now = StateCommands.Serialize(new FlagState { Schema = 1, Modules = new() { [Module] = FlagState.Read(new FlagGraph(c)).Modules[Module] } });
            Check(name, error == null && plan.Errors.Count == 0 && plan.Changes.Count == changes && now == StateCommands.Serialize(wanted),
                error ?? $"{plan.Changes.Count} changes; {string.Join(" ", plan.Errors)}; {now}");
        }
        Moves("turns features on in dependency order", Wanted(true, true, true, 2), 2);
        Moves("applying it again changes nothing", Wanted(true, true, true, 2), 0);
        var bad = new FlagPlan(Wanted(true, true, false, 2), new FlagGraph(c));
        Check("refuses a file that breaks a dependency", bad.Errors.Count > 0 && Feature("b").GetAttributeValue<bool>("pdw_isenabled"), string.Join(" ", bad.Errors));
        Moves("turns features and module off in order", Wanted(false, false, false, 1), 3);
        sync = SyncTool.Call(c, Module, confirmEnvironment: true);
        Check("the environment can be confirmed", sync.Ok && Stored() == here, sync.Json);
    }
}
