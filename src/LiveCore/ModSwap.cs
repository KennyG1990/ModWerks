using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.Server;

namespace VsLive
{
    /// <summary>
    /// Moves a mod that is in the world onto a new build of itself, for the code changes .NET cannot
    /// apply in place. On each side the old build's systems save, are disposed, and everything they left in the engine
    /// is swept out. The new build's systems then start as a joining mod's do. Its types are made anew on
    /// their ids and its block entities and entities go through the engine's own save and load.
    /// Rebinding handlers does not simulate a world load or player arrival.
    /// </summary>
    public static class ModSwap
    {
        const int Wait = 120_000;
        static readonly ConditionalWeakTable<ModContainer, object> tornDown = new();
        static readonly object Marker = new();

        sealed record Departed(ModContainer OldMod, Assembly Outgoing, HashSet<(string Field, int Id)> ChannelsBefore, Dictionary<Type, string> OldEntityBehaviors);

        /// <summary>Why the mod cannot move to a new build, or null. Checked before anything changes.</summary>
        public static async Task<string> Refusal(Assembly old, string stagedDir = null)
        {
            var name = old.GetName().Name;
            EnumAppSide? stagedSide = null;
            if (!string.IsNullOrWhiteSpace(stagedDir))
            {
                var manifest = Path.Combine(stagedDir, "modinfo.json");
                if (File.Exists(manifest))
                {
                    try
                    {
                        var info = Newtonsoft.Json.JsonConvert.DeserializeObject<ModInfo>(File.ReadAllText(manifest));
                        if (info != null) stagedSide = info.Side;
                    }
                    catch { }
                }
            }

            var (serverRefusal, serverFound) = await GameAccess.OnServer(sapi =>
            {
                foreach (var mc in ((ModLoader)sapi.ModLoader).Mods.OfType<ModContainer>())
                {
                    if (mc.Assembly == null || mc.Assembly == old) continue;
                    if (mc.Assembly.GetReferencedAssemblies().Any(r => r.Name == name))
                        return ($"mod {mc.Info?.ModID} is built against {name} and would keep the old build's types; rebuild it with this one (not live yet)", false);
                }
                try
                {
                    foreach (var entity in sapi.World.LoadedEntities.Values)
                        if (entity is EntityAgent { MountedOn: BlockEntity } && OldEntity(entity, old))
                            BedPassenger.Capture(sapi.World, entity);
                }
                catch (InvalidOperationException error) { return (error.Message, false); }
                var serverMc = ((ModLoader)sapi.ModLoader).Mods.OfType<ModContainer>().FirstOrDefault(m => m.Assembly == old);
                if (serverMc != null && stagedSide.HasValue && serverMc.Info != null && serverMc.Info.Side != stagedSide.Value)
                    return ($"its side changed from {serverMc.Info.Side} to {stagedSide.Value}; restart the world for that change", true);
                return ((string)null, serverMc != null);
            }, Wait);
            if (serverRefusal != null) return serverRefusal;

            var (clientRefusal, clientFound) = await GameAccess.OnClient(capi =>
            {
                foreach (var mc in ((ModLoader)capi.ModLoader).Mods.OfType<ModContainer>())
                {
                    if (mc.Assembly == null || mc.Assembly == old) continue;
                    if (mc.Assembly.GetReferencedAssemblies().Any(r => r.Name == name))
                        return ($"mod {mc.Info?.ModID} is built against {name} and would keep the old build's types; rebuild it with this one (not live yet)", false);
                }
                var clientMc = ((ModLoader)capi.ModLoader).Mods.OfType<ModContainer>().FirstOrDefault(m => m.Assembly == old);
                if (clientMc != null && stagedSide.HasValue && clientMc.Info != null && clientMc.Info.Side != stagedSide.Value)
                    return ($"its side changed from {clientMc.Info.Side} to {stagedSide.Value}; restart the world for that change", true);
                return ((string)null, clientMc != null);
            }, Wait);
            if (clientRefusal != null) return clientRefusal;

            return serverFound || clientFound ? null : $"{name} is not in this world";
        }

        /// <summary>Moves the mod from <paramref name="old"/> to the build the engine now gets for its staged folder.</summary>
        public static async Task<List<string>> Swap(LiveMod mod, Assembly old, Assembly restoring = null)
        {
            await ModJoin.OneAtATime.WaitAsync();
            var lines = new List<string>();
            var watch = Stopwatch.StartNew();
            var times = new List<string>();
            void Lap(string phase) { times.Add($"{phase} {watch.ElapsedMilliseconds}"); watch.Restart(); }
            string step = "server teardown";
            bool channelsHeld = restoring != null; // The failed pass may have left the client waiting.
            try
            {
                var serverDeparted = await GameAccess.OnServer(sapi => Teardown(sapi, mod, old, lines, restoring), Wait);
                step = "client teardown";
                var clientDeparted = await GameAccess.OnClient(capi =>
                {
                    var departed = Teardown(capi, mod, old, lines, restoring);
                    if (departed != null || serverDeparted != null)
                    {
                        EngineAccess.Field(typeof(Vintagestory.Client.NoObf.NetworkAPI), "serverChannelsReceived").SetValue(capi.Network, false);
                        channelsHeld = true;
                    }
                    return departed;
                }, Wait);
                if (serverDeparted == null && clientDeparted == null)
                    throw new InvalidOperationException($"{mod.Name} is not loaded on the Server or Client");
                if (serverDeparted != null && clientDeparted == null && serverDeparted.OldMod.Info.Side.Is(EnumAppSide.Client))
                    throw new InvalidOperationException($"{mod.Name} is not loaded on the Client");
                if (clientDeparted != null && serverDeparted == null && clientDeparted.OldMod.Info.Side.Is(EnumAppSide.Server))
                    throw new InvalidOperationException($"{mod.Name} is not loaded on the Server");

                step = "harmony sweep";
                int harmonySwept = await GameAccess.OnServer(_ =>
                {
                    int total = 0;
                    foreach (var asm in new[] { old, serverDeparted?.Outgoing, clientDeparted?.Outgoing }.Where(a => a != null).Distinct())
                        total += SweepHarmony(asm);
                    return total;
                }, Wait);
                if (harmonySwept > 0) lines.Add($"swept {harmonySwept} Harmony patches");

                step = "server systems";
                ModJoin.Side server = serverDeparted != null ? await GameAccess.OnServer(sapi => Enter(sapi, mod, serverDeparted, restoring), Wait) : null;
                Lap("server");
                step = "client systems";
                ModJoin.Side client = clientDeparted != null ? await GameAccess.OnClient(capi => Enter(capi, mod, clientDeparted, restoring), Wait) : null;
                Lap("client");

                // Every type file goes through the content pass, unchanged, so each type is made again from the class
                // registry, which now names the new build's classes. Block entities are rebuilt with their data.
                step = "types";
                var types = TypeFiles(mod.OutDir);
                if (types.Count > 0 && server != null) await LiveContent.Apply(types);   // the client has its types from the server
                Lap($"types ({types.Count} files)");

                step = "entities";
                var clientOld = await GameAccess.OnClient(capi => OldEntityIds(capi.World.LoadedEntities.Values, old), Wait);
                var (moved, serverRemovals) = await GameAccess.OnServer(sapi => MoveOnServer(sapi, old, server?.Mod?.Assembly, server?.OldEntityBehaviors, clientOld, lines), Wait);
                var clientRemovals = await GameAccess.OnClient(capi => MoveOnClient(capi, old, client?.Mod?.Assembly, client?.OldEntityBehaviors, moved, lines), Wait);
                Lap($"entities ({moved.Count})");

                step = "starting the new systems";
                if (server != null)
                    await GameAccess.OnServer(sapi => { ModJoin.FinishServer(sapi, server, firstJoin: false); CheckChannelNames(sapi.Network, server.ChannelsBefore); return 0; }, Wait);
                if (client != null)
                    await GameAccess.OnClient(capi => { ModJoin.FinishClient(capi, client, firstJoin: false); HeldMod.End(capi, client.Mod.Info.ModID); return 0; }, Wait);
                await GameAccess.OnServer(sapi => { if (server != null) HeldMod.End(sapi, server.Mod.Info.ModID); ModJoin.SendChannels(sapi); return 0; }, Wait);
                channelsHeld = false;
                // Reverse maps are still needed while existing entities are saved and moved.
                if (server != null)
                    await GameAccess.OnServer(sapi => { DetachPlayerBehaviors(sapi, old, serverRemovals, lines); return ReleaseTypes(sapi, old); }, Wait);
                if (client != null)
                    await GameAccess.OnClient(capi => { DetachPlayerBehaviors(capi, old, clientRemovals, lines); return ReleaseTypes(capi, old); }, Wait);
                Lap("systems");

                lines.Insert(0, $"{server?.Systems.Count ?? 0} server and {client?.Systems.Count ?? 0} client systems started");
                lines.Add("ms: " + string.Join(", ", times));
                return lines;
            }
            catch (Exception e)
            {
                throw new InvalidOperationException($"rebuild stopped at {step}: {e.Message}", e);
            }
            finally
            {
                // A failed candidate is followed by the restoring swap. Its timers stay held until then, and its
                // half-built channel list is not sent: that can release queued messages to it.
                if (channelsHeld && restoring != null)
                {
                    try { await GameAccess.OnServer(sapi => { ModJoin.SendChannels(sapi); return 0; }, Wait); }
                    catch (Exception e) { Failures.Add("channel list not sent again after a failed rebuild", e); }
                }
                ModJoin.OneAtATime.Release();
            }
        }

