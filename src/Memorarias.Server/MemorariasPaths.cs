namespace Memorarias.Server;

/// <summary>
/// Onde os dados vivem. Igual em Windows e Linux: <c>MEMORARIAS_HOME</c> ou <c>~/.memorarias</c>
/// (no Windows, <c>C:\Users\voce\.memorarias</c>).
/// </summary>
public sealed record MemorariasPaths(string Home)
{
    public const string HomeVariable = "MEMORARIAS_HOME";
    public const string PortVariable = "MEMORARIAS_PORT";
    public const string CaptureResponsesVariable = "MEMORARIAS_CAPTURE_RESPONSES";
    public const int DefaultPort = 47474;

    public string Wiki => Path.Combine(Home, "wiki");
    public string Database => Path.Combine(Home, "db", "memory.sqlite");
    public string ScopeMapFile => Path.Combine(Home, "scopes.map");
    public string AuthTokenFile => Path.Combine(Home, "auth-token");
    public string SpoolDirectory => Path.Combine(Home, "spool");

    public static MemorariasPaths Resolve(Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var configured = environment(HomeVariable);
        var home = !string.IsNullOrWhiteSpace(configured)
            ? Path.GetFullPath(configured)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".memorarias");
        return new MemorariasPaths(home);
    }

    public static int ResolvePort(Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        return int.TryParse(environment(PortVariable), out var port) && port is > 0 and < 65536 ? port : DefaultPort;
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Wiki);
        Directory.CreateDirectory(Path.GetDirectoryName(Database)!);
        Directory.CreateDirectory(SpoolDirectory);
    }
}
