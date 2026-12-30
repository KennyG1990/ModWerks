using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.Client.NoObf;
using Vintagestory.Server;

namespace VsLive
{
    /// <summary>
    /// A creature that cannot start on the client is left out, with the reason in the list of problems.
    /// The game's server logs such a creature and goes on without it. Its client closes the game. That also ended a live
    /// edit that was about to be undone: the server's message about the creature is handled first. So the client now does
    /// what the server does. Undoing the edit, or the next change to the code, brings the creature back.
    /// </summary>
    static class LeftOutCreatures
    {
        // The part of HandleEntityLoadedPacket that waits for the main thread.
        const string ArrivalType = "Vintagestory.Client.NoObf.ClientSystemEntities+<>c__DisplayClass8_0", ArrivalStep = "<HandleEntityLoadedPacket>b__0";

        static readonly ConcurrentDictionary<long, byte> ids = new();
        static MethodInfo make, arrive;
        [ThreadStatic] static bool making, arriving, leftOut;

        public static void Install(Harmony harmony)
        {
            if (!EngineAccess.Has("Creatures that cannot start")) return;
            make = EngineAccess.Method(typeof(ClientSystemEntities), "entityFromPacket");
            arrive = EngineAccess.Method(EngineAccess.TypeInFile("VintagestoryLib", ArrivalType), ArrivalStep);
            harmony.Patch(make, prefix: new HarmonyMethod(typeof(LeftOutCreatures), nameof(Make)));
            harmony.Patch(arrive, prefix: new HarmonyMethod(typeof(LeftOutCreatures), nameof(Arrive)));
        }

        // Both run the game's own step inside a try. A Harmony finalizer would be shorter, but one that hands an error on
        // takes the mod's lines out of the crash report.
        static bool Make(Packet_Entity entitypacket, ClientMain game, ref Entity __result)
        {
            // The game cannot run without your own player.
            if (making || new AssetLocation(entitypacket.EntityType).Equals(new AssetLocation("player"))) return true;
            making = true;
            try
            {
                __result = (Entity)make.Invoke(null, BindingFlags.DoNotWrapExceptions, null, new object[] { entitypacket, game }, null);
                ids.TryRemove(entitypacket.EntityId, out _);
            }
            catch (Exception e)
            {
                leftOut = true;
                ids[entitypacket.EntityId] = 0;
                Failures.Add($"{entitypacket.EntityType} ({entitypacket.EntityId}) could not start on the client, so it is not shown. Without the editor this closes the game", e);
            }
            finally { making = false; }
            return false;
        }

        static bool Arrive(object __instance)
        {
            if (arriving) return true;
            arriving = true;
            leftOut = false;
            try { arrive.Invoke(__instance, BindingFlags.DoNotWrapExceptions, null, null, null); }
            catch (NullReferenceException) when (leftOut) { }   // there is no creature to add
            finally { arriving = false; }
            return false;
        }

        /// <summary>After an edit in place: the server sends them again, as it does for a creature that comes into view.</summary>
        public static async Task TryAgain()
        {
            var again = ids.Keys.ToList();
            if (again.Count == 0) return;
            try
            {
                await GameAccess.OnServer(_ =>
                {
                    foreach (var client in ((ServerMain)GameAccess.ServerWorld).Clients.Values) client.TrackedEntities.ExceptWith(again);
                    return true;
                });
                foreach (var id in again) ids.TryRemove(id, out byte _);
            }
            catch (Exception e) { LiveCore.Log("creatures that were left out were not sent again: " + e.Message); }
        }
    }
}