        /// <summary>
        /// One side's departure before either side starts the next build: the old systems save and are disposed once,
        /// side-local handlers are swept, and channels/behaviors are prepared before Harmony and new systems start.
        /// </summary>
        static Departed Teardown(ICoreAPI api, LiveMod mod, Assembly old, List<string> lines, Assembly restoring)
        {
            var loader = (ModLoader)api.ModLoader;
            // A failure can happen between sides, with only one already on the candidate.
            if (restoring != null && !loader.Mods.OfType<ModContainer>().Any(m => m.Assembly == old)) old = restoring;
            var oldMod = loader.Mods.OfType<ModContainer>().FirstOrDefault(m => m.Assembly == old);
            if (oldMod == null) return null;
            var oldSystems = oldMod.Systems.ToList();
            HeldMod.Begin(api, oldMod.Info.ModID, old);   // its items and creatures stand in the world until the new build has them

            // Their world data goes into the save, as when the world is saved.
            if (api is ICoreServerAPI && restoring == null)
            {
                var saved = Handlers(ModJoin.ServerManager(), "OnGameWorldBeingSaved").OfType<Action>().Where(h => FromOld(h, old)).ToList();
                foreach (var h in saved) ModJoin.Run("OnGameWorldBeingSaved", h);
            }
            if (tornDown.TryAdd(oldMod, Marker))
                loader.RunModPhase(ref oldSystems, ModRunPhase.Dispose);
            var enabled = EngineAccess.Field(typeof(ModLoader), "enabledSystems");
            enabled.SetValue(loader, ((List<ModSystem>)enabled.GetValue(loader)).Except(oldMod.Systems).ToList());

            var swept = Sweep(api, old, sweepCommands: true, sweepHarmony: false);
            lines.Add($"{api.Side.ToString().ToLowerInvariant()}: {oldSystems.Count} old systems disposed" + (swept.Count > 0 ? ", swept " + string.Join(", ", swept.Select(kv => $"{kv.Value} {kv.Key}")) : ""));

            RemoveOwnedChannels(api.Network, old);
            var channelsBefore = ChannelIds(api.Network);
            var oldEntityBehaviors = PrepareEntityBehaviors(api, old, restoring);
            if (api is ICoreServerAPI) PrepareAiTasks(old, restoring);
            return new Departed(oldMod, old, channelsBefore, oldEntityBehaviors);
        }

        /// <summary>Loads the new build's container onto the side and runs Pre and Start after both sides tore down.</summary>
        static ModJoin.Side Enter(ICoreAPI api, LiveMod mod, Departed departed, Assembly restoring)
        {
            var side = ModJoin.Load(api, mod.OutDir, replacing: departed.OldMod);
            CheckChannelNames(api.Network, departed.ChannelsBefore);
            if (restoring != null ? side.Mod.Assembly != restoring : side.Mod.Assembly == departed.Outgoing)
                throw new InvalidOperationException("the engine gave the wrong build");
            side.ChannelsBefore = departed.ChannelsBefore;
            side.OldEntityBehaviors = departed.OldEntityBehaviors;
            return side;
        }

        // ------------------------------------------------------------------ the sweep

        // ClassRegistry.RegisterentityBehavior inserts via Dictionary.Add and skips if the type
        // already exists in reverse. Clear outgoing forward names before Start(), and clear
        // restoring from both maps when rolling back a failed candidate.
        static Dictionary<Type, string> PrepareEntityBehaviors(ICoreAPI api, Assembly old, Assembly restoring)
        {
            var registry = (ClassRegistry)EngineAccess.Field(typeof(ClassRegistryAPI), "registry").GetValue(api.ClassRegistry);
            var forward = registry.entityBehaviorClassNameToTypeMapping;
            var reverse = registry.entityBehaviorTypeToClassNameMapping;
            var names = new Dictionary<Type, string>();
            foreach (var pair in reverse)
                if (pair.Key.Assembly == old || (restoring != null && pair.Key.Assembly == restoring))
                    names[pair.Key] = pair.Value;
            foreach (var key in forward.Where(p => p.Value.Assembly == old || (restoring != null && p.Value.Assembly == restoring)).Select(p => p.Key).ToArray())
                forward.Remove(key);
            if (restoring != null)
                foreach (var key in reverse.Keys.Where(t => t.Assembly == restoring).ToArray())
                    reverse.Remove(key);
            return names;
        }

