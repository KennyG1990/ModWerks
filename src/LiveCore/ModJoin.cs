using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Newtonsoft.Json;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Server;

namespace VsLive
{
    /// <summary>
    /// Opens a mod into the world that is running. The engine loads mods only when a world starts,
    /// once per side. This does each step of that for one more mod: its container and assembly, its systems through
    /// every phase on the server and the client, its content through the live content pass, and the startup events
    /// its systems hook, which have already fired, replayed for its handlers only. The world then records the mod,
    /// so every later start of the world loads it too.
    /// </summary>
    public static class ModJoin
    {
        /// <summary>The world's record of the mods it holds, in its save (<c>SaveGame.ModData</c>).</summary>
        public const string RecordKey = "vslive:mods";

        public sealed record Recorded(string Name, string Src, string Id = null, string Version = null);

        const int Wait = 120_000;

        /// <summary>One join or rebuild at a time (ModSwap shares it).</summary>
        internal static readonly SemaphoreSlim OneAtATime = new(1, 1);

        // Startup events that have fired by the time a player is in the world, by side.
        static readonly string[] ServerEvents = { "AssetsFinalizer", "OnSaveGameLoaded", "OnPlayerJoin", "OnPlayerNowPlaying", "OnPlayerReady" };
        static readonly string[] ClientEvents = { "BlockTexturesLoaded", "PlayerJoin", "PlayerEntitySpawn", "LevelFinalize" };

        internal enum WorldgenSlot { Init, MapRegion, MapRegionNeighbors, MapChunk, ChunkColumn, SpecialHook }
        internal sealed record DeferredWorldgenEntry(string WorldType, WorldgenSlot Slot, int Pass, string HookKey, Delegate Handler);

        /// <summary>One side's part of a join: the mod, its systems, and the event handlers that were there before.</summary>
        internal sealed class Side
        {
            public ModContainer Mod;
            public List<ModSystem> Systems;
            public bool Active => Mod != null && Mod.Enabled;
            public Dictionary<string, Delegate[]> Before;
            public Dictionary<EnumServerRunPhase, int> RunPhasesBefore;
            public Delegate[] WorldgenAccessorsBefore;
            public Delegate[] WorldgenInitBefore;
            internal Dictionary<string, Dictionary<string, WorldGenHookDelegate>> SpecialHooksBefore;
            internal readonly List<DeferredWorldgenEntry> DeferredWorldgen = new();
            public HashSet<(string Field, int Id)> ChannelsBefore;
            internal Dictionary<Type, string> OldEntityBehaviors;
            internal (string ModId, string Folder)? NamesFrom;   // where the game reads the names of its world options
        }

