using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Config;
using Vintagestory.Common;

namespace VsLive
{
    /// <summary>
    /// Opens mods inside the running engine. In a world, a mod joins that world (ModJoin) and
    /// the world records it. With no world open, the engine enters the mod's own world through its built-in world
    /// reload (spike 1a). Each mod is staged in its own root; at world start, the roots on the engine's mod path are the
    /// world's own mod and every mod it records, so no world is opened without its mods and mods from
    /// other worlds stay out.
    /// </summary>
    public static class ModHost
    {
        static string runDir;
        static volatile string testModConfigDir;
        static object lastServerArgs;     // StartServerArgs of the last world, reused for the next one

        public static void Init()
        {
            runDir = Environment.GetEnvironmentVariable("VSLIVE_RUN_DIR");
        }

        public static void Install(Harmony harmony)
        {
            if (Checks.TestWorld.Token != null && Environment.GetEnvironmentVariable("VSLIVE_EDITOR") == "1" && !LiveCore.IsJoinMode)
            {
                var launch = EngineAccess.Method(T("Vintagestory.Client.ScreenManager"), "StartGame");
                if (launch == null) throw new MissingMethodException("Cannot isolate the test save.");
                harmony.Patch(launch, prefix: new HarmonyMethod(typeof(ModHost), nameof(IsolateTestWorld)));
                var modConfig = EngineAccess.PropertyGetter(typeof(GamePaths), nameof(GamePaths.ModConfig));
                if (modConfig == null) throw new MissingMethodException("Cannot isolate test ModConfig.");
                harmony.Patch(modConfig, prefix: new HarmonyMethod(typeof(ModHost), nameof(IsolateModConfig)));
            }
            var handler = EngineAccess.TypeByName("Vintagestory.Server.ServerSystemModHandler");
            var onLoadAssets = handler == null ? null : EngineAccess.Method(handler, "OnLoadAssets");
            if (onLoadAssets == null) throw new MissingMethodException("Cannot protect world sources. ServerSystemModHandler.OnLoadAssets is unavailable.");
            harmony.Patch(onLoadAssets, prefix: new HarmonyMethod(typeof(ModHost), nameof(BeforeModsLoad)));
        }

        static void IsolateTestWorld(bool __0, Vintagestory.Common.StartServerArgs __1)
        {
            if (!__0 || __1 == null) throw new InvalidDataException("Expected a singleplayer test world.");
            __1.SaveFileLocation = WorldMods.FileFor(__1.WorldName);
            testModConfigDir = Path.Combine(Path.GetDirectoryName(__1.SaveFileLocation), "ModConfig");
            Directory.CreateDirectory(testModConfigDir);
            LiveCore.Log("Isolated test save: " + __1.SaveFileLocation);
            LiveCore.Log("Isolated test ModConfig: " + testModConfigDir);
        }

        static bool IsolateModConfig(ref string __result)
        {
            var dir = testModConfigDir;
            if (dir == null) return true;
            __result = dir;
            return false;
        }

        static string RootOf(string name) => Path.Combine(runDir, "modroots", name.ToLowerInvariant());
        internal static string StagedOf(string name) => Path.Combine(RootOf(name), name.ToLowerInvariant());
        static string NameOf(string src) => Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        internal static void CheckFolder(string name, string src)
        {
            if (LiveMod.Get(name) is { } existing && !StringComparer.OrdinalIgnoreCase.Equals(existing.SrcDir, src))
                throw new ApiError(409, $"Duplicate folder name {name}. {existing.SrcDir} is already registered. Choose a distinct folder for {src}.");
        }

        // No member may disappear between preflight and the engine reading its mod paths.
        static void BeforeModsLoad(object __instance)
        {
            if (Environment.GetEnvironmentVariable("VSLIVE_EDITOR") != "1" || LiveCore.IsJoinMode) return;
            var server = (Vintagestory.Server.ServerMain)EngineAccess.Field(__instance.GetType(), "server").GetValue(__instance);
            var save = (Vintagestory.API.Server.ISaveGame)EngineAccess.Field(server.GetType(), "SaveGameData").GetValue(server);
            JoinRecovery.WorldEntered();
            WorldMods.Bind(save, server.GetSaveFilepath());
            var roots = WorldMods.Members.Select(r => RootOf(r.Name)).ToList();
            var args = EngineAccess.Field(server.GetType(), "progArgs").GetValue(server);
            EngineAccess.Property(args.GetType(), "AddModPath").SetValue(args, roots);
            SetClientModPath(roots);
            LiveMod.SetInWorld(WorldMods.Members.Select(r => LiveMod.Get(r.Name)));
        }

        static void SetClientModPath(List<string> roots)
        {
            var parsedArgs = EngineAccess.Field(T("Vintagestory.Client.ScreenManager"), "ParsedArgs").GetValue(null);
            EngineAccess.Property(parsedArgs.GetType(), "AddModPath").SetValue(parsedArgs, new List<string>(roots));
        }

        // ---------------------------------------------------------------- leaving a world and coming back (JoinRecovery)
        // Each runs on the screen manager's thread and gets the screen manager.