        internal static int ReleaseTypes(ICoreAPI api, Assembly old)
        {
            var registry = (ClassRegistry)EngineAccess.Field(typeof(ClassRegistryAPI), "registry").GetValue(api.ClassRegistry);
            int removed = 0;
            foreach (var field in typeof(ClassRegistry).GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (field.GetValue(registry) is Dictionary<Type, string> reverse)
                    foreach (var key in reverse.Keys.Where(t => t.Assembly == old).ToArray())
                        if (reverse.Remove(key)) removed++;
                if (field.GetValue(registry) is Dictionary<string, Type> forward)
                    foreach (var pair in forward.Where(p => p.Value.Assembly == old).ToArray())
                        if (forward.Remove(pair.Key)) removed++;
            }
            if (api is ICoreServerAPI) removed += ReleaseAiTasks(old);
            return removed;
        }

        static Type AiTaskRegistryType() =>
            EngineAccess.TypeIn(AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "VSEssentials"), "Vintagestory.GameContent.AiTaskRegistry");

        static void PrepareAiTasks(Assembly old, Assembly restoring)
        {
            var reg = AiTaskRegistryType();
            if (reg == null) return;
            if (EngineAccess.Field(reg, "TaskTypes")?.GetValue(null) is Dictionary<string, Type> taskTypes)
                foreach (var key in taskTypes.Where(p => p.Value?.Assembly == old || (restoring != null && p.Value?.Assembly == restoring)).Select(p => p.Key).ToArray())
                    taskTypes.Remove(key);
        }

        static int ReleaseAiTasks(Assembly old)
        {
            if (old == null) return 0;
            var reg = AiTaskRegistryType();
            if (reg == null) return 0;
            int removed = 0;
            if (EngineAccess.Field(reg, "TaskTypes")?.GetValue(null) is Dictionary<string, Type> taskTypes)
                foreach (var pair in taskTypes.Where(p => p.Value?.Assembly == old).ToArray())
                    if (taskTypes.Remove(pair.Key)) removed++;
            if (EngineAccess.Field(reg, "TaskCodes")?.GetValue(null) is Dictionary<Type, string> taskCodes)
                foreach (var key in taskCodes.Keys.Where(t => t?.Assembly == old).ToArray())
                    if (taskCodes.Remove(key)) removed++;
            return removed;
        }

        internal static bool FromOld(Delegate d, Assembly old) =>
            d.GetInvocationList().Any(x => x.Method.DeclaringType?.Assembly == old || x.Target?.GetType().Assembly == old);

        static bool IsOld(object o, Assembly old) => o != null && o.GetType().Assembly == old;

        internal static bool DrawnBy(IRenderer renderer, Assembly code) =>
            IsOld(renderer, code) || renderer is DummyRenderer { action: not null } dummy && FromOld(dummy.action, code);

        static IEnumerable<Delegate> Handlers(object owner, string name) =>
            (EngineAccess.Field(owner.GetType(), name)?.GetValue(owner) as Delegate)?.GetInvocationList() ?? Enumerable.Empty<Delegate>();

        static T TryGet<T>(Func<T> getter) where T : class
        {
            try { return getter(); }
            catch (NotImplementedException) { return null; }
        }

        static ServerMain TryServer(ICoreAPI api) =>
            TryGet(() => api?.World as ServerMain) ?? GameAccess.ServerWorld as ServerMain;

        static ClientMain TryClient(ICoreAPI api) =>
            TryGet(() => api?.World as ClientMain);

        internal static IEnumerable<object> EventOwners(ICoreAPI api)
        {
            if (api == null) return Enumerable.Empty<object>();
            var owners = new List<object>();
            if (TryGet(() => api.Event) is object evt) owners.Add(evt);
            if (api is ICoreServerAPI)
            {
                var server = TryServer(api);
                if (server != null)
                {
                    owners.Add(server.ModEventManager);
                    owners.Add(server.EventManager);
                }
            }
            else if (api is ICoreClientAPI capi)
            {
                var cm = TryClient(capi);
                if (cm?.eventManager != null) owners.Add(cm.eventManager);
                if (TryGet(() => capi.Input) is object input) owners.Add(input);
                owners.Add(Vintagestory.Client.ScreenManager.hotkeyManager);
            }
            else
            {
                var cm = TryClient(api);
                if (cm?.eventManager != null) owners.Add(cm.eventManager);
            }
            return owners.Where(o => o != null).Distinct();
        }

        // Use the engine's IDs to retire whole timers. A multicast handler
        // can include a different mod, so keep the remaining delegates in order.
        static bool Prune<T>(ref T handler, Assembly old) where T : Delegate
        {
            if (handler == null || !FromOld(handler, old)) return false;
            var keep = handler.GetInvocationList().Where(d => !FromOld(d, old)).ToArray();
            handler = (T)Delegate.Combine(keep);
            return handler == null;
        }

        // ServerEventAPI.Timer wraps each mod Action in a compiler closure inside VintagestoryLib,
        // so inspect compiler-generated closure fields for delegates pointing into old.
        static bool IsOldTimerTick(Delegate d, Assembly old)
        {
            if (d == null) return false;
            if (FromOld(d, old)) return true;
            return d.GetInvocationList().Any(x =>
                x.Target != null
                && x.Target.GetType().IsDefined(typeof(CompilerGeneratedAttribute), false)
                && x.Target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Any(f => f.GetValue(x.Target) is Delegate inner && FromOld(inner, old)));
        }

        internal static (int Ticks, int Calls) SweepTimers(ICoreAPI api, Assembly old)
        {
            if (api == null || old == null) return (0, 0);
            int ticks = 0, calls = 0;
            foreach (var em in EventOwners(api).OfType<EventManager>())
            {
                object Field(string name) => EngineAccess.Field(typeof(EventManager), name)?.GetValue(em)
                    ?? throw new InvalidOperationException("Cannot verify scheduled work in " + name);
                // Snapshot lists before deregistration changes their indices.
                foreach (var l in ((IList)Field("GameTickListenersEntity")).OfType<GameTickListener>().ToArray())
                {
                    Prune(ref l.ErrorHandler, old);
                    if (Prune(ref l.Handler, old)) { em.RemoveGameTickListener(l.ListenerId); ticks++; }
                }
                foreach (var l in ((IList)Field("GameTickListenersBlock")).OfType<GameTickListenerBlock>().ToArray())
                {
                    Prune(ref l.ErrorHandler, old);
                    bool removed = Prune(ref l.Handler, old) | Prune(ref l.HandlerBare, old);
                    if (removed && l.Handler == null && l.HandlerBare == null)
                    {
                        em.RemoveGameTickListener(l.ListenerId);
                        ticks++;
                    }
                }
                var ordinary = (IDictionary)Field("DelayedCallbacksEntity");
                foreach (var c in ordinary.Values.Cast<DelayedCallback>().ToArray())
                    if (Prune(ref c.Handler, old)) { em.RemoveDelayedCallback(c.ListenerId); calls++; }
                var delayed = (IList)Field("DelayedCallbacksBlock");
                var unique = (IDictionary)Field("SingleDelayedCallbacksBlock");
                foreach (var c in delayed.Cast<DelayedCallbackBlock>().Concat(unique.Values.Cast<DelayedCallbackBlock>()).ToArray())
                    if (Prune(ref c.Handler, old)) { em.RemoveDelayedCallback(c.ListenerId); calls++; }
            }
            if (api is ICoreServerAPI)
            {
                var server = TryServer(api);
                if (server?.Timers != null)
                    foreach (var kv in server.Timers.ToList())
                    {
                        var tick = kv.Value;
                        if (tick == null || !IsOldTimerTick(tick, old)) continue;
                        var keep = tick.GetInvocationList().Where(d => !IsOldTimerTick(d, old)).ToArray();
                        if (keep.Length == 0) server.Timers.Remove(kv.Key);
                        else server.Timers[kv.Key] = (Vintagestory.Server.Timer.Tick)Delegate.Combine(keep);
                        ticks++;
                    }
            }
            return (ticks, calls);
        }

