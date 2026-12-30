using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using VsLive.Checks;

namespace VsLive
{
    /// <summary>
    /// What each mod costs: the time its parts take of a server tick and of a picture (COST-1). The hooks sit where the
    /// game calls the parts of a mod. They are put in by the first measurement, and look at one flag when none runs.
    /// </summary>
    static class Costs
    {
        const string Feature = "What a mod costs";
        const double TickMs = 1000 / 30.0;

        /// <summary>Whose code it is. The game is one of them, and so is the editor.</summary>
        internal sealed record Owner(string Id, string Name)
        {
            public static readonly Owner Game = new("game", "The game"), Editor = new("modwerks", "ModWerks itself");
        }

        internal enum Kind { Rest, Listener, BlockEntity, Delayed, Creature, Behaviour, AiTask, Physics, BlockTick, System, Queued, Renderer, CreatureRenderer, Animation, Dialog }

        static readonly string[] kinds = ["everything else", "tick listener", "block entity", "delayed call", "creature", "creature behaviour", "AI task",
            "creature physics", "block tick", "part of the game", "queued call", "renderer", "creature renderer", "creature animation", "dialog"];

        static volatile bool on, ending;
        static int busy, elsewhere;
        static long until;
        // One clock for each main thread. Kept here and not by the threads, so that nothing of a mod stays behind.
        static volatile Clock ticks, pictures;
        static int tickThread, pictureThread;

        static Clock Mine
        {
            get
            {
                int here = Environment.CurrentManagedThreadId;
                return here == pictureThread ? pictures : here == tickThread ? ticks : null;
            }
        }

        // ------------------------------------------------------------------ the clock of one main thread

        sealed class Sum(Owner owner)
        {
            public readonly Owner Owner = owner;
            public long Tick, Total, Worst;
        }

        internal sealed class Spot
        {
            public Kind Kind;
            public object What;
            public Owner Owner;
            public long Self, Calls;
            public int Copies;
            internal object Sum;
        }

        /// <summary>
        /// One stopwatch that always runs for the part that is working right now. A part that calls another one is not
        /// charged for it, so all parts together are exactly the tick.
        /// </summary>
        internal sealed class Clock
        {
            public readonly Dictionary<(Kind, object, Owner), Spot> Spots = new();
            readonly Dictionary<Owner, Sum> sums = new();
            readonly Spot root;
            Spot[] open = new Spot[64];
            int depth = -1, calls;
            long last, first, end;

            public int Ticks { get; private set; }
            public long Calls { get; private set; }
            public long Worst { get; private set; }
            public volatile bool Done;
            public double Seconds => Stopwatch.GetElapsedTime(first, end).TotalSeconds;
            public (long Total, long Worst) Of(Owner owner) => sums.TryGetValue(owner, out var s) ? (s.Total, s.Worst) : default;
            public IEnumerable<Owner> Owners => sums.Keys;

            public Clock() => root = At(Kind.Rest, null, Owner.Game);

            public bool Running => depth >= 0;

            public void Begin()
            {
                if (Done) return;
                depth = 0;
                calls = 0;
                open[0] = root;
                last = Stopwatch.GetTimestamp();
                if (first == 0) first = last;
            }

            public void End()
            {
                if (!Running) return;
                Charge(Stopwatch.GetTimestamp());
                depth = -1;
                end = last;
                long all = 0;
                // A step of a server that does not play yet, or not now, does nothing and is no tick.
                bool counts = calls > 0;
                if (!counts) root.Self -= ((Sum)root.Sum).Tick;
                foreach (var s in sums.Values)
                {
                    if (counts)
                    {
                        s.Total += s.Tick;
                        s.Worst = Math.Max(s.Worst, s.Tick);
                        all += s.Tick;
                    }
                    s.Tick = 0;
                }
                if (counts) { Ticks++; Calls += calls; Worst = Math.Max(Worst, all); }
                if (ending) Done = true;
            }

            void Charge(long now)
            {
                var spot = open[depth];
                spot.Self += now - last;
                ((Sum)spot.Sum).Tick += now - last;
                last = now;
            }

            /// <summary>Without an owner of its own, a part belongs to whoever called it.</summary>
            public int Enter(Kind kind, object what, Owner owner)
            {
                var spot = At(kind, what, owner ?? open[depth].Owner);
                Charge(Stopwatch.GetTimestamp());
                calls++;
                spot.Calls++;
                if (++depth == open.Length) Array.Resize(ref open, depth * 2);
                open[depth] = spot;
                return depth - 1;
            }

            public void Leave(int to)
            {
                if (depth < 0) return;
                Charge(Stopwatch.GetTimestamp());
                depth = to;
            }

            public void Idle() { if (Running) Charge(Stopwatch.GetTimestamp()); }
            public void Awake() => last = Stopwatch.GetTimestamp();

