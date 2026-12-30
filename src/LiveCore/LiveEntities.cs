using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.Server;

namespace VsLive
{
    public static partial class LiveContent
    {
        static void ReadCreatures(ICoreServerAPI api, List<AssetChange> changes, object loader, Sent sent, ApplyState state, HashSet<AssetLocation> savedFiles)
        {
            var entityChanges = changes.Where(c => IsJson(c.Loc, "entities/")).ToList();
            if (entityChanges.Count == 0) return;

            var codes = new HashSet<AssetLocation>();
            var removalCandidates = new HashSet<AssetLocation>();
            var perFileOldCodes = new Dictionary<AssetChange, HashSet<AssetLocation>>();
            var parsedFiles = new List<(AssetChange Change, List<EntityProperties> Expanded)>();

            foreach (var change in entityChanges)
            {
                var oldCodes = new HashSet<AssetLocation>();
                if (!change.Added)
                    oldCodes.UnionWith(OldCodes(api, loader, "Vintagestory.ServerMods.NoObf.EntityType", change));
                if (state.TypeCodes.TryGetValue(change.Loc, out var remembered))
                    oldCodes.UnionWith(remembered);
                perFileOldCodes[change] = oldCodes;
                removalCandidates.UnionWith(oldCodes);
            }

            foreach (var change in entityChanges)
            {
                try
                {
                    var oldCodes = perFileOldCodes[change];
                    var expanded = change.Deleted
                        ? new List<EntityProperties>()
                        : Expand(api, loader, "Vintagestory.ServerMods.NoObf.EntityType", change.Loc, change.New)
                            .Select(variant => (EntityProperties)EngineAccess.Method(variant.GetType(), "CreateProperties")
                                .Invoke(variant, new object[] { api }))
                            .ToList();
                    foreach (var type in expanded)
                    {
                        if (!codes.Add(type.Code)) throw new InvalidOperationException($"Duplicate creature {type.Code}.");
                        bool isUpdate = api.World.GetEntityType(type.Code) != null &&
                            (oldCodes.Contains(type.Code) || removalCandidates.Contains(type.Code));
                        CheckCreature(api, type, allowExisting: isUpdate);
                        if (type.Server == null) throw new InvalidOperationException($"Missing server settings for {type.Code}.");
                        if (isUpdate) sent.UpdatedCreatureCodes.Add(type.Code);
                        sent.Creatures.Add(type);
                    }
                    parsedFiles.Add((change, expanded));
                }
                catch (Exception e) when (e is not Failures.FileError)
                {
                    throw new Failures.FileError(change.Loc.ToString(), e);
                }
            }

            var playerCode = new AssetLocation("game", "player");
            foreach (var code in removalCandidates)
            {
                if (codes.Contains(code)) continue;
                if (api.World.GetEntityType(code) == null) continue;
                if (playerCode.Equals(code))
                    throw new InvalidOperationException("Cannot delete the built-in player entity.");
                sent.RemovedCreatureCodes.Add(code);
            }
            sent.CreaturePassage = Renames(api, CreatureNames, codes, ((ServerMain)api.World).EntityTypesByCode.Keys, c => api.World.GetEntityType(c) != null, sent.RemovedCreatureCodes, _ => false);
            foreach (var (now, old) in sent.CreaturePassage.From)
                sent.RenamedCreatures[old] = now;
            // A slip in a code would take every living one with it. Who wants that deletes the file, or patches the creature away.
            // Without a living one there is nothing to lose: a new creature's code can be put right as often as it takes.
            var alive = sent.RemovedCreatureCodes.Count == 0 ? new HashSet<AssetLocation>()
                : api.World.LoadedEntities.Values.Where(e => e.Code != null).Select(e => e.Code).ToHashSet();
            foreach (var (change, _) in parsedFiles)
            {
                if (change.Deleted || state.Joining || !savedFiles.Contains(change.Loc)) continue;
                var lost = perFileOldCodes[change].Where(c => sent.RemovedCreatureCodes.Contains(c) && !sent.RenamedCreatures.ContainsKey(c) && alive.Contains(c)).Select(c => c.ToString()).OrderBy(c => c).ToList();
                if (lost.Count > 0)
                    throw new Failures.FileError(change.Loc.ToString(), new InvalidOperationException(
                        $"This edit renames or takes away {string.Join(", ", lost)}, and the living ones would be gone with it. " +
                        "Give the creature its code back, and rename it with Rename in the editor (vs_rename_asset): then they go on under the new name. " +
                        "To do without it, press Play again, or remove the living ones first."));
            }

            foreach (var (change, expanded) in parsedFiles)
            {
                if (!state.TypeCodes.TryGetValue(change.Loc, out var tracked))
                    state.TypeCodes[change.Loc] = tracked = new HashSet<AssetLocation>();
                tracked.UnionWith(expanded.Select(t => t.Code));
            }
        }

