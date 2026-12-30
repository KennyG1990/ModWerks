using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Common;

namespace VsLive
{
    /// <summary>
    /// The timers of a mod stand still while it joins an open world or takes the place of its old build. At an ordinary
    /// start no timer runs before every mod is complete and can send. Here the world goes on meanwhile, and a timer that
    /// sends, or uses what a later step of its mod makes, would end the game.
    /// </summary>
    static class HeldTimers
    {
        sealed class Hold(Assembly code)
        {
            public readonly Assembly Code = code;
            public readonly Dictionary<object, long> Since = new(ReferenceEqualityComparer.Instance);
            public long Now;
        }

        const long Never = 1L << 50;   // milliseconds: later than any world gets old
        static readonly ConditionalWeakTable<EventManager, Hold> holds = new();   // goes with the world
        static readonly FieldInfo[] lists = new[] { "GameTickListenersEntity", "GameTickListenersBlock", "DelayedCallbacksEntity", "DelayedCallbacksBlock", "SingleDelayedCallbacksBlock" }
            .Select(name => EngineAccess.Field(typeof(EventManager), name)).ToArray();

        internal static void Install(Harmony harmony)
        {
            foreach (var name in new[] { "TriggerGameTick", "TriggerGameTickDebug" })
                harmony.Patch(EngineAccess.Method(typeof(EventManager), name), prefix: new HarmonyMethod(typeof(HeldTimers), nameof(BeforeTimers)));
        }

        /// <summary>From here on this mod's timers wait on this side, also those it adds later.</summary>
        internal static void Begin(ICoreAPI api, Assembly code)
        {
            foreach (var timers in ModSwap.EventOwners(api).OfType<EventManager>()) holds.AddOrUpdate(timers, new Hold(code));
        }

        /// <summary>The mod is complete on this side. Its timers go on as if no time had passed.</summary>
        internal static void End(ICoreAPI api, Assembly code)
        {
            foreach (var timers in ModSwap.EventOwners(api).OfType<EventManager>())
            {
                if (!holds.TryGetValue(timers, out var hold) || hold.Code != code) continue;   // another mod's may be there for good
                holds.Remove(timers);
                foreach (var (timer, since) in hold.Since) Move(timer, hold.Now - since - Never);
            }
        }

        /// <summary>
        /// After a join that failed and was undone. What is still held never runs: it belongs to a mod that is not complete. A
        /// rebuild that fails keeps its hold instead, until the old build starts again and has one of its own.
        /// </summary>
        internal static void Forget() => holds.Clear();

        // The game looks at every timer right after this, on the thread that adds and removes them.
        static void BeforeTimers(EventManager __instance, long ellapsedMilliseconds)
        {
            if (!holds.TryGetValue(__instance, out var hold)) return;
            hold.Now = ellapsedMilliseconds;
            void Catch(object timer, params System.Delegate[] handlers)
            {
                if (!hold.Since.ContainsKey(timer) && handlers.Any(h => h != null && ModSwap.FromOld(h, hold.Code)) && hold.Since.TryAdd(timer, ellapsedMilliseconds))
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

        static void Move(object timer, long by)
        {
            if (timer is GameTickListenerBase tick) tick.LastUpdateMilliseconds += by;
            else ((DelayedCallbackBase)timer).CallAtEllapsedMilliseconds += by;
        }
    }
}