        public static async Task<List<string>> Join(LiveMod mod)
        {
            EngineAccess.Require("Joining a mod to an open world");
            EngineAccess.Require("Undoing a failed join");
            await OneAtATime.WaitAsync();
            GameAccess.MostRunning.Value = 120_000;
            var lines = new List<string>();
            var watch = Stopwatch.StartNew();
            var times = new List<string>();
            void Lap(string phase) { times.Add($"{phase} {watch.ElapsedMilliseconds}"); watch.Restart(); }
            JoinRecovery recovery = null;
            string stage = "handbook readiness";
            try
            {
                // The server of a paused game runs nothing, so not even the copy of the world could be made.
                await GameAccess.OnClient(capi =>
                {
                    if (!capi.IsGamePaused) return true;
                    var open = capi.Gui.OpenedGuis.Where(g => g.DialogType == EnumDialogType.Dialog).Select(g => g.DebugName).ToList();
                    // Without a window, opening and closing the game's menu is what resumes play.
                    throw new ApiError(409, $"The game is paused, so {mod.Name} cannot join. " + (open.Count > 0
                        ? $"Close what is open in it ({string.Join(", ", open)}), or use vs_close_dialogs. If it stays paused, press Escape twice."
                        : "Press Escape twice in the game, or use vs_hotkey with escapemenudialog and then vs_close_dialogs.") + $" Then open {mod.Name} again.");
                }, Wait);
                var changes = StagedAssets(mod.OutDir);
                await LiveContent.WaitForHandbookReady(changes, GameAccess.ServerWorld, GameAccess.ClientWorld, timeoutMs: Wait, forceWait: true);
                await GameAccess.OnClient(capi => ChannelsArrived(capi)
                    ? true : throw new ApiError(409, "The channel list of the last join is still arriving. Open the mod again in a moment."), Wait);

                stage = "copying the world";
                recovery = await JoinRecovery.Begin(mod.Name);
                Lap("world copy");

                stage = "server start";
                var server = await GameAccess.OnServer(sapi =>
                    Load(sapi, mod.OutDir, joining: recovery.Server, beforeModRuns: () => recovery.ModRan = true), Wait);
                Lap("server start");
                stage = "client start";
                var client = await GameAccess.OnClient(capi =>
                    Load(capi, mod.OutDir, joining: recovery.Client, beforeModRuns: () => recovery.ModRan = true), Wait);
                Lap("client start");
                if (server.Mod?.WorldConfig != null)
                    await GameAccess.OnServer(sapi => { LiveContent.SeedMissingWorldConfigDefaults(sapi.World.Config, server.Mod.WorldConfig); return 0; }, Wait);
                if (client.Mod?.WorldConfig != null)
                    await GameAccess.OnClient(capi => { LiveContent.SeedMissingWorldConfigDefaults(capi.World.Config, client.Mod.WorldConfig); return 0; }, Wait);
                var info = server.Mod?.Info ?? client.Mod?.Info ?? throw new InvalidOperationException("modinfo.json did not load");
                var id = info.ModID;

                // The content goes in after Start, which registers the classes it names, and before AssetsLoaded,
                // where systems expect the blocks and items loaded, as the engine's own loaders have done by then.
                stage = "content loading";
                var told = await LiveContent.Apply(changes, false, new LiveContent.ApplyState { Joining = true, Owner = id, ModSetChanged = true });
                lines.AddRange(told.Where(line => line.StartsWith(LiveContent.NotUsed, StringComparison.Ordinal)));
                Lap($"content ({changes.Count} files)");

                stage = "server systems";
                if (server.Active)
                {
                    await GameAccess.OnServer(sapi =>
                    {
                        FinishServer(sapi, server, firstJoin: true);
                        ModSwap.CheckChannelNames(sapi.Network, server.ChannelsBefore);
                        return 0;
                    }, Wait);
                }
                Lap("server systems");
                stage = "client systems";
                if (client.Active)
                {
                    await GameAccess.OnClient(capi =>
                    {
                        FinishClient(capi, client, firstJoin: true);
                        HeldMod.End(capi, id);
                        return 0;
                    }, Wait);
                }
                Lap("client systems");
                stage = "server event replay";
                await GameAccess.OnServer(sapi =>
                {
                    // A replayed startup callback can still refuse this first join.
                    // Keep the same server turn for replay and the final world record.
                    if (server.Active)
                    {
                        ReplayPlaying(sapi, server);
                        stage = "network and world registration";
                        ModSwap.CheckChannelNames(sapi.Network, server.ChannelsBefore);
                    }
                    else
                    {
                        stage = "network and world registration";
                    }
                    WorldMods.Add(sapi.WorldManager.SaveGame, mod, info);
                    HeldMod.End(sapi, id);
                    SendChannels(sapi);
                    return 0;
                }, Wait);
                recovery.Joined();
                Lap("channels and record");

                lines.Add($"{mod.Name} ({id} {info.Version}) is in this world: {(mod.NoCode ? "no code" : $"{server.Systems.Count} server and {client.Systems.Count} client systems started")}, {changes.Count} asset files");
                lines.Add("ms: " + string.Join(", ", times));
                LiveCore.Log("mod joined the world: " + string.Join("; ", lines));
                return lines;
            }
            catch (Exception e)
            {
                if (recovery != null) throw await recovery.Undo(mod, Failures.JoinError(mod.Name, stage, e));
                mod.RejectJoin();
                if (e is ApiError) throw;
                throw Failures.JoinError(mod.Name, stage, e);
            }
            finally
            {
                if ((recovery?.Server.Mod ?? recovery?.Client.Mod) is { } joined) HeldMod.Forget(joined.Info.ModID);
                OneAtATime.Release();
            }
        }

