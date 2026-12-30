using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;

namespace VsLive
{
    /// <summary>
    /// The timers of a mod stand still, and what it draws is left out, while it joins an open world or takes the place of its
    /// old build. At an ordinary start neither happens before every mod is complete and can send. Here the world goes on
    /// meanwhile, and a timer that sends, or drawing that uses what a later step of its mod makes, would end the game.
    /// </summary>
    static class HeldMod
    {
        /// <summary>One mod that is not complete on this side: its code, the outgoing build's too, and its timers since when.</summary>
        sealed class Hold(string mod)
        {
            public readonly string Mod = mod;
            public readonly HashSet<Assembly> Code = new();
            public readonly Dictionary<object, long> Since = new(ReferenceEqualityComparer.Instance);
            public readonly HashSet<string> Told = new();
            public long Now;
        }

        const long Never = 1L << 50;   // milliseconds: later than any world gets old
        static readonly ConditionalWeakTable<EventManager, Hold[]> holds = new();   // goes with the world
        static readonly FieldInfo[] lists = new[] { "GameTickListenersEntity", "GameTickListenersBlock", "DelayedCallbacksEntity", "DelayedCallbacksBlock", "SingleDelayedCallbacksBlock" }
            .Select(name => EngineAccess.Field(typeof(EventManager), name)).ToArray();

        internal static void Install(Harmony harmony)
        {
            foreach (var name in new[] { "TriggerGameTick", "TriggerGameTickDebug" })
                harmony.Patch(EngineAccess.Method(typeof(EventManager), name), prefix: new HarmonyMethod(typeof(HeldMod), nameof(BeforeTimers)));
            harmony.Patch(EngineAccess.Method(typeof(ClientEventManager), "TriggerRenderStage"), prefix: new HarmonyMethod(typeof(HeldMod), nameof(BeforeDrawing)));
        }

        /// <summary>From here on what this code runs by a timer or draws waits on this side, also what it adds later.</summary>
        internal static void Begin(ICoreAPI api, string mod, Assembly code)
        {
            if (code == null) return;   // a mod without code has no timers and draws nothing
            foreach (var owner in ModSwap.EventOwners(api).OfType<EventManager>()) Begin(owner, mod, code);
        }

        static void Begin(EventManager owner, string mod, Assembly code)
        {
            lock (holds)
            {
                var held = holds.GetValue(owner, _ => []);
                var hold = held.FirstOrDefault(h => h.Mod == mod);
                if (hold == null) holds.AddOrUpdate(owner, [.. held, hold = new Hold(mod)]);
                hold.Code.Add(code);
            }
        }

        /// <summary>The mod is complete on this side. It is drawn, and its timers go on as if no time had passed.</summary>
        internal static void End(ICoreAPI api, string mod)
        {
            foreach (var owner in ModSwap.EventOwners(api).OfType<EventManager>()) End(owner, mod);
        }

        static void End(EventManager owner, string mod)
        {
            if (Take(owner, mod) is { } hold)
                foreach (var (timer, since) in hold.Since) Move(timer, hold.Now - since - Never);
        }

        /// <summary>
        /// After a join that failed and was undone. What is still held never runs: it belongs to a mod that is not complete. A
        /// rebuild that fails keeps its hold instead, until a build of this mod starts.
        /// </summary>
        internal static void Forget(string mod)
        {
            foreach (var (owner, _) in holds.ToList()) Take(owner, mod);
        }

        static Hold Take(EventManager owner, string mod)
        {
            lock (holds)
            {
                if (!holds.TryGetValue(owner, out var held) || held.FirstOrDefault(h => h.Mod == mod) is not { } hold) return null;
                if (held.Length == 1) holds.Remove(owner);
                else holds.AddOrUpdate(owner, held.Where(h => h != hold).ToArray());
                return hold;
            }
        }

