using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.Client;
using Vintagestory.Common;
using Vintagestory.Server;
using VsLive.Checks;

namespace VsLive
{
    /// <summary>
    /// The way back from a mod that fails while it joins the running world. A mod's own code can
    /// change anything, so nothing here tries to find out what it did. The world is saved and copied before the mod's
    /// first line runs. If the join then fails, the engine leaves the world, the copy takes the save's place and the
    /// engine enters it again, in the same process.
    /// </summary>
    internal sealed class JoinRecovery
    {
        static volatile string blocked;

        /// <summary>Why nothing may change the world now, or null. Never lasts longer than the world it is about.</summary>
        internal static string Blocked => EngineAccess.CoreProblem ?? blocked;

        internal static void Check()
        {
            if (Blocked is { } reason) throw new ApiError(409, reason);
        }

        /// <summary>A world is being loaded, so whatever was wrong with the last one is over.</summary>
        internal static void WorldEntered() { blocked = null; Stuck = false; }

        /// <summary>
        /// The mod holds a thread of the game, which nothing can take back, so the game cannot close by itself either.
        /// Ending the engine loses nothing: the world goes back to its copy when it opens.
        /// </summary>
        internal static volatile bool Stuck;

        /// <summary>While the world is being left, no more terrain is built for it.</summary>
        internal static volatile bool Leaving;

        readonly string mod;
        readonly object serverWorld = GameAccess.ServerWorld, clientWorld = GameAccess.ClientWorld;
        readonly Action<ISaveGame> forgetMod = WorldMods.Remember();
        internal readonly ModJoin.Side Server = new(), Client = new();
        WorldCheckpoint checkpoint;
        StartServerArgs world;

        /// <summary>Set just before the first line of the mod's own code can run.</summary>
        internal bool ModRan;

        JoinRecovery(string mod) => this.mod = mod;

        // ---------------------------------------------------------------- before the join

        /// <summary>Saves the world and copies the save. If that fails the join is refused, with nothing changed.</summary>
        internal static async Task<JoinRecovery> Begin(string mod)
        {
            var recovery = new JoinRecovery(mod);
            try { await recovery.Copy(); }
            catch (Exception e)
            {
                try { recovery.checkpoint?.Discard(); } catch (Exception) { }
                Failures.Add($"{mod} did not join: the world could not be copied first", e);
                throw new ApiError(409, $"{mod} did not join. The world has to be copied first, so that a failed join can be undone, and that failed. {e.Message} Nothing in the world was changed. Fix that and open the mod again.");
            }
            return recovery;
        }

        async Task Copy()
        {
            world = await GameAccess.OnScreenManager(sm => ModHost.RunningWorld(sm)) ?? throw new InvalidOperationException("No single-player world is on screen.");
            var server = (ServerMain)serverWorld;
            checkpoint = new WorldCheckpoint(server.GetSaveFilepath());
            checkpoint.Prepare(keepFree: 2L * Math.Max(0, server.Config.DieBelowDiskSpaceMb) << 20);

            var chunks = (ChunkServerThread)EngineAccess.Field(typeof(ServerMain), "chunkThread").GetValue(server);
            await Until(() => !chunks.runOffThreadSaveNow && !chunks.BackupInProgress, 60, "The game is still busy with an earlier save.");
            // The game does not save while it is unloading chunks, so ask until it does.
            bool saved = false;
            for (var until = DateTime.UtcNow.AddSeconds(20); !saved && DateTime.UtcNow < until;)
            {
                saved = await GameAccess.OnServer(api => SaveNow(api, server), 30_000);
                if (!saved) await Task.Delay(200);
            }
            if (!saved) throw new IOException("The game could not pause to save the world.");
            await Until(() => !chunks.runOffThreadSaveNow, 120, "The game did not finish saving the world.");

            // As the game's own /genbackup: a copy through its open save, while no other save starts.
            chunks.BackupInProgress = true;
            try
            {
                var database = (GameDatabase)EngineAccess.Field(typeof(ChunkServerThread), "gameDatabase").GetValue(chunks);
                await Task.Run(() => checkpoint.Make(file =>
                {
                    database.CreateBackup(file);
                    WorldMods.ReadRecordIn(file);   // throws if the copy is not a world
                }));
            }
            finally { chunks.BackupInProgress = false; }
            checkpoint.Watch(() => ServerRunning() && ReferenceEquals(GameAccess.ServerWorld, serverWorld));
        }