            Spot At(Kind kind, object what, Owner owner)
            {
                if (Spots.TryGetValue((kind, what, owner), out var spot)) return spot;
                if (!sums.TryGetValue(owner, out var sum)) sums[owner] = sum = new Sum(owner);
                return Spots[(kind, what, owner)] = new Spot { Kind = kind, What = what, Owner = owner, Sum = sum };
            }
        }

        // ------------------------------------------------------------------ whose code it is

        /// <summary>Which mod an assembly, a class or an asset belongs to. Null is the game.</summary>
        sealed class Mods
        {
            readonly Dictionary<Assembly, Owner> code = new();
            readonly Dictionary<string, Owner> names = new(StringComparer.OrdinalIgnoreCase), domains = new(StringComparer.OrdinalIgnoreCase);
            readonly List<(string Folder, Owner Owner)> folders = new();
            readonly ConcurrentDictionary<Type, Owner> types = new();
            public readonly List<Owner> All = new();

            public void Learn(ICoreAPI api)
            {
                foreach (var mod in ((ModLoader)api.ModLoader).Mods.OfType<ModContainer>())
                {
                    if (mod.Info?.ModID is not { } id || id is "game" or "survival" or "creative") continue;
                    var owner = All.FirstOrDefault(o => o.Id == id);
                    if (owner == null) All.Add(owner = new Owner(id, string.IsNullOrWhiteSpace(mod.Info.Name) ? id : mod.Info.Name));
                    domains[id] = owner;   // also when another mod brings files for it
                    if (mod.Assembly != null)
                    {
                        code[mod.Assembly] = owner;
                        names[mod.Assembly.GetName().Name] = owner;   // a build made while the game runs has the same name
                    }
                    if (mod.FolderPath is not { Length: > 0 } folder) continue;
                    folders.Add((Path.GetFullPath(folder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, owner));
                    var assets = Path.Combine(folder, "assets");
                    if (!Directory.Exists(assets)) continue;
                    foreach (var domain in Directory.GetDirectories(assets).Select(Path.GetFileName))
                        if (domain is not ("game" or "survival" or "creative")) domains.TryAdd(domain, owner);
                }
            }

            public Owner OfType(Type type) => type == null ? null : types.GetOrAdd(type, t => OfAssembly(t.Assembly));

            public Owner OfDomain(string domain) => domain != null && domains.TryGetValue(domain, out var owner) ? owner : null;

            public Owner OfAssembly(Assembly asm)
            {
                if (code.TryGetValue(asm, out var owner)) return owner;
                if (asm == typeof(Costs).Assembly) return Owner.Editor;
                if (names.TryGetValue(asm.GetName().Name ?? "", out owner)) return owner;
                // A library a mod brings along.
                var at = asm.IsDynamic ? "" : asm.Location;
                return at.Length == 0 ? null : folders.FirstOrDefault(f => at.StartsWith(f.Folder, StringComparison.OrdinalIgnoreCase)).Owner;
            }
        }

        static Mods mods;

        static Owner Of(Delegate call) => mods?.OfType(call.Target?.GetType() ?? call.Method.DeclaringType);

        // ------------------------------------------------------------------ what the game calls instead, while it measures

        static Clock Now => on && Mine is { Running: true } c ? c : null;

        static void Listener(GameTickListener it, long ms)
        {
            if (Now is not { } c) { it.OnTriggered(ms); return; }
            int back = c.Enter(Kind.Listener, it.Handler.Method, Of(it.Handler));
            try { it.OnTriggered(ms); } finally { c.Leave(back); }
        }

        static void BlockListener(GameTickListenerBlock it, IWorldAccessor world, BlockPos pos, long ms)
        {
            if (Now is not { } c) { it.OnTriggered(world, pos, ms); return; }
            int back = c.Enter(Kind.BlockEntity, WhatOf(it), OwnerOf(it));
            try { it.OnTriggered(world, pos, ms); } finally { c.Leave(back); }
        }

        static Delegate CallOf(GameTickListenerBlock it) => (Delegate)it.HandlerBare ?? it.Handler;

        static object WhatOf(GameTickListenerBlock it) => CallOf(it)?.Target is { } target and (BlockEntity or BlockEntityBehavior) ? target.GetType() : CallOf(it)?.Method;

        /// <summary>A class of the game in a mod's block is part of what that mod costs.</summary>
        static Owner OwnerOf(GameTickListenerBlock it)
        {
            var call = CallOf(it);
            return call == null ? null : Of(call) ?? mods?.OfDomain(((call.Target as BlockEntityBehavior)?.Blockentity ?? call.Target as BlockEntity)?.Block?.Code?.Domain);
        }

        static void Delayed(Action<float> call, float dt)
        {
            if (Now is not { } c) { call(dt); return; }
            int back = c.Enter(Kind.Delayed, call.Method, Of(call));
            try { call(dt); } finally { c.Leave(back); }
        }