        // The game looks at every timer right after this, on the thread that adds and removes them.
        static void BeforeTimers(EventManager __instance, long ellapsedMilliseconds)
        {
            if (!holds.TryGetValue(__instance, out var held)) return;
            foreach (var hold in held) hold.Now = ellapsedMilliseconds;
            void Catch(object timer, params Delegate[] handlers)
            {
                if (held.Any(h => h.Since.ContainsKey(timer))) return;
                if (held.FirstOrDefault(h => h.Code.Any(code => handlers.Any(x => x != null && ModSwap.FromOld(x, code)))) is { } hold && hold.Since.TryAdd(timer, ellapsedMilliseconds))
                    Move(timer, Never);
            }
            void Look(object timer)
            {
                switch (timer)
                {
                    case GameTickListener t: Catch(t, t.Handler); break;
                    case GameTickListenerBlock t: Catch(t, t.Handler, t.HandlerBare); break;
                    case DelayedCallback t: Catch(t, t.Handler); break;
                    case DelayedCallbackBlock t: Catch(t, t.Handler); break;
                }
            }
            foreach (var field in lists)
                if (field.GetValue(__instance) is IList list)
                    for (int i = 0; i < list.Count; i++) Look(list[i]);   // by number, as the game does: a mod may add one from another thread
                else foreach (var timer in ((IDictionary)field.GetValue(__instance)).Values) Look(timer);
        }

        static bool IsHeld(Hold[] held, IRenderer renderer) => held.Any(h => h.Code.Any(code => ModSwap.DrawnBy(renderer, code)));

        /// <summary>
        /// Draws in place of the game while a mod is held, everything but what that mod draws itself. The game draws more of it:
        /// its items in a hand or a slot, its creatures, its windows. When one of those fails, the rest is drawn all the same.
        /// </summary>
        static bool BeforeDrawing(ClientEventManager __instance, ClientMain ___game, EnumRenderStage stage, float dt)
        {
            if (!holds.TryGetValue(__instance, out var held)) return true;
            var list = __instance.renderersByStage[(int)stage];
            for (int i = 0; i < list.Count; i++)   // by number, as the game does: drawing may add or take out one
            {
                var (renderer, name) = (list[i].Renderer, list[i].ProfilingName);
                if (IsHeld(held, renderer)) continue;
                var before = new Drawing(___game);
                try { Costs.Renderer(renderer, dt, stage); }
                catch (Exception e)
                {
                    before.Restore(___game);
                    if (held[^1].Told.Add($"{name} {e.GetType()}"))
                        Failures.Add($"{name} was not drawn while {string.Join(" and ", held.Select(h => h.Mod))} is not complete", e);
                }
            }
            return false;
        }

        /// <summary>What one renderer hands to the next. One that fails half way leaves it in any state.</summary>
        readonly struct Drawing(ClientMain game)
        {
            readonly ShaderProgramBase shader = ShaderProgramBase.CurrentShaderProgram;
            readonly FrameBufferRef buffer = ScreenManager.Platform.CurrentFrameBuffer;
            readonly int clips = game.api.Render.ScissorStack.Count;
            readonly bool projection = game.CurrentMatrixModeProjection;
            readonly (int, double[]) view = Copy(game.MvMatrix), projected = Copy(game.PMatrix);

            static (int, double[]) Copy(StackMatrix4 stack) => (stack.Count, stack.Count == 0 ? null : (double[])stack.Top.Clone());

            internal void Restore(ClientMain game)
            {
                if (ShaderProgramBase.CurrentShaderProgram != shader)
                {
                    ShaderProgramBase.CurrentShaderProgram?.Stop();
                    shader?.Use();
                }
                if (ScreenManager.Platform.CurrentFrameBuffer != buffer) ScreenManager.Platform.CurrentFrameBuffer = buffer;
                while (game.api.Render.ScissorStack.Count > clips) game.api.Render.PopScissor();
                game.CurrentMatrixModeProjection = projection;
                Back(game.MvMatrix, view);
                Back(game.PMatrix, projected);
            }

            static void Back(StackMatrix4 stack, (int Count, double[] Top) was)
            {
                while (stack.Count > was.Count) stack.Pop();
                if (stack.Count == was.Count && was.Count > 0) was.Top.CopyTo(stack.Top, 0);
            }
        }

        static void Move(object timer, long by)
        {
            if (timer is GameTickListenerBase tick) tick.LastUpdateMilliseconds += by;
            else ((DelayedCallbackBase)timer).CallAtEllapsedMilliseconds += by;
        }
    }
}
