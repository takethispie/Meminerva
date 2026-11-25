using Microsoft.Build.Locator;

namespace Meminerva.Indexing;

/// <summary>
/// Registers the MSBuild toolset exactly once, before any MSBuildWorkspace is created.
/// Must run before the workspace type is JIT-loaded, so callers keep it out of the
/// workspace-using method (see RoslynCodeIndexer).
/// </summary>
internal static class MSBuildBootstrap
{
    private static readonly object Gate = new();
    private static bool _registered;

    public static void EnsureRegistered()
    {
        lock (Gate)
        {
            if (_registered) return;
            if (!MSBuildLocator.IsRegistered)
            {
                try
                {
                    MSBuildLocator.RegisterDefaults();
                }
                catch
                {
                    // Already registered by the host (e.g. the test runner) or unavailable.
                }
            }
            _registered = true;
        }
    }
}