        /// <summary>Starts the game's own autosave. False when it could not begin; the game itself does not say so.</summary>
        static bool SaveNow(ICoreServerAPI api, ServerMain server)
        {
            if (!server.readyToAutoSave) return false;
            bool began = false;
            Action saving = () => began = true;
            api.Event.GameWorldSave += saving;
            try
            {
                var systems = (ServerSystem[])EngineAccess.Field(typeof(ServerMain), "Systems").GetValue(server);
                EngineAccess.Method(typeof(ServerSystemAutoSaveGame), "doAutoSave").Invoke(systems.OfType<ServerSystemAutoSaveGame>().Single(), null);
            }
            finally { api.Event.GameWorldSave -= saving; }
            return began;
        }

        static async Task Until(System.Func<bool> done, int seconds, string otherwise)
        {
            for (var until = DateTime.UtcNow.AddSeconds(seconds); !done(); await Task.Delay(50))
                if (DateTime.UtcNow > until) throw new TimeoutException(otherwise);
        }

        // ---------------------------------------------------------------- after it

        internal void Joined()
        {
            try { checkpoint.Finish(); }
            // The next open of this world sees that it holds the mod, and removes the copy then.
            catch (Exception e) { LiveCore.Log("could not remove the copy made before the join: " + e.Message); }
        }

        /// <summary>Puts the world back as it was before the join. Returns what to tell the user, which starts with why the join failed.</summary>
        internal async Task<ApiError> Undo(LiveMod failed, ApiError failure)
        {
            var why = failure.Message.TrimEnd();
            if (!why.EndsWith('.')) why += ".";
            if (!ModRan)
            {
                try { await GameAccess.OnClient(api => ForgetNames(api.Logger, api.Assets)); }
                catch (Exception e) { LiveCore.Log("could not forget the names of its world options: " + e.Message); }
                failed.RejectJoin();
                Attempt("remove the copy made before the join", checkpoint.Discard);
                LiveCore.Log($"{mod} did not join. None of its code had run, so the world was not left.");
                return new ApiError(failure.Status, why + " None of its code ran, so nothing in the world changed.");
            }

            blocked = $"{mod} could not join. The world is going back to how it was just before.";
            try
            {
                await Leave(failure);
                failed.RejectJoin();
                var changed = checkpoint.PutBack(TimeSpan.FromSeconds(10));
                LiveCore.Log($"The world is as it was before {mod}. What the failed join left is in {changed}");
                await Enter();
                return new ApiError(failure.Status, $"{why} The world went back to how it was just before the join. Fix the mod and open it again. The world as the mod left it is kept in \"{WorldCheckpoint.FolderName}\" next to the save, until a mod joins.");
            }
            catch (Exception e)
            {
                Failures.Add($"The world could not go back to how it was before {mod}", e);
                string where;
                if (ReferenceEquals(GameAccess.ServerWorld, serverWorld) && ServerRunning())
                {
                    Stuck = true;
                    where = blocked = $"The game cannot leave the world: {e.Message} Press Stop, then Play. The world goes back to how it was before {mod} when it opens.";
                }
                else
                {
                    Leaving = false;
                    blocked = null;
                    where = checkpoint.Copy != null
                        ? $"The world is closed, because its save could not be put back: {e.Message} Nothing is lost. The world before the join is in {checkpoint.Copy}, and as the mod left it in {checkpoint.Save}. Open the world again (Stop, then Play) and the first one is put back."
                        : $"The world went back to how it was just before the join, but did not open again: {e.Message}";
                }
                return new ApiError(failure.Status, why + " " + where);
            }
        }

