// Usage: see README.md. <user> is a sign-in name, "app:<client id>" or "token"; see Connection.cs.
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Crm.Sdk.Messages;

if (args.Length == 2 && args[0] == "flags-check") return StateCommands.CheckFile(args[1]); // needs no environment
if (args.Length < 3)
{
    Console.Error.WriteLine("Usage: <inspect|deploy|verify|sync|verify-sync|verify-rules|verify-app|verify-audit|verify-roles|verify-state|verify-components|flags-export|flags-diff|flags-apply|export|import|verify-managed|ribbon|wait-rebuild|set> <url> <user | app:client-id | token> [option]");
    Console.Error.WriteLine("       flags-check <file>");
    return 2;
}
var (verb, url, user) = (args[0], new Uri(args[1]), args[2]);
using var client = Connection.Open(url, user);
if (client == null) return 1;

// Never act on an environment other than the one named on the command line.
if (!string.Equals(client.ConnectedOrgUriActual.Host.Replace(".api.", "."), url.Host, StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine($"Connected to {client.ConnectedOrgUriActual.Host}, expected {url.Host}. Stopping.");
    return 1;
}
var me = (WhoAmIResponse)client.Execute(new WhoAmIRequest());
Console.WriteLine($"Connected to {client.ConnectedOrgFriendlyName} ({url.Host}), user {me.UserId}");

switch (verb)
{
    case "inspect": Inspect.Run(client); return 0;
    case "ribbon": RibbonCheck.Run(client); return 0;
    case "wait-rebuild": return RebuildWatch.Run(client);
    case "deploy": new Deployer(client, Directory.GetCurrentDirectory(), args.ElementAtOrDefault(3)).Run(); return 0;
    case "sync": return SyncTool.Sync(client, args.ElementAtOrDefault(3)) ? 0 : 1;
    case "verify-sync": return new SyncVerifier(client).Run();
    case "verify-rules": return new SyncVerifier(client).RunRules();
    case "verify-app": return new SyncVerifier(client).RunApp();
    case "verify-audit": return new AuditVerifier(client).Run();
    case "verify-roles": return new SyncVerifier(client).RunRoles(args.ElementAtOrDefault(3) ?? SyncVerifier.DefaultTestUser);
    case "verify-state": return new SyncVerifier(client).RunState();
    case "verify-components": return new SyncVerifier(client).RunComponents(args.ElementAtOrDefault(3));
    case "flags-export" when args.Length > 3: return StateCommands.Export(client, args[3]);
    case "flags-diff" when args.Length > 3: return StateCommands.Diff(client, args[3]);
    case "flags-apply" when args.Length > 3: return StateCommands.Apply(client, args[3]);
    case "export": return Release.Export(client, Directory.GetCurrentDirectory(), args.ElementAtOrDefault(3));
    case "import": return Release.Import(client, Directory.GetCurrentDirectory());
    case "verify-managed": return Release.Verify(client);
    case "verify": return new Verifier(client).Run();
    case "set" when args.Length > 3 && (args[3] is "off" or "1" or "2"):
        new Verifier(client).Set(args[3] == "off" ? 0 : int.Parse(args[3]));
        Console.WriteLine("sample.order-form is now " + args[3]);
        return 0;
    default: Console.Error.WriteLine("Unknown command " + verb); return 2;
}