        static void DelayedBlock(Action<IWorldAccessor, BlockPos, float> call, IWorldAccessor world, BlockPos pos, float dt)
        {
            if (Now is not { } c) { call(world, pos, dt); return; }
            int back = c.Enter(Kind.Delayed, call.Method, Of(call));
            try { call(world, pos, dt); } finally { c.Leave(back); }
        }

        static void Queued(Action call)
        {
            if (Now is not { } c) { call(); return; }
            int back = c.Enter(Kind.Queued, call.Method, Of(call));
            try { call(); } finally { c.Leave(back); }
        }

        static void Creature(Entity it, float dt)
        {
            if (Now is not { } c) { it.OnGameTick(dt); return; }
            int back = c.Enter(Kind.Creature, it.Code, mods?.OfType(it.GetType()) ?? mods?.OfDomain(it.Code?.Domain));
            try { it.OnGameTick(dt); } finally { c.Leave(back); }
        }

        static void Behaviour(EntityBehavior it, float dt)
        {
            if (Now is not { } c) { it.OnGameTick(dt); return; }
            int back = c.Enter(Kind.Behaviour, it.GetType(), mods?.OfType(it.GetType()) ?? mods?.OfDomain(it.entity?.Code?.Domain));
            try { it.OnGameTick(dt); } finally { c.Leave(back); }
        }

        static void PhysicsTick(IPhysicsTickable it, float dt)
        {
            if (Now is not { } c) { if (on && Mine == null) Interlocked.Increment(ref elsewhere); it.OnPhysicsTick(dt); return; }
            int back = c.Enter(Kind.Physics, it.GetType(), mods?.OfType(it.GetType()) ?? mods?.OfDomain(it.Entity?.Code?.Domain));
            try { it.OnPhysicsTick(dt); } finally { c.Leave(back); }
        }

        static void AfterPhysics(IPhysicsTickable it, float dt)
        {
            if (Now is not { } c) { it.AfterPhysicsTick(dt); return; }
            int back = c.Enter(Kind.Physics, it.GetType(), mods?.OfType(it.GetType()) ?? mods?.OfDomain(it.Entity?.Code?.Domain));
            try { it.AfterPhysicsTick(dt); } finally { c.Leave(back); }
        }

        static void BlockTick(Block it, IWorldAccessor world, BlockPos pos, object extra)
        {
            if (Now is not { } c) { it.OnServerGameTick(world, pos, extra); return; }
            int back = c.Enter(Kind.BlockTick, it.GetType(), mods?.OfType(it.GetType()) ?? mods?.OfDomain(it.Code?.Domain));
            try { it.OnServerGameTick(world, pos, extra); } finally { c.Leave(back); }
        }

        static void GameSystem(Vintagestory.Server.ServerSystem it, float dt)
        {
            if (Now is not { } c) { it.OnServerTick(dt); return; }
            int back = c.Enter(Kind.System, it.GetType(), mods?.OfType(it.GetType()));
            try { it.OnServerTick(dt); } finally { c.Leave(back); }
        }

        internal static void Renderer(IRenderer it, float dt, EnumRenderStage stage)
        {
            if (Now is not { } c) { it.OnRenderFrame(dt, stage); return; }
            // The game wraps a bare method in a class of its own.
            var call = (it as DummyRenderer)?.action;
            int back = c.Enter(Kind.Renderer, (object)call?.Method ?? it.GetType(), call != null ? Of(call) : mods?.OfType(it.GetType()));
            try { it.OnRenderFrame(dt, stage); } finally { c.Leave(back); }
        }

        static int Drawing(Clock c, EntityRenderer it) =>
            c.Enter(Kind.CreatureRenderer, it.GetType(), mods?.OfType(it.GetType()) ?? mods?.OfDomain(it.entity?.Code?.Domain));

        static void BeforeRender(EntityRenderer it, float dt)
        {
            if (Now is not { } c) { it.BeforeRender(dt); return; }
            int back = Drawing(c, it);
            try { it.BeforeRender(dt); } finally { c.Leave(back); }
        }

        static void Opaque(EntityRenderer it, float dt, bool shadow)
        {
            if (Now is not { } c) { it.DoRender3DOpaque(dt, shadow); return; }
            int back = Drawing(c, it);
            try { it.DoRender3DOpaque(dt, shadow); } finally { c.Leave(back); }
        }

        static void Batched(EntityRenderer it, float dt, bool shadow)
        {
            if (Now is not { } c) { it.DoRender3DOpaqueBatched(dt, shadow); return; }
            int back = Drawing(c, it);
            try { it.DoRender3DOpaqueBatched(dt, shadow); } finally { c.Leave(back); }
        }

