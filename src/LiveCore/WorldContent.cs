using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;

namespace VsLive
{
    /// <summary>
    /// Names the blocks and items a world holds from mods that are not open. The engine keeps them as "unknown"
    /// placeholders, drawn as black icons and blocks, and says so only in the server's debug log.
    /// </summary>
    public static class WorldContent
    {
        static int remapsDone;

        /// <summary>A new server is starting: its block and item remaps have not run yet.</summary>
        public static void Reset() => remapsDone = 0;

        /// <summary>Runs after the engine's block remap and after its item remap; reports once both are done.</summary>
        public static void AfterRemap()
        {
            if (++remapsDone != 2) return;
            var missing = Missing();
            if (missing.Count == 0) return;
            var open = GameAccess.Server?.ModLoader?.Mods?.Select(m => m.Info?.ModID).ToHashSet() ?? new HashSet<string>();
            var parts = missing.Select(m => (open.Contains(m.Mod) ? $"{m.Mod} is open but no longer has " : $"{m.Mod} is not open; ") +
                                            $"{Count(m.Blocks.Length, "block")}, {Count(m.Items.Length, "item")}: " +
                                            string.Join(", ", m.Blocks.Concat(m.Items).Take(8)));
            LiveCore.Log("world holds content the open mods do not have: " + string.Join("; ", parts) +
                         ". The game shows it as black placeholders; open the mod, or add the files back, to use it.");
        }

        public sealed record ModContent(string Mod, string[] Blocks, string[] Items);

        public static List<ModContent> Missing()
        {
            var world = GameAccess.Server?.World;
            if (world == null) return new List<ModContent>();
            static bool Lost(CollectibleObject c) => c != null && c.IsMissing && c.Code != null && c.Code.Path != "unknown";
            var blocks = world.Blocks.Where(Lost).Select(b => b.Code).ToList();
            var items = world.Items.Where(Lost).Select(i => i.Code).ToList();
            return blocks.Concat(items).Select(c => c.Domain).Distinct().OrderBy(d => d)
                         .Select(d => new ModContent(d,
                                                     blocks.Where(c => c.Domain == d).Select(c => c.ToShortString()).ToArray(),
                                                     items.Where(c => c.Domain == d).Select(c => c.ToShortString()).ToArray()))
                         .ToList();
        }

        static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";
    }
}