        /// <summary>The mod's container, assembly and systems on one side, through StartPre and Start.</summary>
        /// <param name="replacing">A rebuild (ModSwap): the container this one takes the place of. Its origin and checks stay.</param>
        internal static Side Load(ICoreAPI api, string staged, ModContainer replacing = null, Side joining = null,
            Action beforeModRuns = null)
        {
            var loader = (ModLoader)api.ModLoader;
            var side = joining ?? new Side();
            side.Before = Snapshot(api);
            if (api is ICoreServerAPI sapi)
            {
                var sm = ServerManager();
                side.RunPhasesBefore = sm.serverRunPhaseDelegates.ToDictionary(kv => kv.Key, kv => kv.Value.Count);
                side.WorldgenAccessorsBefore = sm.WorldgenBlockAccessor.Cast<Delegate>().ToArray();
                var worldType = sapi.WorldManager.SaveGame?.WorldType;
                side.WorldgenInitBefore = (!string.IsNullOrEmpty(worldType) && sm.WorldgenHandlers.TryGetValue(worldType, out var wgh))
                    ? wgh.OnInitWorldGen.Cast<Delegate>().ToArray()
                    : Array.Empty<Delegate>();
                side.SpecialHooksBefore = sm.WorldgenHandlers.ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value?.SpecialHooks != null
                        ? new Dictionary<string, WorldGenHookDelegate>(kv.Value.SpecialHooks)
                        : new Dictionary<string, WorldGenHookDelegate>());
            }

            var mc = new ModContainer(new DirectoryInfo(staged), api.Logger, false);
            var ctx = new ModCompilationContext();
            using (var assemblies = new ModAssemblyLoader(loader.ModSearchPaths, new List<ModContainer> { mc }))
            {
                mc.LoadModInfo(ctx, assemblies);
                if (joining != null && mc.WorldConfig != null && mc.Info != null) side.NamesFrom = (mc.Info.ModID, mc.FolderPath);
                if (mc.Info == null) throw new InvalidOperationException($"its modinfo.json could not be read ({mc.Error}) in {staged}");
                if (replacing != null)
                {
                    if (mc.Info.ModID != replacing.Info.ModID) throw new InvalidOperationException($"its mod id changed from {replacing.Info.ModID} to {mc.Info.ModID}; open it as a new mod");
                    if (mc.Info.Side != replacing.Info.Side) throw new InvalidOperationException($"its side changed from {replacing.Info.Side} to {mc.Info.Side}; restart the world for that change");
                }
                // As in the game: a mod without code is on both sides, whatever its side says.
                if (mc.Info.Type == EnumModType.Code && !mc.Info.Side.Is(api.Side))
                {
                    mc.Status = ModStatus.Unused;
                    side.Mod = mc;
                    side.Systems = new List<ModSystem>();
                    return side;
                }
                if (replacing == null)
                {
                    if (loader.GetMod(mc.Info.ModID) != null) throw new ApiError(409, $"mod {mc.Info.ModID} is already in this world");
                    var missing = mc.Info.Dependencies.Where(d => loader.GetMod(d.ModID) == null).Select(d => d.ModID).ToList();
                    if (missing.Count > 0) throw new InvalidOperationException($"{mc.Info.ModID} needs {string.Join(", ", missing)}, which this world does not have; open those first");
                }
                mc.Unpack(loader.UnpackPath);
                mc.LoadAssembly(ctx, assemblies);
            }
            if (mc.Status == ModStatus.Errored || mc.Assembly == null && mc.Info.Type != EnumModType.Content) throw new InvalidOperationException($"its assembly did not load on the {api.Side} ({mc.Error}); the engine log says why");
            side.Mod = mc;
            if (joining != null)
            {
                side.ChannelsBefore = ModSwap.ChannelIds(api.Network);
                // Messages wait until the server has sent its list of channels again, with this mod's.
                if (api is ICoreClientAPI) channelsArrived.SetValue(api.Network, false);
            }
            // A missing dependency, a duplicate id or an assembly that does not load was refused above, before this.
            beforeModRuns?.Invoke();
            HeldMod.Begin(api, mc.Info.ModID, mc.Assembly);
            mc.InstantiateModSystems(api.Side);
            side.Systems = mc.Systems.OrderBy(s => s.ExecuteOrder()).ToList();