        static void AfterOit(EntityRenderer it, float dt, bool shadow)
        {
            if (Now is not { } c) { it.DoRender3DAfterOIT(dt, shadow); return; }
            int back = Drawing(c, it);
            try { it.DoRender3DAfterOIT(dt, shadow); } finally { c.Leave(back); }
        }

        static void Flat(EntityRenderer it, float dt)
        {
            if (Now is not { } c) { it.DoRender2D(dt); return; }
            int back = Drawing(c, it);
            try { it.DoRender2D(dt); } finally { c.Leave(back); }
        }

        static readonly FieldInfo animated = EngineAccess.Field(typeof(AnimationManager), "entity");

        static void Animate(IAnimationManager it, float dt)
        {
            if (Now is not { } c) { it.OnClientFrame(dt); return; }
            var whose = it is AnimationManager ? animated?.GetValue(it) as Entity : null;
            int back = c.Enter(Kind.Animation, it.GetType(), mods?.OfType(it.GetType()) ?? mods?.OfDomain(whose?.Code?.Domain));
            try { it.OnClientFrame(dt); } finally { c.Leave(back); }
        }

        static void Dialog(GuiDialog it, float dt)
        {
            if (Now is not { } c) { it.OnRenderGUI(dt); return; }
            int back = c.Enter(Kind.Dialog, it.GetType(), mods?.OfType(it.GetType()));
            try { it.OnRenderGUI(dt); } finally { c.Leave(back); }
        }

        // The AI tasks belong to a mod of the game that this file does not refer to.
        static System.Func<object, bool> should;
        static Action<object> start;
        static System.Func<object, float, bool> goOn;

        static bool Should(object it)
        {
            if (Now is not { } c) return should(it);
            int back = c.Enter(Kind.AiTask, it.GetType(), mods?.OfType(it.GetType()));
            try { return should(it); } finally { c.Leave(back); }
        }

        static void Start(object it)
        {
            if (Now is not { } c) { start(it); return; }
            int back = c.Enter(Kind.AiTask, it.GetType(), mods?.OfType(it.GetType()));
            try { start(it); } finally { c.Leave(back); }
        }

        static bool GoOn(object it, float dt)
        {
            if (Now is not { } c) return goOn(it, dt);
            int back = c.Enter(Kind.AiTask, it.GetType(), mods?.OfType(it.GetType()));
            try { return goOn(it, dt); } finally { c.Leave(back); }
        }

        static void Begin() { if (on) Mine?.Begin(); }
        static void End() { if (on) Mine?.End(); }
        static void Idle() => Now?.Idle();
        static void Awake() => Now?.Awake();

        // ------------------------------------------------------------------ putting it in

        static bool installed;
        static readonly List<(MethodInfo Call, MethodInfo Ours)> swaps = new();
        static readonly HashSet<MethodInfo> waits = new();
        static readonly HashSet<MethodInfo> found = new();

        static bool Same(MethodInfo a, MethodInfo b) =>
            a == b || a.DeclaringType?.IsGenericType != true && a.Module == b.Module && a.MetadataToken == b.MetadataToken;

        // Last, so that a mod that changes the same method finds it as the game made it.
        [HarmonyPriority(Priority.Last)]
        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code)
        {
            foreach (var c in code)
            {
                if ((c.opcode == System.Reflection.Emit.OpCodes.Call || c.opcode == System.Reflection.Emit.OpCodes.Callvirt) && c.operand is MethodInfo called)
                {
                    if (swaps.FirstOrDefault(s => Same(s.Call, called)) is { Ours: not null } swap)
                    {
                        found.Add(swap.Call);
                        c.opcode = System.Reflection.Emit.OpCodes.Call;
                        c.operand = swap.Ours;
                    }
                    else if (waits.FirstOrDefault(w => Same(w, called)) is { } wait)
                    {
                        found.Add(wait);
                        yield return CodeInstruction.Call(typeof(Costs), nameof(Idle)).MoveLabelsFrom(c);
                        yield return c;
                        yield return CodeInstruction.Call(typeof(Costs), nameof(Awake));
                        continue;
                    }
                }
                yield return c;
            }
        }

        static MethodInfo Ours(string name) => new HarmonyMethod(typeof(Costs), name).method;

