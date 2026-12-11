using System.Runtime.CompilerServices;

namespace CodexTokenMonitor.Tests;

internal static class TestPaths
{
    // A cost estimate can migrate price-settings.json even when a test never saves settings.
    [ModuleInitializer]
    internal static void Initialize() =>
        MonitorCachePaths.TestProcessRoot = Path.Combine(Path.GetTempPath(), $"CodexTokenMonitor.Tests-{Guid.NewGuid():N}");
}
