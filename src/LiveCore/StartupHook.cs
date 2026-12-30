// .NET startup hook entry point. The runtime calls StartupHook.Initialize() before the
// application's Main when DOTNET_STARTUP_HOOKS names this assembly. It must be a class
// named StartupHook in the global namespace.
internal class StartupHook
{
    public static void Initialize()
    {
        // The game starts its crash reporter with the same environment, so this hook loads there too. Only the game
        // itself gets the live core; otherwise the reporter takes the agent API's port and status says "starting"
        // after a crash.
        var name = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
        bool observer = System.Environment.GetEnvironmentVariable("VSLIVE_CHECK_PROFILE") != null;
        if (!string.Equals(name, observer ? "VintagestoryServer" : "Vintagestory", System.StringComparison.OrdinalIgnoreCase)) return;
        VsLive.LiveCore.Boot();
    }
}