        static void Patch()
        {
            var harmony = new Harmony("vs-live.costs");
            Type Engine(string name) => EngineAccess.TypeInFile("VintagestoryLib", name) ?? throw new EngineChanged($"{Feature}: the game has no {name} any more.");
            MethodInfo Swapped(Type owner, string name, string ours, Type[] parameters = null)
            {
                var call = EngineAccess.Method(owner, name, parameters);
                swaps.Add((call, Ours(ours)));
                return call;
            }
            void In(Type owner, string method, params MethodInfo[] calls)
            {
                foreach (var m in EngineAccess.Methods(owner, method).Where(m => !m.IsGenericMethodDefinition))
                {
                    found.Clear();
                    harmony.Patch(m, transpiler: new HarmonyMethod(Ours(nameof(Swap))));
                    if (calls.All(found.Contains)) return;
                }
                throw new EngineChanged($"{Feature}: {owner.Name}.{method} no longer does what this needs.");
            }
            try
            {
                swaps.Clear();
                waits.Clear();
                var sleep = AccessTools.Method(typeof(Thread), nameof(Thread.Sleep), [typeof(int)]);   // .NET's own
                waits.Add(sleep);
                var one = new[] { typeof(float) };
                var two = new[] { typeof(float), typeof(bool) };
                var listener = Swapped(typeof(GameTickListener), "OnTriggered", nameof(Listener));
                var blockListener = Swapped(typeof(GameTickListenerBlock), "OnTriggered", nameof(BlockListener));
                var delayed = Swapped(typeof(Action<float>), "Invoke", nameof(Delayed));
                var delayedBlock = Swapped(typeof(Action<IWorldAccessor, BlockPos, float>), "Invoke", nameof(DelayedBlock));
                var queued = Swapped(typeof(Action), "Invoke", nameof(Queued));
                var creature = Swapped(typeof(Entity), "OnGameTick", nameof(Creature), one);
                var behaviour = Swapped(typeof(EntityBehavior), "OnGameTick", nameof(Behaviour), one);
                var physics = Swapped(typeof(IPhysicsTickable), "OnPhysicsTick", nameof(PhysicsTick), one);
                var afterPhysics = Swapped(typeof(IPhysicsTickable), "AfterPhysicsTick", nameof(AfterPhysics), one);
                var blockTick = Swapped(typeof(Block), "OnServerGameTick", nameof(BlockTick));
                var system = Swapped(typeof(Vintagestory.Server.ServerSystem), "OnServerTick", nameof(GameSystem), one);
                var renderer = Swapped(typeof(IRenderer), "OnRenderFrame", nameof(Renderer));
                var before = Swapped(typeof(EntityRenderer), "BeforeRender", nameof(BeforeRender), one);
                var opaque = Swapped(typeof(EntityRenderer), "DoRender3DOpaque", nameof(Opaque), two);
                var batched = Swapped(typeof(EntityRenderer), "DoRender3DOpaqueBatched", nameof(Batched), two);
                var afterOit = Swapped(typeof(EntityRenderer), "DoRender3DAfterOIT", nameof(AfterOit), two);
                var flat = Swapped(typeof(EntityRenderer), "DoRender2D", nameof(Flat), one);
                var animate = Swapped(typeof(IAnimationManager), "OnClientFrame", nameof(Animate), one);
                var dialog = Swapped(typeof(GuiDialog), "OnRenderGUI", nameof(Dialog), one);

                In(typeof(EventManager), "TriggerGameTick", listener, blockListener, delayed, delayedBlock);
                In(typeof(EventManager), "TriggerGameTickDebug", listener, blockListener, delayed, delayedBlock);
                In(typeof(Entity), "OnGameTick", behaviour);

                var server = typeof(Vintagestory.Server.ServerMain);
                In(server, "ProcessMainThreadTasks", queued);
                In(server, "Process", system, sleep);
                In(Engine("Vintagestory.Server.ServerSystemEntitySimulation"), "TickEntities", creature);
                In(Engine("Vintagestory.Server.ServerSystemBlockSimulation"), "OnServerTick", blockTick);
                var bodies = Engine("Vintagestory.Server.PhysicsManager");
                In(bodies, "ServerTick", afterPhysics);
                In(bodies, "DoWork", physics, behaviour);
                In(bodies, "DoFirstPhysicsTick", physics, afterPhysics);
                In(bodies, "SendPositionsForNonTickableEntities", behaviour);

                In(typeof(ClientMain), "ExecuteMainThreadTasks", queued);
                In(typeof(ClientEventManager), "TriggerRenderStage", renderer);
                In(typeof(ClientSystemEntities), "OnGameTick", creature);
                In(typeof(GuiManager), "OnRenderFrameGUI", dialog);
                In(typeof(SystemRenderEntities), "OnBeforeRender", before, animate);
                In(typeof(SystemRenderEntities), "OnRenderOpaque3D", opaque, batched);
                In(typeof(SystemRenderEntities), "OnRenderAfterOIT", afterOit);
                In(typeof(SystemRenderEntities), "OnRenderFrameShadows", opaque, batched);
                In(typeof(SystemRenderEntities), "OnRenderFrame2D", flat);
                var window = Engine("Vintagestory.Client.NoObf.ClientPlatformWindows");
                // Showing the picture waits for the screen, and for the graphics card when that is behind.
                var picture = EngineAccess.Method(window, "window_RenderFrame");
                var show = PatchProcessor.GetOriginalInstructions(picture).Select(i => i.operand).OfType<MethodInfo>().FirstOrDefault(m => m.Name == "SwapBuffers")
                    ?? throw new EngineChanged($"{Feature}: the game shows its pictures in another way.");
                waits.Add(show);
                In(window, "window_RenderFrame", sleep, show);

                PatchAiTasks(In);

                foreach (var tick in new[] { EngineAccess.Method(server, "Process"), picture })
                    harmony.Patch(tick, prefix: new HarmonyMethod(Ours(nameof(Begin))), postfix: new HarmonyMethod(Ours(nameof(End))));
            }
            catch
            {
                harmony.UnpatchAll(harmony.Id);
                throw;
            }
        }

