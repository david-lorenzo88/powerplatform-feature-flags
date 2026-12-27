using Microsoft.PowerPlatform.Dataverse.Client;

/// <summary>
/// Signs in as a person, as an application, or with a token that another step obtained. Secrets come from
/// environment variables, never from the command line, where process lists and logs can show them.
/// </summary>
static class Connection
{
    const string SecretVariable = "PDW_CLIENT_SECRET", TokenVariable = "PDW_ACCESS_TOKEN";

    public static ServiceClient Open(Uri url, string user)
    {
        try
        {
            var client = user == "token" ? WithToken(url) : user.StartsWith("app:") ? AsApplication(url, user[4..]) : AsPerson(url, user);
            if (client.IsReady) return client;
            Console.Error.WriteLine("Connection failed: " + client.LastError);
            client.Dispose();
        }
        // The client throws its own exceptions with the useful text inside.
        catch (Exception ex) { Console.Error.WriteLine("Connection failed: " + (ex.InnerException ?? ex).Message); }
        return null;
    }

    static string Need(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Set the environment variable {variable}.");

    static ServiceClient AsPerson(Uri url, string user)
    {
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PdwFeatureFlagsDeploy", "token");
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        // The app id is Microsoft's public client for development tools; sign-in happens in the browser.
        return new ServiceClient(
            $"AuthType=OAuth;Url={url};Username={user};AppId=51f81489-12ee-4a9e-aaae-a2591f45987d;" +
            $"RedirectUri=http://localhost;LoginPrompt=Auto;TokenCacheStorePath={cache};RequireNewInstance=true");
    }

    static ServiceClient AsApplication(Uri url, string clientId)
    {
        if (!Guid.TryParse(clientId, out _)) throw new InvalidOperationException("After app: put the application's client ID.");
        return new ServiceClient(url, clientId, Need(SecretVariable), true);
    }

    // For pipelines that sign in without a secret. The token is not renewed, so it must outlive the command.
    static ServiceClient WithToken(Uri url)
    {
        var token = Need(TokenVariable);
        return new ServiceClient(url, _ => Task.FromResult(token), true);
    }
}