            // Other threads read the mod list, so it is swapped for a copy, never changed in place.
            var field = EngineAccess.Field(typeof(ModLoader), "loadedMods");
            field.SetValue(loader, new Dictionary<string, ModContainer>((Dictionary<string, ModContainer>)field.GetValue(loader)) { [mc.Info.ModID] = mc });

            // The engine finds a mod's files by their origin, and its translations by scanning the origins. A rebuild
            // keeps the origin it has.
            if (replacing == null) AddOrigin(api, staged);

            if (api is ICoreServerAPI)
            {
                LiveContent.WithWorldgenPaused((ServerMain)GameAccess.ServerWorld, () =>
                {
                    try
                    {
                        Phase(api, side, ModRunPhase.Pre);
                        Phase(api, side, ModRunPhase.Start);
                    }
                    finally
                    {
                        StageWorldgenDelegates(ServerManager(), side);
                    }
                });
            }
            else
            {
                ModSwap.OrDrawNothing((ICoreClientAPI)api, mc.Assembly, () =>
                {
                    Phase(api, side, ModRunPhase.Pre);
                    Phase(api, side, ModRunPhase.Start);
                });
            }
            if (joining != null) ModSwap.CheckChannelNames(api.Network, side.ChannelsBefore);
            return side;
        }

        // RunModPhase logs failed callbacks and continues. Both joins and swaps must
        // observe the per-system result before recording a mod as successfully loaded.
        static void Phase(ICoreAPI api, Side side, ModRunPhase phase)
        {
            var loader = (ModLoader)api.ModLoader;
            var run = EngineAccess.Method(typeof(ModLoader), "TryRunModPhase");
            var active = new List<ModSystem>();
            foreach (var system in side.Systems)
            {
                if (!system.ShouldLoad(api)) continue;
                if (!(bool)run.Invoke(loader, new object[] { system.Mod, system, api, phase }))
                    throw new InvalidOperationException($"{api.Side} {system.GetType().FullName} failed during {phase}. Check the game log.");
                active.Add(system);
            }
            if (phase == ModRunPhase.Normal) side.Systems = active;
        }

        static readonly FieldInfo channelsArrived = EngineAccess.Field(typeof(Vintagestory.Client.NoObf.NetworkAPI), "serverChannelsReceived");
        static bool ChannelsArrived(ICoreClientAPI capi) => (bool)channelsArrived.GetValue(capi.Network);

        static void AddOrigin(ICoreAPI api, string staged)
        {
            var am = (AssetManager)api.Assets;
            var origin = new FolderOrigin(staged, api.Side == EnumAppSide.Client ? "textures/" : null);
            am.Origins = new List<IAssetOrigin>(am.Origins) { origin };
            var byDomain = LiveContent.ModOrigins.GetOrCreateValue(am);
            var assets = Path.Combine(staged, "assets");
            if (Directory.Exists(assets))
                foreach (var dir in Directory.GetDirectories(assets)) byDomain[Path.GetFileName(dir).ToLowerInvariant()] = origin;
        }

        /// <summary>Server: AssetsLoaded, AssetsFinalize and StartServerSide, then the startup events it missed.</summary>
        internal static void FinishServer(ICoreServerAPI sapi, Side side, bool firstJoin)
        {
            var loader = (ModLoader)sapi.ModLoader;
            var server = (ServerMain)GameAccess.ServerWorld;
            var events = ServerManager();
            LiveContent.WithWorldgenPaused(server, () =>
            {
                try
                {
                    Phase(sapi, side, ModRunPhase.AssetsLoaded);
                    Replay<Action>(events, side, "AssetsFinalizer", h => h(), firstJoin);
                    Phase(sapi, side, ModRunPhase.AssetsFinalize);
                    Phase(sapi, side, ModRunPhase.Normal);
                    AddSystems(loader, side.Systems);
                }
                finally
                {
                    StageWorldgenDelegates(events, side);
                }
                // Rebind future handlers without replaying a world load or player grants.
                if (!firstJoin)
                {
                    ReplayWorldgenLocked(sapi, server, side, firstJoin: false);
                    if (Handlers(events, "OnSaveGameLoaded").Except(side.Before["OnSaveGameLoaded"]).Any())
                        LiveCore.Log($"{side.Mod.Info.ModID}: SaveGameLoaded registered for future loads only. Check any private state initialized there after a rebuild.");
                }
            });
            if (firstJoin) ReplayServer(sapi, side);
        }

