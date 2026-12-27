// Usage: dotnet run --project tools/deploy -- <inspect|deploy|verify|sync|verify-sync|verify-rules|verify-app|verify-audit|verify-roles|export|import|verify-managed|ribbon|wait-rebuild|set> <https://org.crm.dynamics.com> <user> [off|1|2 | first deploy step | module key | version]
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Crm.Sdk.Messages;

if (args.Length < 3) { Console.Error.WriteLine("Usage: <inspect|deploy|verify|sync|verify-sync|verify-rules|verify-app|verify-audit|verify-roles|export|import|verify-managed|ribbon|wait-rebuild|set> <url> <user> [off|1|2]"); return 2; }
var (verb, url, user) = (args[0], new Uri(args[1]), args[2]);
var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PdwFeatureFlagsDeploy", "token");
Directory.CreateDirectory(Path.GetDirectoryName(cache)!);

// The app id is Microsoft's public client for development tools; sign-in happens in the browser.
using var client = new ServiceClient(
    $"AuthType=OAuth;Url={url};Username={user};AppId=51f81489-12ee-4a9e-aaae-a2591f45987d;" +
    $"RedirectUri=http://localhost;LoginPrompt=Auto;TokenCacheStorePath={cache};RequireNewInstance=true");
if (!client.IsReady) { Console.Error.WriteLine("Connection failed: " + client.LastError); return 1; }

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