        static void CheckCreature(ICoreAPI api, EntityProperties type, bool allowExisting = false)
        {
            if (!allowExisting && api.World.GetEntityType(type.Code) != null)
                throw new InvalidOperationException($"Creature {type.Code} already exists on {api.Side}.");
            var registry = (ClassRegistry)EngineAccess.Field(typeof(ClassRegistryAPI), "registry").GetValue(api.ClassRegistry);
            if (type.Class == null || !registry.entityClassNameToTypeMapping.TryGetValue(type.Class, out var cls)
                || !typeof(Entity).IsAssignableFrom(cls) || cls.IsAbstract)
                throw new InvalidOperationException($"Unknown creature class {type.Class} for {type.Code} on {api.Side}.");
            var shape = type.Client?.Shape?.Base;
            if (shape == null || !api.Assets.Exists(shape.Clone().WithPathPrefixOnce("shapes/").WithPathAppendixOnce(".json")))
            {
                // The game would show nothing in its place, and says so in its log only.
                bool elsewhere = shape != null && api.Side == EnumAppSide.Client && GameAccess.Server?.Assets.Exists(shape.Clone().WithPathPrefixOnce("shapes/").WithPathAppendixOnce(".json")) == true;
                throw new InvalidOperationException($"Missing creature shape {shape} for {type.Code}" +
                    (elsewhere ? " on the client: a player does not have the files of a mod for the server only." : "."));
            }
        }

        static void PrepareCreatures(ICoreClientAPI api, ClientMain game, Sent sent)
        {
            var types = sent.ClientCreatures;
            foreach (var packet in sent.CreaturePackets)
            {
                var type = EntityTypeNet.FromPacket(packet, null);
                CheckCreature(api, type, allowExisting: sent.UpdatedCreatureCodes.Contains(type.Code));
                types.Add(type);
            }
            game.TesselatorManager.LoadEntityShapes(types, api);
            PlaceNewTextures(game, game.EntityAtlasManager, () =>
                EngineAccess.Method(typeof(EntityTextureAtlasManager), "CollectTextures")
                    .Invoke(game.EntityAtlasManager, new object[] { types }));
            if (sent.UpdatedCreatureCodes.Count > 0)
                ClearAnimationCache(api, types);
        }

        static void InvalidateCreatureLists(ClientMain game)
        {
            EngineAccess.Field(typeof(ClientMain), "entityTypesCached").SetValue(game, null);
            EngineAccess.Field(typeof(ClientMain), "entityCodesCached").SetValue(game, null);
        }

        static float? ConfiguredMaxHealth(EntityProperties type)
        {
            if (type?.Server?.BehaviorsAsJsonObj == null) return null;
            foreach (var beh in type.Server.BehaviorsAsJsonObj)
            {
                if (beh?["code"]?.AsString() == "health" && beh["maxhealth"]?.Exists == true)
                    return beh["maxhealth"].AsFloat(0f);
            }
            return null;
        }