        static object ScreenOf(object manager) => EngineAccess.Field(T("Vintagestory.Client.ScreenManager"), "CurrentScreen").GetValue(manager);

        /// <summary>What the world on screen was started with, or null.</summary>
        internal static StartServerArgs RunningWorld(object manager) =>
            ScreenOf(manager) is { } screen && T("Vintagestory.Client.GuiScreenRunningGame").IsInstanceOfType(screen)
                ? (StartServerArgs)EngineAccess.Field(screen.GetType(), "serverargs").GetValue(screen) : null;

        /// <summary>Leaves the world on screen, which stops its server. Nothing to do if the server already threw it out.</summary>
        internal static bool LeaveWorld(object manager, string why)
        {
            var screen = ScreenOf(manager);
            var running = T("Vintagestory.Client.GuiScreenRunningGame");
            if (screen == null || !running.IsInstanceOfType(screen)) return false;
            try { EngineAccess.Method(running, "ExitOrRedirect").Invoke(screen, new object[] { false, why, EnumExitMode.SoftExit }); }
            catch (Exception e)
            {
                // What the failed mod left behind can throw while the client closes. The server still has to stop.
                LiveCore.Log("leaving the world: " + (e.InnerException ?? e));
                var platform = Vintagestory.Client.ScreenManager.Platform;
                if (platform.IsServerRunning) platform.ExitSinglePlayerServer(EnumExitMode.SoftExit);
                EngineAccess.Method(manager.GetType(), "StartMainMenu").Invoke(manager, null);
            }
            return true;
        }

        internal static bool EnterWorld(object manager, StartServerArgs world)
        {
            EngineAccess.Method(T("Vintagestory.Client.ScreenManager"), "ConnectToSingleplayer").Invoke(manager, new object[] { world });
            return true;
        }

        static Type T(string name) => EngineAccess.TypeByName(name) ?? throw new ApiError(500, "engine type not found: " + name);

        static readonly System.Threading.SemaphoreSlim opening = new(1, 1);
        internal static bool TryAcquireOpening() => opening.Wait(0);
        internal static void ReleaseOpening() => opening.Release();
        internal static volatile bool Stopping;

        internal static void CheckRunning()
        {
            if (Stopping) throw new ApiError(409, "The game is saving and closing.");
        }

        // Acquire in the same order as Open. Never wait on a game thread here.
        // A refusal leaves the running session alone. Only a new request can retry.
        internal static void Stop()
        {
            if (JoinRecovery.Stuck)
            {
                Stopping = true;
                LiveCore.Log("quit: a mod holds a thread of the game, so the engine ends without saving. The world goes back to its copy when it opens.");
                System.Threading.Tasks.Task.Delay(500).ContinueWith(_ => System.Diagnostics.Process.GetCurrentProcess().Kill());
                return;
            }
            if (!opening.Wait(0)) throw new ApiError(409, "A mod import is in progress. Retry Stop after it finishes.");
            try
            {
                if (Stopping) return;
                if (!LiveMod.compileGate.Wait(0)) throw new ApiError(409, "A live edit is in progress. Retry Stop after it finishes.");
                try
                {
                    Stopping = true;
                    if (!GameAccess.RequestClose())
                        throw new ApiError(409, "The game is still starting. Retry Stop when it is ready.");
                }
                catch { Stopping = false; throw; }
                finally { LiveMod.compileGate.Release(); }
            }
            finally { opening.Release(); }
        }

        public static async Task<object> Open(string src, string world)
        {
            await opening.WaitAsync();
            var active = LiveMod.Focus;
            try { return await OpenCore(src, world); }
            catch { LiveMod.SelectSource(active); throw; }
            finally { opening.Release(); }
        }

        static async Task<object> OpenCore(string src, string world)
        {
            CheckRunning();
            if (LiveCore.IsJoinMode)
                throw new ApiError(409, $"there is no local game server (joined to external server {LiveCore.JoinAddress})");
            JoinRecovery.Check();
            GameAccess.NotWhileLoading();   // it would open a second world over the one that is coming
            if (string.IsNullOrWhiteSpace(src)) throw new ApiError(400, "mod is missing: the folder of the mod to open");
            if (runDir == null) throw new ApiError(409, "the engine was not started by the editor (VSLIVE_RUN_DIR is not set)");
            src = Path.TrimEndingDirectorySeparator(Path.GetFullPath(src));
            if (!File.Exists(Path.Combine(src, "modinfo.json"))) throw new ApiError(400, "not a mod folder (no modinfo.json): " + src);
            var name = NameOf(src);
            CheckFolder(name, src);

            var current = GameAccess.InWorld ? GameAccess.Server?.WorldManager?.SaveGame?.WorldName : null;
            if (current != null && (world == null || world.Equals(current, StringComparison.OrdinalIgnoreCase)))
            {
                if (LiveMod.Get(name) is { InWorld: true } already)
                {
                    LiveMod.SelectSource(already);
                    return new { opened = name, world = current, joined = false, note = $"{name} is already in this world; its edits apply live" };
                }
                // Same order as a rebuild. No watcher may publish a batch between join and recovery.
                await LiveMod.compileGate.WaitAsync();
                try
                {
                    JoinRecovery.Check();
                    WorldMods.CheckJoin(src);
                    var mod = LiveMod.Open(src, StagedOf(name), name);
                    if (!mod.Compiled) throw new ApiError(422, $"{name} does not compile; GET /failures has the errors");
                    mod.CheckStagedCode();
                    var lines = await ModJoin.Join(mod);
                    LiveMod.SetInWorld(LiveMod.All.Where(m => m.InWorld).Append(mod));
                    return new { opened = name, world = current, joined = true, engineRelaunched = false, worldLeft = false, lines };
                }
                finally { LiveMod.compileGate.Release(); }
            }
            return EnterOwnWorld(src, name, world);
        }

