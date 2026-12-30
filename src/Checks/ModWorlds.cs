using System;

namespace VsLive.Checks
{
    /// <summary>
    /// Each mod gets its own world by default. A world opened without a mod whose blocks it holds discards those
    /// blocks' data for good ("Failed loading blockentity ... Will discard it"), so a world records every
    /// mod opened into it and loads them all at each start (ModHost and ModJoin in the live core).
    /// </summary>
    public static class ModWorlds
    {
        public static string For(string modName) =>
            string.IsNullOrEmpty(modName) || modName.Equals("LiveSpike", StringComparison.OrdinalIgnoreCase)
                ? "vs-live-spike"
                : "vs-live-" + modName.ToLowerInvariant();
    }
}