        static void StageWorldgenDelegates(ServerEventManager events, Side side)
        {
            var asm = side?.Mod?.Assembly;
            if (events?.WorldgenHandlers == null || asm == null) return;
            foreach (var (worldType, wgh) in events.WorldgenHandlers)
            {
                if (wgh == null) continue;
                PullList(wgh.OnInitWorldGen, asm, worldType, WorldgenSlot.Init, 0, side.DeferredWorldgen);
                PullList(wgh.OnMapRegionGen, asm, worldType, WorldgenSlot.MapRegion, 0, side.DeferredWorldgen);
                PullList(wgh.OnMapRegionNeighborsLoaded, asm, worldType, WorldgenSlot.MapRegionNeighbors, 0, side.DeferredWorldgen);
                PullList(wgh.OnMapChunkGen, asm, worldType, WorldgenSlot.MapChunk, 0, side.DeferredWorldgen);
                if (wgh.OnChunkColumnGen != null)
                {
                    for (int pass = 0; pass < wgh.OnChunkColumnGen.Length; pass++)
                        PullList(wgh.OnChunkColumnGen[pass], asm, worldType, WorldgenSlot.ChunkColumn, pass, side.DeferredWorldgen);
                }
                if (wgh.SpecialHooks != null)
                {
                    Dictionary<string, WorldGenHookDelegate> priorHooks = null;
                    side.SpecialHooksBefore?.TryGetValue(worldType, out priorHooks);
                    foreach (var kv in wgh.SpecialHooks.Where(p => p.Value != null && ModSwap.FromOld(p.Value, asm)).ToList())
                    {
                        side.DeferredWorldgen.Add(new DeferredWorldgenEntry(worldType, WorldgenSlot.SpecialHook, 0, kv.Key, kv.Value));
                        if (priorHooks != null && priorHooks.TryGetValue(kv.Key, out var prevHook))
                            wgh.SpecialHooks[kv.Key] = prevHook;
                        else
                            wgh.SpecialHooks.Remove(kv.Key);
                    }
                }
            }
        }