        static bool ServerRunning() => ScreenManager.Platform.IsServerRunning;

        async Task Leave(ApiError failure)
        {
            // Its handlers would otherwise run while the world closes. The rest of what it added goes with the world.
            bool hung = failure.Status == 504;
            if (!hung)
            {
                try { await GameAccess.OnServer(api => { forgetMod(api.WorldManager.SaveGame); return Detach(api, Server); }); }
                catch (Exception e) { LiveCore.Log("could not detach the failed mod on the server: " + e.Message); }
                try { await GameAccess.OnClient(api => { ForgetNames(null, null); return Detach(api, Client); }); }
                catch (Exception e) { LiveCore.Log("could not detach the failed mod on the client: " + e.Message); }
            }
            forgetMod(null);
            Leaving = true;
            Attempt("wait for the terrain being built", EnginePatches.DrainTerrain);
            await GameAccess.OnScreenManager(sm => ModHost.LeaveWorld(sm, $"ModWerks: {mod} could not join"), 30_000);
            await Until(() => !ServerRunning(), 60, "The game server did not stop.");
            Leaving = false;
        }

        async Task Enter()
        {
            await GameAccess.OnScreenManager(sm => ModHost.EnterWorld(sm, world), 30_000);
            await Until(() => !ReferenceEquals(GameAccess.ServerWorld, serverWorld) && !ReferenceEquals(GameAccess.ClientWorld, clientWorld) && GameAccess.InWorld,
                300, "The world did not finish opening within 5 minutes.");
        }

        static bool Detach(ICoreAPI api, ModJoin.Side side)
        {
            if (side.Mod is not { Assembly: { } code } container) return false;
            foreach (var system in container.Systems.Reverse()) Attempt("dispose " + system.GetType().Name, system.Dispose);
            var enabled = EngineAccess.Field(typeof(ModLoader), "enabledSystems");
            enabled.SetValue(api.ModLoader, ((List<ModSystem>)enabled.GetValue(api.ModLoader)).Except(container.Systems).ToList());
            Attempt("remove its event handlers", () => ModSwap.SweepEvents(api, code));
            Attempt("remove its timers", () => ModSwap.SweepTimers(api, code));
            if (api is ICoreClientAPI capi) Attempt("remove its windows and keys", () => ModSwap.SweepClientHooks(capi, code));
            Attempt("remove its patches", () => ModSwap.SweepHarmony(code));
            return true;
        }

        static void Attempt(string what, Action action)
        {
            try { action(); }
            catch (Exception e) { LiveCore.Log($"after a failed join, could not {what}: {e.Message}"); }
        }

        // The game keeps the folders it reads names of world options from for as long as it runs, not for as long as
        // the world is open.
        bool ForgetNames(ILogger logger, IAssetManager assets)
        {
            var folders = EngineAccess.Field(typeof(TranslationService), "preLoadModPaths");
            bool removed = false;
            foreach (var side in new[] { Server, Client })
                if (side.NamesFrom is { } from)
                    foreach (var language in Lang.AvailableLanguages.Values)
                        if (folders.GetValue(language) is IDictionary<string, string> paths && paths.TryGetValue(from.ModId, out var path) &&
                            string.Equals(path, from.Folder, StringComparison.OrdinalIgnoreCase))
                            removed |= paths.Remove(from.ModId);
            if (removed && assets != null)
                foreach (var language in new[] { Lang.CurrentLocale, Lang.DefaultLocale }.Distinct().Where(Lang.AvailableLanguages.ContainsKey))
                    Lang.LoadLanguage(logger, assets, language);
            return removed;
        }
    }
}
