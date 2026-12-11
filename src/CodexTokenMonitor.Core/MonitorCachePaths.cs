namespace CodexTokenMonitor;

internal static class MonitorCachePaths
{
    private static readonly AsyncLocal<CachePathScope?> CurrentScope = new();

    // HTTP request handlers do not inherit the calling test's AsyncLocal scope.
    internal static string? TestProcessRoot { get; set; }

    public static string LocalAppData =>
        CurrentScope.Value?.Root ?? TestProcessRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    internal static bool IsIsolated => CurrentScope.Value is not null || TestProcessRoot is not null;

    // Dispose nested scopes in LIFO order within each execution context.
    internal static IDisposable PushLocalAppDataRoot(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var scope = new CachePathScope(Path.GetFullPath(path), CurrentScope.Value);
        CurrentScope.Value = scope;
        return scope;
    }

    private sealed class CachePathScope(string root, CachePathScope? previous) : IDisposable
    {
        public string Root { get; } = root;

        public void Dispose()
        {
            if (ReferenceEquals(CurrentScope.Value, this)) CurrentScope.Value = previous;
        }
    }
}