        internal static int SweepHarmony(Assembly old)
        {
            if (old == null) return 0;
            int removed = 0;
            foreach (var original in Harmony.GetAllPatchedMethods().ToList())
            {
                var info = Harmony.GetPatchInfo(original);
                if (info == null) continue;
                foreach (var p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers).ToList())
                    if (p.PatchMethod?.DeclaringType?.Assembly == old)
                    {
                        new Harmony(p.owner).Unpatch(original, p.PatchMethod);
                        removed++;
                    }
            }
            return removed;
        }

        /// <summary>
        /// Takes out of one side every handler, tick listener, callback, renderer, dialog, hotkey handler, command and
        /// Harmony patch that points into the old build, and returns how many of each.
        /// </summary>
        internal static Dictionary<string, int> Sweep(ICoreAPI api, Assembly old, bool sweepCommands = true, bool sweepHarmony = true)
        {
            var n = new Dictionary<string, int>();
            void Count(string what, int k = 1) { if (k > 0) n[what] = n.GetValueOrDefault(what) + k; }

            Count("event handlers", SweepEvents(api, old));
            var timers = SweepTimers(api, old);
            Count("tick listeners", timers.Ticks);
            Count("callbacks", timers.Calls);

            var chatCommands = TryGet(() => api?.ChatCommands);
            if (sweepCommands && chatCommands != null && EngineAccess.Field(chatCommands.GetType(), "ichatCommands")?.GetValue(chatCommands) is IDictionary commands)
                foreach (var key in commands.Keys.Cast<object>().ToList())
                    if (PointsInto(commands[key], old, 3)) { commands.Remove(key); Count("commands"); }

            if (api is ICoreClientAPI capi)
            {
                var clientHooks = SweepClientHooks(capi, old);
                Count("renderers", clientHooks.Renderers);
                Count("dialogs", clientHooks.Dialogs);
                Count("hotkey handlers", clientHooks.Hotkeys);
                Count("composers", clientHooks.Composers);
            }

            // Harmony patches are process-wide: the server side takes them out for both.
            if (sweepHarmony && api is ICoreServerAPI)
                Count("Harmony patches", SweepHarmony(old));
            return n;
        }

        /// <summary>
        /// A step of a client start. When it fails, what the mod draws and shows so far goes in the same turn: the next frame
        /// would draw a mod that is not complete, and an error there ends the game.
        /// </summary>
        internal static void OrDrawNothing(ICoreClientAPI capi, Assembly code, Action step)
        {
            try { step(); }
            catch
            {
                try { SweepClientHooks(capi, code); }
                catch (Exception e) { Failures.Add("what a mod draws was not taken out after its start failed", e); }
                throw;
            }
        }

        internal static (int Renderers, int Dialogs, int Hotkeys, int Composers) SweepClientHooks(ICoreClientAPI capi, Assembly old)
        {
            if (capi == null || old == null) return (0, 0, 0, 0);
            int renderers = 0, dialogs = 0, hotkeys = 0, composers = 0;
            var em = TryClient(capi)?.eventManager;
            if (em?.renderersByStage != null)
                foreach (var list in em.renderersByStage)
                {
                    if (list == null) continue;
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        var renderer = EngineAccess.Field(list[i]?.GetType(), "Renderer")?.GetValue(list[i]);
                        if (IsOld(renderer, old))
                        {
                            list.RemoveAt(i);
                            try { (renderer as IDisposable)?.Dispose(); } catch (Exception) { }
                            renderers++;
                        }
                        else if (renderer is DummyRenderer dummy && dummy.action != null && FromOld(dummy.action, old))
                        {
                            renderers++;
                            if (Prune(ref dummy.action, old))
                            {
                                list.RemoveAt(i);
                                try { dummy.Dispose(); } catch (Exception) { }
                            }
                        }
                    }
                }
            if (TryGet(() => capi.Event) is ClientEventAPI clientEventApi
                && EngineAccess.Field(typeof(ClientEventAPI), "itemStackRenderersByTarget")?.GetValue(clientEventApi)
                    is Dictionary<int, ItemRenderDelegate>[][] itemRenderers)
                foreach (var byTarget in itemRenderers)
                {
                    if (byTarget == null) continue;
                    foreach (var dict in byTarget)
                    {
                        if (dict == null) continue;
                        foreach (var key in dict.Keys.ToList())
                        {
                            var d = dict[key];
                            if (d == null || !FromOld(d, old)) continue;
                            if (Prune(ref d, old)) dict.Remove(key);
                            else dict[key] = d;
                            renderers++;
                        }
                    }
                }
            var gui = TryGet(() => capi.Gui);
            if (gui != null)
            {
                var loaded = TryGet(() => gui.LoadedGuis);
                var opened = TryGet(() => gui.OpenedGuis);
                var oldDialogs = (loaded ?? Enumerable.Empty<GuiDialog>())
                    .Concat(opened ?? Enumerable.Empty<GuiDialog>())
                    .Where(d => IsOld(d, old))
                    .Distinct()
                    .ToList();
                var oldComposers = new HashSet<GuiComposer>(ReferenceEqualityComparer.Instance);
                foreach (var dialog in oldDialogs)
                {
                    if (dialog.Composers != null)
                        foreach (var comp in dialog.Composers.Values)
                            if (comp != null) oldComposers.Add(comp);
                }
                foreach (var dialog in oldDialogs)
                {
                    try { dialog.TryClose(); } catch (Exception) { }
                    try { dialog.Dispose(); } catch (Exception) { }
                    loaded?.Remove(dialog);
                    opened?.Remove(dialog);
                    dialogs++;
                }
                var cm = TryClient(capi);
                var dialogComposers = cm?.GuiComposers?.Composers;
                if (dialogComposers != null)
                {
                    foreach (var kv in dialogComposers.ToList())
                    {
                        var comp = kv.Value;
                        if (comp == null || (!oldComposers.Contains(comp) && !IsOldComposer(comp, old))) continue;
                        if (!oldComposers.Contains(comp))
                            try { comp.Dispose(); } catch (Exception) { }
                        dialogComposers.Remove(kv.Key);
                        composers++;
                    }
                }
                if (gui is GuiAPI guiApi && guiApi.guimgr != null)
                {
                    var prevField = EngineAccess.Field(typeof(GuiManager), "prevMousedOverDialog");
                    if (prevField?.GetValue(guiApi.guimgr) is GuiDialog prev && IsOld(prev, old))
                        prevField.SetValue(guiApi.guimgr, null);
                }
            }
            var hotKeys = Vintagestory.Client.ScreenManager.hotkeyManager != null
                ? TryGet(() => TryGet(() => capi.Input)?.HotKeys)
                : null;
            if (hotKeys != null)
                foreach (var hotkey in hotKeys.Values.ToList())
                    if (hotkey?.Handler != null && FromOld(hotkey.Handler, old))
                    {
                        var handler = hotkey.Handler;
                        Prune(ref handler, old);
                        hotkey.Handler = handler;
                        hotkeys++;
                    }
            if (shaderProgramsField?.GetValue(null) is ShaderProgram[] programs)
            {
                var idsByName = shaderIdsByNameField?.GetValue(null) as IDictionary<string, int>;
                for (int i = 0; i < programs.Length; i++)
                {
                    if (!IsOld(programs[i], old)) continue;
                    try { programs[i].Dispose(); } catch (Exception) { }
                    programs[i] = null;
                    if (idsByName != null)
                        foreach (var key in idsByName.Where(kv => kv.Value == i).Select(kv => kv.Key).ToList())
                            idsByName.Remove(key);
                    renderers++;
                }
            }
            return (renderers, dialogs, hotkeys, composers);
        }

        static readonly FieldInfo shaderProgramsField = EngineAccess.Field(typeof(ShaderRegistry), "shaderPrograms");
        static readonly FieldInfo shaderIdsByNameField = EngineAccess.Field(typeof(ShaderRegistry), "shaderIdsByName");
        static readonly FieldInfo composerInteractiveField = EngineAccess.Field(typeof(GuiComposer), "interactiveElements");
        static readonly FieldInfo composerStaticField = EngineAccess.Field(typeof(GuiComposer), "staticElements");

        static bool IsOldComposer(GuiComposer composer, Assembly old)
        {
            if (IsOld(composer, old)) return true;
            if (composer.OnFocusChanged != null && FromOld(composer.OnFocusChanged, old)) return true;
            foreach (var field in new[] { composerInteractiveField, composerStaticField })
            {
                if (field?.GetValue(composer) is IDictionary<string, GuiElement> dict)
                {
                    foreach (var el in dict.Values)
                        if (el != null && (IsOld(el, old) || HasOldDelegate(el, old)))
                            return true;
                }
            }
            return false;
        }

        static bool HasOldDelegate(object o, Assembly old)
        {
            for (var t = o.GetType(); t != null && t != typeof(object); t = t.BaseType)
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (f.GetValue(o) is Delegate d && FromOld(d, old))
                        return true;
            return false;
        }

        internal static int SweepEvents(ICoreAPI api, Assembly old)
        {
            if (api == null || old == null) return 0;
            if (api is ICoreServerAPI)
            {
                var server = TryServer(api);
                int SweepServer()
                {
                    int r = EventOwners(api).Sum(owner => SweepHandlers(owner, old));
                    var wgs = new[] { server?.ModEventManager?.WorldgenHandlers, server?.EventManager?.WorldgenHandlers }
                        .Where(d => d != null)
                        .SelectMany(d => d.Values)
                        .Where(wg => wg != null)
                        .Distinct();
                    foreach (var wg in wgs) r += SweepHandlers(wg, old);
                    return r;
                }
                if (server != null &&
                    (LiveContent.HasWorldgenDelegates(server.ModEventManager, old) ||
                     LiveContent.HasWorldgenDelegates(server.EventManager, old)))
                {
                    int pausedRemoved = 0;
                    LiveContent.WithWorldgenPaused(server, () => pausedRemoved = SweepServer());
                    return pausedRemoved;
                }
                return SweepServer();
            }
            int removed = EventOwners(api).Sum(owner => SweepHandlers(owner, old));
            if (api is ICoreClientAPI capi)
            {
                var links = TryGet(() => capi.LinkProtocols);
                if (links != null)
                    foreach (var key in links.Keys.ToList())
                    {
                        var d = links[key];
                        if (d == null || !FromOld(d, old)) continue;
                        if (Prune(ref d, old)) links.Remove(key);
                        else links[key] = d;
                        removed++;
                    }
                var cm = TryClient(capi);
                if (cm != null)
                {
                    var spawnerLock = EngineAccess.Field(typeof(ClientMain), "asyncParticleSpawnersLock")?.GetValue(cm);
                    if (EngineAccess.Field(typeof(ClientMain), "asyncParticleSpawners")?.GetValue(cm) is IList spawners)
                        lock (spawnerLock ?? spawners) removed += RemoveOld(spawners, old);
                    var retesselated = cm.eventManager?.OnChunkRetesselated;
                    if (retesselated != null)
                        foreach (var key in retesselated.Keys.ToList())
                        {
                            var list = retesselated[key];
                            if (list == null) continue;
                            for (int i = list.Count - 1; i >= 0; i--)
                            {
                                var listener = list[i];
                                if (listener?.Handler == null || !FromOld(listener.Handler, old)) continue;
                                if (Prune(ref listener.Handler, old)) list.RemoveAt(i);
                                removed++;
                            }
                            if (list.Count == 0) retesselated.Remove(key);
                        }
                }
                removed += SweepSettingWatchers(ClientSettings.Inst, old);
            }
            return removed;
        }

        static int SweepSettingWatchers(object settings, Assembly old)
        {
            if (settings == null) return 0;
            int removed = 0;
            foreach (var name in new[] { "BoolSettings", "IntSettings", "FloatSettings", "StringSettings", "StringListSettings" })
            {
                var sc = EngineAccess.Field(typeof(SettingsBaseNoObf), name)?.GetValue(settings);
                if (sc == null) continue;
                if (EngineAccess.Field(sc.GetType(), "Watchers")?.GetValue(sc) is not IList watchers) continue;
                for (int i = watchers.Count - 1; i >= 0; i--)
                {
                    var w = watchers[i];
                    if (w == null) continue;
                    var hf = EngineAccess.Field(w.GetType(), "handler");
                    if (hf?.GetValue(w) is Delegate d && FromOld(d, old))
                    {
                        if (Prune(ref d, old)) watchers.RemoveAt(i);
                        else hf.SetValue(w, d);
                        removed++;
                    }
                }
            }
            return removed;
        }

        /// <summary>Detach callbacks on the owning game thread without replacing the event manager.</summary>
        static int SweepHandlers(object owner, Assembly old)
        {
            int removed = 0;
            for (var t = owner.GetType(); t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    var value = f.GetValue(owner);
                    if (value is Delegate d)
                    {
                        var all = d.GetInvocationList();
                        var keep = all.Where(x => !FromOld(x, old)).ToArray();
                        if (keep.Length == all.Length) continue;
                        f.SetValue(owner, Delegate.Combine(keep));
                        removed += all.Length - keep.Length;
                    }
                    // PushEvent walks ordered records, not a delegate list.
                    // Keep the record, its filter and its priority when a multicast
                    // handler still has a subscriber belonging to another assembly.
                    else if (value is List<EventBusListener> bus)
                    {
                        for (int i = bus.Count - 1; i >= 0; i--)
                        {
                            var entry = bus[i];
                            if (entry?.handler == null || !FromOld(entry.handler, old)) continue;
                            if (Prune(ref entry.handler, old)) bus.RemoveAt(i);
                            removed++;
                        }
                    }
                    else if (value is IList list && IsDelegateList(f.FieldType)) removed += RemoveOld(list, old);
                    else if (value is IDictionary dict)
                        foreach (var key in dict.Keys.Cast<object>().ToList())
                        {
                            var v = dict[key];
                            if (v is Delegate dv && FromOld(dv, old))
                            {
                                if (Prune(ref dv, old)) dict.Remove(key);
                                else dict[key] = dv;
                                removed++;
                            }
                            else if (v is IList l && IsDelegateList(v.GetType())) removed += RemoveOld(l, old);
                        }
                    else if (value is Array arr)
                        foreach (var elem in arr)
                            if (elem is IList l && IsDelegateList(elem.GetType())) removed += RemoveOld(l, old);
                }
            }
            return removed;
        }

        static bool IsDelegateList(Type t) =>
            t.IsGenericType && t.GetGenericArguments().Length == 1 && typeof(Delegate).IsAssignableFrom(t.GetGenericArguments()[0]);

        static int RemoveOld(IList list, Assembly old)
        {
            int removed = 0;
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i] is Delegate d && FromOld(d, old))
                {
                    if (Prune(ref d, old)) list.RemoveAt(i);
                    else list[i] = d;
                    removed++;
                }
            return removed;
        }

        /// <summary>Whether an object, or a delegate or object it holds (a few levels down), is the old build's.</summary>
        static bool PointsInto(object o, Assembly old, int depth)
        {
            if (o == null) return false;
            if (o is Delegate d) return FromOld(d, old);
            if (IsOld(o, old)) return true;
            if (depth == 0 || o is string || o.GetType().IsPrimitive) return false;
            if (o is IDictionary dict) return dict.Values.Cast<object>().Any(v => PointsInto(v, old, depth - 1));
            if (o is IEnumerable seq && o is not IChatCommand) return seq.Cast<object>().Take(64).Any(v => PointsInto(v, old, depth - 1));
            for (var t = o.GetType(); t != null && t != typeof(object); t = t.BaseType)
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (!f.FieldType.IsValueType && PointsInto(f.GetValue(o), old, depth - 1)) return true;
            return false;
        }

        // ------------------------------------------------------------------ channels

        /// <summary>The channels a side has now, by id, as the engine keeps them (server: channels; client: clientchannels).</summary>
        internal static HashSet<(string Field, int Id)> ChannelIds(object net) =>
            Channels(net).Select(c => (c.Field, c.Id)).ToHashSet();

        internal sealed record ChannelEntry(string Field, int Id, NetworkChannelBase Channel, System.Func<int, bool> Remove);

        // The server's ordered tables implement only the generic IDictionary. A failed cast
        // must not silently turn a populated side into an empty snapshot.
        internal static IEnumerable<ChannelEntry> Channels(object net)
        {
            IEnumerable<ChannelEntry> Read<T>(string field) where T : NetworkChannelBase
            {
                if (EngineAccess.Field(net.GetType(), field)?.GetValue(net) is not IDictionary<int, T> table)
                    throw new InvalidOperationException($"Unable to inspect game network table {field}.");
                foreach (var pair in table)
                    yield return new ChannelEntry(field, pair.Key, pair.Value, table.Remove);
            }
            return net is Vintagestory.Server.NetworkAPI
                ? Read<Vintagestory.Server.NetworkChannel>("channels").Concat(Read<Vintagestory.Server.UdpNetworkChannel>("channelsUdp"))
                : Read<Vintagestory.Client.NoObf.NetworkChannel>("clientchannels").Concat(Read<Vintagestory.Client.NoObf.UdpNetworkChannel>("clientchannelsUdp"));
        }

        // GetChannel takes the first matching name. Remove an outgoing build's
        // channels BEFORE startup looks them up, including when restoring a failed candidate.
        // Match message types by assembly identity. A name alone never proves ownership.
        static void RemoveOwnedChannels(object net, Assembly outgoing)
        {
            var messages = EngineAccess.Field(typeof(NetworkChannelBase), "messageTypes");
            foreach (var entry in Channels(net).ToList())
            {
                var types = (Dictionary<Type, int>)messages.GetValue(entry.Channel);
                if (types.Count > 0 && types.Keys.All(type => type.Assembly == outgoing) && !entry.Remove(entry.Id))
                    throw new InvalidOperationException($"Could not detach {entry.Channel.ChannelName}.");
            }
        }

        internal static void CheckChannelNames(object net, HashSet<(string Field, int Id)> before)
        {
            var entries = Channels(net).ToList();
            bool Existing(ChannelEntry e) => before.Contains((e.Field, e.Id));
            var names = entries.Where(Existing).Select(e => (e.Field, e.Channel.ChannelName)).ToHashSet();
            foreach (var entry in entries.Where(e => !Existing(e)))
                if (!names.Add((entry.Field, entry.Channel.ChannelName)))
                    throw new InvalidOperationException($"Network channel {entry.Channel.ChannelName} is already registered in {entry.Field}.");
        }

        // ------------------------------------------------------------------ entities

        static bool OldEntity(Entity e, Assembly old) =>
            e is not EntityPlayer && (e.GetType().Assembly == old
                || (e.SidedProperties?.Behaviors?.Any(b => b.GetType().Assembly == old) ?? false)
                || HasOldAiTask(e, old));

        static bool HasOldAiTask(Entity e, Assembly old)
        {
            var behaviors = e.SidedProperties?.Behaviors;
            if (behaviors == null) return false;
            foreach (var b in behaviors)
            {
                if (b == null) continue;
                var t = b.GetType();
                var mgrProp = EngineAccess.Property(t, "TaskManager");
                object mgr = EngineAccess.Field(t, "TaskManager")?.GetValue(b)
                    ?? (mgrProp?.GetIndexParameters().Length == 0 ? mgrProp.GetValue(b) : null);
                if (mgr == null) continue;
                var allTasksProp = EngineAccess.Property(mgr.GetType(), "AllTasks");
                if (allTasksProp?.GetIndexParameters().Length == 0 && allTasksProp.GetValue(mgr) is IEnumerable tasks)
                    foreach (var task in tasks)
                        if (task?.GetType().Assembly == old) return true;
            }
            return false;
        }

        static HashSet<long> OldEntityIds(IEnumerable<Entity> entities, Assembly old) =>
            entities.Where(e => OldEntity(e, old)).Select(e => e.EntityId).ToHashSet();

        /// <summary>A moved entity as the client needs it: the server's new object's client bytes.</summary>
        public sealed record Moved(long Id, string Code, int SimulationRange, byte[] ClientData);

        /// <summary>
        /// Server: each entity whose class or a behavior is the old build's goes out of its chunk as an unload and comes
        /// back from its own bytes as a chunk load brings it, keeping its id (ServerMain.LoadEntity).
        /// </summary>
        static (List<Moved> Moved, List<PlayerBehaviorRemoval> Removals) MoveOnServer(ICoreServerAPI sapi, Assembly old, Assembly next,
            Dictionary<Type, string> oldEntityBehaviors, HashSet<long> clientOld, List<string> lines)
        {
            var server = (ServerMain)GameAccess.ServerWorld;
            var moved = new List<Moved>();
            var removals = MovePlayerBehaviors(sapi, old, next, oldEntityBehaviors, lines);
            foreach (var e in sapi.World.LoadedEntities.Values.Where(e => OldEntity(e, old) || clientOld.Contains(e.EntityId)).ToList())
            {
                var bed = BedPassenger.Capture(sapi.World, e);
                var data = new MemoryStream();
                e.ToBytes(new BinaryWriter(data), forClient: false);
                long chunk = e.InChunkIndex3d;
                server.DespawnEntity(e, new EntityDespawnData { Reason = EnumDespawnReason.Unload });
                server.EntityDespawnSendQueue.RemoveAll(kv => kv.Key == e);   // the client moves its own copy
                server.WorldMap.GetServerChunk(chunk)?.RemoveEntity(e.EntityId);

                var fresh = sapi.ClassRegistry.CreateEntity(e.Properties);
                fresh.FromBytes(new BinaryReader(new MemoryStream(data.ToArray())), false);
                server.WorldMap.GetServerChunk(chunk)?.AddEntity(fresh);
                if (!server.LoadEntity(fresh, chunk)) throw new InvalidOperationException($"entity {e.Code} ({e.EntityId}) did not load again; the server log says why");
                bed?.Transfer(sapi.World, fresh);

                var forClient = new MemoryStream();
                fresh.ToBytes(new BinaryWriter(forClient), forClient: true);
                moved.Add(new Moved(fresh.EntityId, fresh.Code.ToString(), fresh.SimulationRange, forClient.ToArray()));
            }
            if (moved.Count > 0) lines.Add($"{moved.Count} entities moved ({string.Join(", ", moved.GroupBy(m => m.Code).Select(g => $"{g.Count()} {g.Key}"))})");
            return (moved, removals);
        }

        /// <summary>Client: the old copy goes as a despawn packet takes it, and the new one comes as a spawn packet makes it.</summary>
        static List<PlayerBehaviorRemoval> MoveOnClient(ICoreClientAPI capi, Assembly old, Assembly next,
            Dictionary<Type, string> oldEntityBehaviors, List<Moved> moved, List<string> lines)
        {
            var removals = MovePlayerBehaviors(capi, old, next, oldEntityBehaviors, lines);
            RespawnMovedOnClient(capi, moved);
            return removals;
        }

        internal static void DespawnOnClient(ClientMain game, Entity had, EnumDespawnReason reason)
        {
            var gone = new EntityDespawnData { Reason = reason };
            game.eventManager?.TriggerEntityDespawn(had, gone);
            ClientChunk(game, had.InChunkIndex3d)?.RemoveEntity(had.EntityId);
            game.RemoveEntityRenderer(had);
            had.OnEntityDespawn(gone);
            game.LoadedEntities.Remove(had.EntityId);
        }

        internal static void RespawnMovedOnClient(ICoreClientAPI capi, List<Moved> moved)
        {
            var game = (ClientMain)capi.World;
            foreach (var m in moved)
            {
                BedPassenger bed = null;
                if (game.LoadedEntities.TryGetValue(m.Id, out var had))
                {
                    bed = BedPassenger.Capture(capi.World, had);
                    DespawnOnClient(game, had, EnumDespawnReason.Unload);
                }
                var type = game.GetEntityType(new AssetLocation(m.Code));
                if (type == null) throw new InvalidOperationException($"the client has no entity type {m.Code}");
                var fresh = capi.ClassRegistry.CreateEntity(type);
                fresh.SimulationRange = m.SimulationRange;
                fresh.Api = capi;
                fresh.FromBytes(new BinaryReader(new MemoryStream(m.ClientData)), isSync: true);
                long chunk = game.WorldMap.ChunkIndex3D(fresh.Pos);
                fresh.Initialize(type.Clone(), capi, chunk);
                fresh.AfterInitialized(onFirstSpawn: false);
                ClientChunk(game, chunk)?.AddEntity(fresh);
                game.LoadedEntities[fresh.EntityId] = fresh;
                bed?.Transfer(capi.World, fresh);
                game.eventManager?.TriggerEntityLoaded(fresh);
            }
        }

        // ------------------------------------------------------------------ player behaviors

        sealed record PlayerBehaviorRemoval(EntityPlayer Player, EntityBehavior Behavior);
        sealed record PlannedPlayerBehavior(int Index, EntityBehavior Old, System.Func<EntityPlayer, EntityBehavior> Create, JsonObject Config);

        static List<PlayerBehaviorRemoval> MovePlayerBehaviors(ICoreAPI api, Assembly old, Assembly next,
            Dictionary<Type, string> oldNames, List<string> lines)
        {
            var players = api switch
            {
                ICoreServerAPI sapi => sapi.World.LoadedEntities.Values.OfType<EntityPlayer>()
                    .Concat(sapi.World.AllOnlinePlayers.Select(p => p.Entity).Where(e => e != null))
                    .Distinct().ToList(),
                ICoreClientAPI capi => capi.World.LoadedEntities.Values.OfType<EntityPlayer>()
                    .Concat(capi.World.Player?.Entity is { } me ? new[] { me } : Array.Empty<EntityPlayer>())
                    .Distinct().ToList(),
                _ => new List<EntityPlayer>()
            };

            var removals = new List<PlayerBehaviorRemoval>();
            var perPlayer = new Dictionary<EntityPlayer, List<PlannedPlayerBehavior>>();

            // Phase A: validate and plan every replacement before mutating any player.
            foreach (var player in players)
            {
                var behaviors = player.SidedProperties?.Behaviors;
                if (behaviors == null || behaviors.Count == 0) continue;
                var list = new List<PlannedPlayerBehavior>();
                for (int i = 0; i < behaviors.Count; i++)
                {
                    var beh = behaviors[i];
                    if (beh == null || beh.GetType().Assembly != old) continue;
                    string regName = oldNames != null && oldNames.TryGetValue(beh.GetType(), out var rn) ? rn : null;
                    string propName = beh.PropertyName();
                    System.Func<EntityPlayer, EntityBehavior> factory = null;

                    if (!string.IsNullOrEmpty(regName))
                    {
                        var t = api.ClassRegistry.GetEntityBehaviorClass(regName);
                        if (t != null)
                        {
                            if (t.Assembly == old)
                                throw new InvalidOperationException($"player behavior {regName} still points at the outgoing build");
                            factory = p => api.ClassRegistry.CreateEntityBehavior(p, regName);
                        }
                        else
                        {
                            removals.Add(new PlayerBehaviorRemoval(player, beh));
                            continue;
                        }
                    }
                    else
                    {
                        var regByProp = !string.IsNullOrEmpty(propName) ? api.ClassRegistry.GetEntityBehaviorClass(propName) : null;
                        if (regByProp != null && regByProp.Assembly != old)
                        {
                            factory = p => api.ClassRegistry.CreateEntityBehavior(p, propName);
                        }
                        else
                        {
                            var t = next?.GetType(beh.GetType().FullName);
                            if (t == null)
                            {
                                removals.Add(new PlayerBehaviorRemoval(player, beh));
                                continue;
                            }
                            if (!typeof(EntityBehavior).IsAssignableFrom(t) || t.IsAbstract)
                                throw new InvalidOperationException($"player behavior {t.FullName} is no longer an EntityBehavior");
                            var playerType = player.GetType();
                            var ctor = t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                                .Where(c =>
                                {
                                    var ps = c.GetParameters();
                                    return ps.Length == 1 && ps[0].ParameterType.IsAssignableFrom(playerType);
                                })
                                .OrderByDescending(c => c.GetParameters()[0].ParameterType == typeof(Entity) ? 3
                                    : c.GetParameters()[0].ParameterType == typeof(EntityAgent) ? 2 : 1)
                                .FirstOrDefault();
                            if (ctor == null)
                                throw new InvalidOperationException($"player behavior {t.FullName} cannot be recreated: expected a single (Entity) constructor");
                            factory = p => (EntityBehavior)ctor.Invoke(new object[] { p });
                        }
                    }

                    list.Add(new PlannedPlayerBehavior(i, beh, factory, BehaviorConfig(player, regName, propName)));
                }
                if (list.Count > 0) perPlayer[player] = list;
            }

            if (perPlayer.Count == 0) return removals;

            // Phase B: flush old behavior state into player attributes and construct replacements before despawning.
            var built = new Dictionary<EntityPlayer, List<(PlannedPlayerBehavior Plan, EntityBehavior Fresh)>>();
            foreach (var (player, list) in perPlayer)
            {
                var pairs = new List<(PlannedPlayerBehavior, EntityBehavior)>(list.Count);
                foreach (var plan in list)
                {
                    plan.Old.ToBytes(forClient: false);
                    var fresh = plan.Create(player);
                    pairs.Add((plan, fresh));
                }
                built[player] = pairs;
            }

            // Phase C: despawn old behaviors, swap in place, recache server lists, and initialize in order.
            int movedCount = 0;
            foreach (var (player, pairs) in built)
            {
                var gone = new EntityDespawnData { Reason = EnumDespawnReason.Unload };
                foreach (var (plan, _) in pairs) plan.Old.OnEntityDespawn(gone);
                SweepWatchedAttributes(player, old);

                var list = player.SidedProperties.Behaviors;
                foreach (var (plan, fresh) in pairs)
                {
                    list[plan.Index] = fresh;
                    movedCount++;
                }
                if (api is ICoreServerAPI) player.CacheServerBehaviors();

                foreach (var (plan, fresh) in pairs)
                {
                    fresh.FromBytes(isSync: false);
                    fresh.Initialize(player.Properties, plan.Config);
                }
                foreach (var (_, fresh) in pairs) fresh.AfterInitialized(onFirstSpawn: false);
                foreach (var (_, fresh) in pairs) fresh.OnEntityLoaded();
            }

            if (movedCount > 0)
                lines.Add($"{movedCount} player behaviors moved on {built.Count} players ({api.Side.ToString().ToLowerInvariant()})");
            return removals;
        }

        static void DetachPlayerBehaviors(ICoreAPI api, Assembly old, List<PlayerBehaviorRemoval> removals, List<string> lines)
        {
            if (removals == null || removals.Count == 0) return;
            var gone = new EntityDespawnData { Reason = EnumDespawnReason.Unload };
            foreach (var group in removals.GroupBy(r => r.Player))
            {
                var player = group.Key;
                foreach (var r in group)
                {
                    r.Behavior.ToBytes(forClient: false);
                    r.Behavior.OnEntityDespawn(gone);
                    player.SidedProperties?.Behaviors?.Remove(r.Behavior);
                }
                SweepWatchedAttributes(player, old);
                if (api is ICoreServerAPI) player.CacheServerBehaviors();
            }
            lines.Add($"{removals.Count} removed player behaviors detached ({api.Side.ToString().ToLowerInvariant()})");
        }

        static JsonObject BehaviorConfig(EntityPlayer player, string regName, string propName)
        {
            var configs = player.SidedProperties?.BehaviorsAsJsonObj;
            if (configs != null)
            {
                foreach (var cfg in configs)
                {
                    var code = cfg?["code"]?.AsString();
                    if (code == null) continue;
                    if ((!string.IsNullOrEmpty(regName) && string.Equals(code, regName, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(propName) && string.Equals(code, propName, StringComparison.OrdinalIgnoreCase)))
                        return cfg;
                }
            }
            return JsonObject.FromJson("{}");
        }

        static void SweepWatchedAttributes(EntityPlayer player, Assembly old)
        {
            if (player.WatchedAttributes?.OnModified is { } listeners)
                listeners.RemoveAll(item => item?.listener != null && FromOld(item.listener, old));
        }

        static readonly MethodInfo getClientChunk = EngineAccess.Method(typeof(ClientWorldMap), "GetClientChunk", new[] { typeof(long) });

        static IWorldChunk ClientChunk(ClientMain game, long index3d) => getClientChunk.Invoke(game.WorldMap, new object[] { index3d }) as IWorldChunk;

        // ------------------------------------------------------------------ files

        /// <summary>The mod's block and item files, unchanged: the content pass makes each type again.</summary>
        static List<AssetChange> TypeFiles(string staged)
        {
            var root = Path.Combine(staged, "assets");
            if (!Directory.Exists(root)) return new List<AssetChange>();
            return Directory.GetFiles(root, "*.json", SearchOption.AllDirectories)
                            .Select(f => (file: f, loc: LiveMod.AssetOf(root, f)))
                            .Where(x => x.loc != null && (x.loc.Path.StartsWith("blocktypes/") || x.loc.Path.StartsWith("itemtypes/")))
                            .Select(x => { var bytes = File.ReadAllBytes(x.file); return new AssetChange(x.loc, bytes, bytes); })
                            .ToList();
        }
    }
}