        /// <summary>
        /// Leaves the world and enters it again through the engine's own world reload, in the same process. For tests
        /// of what a world keeps: the mods it records load again, and its blocks come back from the save.
        /// </summary>
        public static object Reload()
        {
            CheckRunning();
            if (LiveCore.IsJoinMode)
                throw new ApiError(409, $"there is no local game server (joined to external server {LiveCore.JoinAddress})");
            JoinRecovery.Check();
            if (opening.CurrentCount == 0) throw new ApiError(409, "A mod import is still in progress.");
            var world = GameAccess.InWorld ? GameAccess.Server?.WorldManager?.SaveGame?.WorldName : null;
            if (world == null) throw new ApiError(409, "no world is open");
            WorldMods.CheckReload();
            var screenManagerType = T("Vintagestory.Client.ScreenManager");
            var screenManager = EngineAccess.Field(T("Vintagestory.Client.ClientProgram"), "screenManager").GetValue(null);
            var runningType = T("Vintagestory.Client.GuiScreenRunningGame");
            Action go = () =>
            {
                var now = EngineAccess.Field(screenManagerType, "CurrentScreen").GetValue(screenManager);
                if (now != null && runningType.IsInstanceOfType(now))
                    EngineAccess.Method(runningType, "ReloadWorld").Invoke(now, new object[] { "ModWerks: reloading the world" });
                else GameAccess.Stays();
            };
            GameAccess.Leaving();
            EngineAccess.Method(screenManagerType, "EnqueueMainThreadTask", new[] { typeof(Action) }).Invoke(null, new object[] { go });
            LiveCore.Log($"reloading world {world} inside the running engine");
            return new { reloading = world, note = "the engine is leaving the world and entering it again; poll /status until it is in world" };
        }

        /// <summary>No world is open (or another world was named): enter the mod's world through the engine's world reload.</summary>
        static object EnterOwnWorld(string src, string name, string world)
        {
            // Same rule as the editor (src/Checks/ModWorlds.cs): each mod has its own world by default.
            world ??= name.Equals("LiveSpike", StringComparison.OrdinalIgnoreCase) ? "vs-live-spike" : "vs-live-" + name.ToLowerInvariant();
            var screenManagerType = T("Vintagestory.Client.ScreenManager");

            var screenManager = EngineAccess.Field(T("Vintagestory.Client.ClientProgram"), "screenManager").GetValue(null);
            var screen = EngineAccess.Field(screenManagerType, "CurrentScreen").GetValue(screenManager);
            var runningType = T("Vintagestory.Client.GuiScreenRunningGame");
            if (screen != null && runningType.IsInstanceOfType(screen))
                lastServerArgs = EngineAccess.Field(runningType, "serverargs").GetValue(screen);
            if (lastServerArgs == null) throw new ApiError(409, "enter a world once before opening a mod");

            WorldMods.Prepare(world, src);
            var compiled = $"compiled {name} generation {LiveMod.Get(name).Gen}";
            SetClientModPath(WorldMods.Members.Select(r => RootOf(r.Name)).ToList());

            var args = EngineAccess.Method(typeof(object), "MemberwiseClone").Invoke(lastServerArgs, null);
            EngineAccess.Field(args.GetType(), "SaveFileLocation").SetValue(args, WorldMods.FileFor(world));
            EngineAccess.Field(args.GetType(), "WorldName").SetValue(args, world);
            lastServerArgs = args;

            Action go = () =>
            {
                var now = EngineAccess.Field(screenManagerType, "CurrentScreen").GetValue(screenManager);
                if (now != null && runningType.IsInstanceOfType(now))
                {
                    EngineAccess.Field(runningType, "serverargs").SetValue(now, args);
                    EngineAccess.Method(runningType, "ReloadWorld").Invoke(now, new object[] { "ModWerks: opening mod " + name });
                }
                else
                {
                    EngineAccess.Method(screenManagerType, "ConnectToSingleplayer").Invoke(screenManager, new[] { args });
                }
            };
            GameAccess.Leaving();
            EngineAccess.Method(screenManagerType, "EnqueueMainThreadTask", new[] { typeof(Action) }).Invoke(null, new object[] { go });
            LiveCore.Log($"opening mod {name} in world {world} inside the running engine ({compiled})");
            return new { opening = name, world, compiled, joined = false, note = "the engine is entering the mod's world; it loads every mod that world records. Poll /status until it is in world" };
        }
    }
}
