using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Server;

namespace VsLive
{
    // Only in the disposable dedicated server. No editor, assembly redirects or agent API.
    internal static class CompatibilityObserver
    {
        internal sealed record Snapshot(Dictionary<string,string> Versions, string[] Order, string[] Errors);
        static readonly Dictionary<string,string> versions = new();
        static readonly List<string> order = new(), errors = new();
        static string profile;
        static HashSet<string> selected;

        internal static void Install(string directory)
        {
            profile = directory;
            selected = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(profile, "selected.json"))).ToHashSet();
            var harmony = new Harmony("vs-live.compatibility");
            harmony.Patch(EngineAccess.Method(typeof(ModLoader), "TryRunModPhase"),
                prefix: new HarmonyMethod(typeof(CompatibilityObserver), nameof(Before)),
                postfix: new HarmonyMethod(typeof(CompatibilityObserver), nameof(After)));
            harmony.Patch(EngineAccess.Method(typeof(ServerMain), "Process"),
                postfix: new HarmonyMethod(typeof(CompatibilityObserver), nameof(Reached)));
        }

        static Dictionary<string,Type> Registrations(ICoreAPI api)
        {
            var registry = (ClassRegistry)EngineAccess.Field(typeof(ClassRegistryAPI), "registry").GetValue(api.ClassRegistry);
            var result = new Dictionary<string,Type>();
            foreach (var field in typeof(ClassRegistry).GetFields())
                if (field.GetValue(registry) is Dictionary<string,Type> map)
                    foreach (var pair in map) result[field.Name + "/" + pair.Key] = pair.Value;
            return result;
        }

        static void Before(ICoreAPI api, ModRunPhase phase, out Dictionary<string,Type> __state)
        {
            __state = phase == ModRunPhase.Start ? Registrations(api) : null;
        }

        static void After(Mod mod, ModSystem system, ICoreAPI api, ModRunPhase phase, bool __result, Dictionary<string,Type> __state)
        {
            var id = mod.Info.ModID;
            if (!__result) errors.Add($"{id} {system.GetType().FullName} failed during {phase}");
            if (selected.Contains(id))
            {
                versions[id] = mod.Info.Version;
                if (phase == ModRunPhase.Start) order.Add(id + "/" + system.GetType().FullName);
            }
            if (__state == null) return;
            foreach (var (key, type) in Registrations(api))
            {
                if (!__state.TryGetValue(key, out var previous) || previous == type) continue;
                var owner = api.ModLoader.Mods.OfType<ModContainer>().FirstOrDefault(m => m.Assembly == previous.Assembly)?.Info.ModID;
                if (selected.Contains(id) || selected.Contains(owner))
                    errors.Add($"{id} replaced {owner ?? previous.Assembly.GetName().Name} registration {key} ({previous.FullName} to {type.FullName})");
            }
        }

        static void Reached(ServerMain __instance, EnumServerRunPhase ___RunPhase)
        {
            // The RunGame event precedes worker startup. Stopping there makes shutdown
            // wait on threads that never started. Observe a complete tick instead.
            if (___RunPhase != EnumServerRunPhase.RunGame || __instance.exitState.Exit) return;
            if (!Path.GetFullPath(GamePaths.DataPath).TrimEnd(Path.DirectorySeparatorChar)
                .Equals(profile, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected server profile");
            // A mod without code has no system that could be seen starting.
            foreach (var mod in ((IWorldAccessor)__instance).Api.ModLoader.Mods)
                if (mod.Info.Type == EnumModType.Content && selected.Contains(mod.Info.ModID)) versions[mod.Info.ModID] = mod.Info.Version;
            File.WriteAllText(Path.Combine(profile, "observed.json"),
                JsonSerializer.Serialize(new Snapshot(versions, order.ToArray(), errors.ToArray())));
            // Return through ServerProgram's ordinary shutdown and save path.
            __instance.exitState.Mode = EnumExitMode.SoftExit;
        }
    }
}