        static void SyncEntitySpawner(ServerMain server, IEnumerable<KeyValuePair<AssetLocation, EntityProperties>> entries)
        {
            var entryList = entries.ToList();
            if (entryList.Count == 0) return;

            bool anyRemoved = entryList.Any(kv => kv.Value == null);
            var systems = EngineAccess.Field(typeof(ServerMain), "Systems")?.GetValue(server) as ServerSystem[];
            var spawner = systems?.OfType<ServerSystemEntitySpawner>().FirstOrDefault();
            if (spawner != null)
            {
                var dictField = EngineAccess.Field(typeof(ServerSystemEntitySpawner), "entityTypesByCode");
                if (dictField?.GetValue(spawner) is Dictionary<AssetLocation, EntityProperties> existing)
                {
                    var next = new Dictionary<AssetLocation, EntityProperties>(existing);
                    foreach (var (code, prop) in entryList)
                    {
                        if (prop != null) next[code] = prop;
                        else next.Remove(code);
                    }
                    dictField.SetValue(spawner, next);
                }
                if (anyRemoved && EngineAccess.Field(typeof(ServerSystemEntitySpawner), "readyToSpawn")?.GetValue(spawner) is { } readyQueue)
                    readyQueue.GetType().GetMethod("Clear")?.Invoke(readyQueue, null); // .NET's own
            }

            var toInit = entryList.Select(kv => kv.Value).Where(t => t?.Server?.SpawnConditions?.Runtime != null).ToList();
            if (toInit.Count > 0)
            {
                var searchCache = new Dictionary<AssetLocation, Block[]>();
                var lcg = new LCGRandom();
                lcg.SetWorldSeed(server.World.Seed);
                foreach (var t in toInit)
                    t.Server.SpawnConditions.Runtime.Initialise(lcg, server, t.Code.ToShortString(), searchCache);
            }
        }

        /// <summary>A creature as it was before it moved onto changed settings, so that a change that fails halfway can put it back.</summary>
        sealed class Before
        {
            public Entity Entity;
            public BedPassenger Bed;
            public byte[] Data;
            public long Chunk;
            public bool MovedOver;
            public bool Far;   // its type is back, and its land was not loaded then
        }

        /// <summary>Takes a creature out of the server's world, to be put back in from its data. Nobody is told that it left.</summary>
        static void TakeOut(ServerMain server, Entity e, long chunk)
        {
            server.DespawnEntity(e, new EntityDespawnData { Reason = EnumDespawnReason.Unload });
            server.EntityDespawnSendQueue.RemoveAll(kv => kv.Key == e);
            server.WorldMap.GetServerChunk(chunk)?.RemoveEntity(e.EntityId);
        }

        /// <summary>
        /// Takes out a creature that is only half there, because its own code failed on the way in or on the way out. Each
        /// of its parts has to leave: one that stays in the physics list goes on moving, and the players are sent it again
        /// and again.
        /// </summary>
        static void LetGo(ServerMain server, Entity e, long chunk)
        {
            var gone = new EntityDespawnData { Reason = EnumDespawnReason.Unload };
            try { e.OnEntityDespawn(gone); }
            catch (Exception)
            {
                foreach (var part in e.SidedProperties?.Behaviors?.ToList() ?? new List<EntityBehavior>())
                    try { part.OnEntityDespawn(gone); } catch (Exception) { }
            }
            e.State = EnumEntityState.Despawned;
            server.EntityDespawnSendQueue.RemoveAll(kv => kv.Key == e);
            server.WorldMap.GetServerChunk(chunk)?.RemoveEntity(e.EntityId);
            // Through its own type: the plain dictionary's TryRemove leaves the creature in the cached list that the game ticks.
            var all = (CachingConcurrentDictionary<long, Entity>)((IServerWorldAccessor)server).LoadedEntities;
            if (all.TryGetValue(e.EntityId, out var loaded) && ReferenceEquals(loaded, e)) all.TryRemove(e.EntityId, out _);
        }