        static void PatchAiTasks(Action<Type, string, MethodInfo[]> into)
        {
            var manager = EngineAccess.TypeByName("Vintagestory.GameContent.AiTaskManager");
            var task = EngineAccess.TypeByName("Vintagestory.API.Common.IAiTask");
            if (manager == null || task == null) throw new EngineChanged($"{Feature}: the game's creatures have no AI tasks any more.");
            var it = System.Linq.Expressions.Expression.Parameter(typeof(object));
            var dt = System.Linq.Expressions.Expression.Parameter(typeof(float));
            var asTask = System.Linq.Expressions.Expression.Convert(it, task);
            var shouldExecute = EngineAccess.Method(task, "ShouldExecute");
            var startExecute = EngineAccess.Method(task, "StartExecute");
            var continueExecute = EngineAccess.Method(task, "ContinueExecute");
            should = System.Linq.Expressions.Expression.Lambda<System.Func<object, bool>>(System.Linq.Expressions.Expression.Call(asTask, shouldExecute), it).Compile();
            start = System.Linq.Expressions.Expression.Lambda<Action<object>>(System.Linq.Expressions.Expression.Call(asTask, startExecute), it).Compile();
            goOn = System.Linq.Expressions.Expression.Lambda<System.Func<object, float, bool>>(System.Linq.Expressions.Expression.Call(asTask, continueExecute, dt), it, dt).Compile();
            swaps.Add((shouldExecute, Ours(nameof(Should))));
            swaps.Add((startExecute, Ours(nameof(Start))));
            swaps.Add((continueExecute, Ours(nameof(GoOn))));
            into(manager, "StartNewTasks", [shouldExecute, startExecute]);
            into(manager, "ProcessRunningTasks", [continueExecute]);
        }

        /// <summary>The first measurement changes methods that both threads of the game use, so the server waits in between.</summary>
        static async Task Install()
        {
            if (installed) return;
            EngineAccess.Require(Feature);
            using var done = new ManualResetEventSlim();
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = GameAccess.Server == null ? null : GameAccess.OnServer(_ => { held.SetResult(); return done.Wait(TimeSpan.FromSeconds(30)); });
            if (server != null) await await Task.WhenAny(held.Task, server);
            try
            {
                await GameAccess.OnClient(_ => { Patch(); return true; });
                installed = true;
            }
            finally
            {
                done.Set();
                if (server != null) await server;
            }
        }

        // ------------------------------------------------------------------ measuring