        static void PullList<T>(List<T> list, Assembly asm, string worldType, WorldgenSlot slot, int pass, List<DeferredWorldgenEntry> dst)
            where T : Delegate
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; )
            {
                if (list[i] is { } del && ModSwap.FromOld(del, asm))
                {
                    dst.Add(new DeferredWorldgenEntry(worldType, slot, pass, null, del));
                    list.RemoveAt(i);
                }
                else i++;
            }
        }

        static void CommitWorldgenDelegates(ServerEventManager events, Side side)
        {
            if (side.DeferredWorldgen.Count == 0) return;
            foreach (var entry in side.DeferredWorldgen)
            {
                var wgh = events.GetOrCreateWorldGenHandler(entry.WorldType);
                switch (entry.Slot)
                {
                    case WorldgenSlot.Init:
                        if (entry.Handler is Action init) wgh.OnInitWorldGen.Add(init);
                        break;
                    case WorldgenSlot.MapRegion:
                        if (entry.Handler is MapRegionGeneratorDelegate mr) wgh.OnMapRegionGen.Add(mr);
                        break;
                    case WorldgenSlot.MapRegionNeighbors:
                        if (entry.Handler is MapRegionGeneratorDelegate mrn) wgh.OnMapRegionNeighborsLoaded.Add(mrn);
                        break;
                    case WorldgenSlot.MapChunk:
                        if (entry.Handler is MapChunkGeneratorDelegate mc) wgh.OnMapChunkGen.Add(mc);
                        break;
                    case WorldgenSlot.ChunkColumn:
                        if (entry.Handler is ChunkColumnGenerationDelegate cc && entry.Pass >= 0 && entry.Pass < wgh.OnChunkColumnGen.Length)
                            (wgh.OnChunkColumnGen[entry.Pass] ??= new List<ChunkColumnGenerationDelegate>()).Add(cc);
                        break;
                    case WorldgenSlot.SpecialHook:
                        if (entry.Handler is WorldGenHookDelegate sh && entry.HookKey != null)
                            wgh.SpecialHooks[entry.HookKey] = sh;
                        break;
                }
            }
            side.DeferredWorldgen.Clear();
        }

        static bool HasPendingWorldgen(ICoreServerAPI sapi, Side side)
        {
            if (side.DeferredWorldgen.Count > 0) return true;
            var events = ServerManager();
            if (events.WorldgenBlockAccessor.Cast<Delegate>().Except(side.WorldgenAccessorsBefore ?? Array.Empty<Delegate>()).Any())
                return true;
            var worldType = sapi.WorldManager.SaveGame?.WorldType;
            return !string.IsNullOrEmpty(worldType) && events.WorldgenHandlers.TryGetValue(worldType, out var wgh) &&
                   wgh.OnInitWorldGen.Cast<Delegate>().Except(side.WorldgenInitBefore ?? Array.Empty<Delegate>()).Any();
        }

        static void ReplayWorldgen(ICoreServerAPI sapi, Side side, bool firstJoin)
        {
            if (!HasPendingWorldgen(sapi, side)) return;
            var server = (ServerMain)GameAccess.ServerWorld;
            LiveContent.WithWorldgenPaused(server, () => ReplayWorldgenLocked(sapi, server, side, firstJoin));
        }

        static void ReplayWorldgenLocked(ICoreServerAPI sapi, ServerMain server, Side side, bool firstJoin)
        {
            if (!HasPendingWorldgen(sapi, side)) return;
            var events = ServerManager();
            var newAccessors = events.WorldgenBlockAccessor
                .Cast<Delegate>()
                .Except(side.WorldgenAccessorsBefore ?? Array.Empty<Delegate>())
                .OfType<WorldGenThreadDelegate>()
                .ToList();
            var worldType = sapi.WorldManager.SaveGame?.WorldType;
            var stagedInits = !string.IsNullOrEmpty(worldType)
                ? side.DeferredWorldgen
                    .Where(e => e.Slot == WorldgenSlot.Init && string.Equals(e.WorldType, worldType, StringComparison.Ordinal))
                    .Select(e => e.Handler)
                    .OfType<Action>()
                : Enumerable.Empty<Action>();
            var unstagedInits = !string.IsNullOrEmpty(worldType) && events.WorldgenHandlers.TryGetValue(worldType, out var wgh)
                ? wgh.OnInitWorldGen
                    .Cast<Delegate>()
                    .Except(side.WorldgenInitBefore ?? Array.Empty<Delegate>())
                    .OfType<Action>()
                : Enumerable.Empty<Action>();
            var newInits = stagedInits.Concat(unstagedInits).ToList();

            var chunkThread = EngineAccess.Field(typeof(ServerMain), "chunkThread")?.GetValue(server) as Vintagestory.Server.ChunkServerThread;
            var provider = chunkThread == null
                ? null
                : EngineAccess.Field(typeof(Vintagestory.Server.ChunkServerThread), "loadsavegame")?.GetValue(chunkThread) as IChunkProviderThread;
            bool committed = false;
            try
            {
                if (provider != null)
                {
                    foreach (var h in newAccessors)
                    {
                        if (firstJoin) RunStartup("GetWorldgenBlockAccessor", () => h(provider));
                        else Run("GetWorldgenBlockAccessor", () => h(provider));
                    }
                }
                foreach (var h in newInits)
                {
                    if (firstJoin) RunStartup("InitWorldGenerator", () => h());
                    else Run("InitWorldGenerator", () => h());
                }
                CommitWorldgenDelegates(events, side);
                committed = true;
            }
            finally
            {
                if (!committed) StageWorldgenDelegates(events, side);
            }
        }

        /// <summary>
        /// What a server has been through when a client starts, up to the player's arrival. It comes before the mod's client
        /// step, which can send: a message has to find what the mod loads here.
        /// </summary>
        static void ReplayServer(ICoreServerAPI sapi, Side side)
        {
            var events = ServerManager();
            ReplayWorldgen(sapi, side, firstJoin: true);
            // Each run phase the world has passed, in order, for the handlers this mod added.
            foreach (var phase in Enum.GetValues<EnumServerRunPhase>().Distinct().Where(p => p >= EnumServerRunPhase.AssetsReady && p <= EnumServerRunPhase.RunGame).OrderBy(p => p))
            {
                if (!events.serverRunPhaseDelegates.TryGetValue(phase, out var list)) continue;
                foreach (var h in list.Skip(side.RunPhasesBefore.GetValueOrDefault(phase)).ToList())
                    RunStartup($"run phase {phase}", () => h());
            }
            Replay<Action>(events, side, "OnSaveGameLoaded", h => h());
            foreach (var player in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>())
                Replay<PlayerDelegate>(events, side, "OnPlayerJoin", h => h(player));
        }

        /// <summary>The player is in the world. At an ordinary start, too, this comes after the client's own start.</summary>
        static void ReplayPlaying(ICoreServerAPI sapi, Side side)
        {
            var events = ServerManager();
            foreach (var player in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>())
            {
                Replay<PlayerDelegate>(events, side, "OnPlayerNowPlaying", h => h(player));
                Replay<PlayerDelegate>(events, side, "OnPlayerReady", h => h(player));
            }
        }

        /// <summary>Client: AssetsLoaded and StartClientSide, then the events it missed, in the client's start order.</summary>
        internal static void FinishClient(ICoreClientAPI capi, Side side, bool firstJoin)
        {
            var loader = (ModLoader)capi.ModLoader;
            var events = (Vintagestory.Client.NoObf.ClientEventAPI)capi.Event;
            ModSwap.OrDrawNothing(capi, side.Mod.Assembly, () =>
            {
                Phase(capi, side, ModRunPhase.AssetsLoaded);
                Phase(capi, side, ModRunPhase.Normal);
                AddSystems(loader, side.Systems);
                // Here an ordinary start has the server's channel list, so a mod can send in every event below.
                ModSwap.CheckChannelNames(capi.Network, side.ChannelsBefore);
                ConnectChannels(capi, () => Replay<Action>(events, side, "BlockTexturesLoaded", h => h(), firstJoin));
                if (firstJoin)
                {
                    var me = capi.World.Player;
                    Replay<PlayerEventDelegate>(events, side, "PlayerJoin", h => h(me));
                    Replay<PlayerEventDelegate>(events, side, "PlayerEntitySpawn", h => h(me));
                }
                Phase(capi, side, ModRunPhase.AssetsFinalize);
                if (firstJoin) Replay<Action>(events, side, "LevelFinalize", h => h());
            });
        }

        static void AddSystems(ModLoader loader, List<ModSystem> started)
        {
            var field = EngineAccess.Field(typeof(ModLoader), "enabledSystems");
            field.SetValue(loader, ((List<ModSystem>)field.GetValue(loader)).Concat(started).ToList());
        }

        /// <summary>The server sends its channel list only when a player joins; this sends it again to each player.</summary>
        internal static void SendChannels(ICoreServerAPI sapi)
        {
            var net = (Vintagestory.Server.NetworkAPI)sapi.Network;
            foreach (var player in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>()) net.SendChannelsPacket(player);
        }

        static readonly MethodInfo takeChannels = EngineAccess.Method(typeof(Vintagestory.Client.NoObf.NetworkAPI), "HandleChannelsPacket"),
            takeMessage = EngineAccess.Method(typeof(Vintagestory.Client.NoObf.NetworkAPI), "HandleCustomPacket"),
            takeUdpMessage = EngineAccess.Method(typeof(Vintagestory.Client.NoObf.NetworkAPI), "HandleCustomUdpPacket");
        static readonly FieldInfo waiting = EngineAccess.Field(typeof(Vintagestory.Client.NoObf.NetworkAPI), "earlyPackets"),
            waitingUdp = EngineAccess.Field(typeof(Vintagestory.Client.NoObf.NetworkAPI), "earlyUdpPackets");

        /// <summary>The client takes in the server's channels at once. The list the server sends comes some frames later.</summary>
        /// <param name="beforeMessages">Can send already. The messages that came meanwhile are handed out after it, as at an ordinary start.</param>
        static void ConnectChannels(ICoreClientAPI capi, Action beforeMessages)
        {
            // What a handler throws is told as it is.
            void Call(MethodInfo method, object packet) => method.Invoke(capi.Network, BindingFlags.DoNotWrapExceptions, null, new[] { packet }, null);
            var queue = (Queue<Packet_Server>)waiting.GetValue(capi.Network);
            var queueUdp = (Queue<Packet_CustomPacket>)waitingUdp.GetValue(capi.Network);
            var messages = queue.ToArray();
            var messagesUdp = queueUdp.ToArray();
            queue.Clear();
            queueUdp.Clear();
            var all = ModSwap.Channels(GameAccess.Server.Network).ToLookup(c => c.Field == "channelsUdp");
            var list = new Packet_NetworkChannels();
            list.SetChannelIds(all[false].Select(c => c.Id).ToArray());
            list.SetChannelNames(all[false].Select(c => c.Channel.ChannelName).ToArray());
            list.SetChannelUdpIds(all[true].Select(c => c.Id).ToArray());
            list.SetChannelUdpNames(all[true].Select(c => c.Channel.ChannelName).ToArray());
            Call(takeChannels, new Packet_Server { Id = 56, NetworkChannels = list });
            try { beforeMessages(); }
            catch
            {
                // Some are for other mods. They wait on, for the list that is sent once the old build is back.
                foreach (var m in messages) queue.Enqueue(m);
                foreach (var m in messagesUdp) queueUdp.Enqueue(m);
                channelsArrived.SetValue(capi.Network, false);
                throw;
            }
            foreach (var m in messages) Call(takeMessage, m);
            foreach (var m in messagesUdp) Call(takeUdpMessage, m);
        }

        internal static ServerEventManager ServerManager() => ((ServerMain)GameAccess.ServerWorld).ModEventManager;

        static Dictionary<string, Delegate[]> Snapshot(ICoreAPI api)
        {
            object owner = api is ICoreServerAPI ? ServerManager() : api.Event;
            var names = api is ICoreServerAPI ? ServerEvents : ClientEvents;
            return names.ToDictionary(n => n, n => Handlers(owner, n));
        }

        static Delegate[] Handlers(object owner, string name) =>
            (EngineAccess.Field(owner.GetType(), name)?.GetValue(owner) as Delegate)?.GetInvocationList() ?? Array.Empty<Delegate>();

        /// <summary>Calls the handlers of an event that were added since the snapshot, and no others.</summary>
        static void Replay<T>(object owner, Side side, string name, Action<T> call, bool firstJoin = true) where T : Delegate
        {
            var before = side.Before.GetValueOrDefault(name) ?? Array.Empty<Delegate>();
            foreach (var h in Handlers(owner, name).Except(before).OfType<T>())
            {
                if (firstJoin) RunStartup(name, () => call(h));
                else Run(name, () => call(h));
            }
        }

        static void RunStartup(string what, Action call)
        {
            try { call(); }
            catch (Exception e)
            {
                throw new InvalidOperationException($"Startup replay of {what} failed. {e.Message}", e);
            }
        }

        internal static void Run(string what, Action call)
        {
            try { call(); }
            catch (Exception e) { Failures.Add($"a handler of {what} threw", e); }
        }

        /// <summary>Every file under the staged copy's assets, as added: the content pass a newly saved file takes.</summary>
        static List<AssetChange> StagedAssets(string staged)
        {
            var root = Path.Combine(staged, "assets");
            if (!Directory.Exists(root)) return new List<AssetChange>();
            return Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                            .Select(f => (file: f, loc: LiveMod.AssetOf(root, f)))
                            .Where(x => x.loc != null)
                            .Select(x => new AssetChange(x.loc, null, File.ReadAllBytes(x.file)))
                            .ToList();
        }

        // ------------------------------------------------------------------ the world's record

        public static List<Recorded> Read(byte[] data)
        {
            if (data == null || data.Length == 0) return new List<Recorded>();
            return JsonConvert.DeserializeObject<List<Recorded>>(Encoding.UTF8.GetString(data))
                ?? throw new InvalidDataException("Invalid world source list.");
        }
    }
}