        /// <summary>Puts a creature in the server's world from its data, with the settings its code has now.</summary>
        static Entity PutIn(ICoreServerAPI api, ServerMain server, AssetLocation code, byte[] data, long chunk, Dictionary<string, string> names = null)
        {
            var fresh = api.ClassRegistry.CreateEntity(server.EntityTypesByCode[code]);
            var from = new BinaryReader(new MemoryStream(data));
            if (names == null) fresh.FromBytes(from, false);
            else fresh.FromBytes(from, false, names);
            var terrain = server.WorldMap.GetServerChunk(chunk);
            terrain?.AddEntity(fresh);
            if (server.LoadEntity(fresh, chunk)) return fresh;
            // The game only logs why. It leaves the creature in the terrain, where it would be saved broken, and in its
            // list of loaded ones too if it was the very last step that failed.
            LetGo(server, fresh, chunk);
            throw new InvalidOperationException($"entity {code} ({fresh.EntityId}) did not load again after live edit; the server log says why");
        }

        /// <summary>
        /// The creatures whose type was deleted live, by world. They come back when the type does, as placed blocks do. The
        /// world on the disk has no place for a creature without a type, so what is still here when it closes is gone.
        /// </summary>
        static readonly ConditionalWeakTable<object, List<Before>> Shelf = new();

        /// <summary>
        /// Puts the kept creatures of these types back in the world, once everything else has worked. One that fails stays kept
        /// for the next try. One whose land was not loaded comes back with whatever is saved next.
        /// </summary>
        static async Task BringBack(Sent sent, object serverWorld, object clientWorld)
        {
            if (!Shelf.TryGetValue(serverWorld, out var kept) || kept.Count == 0) return;
            var codes = sent.Creatures.Select(t => t.Code).ToHashSet();
            var back = new List<ModSwap.Moved>();
            int far = 0;
            try
            {
                await GameAccess.OnServer(api =>
                {
                    if (GameAccess.ServerWorld != serverWorld) return false;
                    var server = (ServerMain)serverWorld;
                    foreach (var was in kept.Where(k => codes.Contains(k.Entity.Code) || k.Far && server.EntityTypesByCode.ContainsKey(k.Entity.Code)).ToList())
                    {
                        if (was.Far = server.WorldMap.GetServerChunk(was.Chunk) == null) { far++; continue; }
                        try
                        {
                            if (api.World.GetEntityById(was.Entity.EntityId) == null) back.Add(ForClient(PutIn(api, server, was.Entity.Code, was.Data, was.Chunk)));
                            kept.Remove(was);
                        }
                        catch (Exception e) { Failures.Add($"Could not bring creature {was.Entity.Code} ({was.Entity.EntityId}) back", e); }
                    }
                    return true;
                }, PassWaitMs);
                if (back.Count > 0)
                    await GameAccess.OnClient(capi =>
                    {
                        if (GameAccess.ClientWorld == clientWorld) ModSwap.RespawnMovedOnClient(capi, back);
                        return true;
                    }, PassWaitMs);
            }
            catch (Exception e) { Failures.Add("Could not bring creatures back", e); }
            if (back.Count > 0) sent.Lines.Add($"{back.Count} living creature(s) came back with their type");
            if (far > 0) sent.Lines.Add($"{far} more wait in land that is not loaded: the next change you save there brings them back");
        }

        /// <summary>Whoever sits on a creature gets off before it goes. The game does that only when it dies.</summary>
        static void LetRidersOff(Entity e)
        {
            foreach (var seat in e.GetInterface<IMountable>()?.Seats ?? Array.Empty<IMountableSeat>())
                if (seat?.Passenger is EntityAgent rider && !rider.TryUnmount())
                    LiveCore.Log($"{rider.Code} could not get off {e.Code} ({e.EntityId}) before it was removed");
        }