        internal static async Task<object> Measure(JsonNode body)
        {
            double seconds = Number(body, "seconds", 1, 60) ?? 5;
            double? limit = Number(body, "limit_ms", 0.001, 1000);
            var only = (body?["mod"] as JsonValue)?.TryGetValue(out string m) == true && !string.IsNullOrWhiteSpace(m) ? m.Trim() : null;
            if (!GameAccess.InWorld) throw new ApiError(409, "no world is open to measure: press Play first");
            if (GameAccess.Client.IsGamePaused) throw new ApiError(409, "the game is paused, so nothing runs that could be measured");
            if (limit != null && GameAccess.Server == null) throw new ApiError(409, "limit_ms is about the server's ticks, and this game only joined another server");
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
                throw new ApiError(409, $"a measurement is running already, for {Math.Max(1, (int)Math.Ceiling((until - Environment.TickCount64) / 1000.0))} s more");
            until = Environment.TickCount64 + (long)(seconds * 1000);
            try
            {
                var (client, server) = (GameAccess.ClientWorld, GameAccess.Server == null ? null : GameAccess.ServerWorld);
                var known = new Mods();
                if (server != null) await GameAccess.OnServer(api => { known.Learn(api); return true; });
                await GameAccess.OnClient(api => { known.Learn(api); return true; });
                var chosen = only == null ? null : known.All.FirstOrDefault(o => o.Id.Equals(only, StringComparison.OrdinalIgnoreCase) || o.Name.Equals(only, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ApiError(404, $"no mod {only} is in this world. " + (known.All.Count == 0 ? "There is none but the game." : $"There are: {string.Join(", ", known.All.Select(o => o.Id).Order())}."));
                await Install();

                mods = known;
                elsewhere = 0;
                ending = false;
                var builds = Builds();
                tickThread = server == null ? 0 : await GameAccess.OnServer(_ => Environment.CurrentManagedThreadId);
                pictureThread = await GameAccess.OnClient(_ => Environment.CurrentManagedThreadId);
                (ticks, pictures) = (server == null ? null : new(), new());
                until = Environment.TickCount64 + (long)(seconds * 1000);
                on = true;
                // Whole ticks only: when the time is over, each side ends with the one it is at.
                while (!(pictures.Done && ticks?.Done != false))
                {
                    long left = until - Environment.TickCount64;
                    if (left <= 0) ending = true;
                    if (left < -20_000) throw new ApiError(504, "the game did not finish a tick or a picture within 20 seconds");
                    await Task.Delay((int)Math.Clamp(left, 20, 100));
                    if (GameAccess.ClientWorld != client || GameAccess.Client == null || server != null && (GameAccess.ServerWorld != server || GameAccess.Server == null))
                        throw new ApiError(409, "the world was closed during the measurement");
                    if (GameAccess.Client.IsGamePaused) throw new ApiError(409, "the game was paused during the measurement: measure again while it runs");
                    if (Builds() != builds) throw new ApiError(409, "a mod was changed during the measurement: measure again");
                }
                on = false;
                if (ticks != null) await GameAccess.OnServer(api => { Count(api, ticks); return true; });
                await GameAccess.OnClient(api => { Count(api, pictures); return true; });
                return Report(known, ticks, pictures, chosen, limit);
            }
            finally
            {
                on = false;
                mods = null;
                ticks = pictures = null;
                Volatile.Write(ref busy, 0);
            }
        }

        static double? Number(JsonNode body, string name, double least, double most)
        {
            if (body?[name] is not { } node) return null;
            if (node is not JsonValue v || !v.TryGetValue(out double d) || !(d >= least && d <= most))
                throw new ApiError(400, $"{name} must be a number from {least.ToString(System.Globalization.CultureInfo.InvariantCulture)} to {most.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            return d;
        }

        static string Builds() => string.Join(";", LiveMod.All.Where(m => m.InWorld).Select(m => $"{m.Name} {m.Build} {m.Gen}"));

        /// <summary>How many there are of what was measured, for what is counted easily.</summary>
        static void Count(ICoreAPI api, Clock clock)
        {
            var counted = new HashSet<(Spot, object)>();   // one with two timers is one
            void Add(Kind kind, object what, Owner owner, object it)
            {
                if (what != null && clock.Spots.TryGetValue((kind, what, owner ?? Owner.Game), out var spot) && counted.Add((spot, it))) spot.Copies++;
            }
            IEnumerable<object> InList(EventManager events, string list)
            {
                // By number: a mod may add a timer from another thread.
                var all = (System.Collections.IList)EngineAccess.Field(typeof(EventManager), list).GetValue(events);
                for (int i = 0; i < all.Count; i++) yield return all[i];
            }
            foreach (var events in ModSwap.EventOwners(api).OfType<EventManager>().Distinct())
            {
                foreach (var it in InList(events, "GameTickListenersEntity").OfType<GameTickListener>()) Add(Kind.Listener, it.Handler.Method, Of(it.Handler), it.Handler.Target ?? it);
                foreach (var it in InList(events, "GameTickListenersBlock").OfType<GameTickListenerBlock>()) Add(Kind.BlockEntity, WhatOf(it), OwnerOf(it), CallOf(it)?.Target ?? it);
            }
            var creatures = api is ICoreServerAPI server ? server.World.LoadedEntities.Values : ((ICoreClientAPI)api).World.LoadedEntities.Values;
            foreach (var it in creatures) Add(Kind.Creature, it.Code, mods?.OfType(it.GetType()) ?? mods?.OfDomain(it.Code?.Domain), it);
        }

        static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        static double Round(double x) => x == 0 ? 0 : Math.Round(x, Math.Clamp(3 - (int)Math.Floor(Math.Log10(Math.Abs(x))), 0, 6));

        static object Report(Mods known, Clock ticks, Clock pictures, Owner chosen, double? limit)
        {
            double PerTick(Clock c, long time) => c is { Ticks: > 0 } ? Ms(time) / c.Ticks : 0;
            double Tick(Owner o) => ticks == null ? 0 : PerTick(ticks, ticks.Of(o).Total);
            double Picture(Owner o) => PerTick(pictures, pictures.Of(o).Total);
            var patches = Patches(known);

            object[] Parts(Owner owner, int most) => new[] { (Clock: ticks, Where: "server"), (Clock: pictures, Where: "client") }.Where(s => s.Clock != null)
                .SelectMany(s => s.Clock.Spots.Values.Where(p => p.Owner == owner && p.Self > 0).Select(p => (s.Clock, s.Where, Spot: p, Ms: PerTick(s.Clock, p.Self))))
                .OrderByDescending(p => p.Ms).Take(most).Select(p => (object)new
                {
                    what = kinds[(int)p.Spot.Kind],
                    name = Name(p.Spot.What),
                    type = (p.Spot.What as Type ?? (p.Spot.What as MethodInfo)?.DeclaringType)?.FullName,
                    where = p.Where,
                    copies = p.Spot.Copies > 0 ? p.Spot.Copies : (int?)null,
                    calls_per_second = p.Spot.Kind == Kind.Rest ? (double?)null : Round(p.Spot.Calls / Math.Max(0.001, p.Clock.Seconds)),
                    us_per_call = p.Spot.Kind == Kind.Rest ? (double?)null : Round(Ms(p.Spot.Self) * 1000 / Math.Max(1, p.Spot.Calls)),
                    ms = Round(p.Ms),
                }).ToArray();

            object Line(Owner o, int most) => new
            {
                id = o.Id,
                name = o.Name,
                tick_ms = ticks == null ? (double?)null : Round(Tick(o)),
                tick_percent = ticks == null ? (double?)null : Round(Tick(o) / TickMs * 100),
                worst_tick_ms = ticks == null ? (double?)null : Round(Ms(ticks.Of(o).Worst)),
                picture_ms = Round(Picture(o)),
                worst_picture_ms = Round(Ms(pictures.Of(o).Worst)),
                patches = patches.GetValueOrDefault(o),
                within_limit = limit == null || o == Owner.Game || o == Owner.Editor ? (bool?)null : Tick(o) <= limit,
                parts = Parts(o, most),
            };

            object Whole(Clock c) => new
            {
                count = c.Ticks,
                per_second = Round(c.Ticks / Math.Max(0.001, c.Seconds)),
                ms = Round(PerTick(c, c.Owners.Sum(o => c.Of(o).Total))),
                worst_ms = Round(Ms(c.Worst)),
                measuring_ms = Round(c.Calls * CostOfOne() / Math.Max(1, c.Ticks)),
            };

            var shown = (chosen == null ? known.All : [chosen]).OrderByDescending(o => Tick(o) + Picture(o)).ThenBy(o => o.Id).ToList();
            var notes = new List<string>();
            if (shown.Count > 0) notes.Add("What a mod does when something happens (events, network messages), and what it puts into the game's own methods (patches), counts for the game.");
            if (ticks == null) notes.Add("This game joined another server, so only this computer's side was measured.");
            if (elsewhere > 0) notes.Add("Some creature physics ran on other threads and is not in it.");
            return new
            {
                seconds = Round((ticks ?? pictures).Seconds),
                server = ticks == null ? null : Whole(ticks),
                client = Whole(pictures),
                limit_ms = limit,
                within_limit = limit == null ? (bool?)null : shown.All(o => Tick(o) <= limit),
                mods = shown.Select(o => Line(o, 60)).ToArray(),
                game = Line(Owner.Game, 25),
                editor = Line(Owner.Editor, 10),
                notes,
            };
        }

        /// <summary>What measuring one call costs on this computer, in milliseconds. It is in the numbers of whoever made the call.</summary>
        static double CostOfOne()
        {
            var c = new Clock();
            c.Begin();
            const int Times = 20_000;
            long from = Stopwatch.GetTimestamp();
            for (int i = 0; i < Times; i++) c.Leave(c.Enter(Kind.Behaviour, typeof(Costs), null));
            return Ms(Stopwatch.GetTimestamp() - from) / Times;
        }

        static string Name(object what) => what switch
        {
            null => null,
            AssetLocation code => code.ToString(),
            MethodInfo method => Named(method.DeclaringType) + "." + Inner(method.Name),
            Type type => Named(type),
            _ => what.ToString(),
        };

        /// <summary>The class as it is written in the source, not the ones the compiler puts inside it.</summary>
        static string Named(Type type)
        {
            while (type is { DeclaringType: not null } && type.Name.StartsWith('<')) type = type.DeclaringType;
            return type?.Name.Split('`')[0];
        }

        // <Start>b__3_0 is a function written inside Start.
        static string Inner(string name) => name.StartsWith('<') && name.IndexOf('>') is > 1 and var end ? name[1..end] : name;

        /// <summary>How many of the game's methods each mod changes.</summary>
        static Dictionary<Owner, int> Patches(Mods known)
        {
            var count = new Dictionary<Owner, int>();
            foreach (var method in Harmony.GetAllPatchedMethods().ToList())
            {
                if (Harmony.GetPatchInfo(method) is not { } info) continue;
                foreach (var owner in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)
                    .Select(p => known.OfType(p.PatchMethod?.DeclaringType)).Where(o => o != null).Distinct())
                    count[owner] = count.GetValueOrDefault(owner) + 1;
            }
            return count;
        }
    }
}