        static ModSwap.Moved ForClient(Entity fresh)
        {
            var data = new MemoryStream();
            fresh.ToBytes(new BinaryWriter(data), forClient: true);
            return new ModSwap.Moved(fresh.EntityId, fresh.Code.ToString(), fresh.SimulationRange, data.ToArray());
        }

        /// <summary>Every creature a failed change had moved, or was moving, is again as it was. Its old settings have to be back first.</summary>
        static List<ModSwap.Moved> PutBack(ICoreServerAPI api, ServerMain server, List<Before> before, Sent sent)
        {
            var back = new List<ModSwap.Moved>();
            foreach (var was in before)
            {
                var now = api.World.GetEntityById(was.Entity.EntityId);
                if (now == null && was.MovedOver) continue;   // it died, or its terrain was unloaded, since it moved
                try
                {
                    var bed = now == null ? was.Bed : BedPassenger.Capture(api.World, now);
                    // It can have walked into other terrain since, and the terrain it was in can be gone.
                    long chunk = now != null && server.WorldMap.GetServerChunk(was.Chunk) == null ? now.InChunkIndex3d : was.Chunk;
                    if (now != null)
                        try { TakeOut(server, now, now.InChunkIndex3d); }
                        catch (Exception e)
                        {
                            // Its own code failed on the way out. It still has to make room for the one from before.
                            LiveCore.Log($"creature {was.Entity.Code} ({was.Entity.EntityId}) failed while it was taken out: {e.GetBaseException().Message}");
                            LetGo(server, now, now.InChunkIndex3d);
                        }
                    var fresh = PutIn(api, server, was.Entity.Code, was.Data, chunk);
                    bed?.Transfer(api.World, fresh);
                    back.Add(ForClient(fresh));
                }
                catch (Exception e)
                {
                    sent.CreaturesHalfDone = true;
                    Shelf.GetOrCreateValue(server).Add(was);   // the next save of its file tries again
                    Failures.Add($"Could not put creature {was.Entity.Code} ({was.Entity.EntityId}) back after a failed change", e);
                }
            }
            return back;
        }

        // Prepare both sides first. Publish to both sides and migrate/despawn living entities if types changed or were removed.
        static async Task PublishCreatures(Sent sent, object serverWorld, object clientWorld)
        {
            var priorClient = new Dictionary<AssetLocation, EntityProperties>();
            var priorServer = new Dictionary<AssetLocation, EntityProperties>();
            var before = new List<Before>();
            var removedEntityIds = new HashSet<long>();
            Dictionary<string, string> priorNames = null;
            bool serverMutated = false;
            try
            {
                if (sent.ClientCreatures.Count > 0)
                {
                    await GameAccess.OnClient(api =>
                    {
                        if (GameAccess.ClientWorld != clientWorld) throw new InvalidOperationException("Client world changed.");
                        var game = (ClientMain)clientWorld;
                        foreach (var type in sent.ClientCreatures)
                            CheckCreature(api, type, allowExisting: sent.UpdatedCreatureCodes.Contains(type.Code));
                        foreach (var type in sent.ClientCreatures)
                        {
                            priorClient[type.Code] = game.EntityClassesByCode.TryGetValue(type.Code, out var prev) ? prev : null;
                            if (prev != null) type.Id = prev.Id;
                            EngineAccess.Method(typeof(EntityProperties), "PopulateDrops").Invoke(type, new object[] { game });
                            game.EntityClassesByCode[type.Code] = type;
                        }
                        InvalidateCreatureLists(game);
                        return true;
                    }, PassWaitMs);
                }

                var moved = new List<ModSwap.Moved>();
                await GameAccess.OnServer(api =>
                {
                    if (GameAccess.ServerWorld != serverWorld) throw new InvalidOperationException("Server world changed.");
                    var server = (ServerMain)serverWorld;
                    foreach (var type in sent.Creatures)
                        CheckCreature(api, type, allowExisting: sent.UpdatedCreatureCodes.Contains(type.Code));
                    serverMutated = true;

                    var removedProps = new List<EntityProperties>();
                    if (sent.RemovedCreatureCodes.Count > 0)
                    {
                        foreach (var e in api.World.LoadedEntities.Values
                            .Where(e => e is not EntityPlayer && e.Code != null && sent.RemovedCreatureCodes.Contains(e.Code) && !sent.RenamedCreatures.ContainsKey(e.Code)).ToList())
                        {
                            try { LetRidersOff(e); }
                            catch (Exception off) { LiveCore.Log($"riders of {e.Code} ({e.EntityId}): {off.GetBaseException().Message}"); }
                            var data = new MemoryStream();
                            e.ToBytes(new BinaryWriter(data), forClient: false);
                            var was = new Before { Entity = e, Bed = BedPassenger.Capture(api.World, e), Data = data.ToArray(), Chunk = e.InChunkIndex3d, MovedOver = false };
                            before.Add(was);
                            removedEntityIds.Add(e.EntityId);
                            try { server.DespawnEntity(e, new EntityDespawnData { Reason = EnumDespawnReason.Removed }); }
                            catch { LetGo(server, e, was.Chunk); }
                            server.EntityDespawnSendQueue.RemoveAll(kv => kv.Key == e);
                            server.WorldMap.GetServerChunk(was.Chunk)?.RemoveEntity(e.EntityId);
                        }
                        foreach (var code in sent.RemovedCreatureCodes)
                        {
                            if (server.EntityTypesByCode.TryGetValue(code, out var prev))
                            {
                                priorServer[code] = prev;
                                removedProps.Add(prev);
                                server.EntityTypesByCode.Remove(code);
                            }
                        }
                    }

                    foreach (var type in sent.Creatures)
                    {
                        priorServer.TryAdd(type.Code, server.EntityTypesByCode.TryGetValue(type.Code, out var prev) ? prev : null);
                        if (server.EntityTypesByCode.TryGetValue(type.Code, out prev))
                        {
                            type.Id = prev.Id;
                            server.EntityTypesByCode[type.Code] = type;
                        }
                        else
                        {
                            api.RegisterEntityClass(type.Class, type);
                        }
                    }
                    EngineAccess.Field(typeof(ServerMain), "entityTypesCached").SetValue(server, server.EntityTypesByCode.Values.ToList());
                    EngineAccess.Field(typeof(ServerMain), "entityCodesCached").SetValue(server, null);
                    if (sent.RenamedCreatures.Count > 0)
                    {
                        priorNames = server.EntityCodeRemappings;
                        server.EntityCodeRemappings = Led(priorNames, sent.RenamedCreatures);
                    }
                    if (removedProps.Count > 0) ClearAnimationCache(api, removedProps);
                    SyncEntitySpawner(server,
                        sent.RemovedCreatureCodes.Select(c => new KeyValuePair<AssetLocation, EntityProperties>(c, null))
                            .Concat(sent.Creatures.Select(t => new KeyValuePair<AssetLocation, EntityProperties>(t.Code, t))));

                    if (sent.UpdatedCreatureCodes.Count + sent.RenamedCreatures.Count > 0)
                    {
                        var names = sent.RenamedCreatures.ToDictionary(r => r.Key.ToString(), r => r.Value.ToString());
                        foreach (var e in api.World.LoadedEntities.Values
                            .Where(e => e is not EntityPlayer && e.Code != null && (sent.UpdatedCreatureCodes.Contains(e.Code) || sent.RenamedCreatures.ContainsKey(e.Code))).ToList())
                        {
                            var oldHealthTree = e.WatchedAttributes.GetTreeAttribute("health");
                            float? oldBaseMax = oldHealthTree?.HasAttribute("basemaxhealth") == true ? oldHealthTree.GetFloat("basemaxhealth") : null;
                            float? oldCurHealth = oldHealthTree?.HasAttribute("currenthealth") == true ? oldHealthTree.GetFloat("currenthealth") : null;
                            var data = new MemoryStream();
                            e.ToBytes(new BinaryWriter(data), forClient: false);
                            var was = new Before { Entity = e, Bed = BedPassenger.Capture(api.World, e), Data = data.ToArray(), Chunk = e.InChunkIndex3d };
                            before.Add(was);
                            TakeOut(server, e, was.Chunk);
                            var code = sent.RenamedCreatures.GetValueOrDefault(e.Code) ?? e.Code;
                            var nextType = server.EntityTypesByCode[code];
                            var fresh = PutIn(api, server, code, was.Data, was.Chunk, names);
                            was.MovedOver = true;
                            was.Bed?.Transfer(api.World, fresh);

                            var oldCfgMax = ConfiguredMaxHealth(priorServer.GetValueOrDefault(e.Code));
                            var newCfgMax = ConfiguredMaxHealth(nextType);
                            if (newCfgMax.HasValue && (!oldCfgMax.HasValue || MathF.Abs(oldCfgMax.Value - newCfgMax.Value) > 0.0001f))
                            {
                                var ht = fresh.WatchedAttributes.GetTreeAttribute("health");
                                if (ht != null)
                                {
                                    ht.SetFloat("basemaxhealth", newCfgMax.Value);
                                    if (!oldCurHealth.HasValue || !oldBaseMax.HasValue || oldCurHealth.Value >= oldBaseMax.Value - 0.001f || oldCurHealth.Value > newCfgMax.Value)
                                        ht.SetFloat("currenthealth", newCfgMax.Value);
                                    var hBeh = fresh.GetBehavior("health");
                                    if (hBeh != null) EngineAccess.Method(hBeh.GetType(), "MarkDirty")?.Invoke(hBeh, null);
                                }
                            }

                            moved.Add(ForClient(fresh));
                        }
                    }
                    return true;
                }, PassWaitMs);

                if (sent.RemovedCreatureCodes.Count > 0 || moved.Count > 0)
                {
                    await GameAccess.OnClient(capi =>
                    {
                        if (GameAccess.ClientWorld != clientWorld) throw new InvalidOperationException("Client world changed.");
                        var game = (ClientMain)clientWorld;
                        if (sent.RemovedCreatureCodes.Count > 0)
                        {
                            var toDespawn = game.LoadedEntities.Values
                                .Where(e => e is not EntityPlayer && (removedEntityIds.Contains(e.EntityId) ||
                                    (e.Code != null && sent.RemovedCreatureCodes.Contains(e.Code) && !moved.Any(m => m.Id == e.EntityId))))
                                .ToList();
                            foreach (var e in toDespawn)
                                ModSwap.DespawnOnClient(game, e, EnumDespawnReason.Removed);
                            var removedClientProps = new List<EntityProperties>();
                            foreach (var code in sent.RemovedCreatureCodes)
                            {
                                if (game.EntityClassesByCode.TryGetValue(code, out var prev))
                                {
                                    priorClient.TryAdd(code, prev);
                                    removedClientProps.Add(prev);
                                    game.EntityClassesByCode.Remove(code);
                                }
                            }
                            if (removedClientProps.Count > 0) ClearAnimationCache(capi, removedClientProps);
                            InvalidateCreatureLists(game);
                        }
                        if (moved.Count > 0)
                            ModSwap.RespawnMovedOnClient(capi, moved);
                        return true;
                    }, PassWaitMs);
                }

                var addedCodes = sent.Creatures.Where(t => !sent.UpdatedCreatureCodes.Contains(t.Code)).Select(t => t.Code).ToList();
                var updatedCodes = sent.Creatures.Where(t => sent.UpdatedCreatureCodes.Contains(t.Code)).Select(t => t.Code).ToList();
                if (addedCodes.Count > 0)
                    sent.Lines.Add($"new creature types on both sides: {string.Join(", ", addedCodes)}");
                if (updatedCodes.Count > 0)
                    sent.Lines.Add($"updated creature types on both sides: {string.Join(", ", updatedCodes)} ({moved.Count} loaded migrated)");
                if (updatedCodes.Any(c => c.Domain == "game" && c.Path == "player"))
                    sent.Lines.Add("the players in this world keep the settings they came with; a changed game:player reaches them at the next Play");
                if (sent.RenamedCreatures.Count > 0)
                {
                    await GameAccess.OnServer(api =>
                    {
                        if (GameAccess.ServerWorld == serverWorld)
                            Went((ServerMain)serverWorld, sent.CreaturePassage, c => api.World.GetEntityType(c) != null);
                        return true;
                    }, PassWaitMs);
                    sent.Lines.Add($"renamed creature types on both sides: {string.Join(", ", sent.RenamedCreatures.Select(r => $"{r.Key} is now {r.Value}"))} ({moved.Count} living go on)");
                }
                var removed = sent.RemovedCreatureCodes.Where(c => !sent.RenamedCreatures.ContainsKey(c)).ToList();
                if (removed.Count > 0)
                    sent.Lines.Add($"removed creature types on both sides: {string.Join(", ", removed)} ({removedEntityIds.Count} living taken out" +
                        (removedEntityIds.Count > 0 ? "; they come back with the type, until this world is left)" : ")"));
                if (removedEntityIds.Count > 0)
                    Shelf.GetOrCreateValue(serverWorld).AddRange(before.Where(b => removedEntityIds.Contains(b.Entity.EntityId)));
            }
            catch
            {
                // Each side goes back by itself. The client may be the reason for the failure, and not answer.
                await Undo("client", () => GameAccess.OnClient(api =>
                {
                    if (GameAccess.ClientWorld != clientWorld) return false;
                    var game = (ClientMain)clientWorld;
                    foreach (var kv in priorClient)
                    {
                        if (kv.Value == null) game.EntityClassesByCode.Remove(kv.Key);
                        else game.EntityClassesByCode[kv.Key] = kv.Value;
                    }
                    InvalidateCreatureLists(game);
                    return true;
                }));
                if (serverMutated && GameAccess.ServerWorld == serverWorld)
                {
                    var back = new List<ModSwap.Moved>();
                    await Undo("server", () => GameAccess.OnServer(api =>
                    {
                        if (GameAccess.ServerWorld != serverWorld) return false;
                        var server = (ServerMain)serverWorld;
                        foreach (var kv in priorServer)
                        {
                            if (kv.Value == null) server.EntityTypesByCode.Remove(kv.Key);
                            else server.EntityTypesByCode[kv.Key] = kv.Value;
                        }
                        EngineAccess.Field(typeof(ServerMain), "entityTypesCached").SetValue(server, server.EntityTypesByCode.Values.ToList());
                        EngineAccess.Field(typeof(ServerMain), "entityCodesCached").SetValue(server, null);
                        SyncEntitySpawner(server, priorServer);
                        if (priorNames != null) server.EntityCodeRemappings = priorNames;
                        back = PutBack(api, server, before, sent);
                        return true;
                    }));
                    if (back.Count > 0)
                        await Undo("client", () => GameAccess.OnClient(capi =>
                        {
                            if (GameAccess.ClientWorld == clientWorld) ModSwap.RespawnMovedOnClient(capi, back);
                            return true;
                        }));
                }
                throw;
            }
            await BringBack(sent, serverWorld, clientWorld);

            async Task Undo(string side, System.Func<Task<bool>> work)
            {
                try { await work(); }
                catch (Exception e)
                {
                    sent.CreaturesHalfDone = true;
                    Failures.Add($"Could not put creatures back on the {side} after a failed change", e);
                }
            }
        }
    }
}
