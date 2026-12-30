using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using ApiDict = Vintagestory.API.Datastructures.OrderedDictionary<Vintagestory.API.Common.AssetLocation, int>;

namespace VsLive
{
    /// <summary>The client half of <see cref="LiveContent"/>: it mirrors what the server pass did.</summary>
    public static partial class LiveContent
    {
        /// <summary>
        /// A type is put in the client's tables before it is loaded, and the world map thread reads those tables while
        /// the pass runs. A pass that fails halfway therefore puts every replaced type back, so no half-made type is
        /// left for the map to draw, and each type read from a packet has its api before it is put in.
        /// </summary>
        static List<string> ClientPass(ICoreClientAPI capi, List<AssetChange> changes, Sent sent, bool joining,
            Dictionary<AssetLocation, IAsset> priorClientAssets = null, PatchPlan clientPatchPlan = null)
        {
            var undo = new List<Action>();
            try
            {
                var lines = ClientPassCore(capi, changes, sent, undo, joining, priorClientAssets, clientPatchPlan);
                sent.ClientUndo = undo;
                return lines;
            }
            catch
            {
                for (int i = undo.Count - 1; i >= 0; i--) Quietly(undo[i]);
                throw;
            }
        }

        static readonly System.Reflection.FieldInfo CollectibleApi = EngineAccess.Field(typeof(CollectibleObject), "api");
        static readonly System.Reflection.FieldInfo ShaderProgramsField = EngineAccess.Field(typeof(ShaderRegistry), "shaderPrograms");
        static readonly System.Reflection.FieldInfo ShaderIncludesField = EngineAccess.Field(typeof(ShaderRegistry), "includes");
        static readonly System.Reflection.FieldInfo ClientSystemsField = EngineAccess.Field(typeof(ClientMain), "clientSystems");
        static readonly System.Reflection.FieldInfo ClientSystemGameField = EngineAccess.Field(typeof(ClientSystem), "game");
        static readonly System.Reflection.FieldInfo SoundConfigField = EngineAccess.Field(typeof(ClientMain), "SoundConfig");
        static readonly System.Reflection.FieldInfo AmbientSoundsField = EngineAccess.Field(typeof(SystemPlayerSounds), "ambientSounds");
        static readonly System.Reflection.FieldInfo ShouldStartScanningLockField = EngineAccess.Field(typeof(SystemClientTickingBlocks), "shouldStartScanningLock");
        static readonly System.Reflection.FieldInfo ShouldStartScanningField = EngineAccess.Field(typeof(SystemClientTickingBlocks), "shouldStartScanning");

        internal static void InstallAmbientSoundGuard(Harmony harmony)
        {
            if (!EngineAccess.Has("Live content")) return;
            var onScan = EngineAccess.Method(typeof(SystemPlayerSounds), "OnAmbientSoundScan");
            if (onScan != null)
                harmony.Patch(onScan, prefix: new HarmonyMethod(typeof(LiveContent), nameof(FilterMissingAmbientSounds)));
        }

        static void FilterMissingAmbientSounds(SystemPlayerSounds __instance, List<AmbientSound> newAmbientSounds)
        {
            if (newAmbientSounds == null || newAmbientSounds.Count == 0) return;
            if (ClientSystemGameField?.GetValue(__instance) is not ClientMain game || SoundConfigField?.GetValue(game) == null) return;
            newAmbientSounds.RemoveAll(a =>
            {
                if (a?.AssetLoc == null) return true;
                var resolved = game.ResolveSoundPath(a.AssetLoc.Clone());
                if (resolved == null) return true;
                var fullLoc = resolved.Clone().WithPathPrefixOnce("sounds/").WithPathAppendixOnce(".ogg");
                return !ScreenManager.soundAudioData.ContainsKey(fullLoc);
            });
        }

        static List<string> ClientPassCore(ICoreClientAPI capi, List<AssetChange> changes, Sent sent, List<Action> undo, bool joining,
            Dictionary<AssetLocation, IAsset> priorClientAssets = null, PatchPlan clientPatchPlan = null)
        {
            var game = (ClientMain)GameAccess.ClientWorld;
            var am = (AssetManager)capi.Assets;
            foreach (var c in changes)
            {
                var cat = AssetCategory.FromCode(c.Loc.FirstPathPart());
                if (cat != null && (cat.SideType & EnumAppSide.Client) == 0) continue;
                priorClientAssets?.TryAdd(c.Loc, am.Assets.GetValueOrDefault(c.Loc));
                if (c.Deleted) RemoveAsset(am, c.Loc);
                else PutAsset(am, c.Loc, c.New, c.Patched);
            }
            if (clientPatchPlan != null)
            {
                clientPatchPlan.Commit();
                undo.Add(clientPatchPlan.Rollback);
            }
            var lines = new List<string>();
            var tm = game.TesselatorManager;
            if (sent.CreaturePackets.Count > 0) PrepareCreatures(capi, game, sent);
            // Parts of the pass that take 50 ms or more are named in its log line.
            var partWatch = System.Diagnostics.Stopwatch.StartNew();
            var slowParts = new List<string>();
            void Part(string name) { if (partWatch.ElapsedMilliseconds >= 50) slowParts.Add($"{name} {partWatch.ElapsedMilliseconds}"); partWatch.Restart(); }

            // An old name goes first. A deleted type of the new name may come under it.
            foreach (var old in sent.RenamedItems.Keys)
                if (game.ItemsByCode.Remove(old, out var was)) undo.Add(() => game.ItemsByCode[old] = was);
            foreach (var old in sent.RenamedBlocks.Keys)
                if (game.BlocksByCode.Remove(old, out var was)) undo.Add(() => game.BlocksByCode[old] = was);

            // Types, read from the packets the server made, as the client reads them at join.
            var items = new List<Item>();
            var unloaded = new List<CollectibleObject>();
            foreach (var pkt in sent.Items)
            {
                var item = ItemTypeNet.ReadItemTypePacket(pkt, game, ClientMain.ClassRegistry);
                CollectibleApi.SetValue(item, capi);
                while (game.Items.Count <= item.ItemId) game.Items.Add(new Item(0));
                if (game.Items[item.ItemId] is { Code: not null } was && (was.Code.Equals(item.Code) || sent.RenamedItems.ContainsKey(was.Code))) unloaded.Add(was);
                var (prev, prevByCode) = (game.Items[item.ItemId], game.ItemsByCode.GetValueOrDefault(item.Code));
                undo.Add(() => { game.Items[item.ItemId] = prev; if (prevByCode != null) game.ItemsByCode[item.Code] = prevByCode; else game.ItemsByCode.Remove(item.Code); });
                game.Items[item.ItemId] = item;
                game.ItemsByCode[item.Code] = item;
                items.Add(item);
            }
            var blocks = new List<Block>();
            int oldBlockCount = game.Blocks.Count;
            foreach (var pkt in sent.Blocks)
            {
                var block = BlockTypeNet.ReadBlockTypePacket(pkt, game, ClientMain.ClassRegistry);
                CollectibleApi.SetValue(block, capi);
                if (block.BlockId < oldBlockCount && game.Blocks[block.BlockId] is { Code: not null } was && (was.Code.Equals(block.Code) || sent.RenamedBlocks.ContainsKey(was.Code))) unloaded.Add(was);
                var (prev, prevByCode) = (game.Blocks[block.BlockId], game.BlocksByCode.GetValueOrDefault(block.Code));
                undo.Add(() => { game.Blocks[block.BlockId] = prev; if (prevByCode != null) game.BlocksByCode[block.Code] = prevByCode; else game.BlocksByCode.Remove(block.Code); });
                game.Blocks[block.BlockId] = block;
                game.BlocksByCode[block.Code] = block;
                blocks.Add(block);
            }
            if (items.Count + blocks.Count > 0)
            {
                GrowClientTables(game, oldBlockCount, blocks, items);
                game.LoadCollectibles(game.Items, game.Blocks);
                Part("load");
                foreach (var c in items.Cast<CollectibleObject>().Concat(blocks)) ResolveOnClient(game, c);
                if (blocks.Count > 0 && (SoundConfigField?.GetValue(game) as SoundConfig)?.defaultBlockSounds is { } defaults)
                {
                    foreach (var block in blocks)
                    {
                        block.Sounds ??= new BlockSounds();
                        if (block.Sounds.Walk.Location == null) block.Sounds.Walk = defaults.Walk;
                        if (block.Sounds.Place.Location == null) block.Sounds.Place = defaults.Place;
                        if (block.Sounds.Hit.Location == null) block.Sounds.Hit = defaults.Hit;
                        if (block.Sounds.Break.Location == null) block.Sounds.Break = defaults.Break;
                    }
                }
                Part("resolve");
            }
            var redo = new HashSet<Block>(blocks);
            var redoItems = new HashSet<Item>(items);

            // OBJ and JSON assets can have the same base name. Keep their caches independent.
            // Replace the mesh reference in place so readers never see a missing entry.
            var objKeys = new HashSet<AssetLocation>();
            var deletedObjKeys = new HashSet<AssetLocation>();
            var restoredObjs = new List<(AssetLocation Key, IAsset Old)>();
            foreach (var c in changes.Where(c => IsObjShape(c.Loc)))
            {
                var key = new AssetLocation(c.Loc.Domain, c.Loc.Path["shapes/".Length..^".obj".Length]);
                if (c.Deleted)
                {
                    if (tm.objs.TryGetValue(key, out var old))
                    {
                        restoredObjs.Add((key, old));
                        undo.Add(() => tm.objs[key] = old);
                    }
                    tm.objs.Remove(key);
                    deletedObjKeys.Add(key);
                    objKeys.Add(key);
                    continue;
                }
                if (tm.objs.TryGetValue(key, out var prevObj)) undo.Add(() => tm.objs[key] = prevObj);
                else undo.Add(() => tm.objs.Remove(key));
                tm.objs[key] = am.Assets[c.Loc];
                objKeys.Add(key);
            }
            var shapeKeys = changes.Where(c => !c.Added && IsJson(c.Loc, "shapes/"))
                                   .Select(c => new AssetLocation(c.Loc.Domain, c.Loc.Path["shapes/".Length..^".json".Length])).ToHashSet();
            foreach (var k in shapeKeys) tm.shapes.Remove(k);
            shapeKeys.UnionWith(objKeys);
            foreach (var i in items)
                if (i?.Shape != null && !i.Shape.VoxelizeTexture && i.Shape.Alternates != null && i.Shape.BakedAlternates == null)
                    i.Shape.LoadAlternates(capi.Assets, capi.Logger);

            if (shapeKeys.Count > 0)
            {
                foreach (var b in game.Blocks) if (b?.Code != null && ShapesOf(b).Any(shapeKeys.Contains)) redo.Add(b);
                foreach (var i in game.Items)
                    if (i?.Code != null && CompositesOf(i).Any(cs => cs.Base != null && shapeKeys.Contains(cs.Base)))
                        redoItems.Add(i);
                var updatedShapes = shapeKeys.Where(k => !deletedObjKeys.Contains(k)).ToList();
                if (updatedShapes.Count > 0)
                    lines.Add($"shape{(updatedShapes.Count == 1 ? "" : "s")} {string.Join(", ", updatedShapes)} updated");
                if (deletedObjKeys.Count > 0)
                    lines.Add($"OBJ shape{(deletedObjKeys.Count == 1 ? "" : "s")} {string.Join(", ", deletedObjKeys)} removed (fallback mesh)");
                if (changes.Any(c => !c.Added && IsObjShape(c.Loc)))
                    lines.Add("Engine meshes refreshed. Custom renderers that cache their own mesh may still show the previous model.");
            }
            foreach (var i in redoItems)
                if (i.Shape != null && !i.Shape.VoxelizeTexture && i.Shape.Alternates != null && i.Shape.BakedAlternates == null)
                    i.Shape.LoadAlternates(capi.Assets, capi.Logger);
            LoadMissingShapes(tm, redo.SelectMany(CompositesOf).Concat(redoItems.SelectMany(CompositesOf)), "live content", deletedObjKeys);
            if (shapeKeys.Count > 0)
            {
                var affectedEntities = game.EntityClassesByCode.Values
                    .Where(t => !sent.RemovedCreatureCodes.Contains(t.Code) && !sent.UpdatedCreatureCodes.Contains(t.Code) && UsesShape(t, shapeKeys))
                    .ToList();
                if (affectedEntities.Count > 0)
                {
                    var priorEntityShapes = affectedEntities
                        .Select(t => (Type: t, t.Client.LoadedShape, t.Client.LoadedAlternateShapes))
                        .ToList();
                    undo.Add(() =>
                    {
                        foreach (var (t, origShape, origAlts) in priorEntityShapes)
                        {
                            t.Client.LoadedShape = origShape;
                            t.Client.LoadedAlternateShapes = origAlts;
                        }
                        ClearAnimationCache(capi, affectedEntities);
                        var origByCode = priorEntityShapes.ToDictionary(x => x.Type.Code, x => x.Type);
                        foreach (var e in capi.World.LoadedEntities.Values)
                        {
                            if (e?.Code == null || !origByCode.TryGetValue(e.Code, out var orig) || e.Properties?.Client == null) continue;
                            e.Properties.Client.LoadedShape = orig.Client.LoadedShape;
                            e.Properties.Client.LoadedAlternateShapes = orig.Client.LoadedAlternateShapes;
                            e.Properties.Client.DetermineLoadedShape(e.EntityId);
                            if (e.Properties.Client.ShapeForEntity?.Base != null) AnimationCache.ClearCache(capi, e);
                            e.MarkShapeModified();
                        }
                    });
                    tm.LoadEntityShapes(affectedEntities, capi);
                    var missing = affectedEntities.FirstOrDefault(t => t.Client.LoadedShape == null);
                    if (missing != null)
                        throw new Failures.FileError(missing.Client.Shape?.Base?.ToString() ?? missing.Code.ToString(),
                            new InvalidOperationException("Entity shape failed to load."));
                    ClearAnimationCache(capi, affectedEntities);
                    var byCode = affectedEntities.ToDictionary(t => t.Code);
                    int refreshedEntities = 0;
                    foreach (var e in capi.World.LoadedEntities.Values)
                    {
                        if (e?.Code == null || !byCode.TryGetValue(e.Code, out var updated) || e.Properties?.Client == null) continue;
                        e.Properties.Client.LoadedShape = updated.Client.LoadedShape;
                        e.Properties.Client.LoadedAlternateShapes = updated.Client.LoadedAlternateShapes;
                        e.Properties.Client.DetermineLoadedShape(e.EntityId);
                        if (e.Properties.Client.ShapeForEntity?.Base != null) AnimationCache.ClearCache(capi, e);
                        e.MarkShapeModified();
                        refreshedEntities++;
                    }
                    lines.Add($"entity shapes refreshed ({affectedEntities.Count} type{(affectedEntities.Count == 1 ? "" : "s")}, {refreshedEntities} loaded)");
                }
            }

            // Textures: new names get a place in the atlas; a changed picture is drawn over its place, or gets a new
            // place if its size changed, and then whatever uses it is meshed again.
            if (blocks.Count > 0)
                PlaceNewTextures(game, game.BlockAtlasManager, () => EngineAccess.Method(typeof(BlockTextureAtlasManager), "CollectTextures").Invoke(game.BlockAtlasManager, new object[] { blocks, tm.shapes }));
            if (items.Count > 0)
                PlaceNewTextures(game, game.ItemAtlasManager, () => EngineAccess.Method(typeof(ItemTextureAtlasManager), "CollectTextures").Invoke(game.ItemAtlasManager, new object[] { items, new Dictionary<AssetLocation, UnloadableShape>(tm.shapes) }));
            var moved = new HashSet<int>();
            var entityMoved = new HashSet<int>();
            foreach (var c in changes.Where(c => c.Loc.Path.StartsWith("textures/") && c.Loc.Path.EndsWith(".png")))
            {
                var name = new AssetLocation(c.Loc.Domain, c.Loc.Path["textures/".Length..^".png".Length]);
                int n = RedrawTexture(game, game.BlockAtlasManager, name, moved, quietFallback: c.Deleted)
                      + RedrawTexture(game, game.ItemAtlasManager, name, moved, quietFallback: c.Deleted)
                      + RedrawTexture(game, game.EntityAtlasManager, name, entityMoved, quietFallback: c.Deleted);
                if (c.Deleted) lines.Add(n > 0 ? $"texture {name} removed (fallback to unknown)" : $"texture {name} removed");
                else if (n > 0) lines.Add($"texture {name} updated");
            }
            if (moved.Count > 0)
            {
                var faces = game.FastBlockTextureSubidsByBlockAndFace;
                foreach (var b in game.Blocks)
                    if (b?.Code != null && (TextureIds(b).Any(moved.Contains) || (b.BlockId < faces.Length && faces[b.BlockId]?.Any(moved.Contains) == true))) redo.Add(b);
                foreach (var i in game.Items)
                    if (i?.Code != null && TextureIds(i).Any(moved.Contains)) redoItems.Add(i);
            }
            if (entityMoved.Count > 0)
            {
                var entityAtlasNames = (ApiDict)EngineAccess.Field(typeof(TextureAtlasManager), "textureNamesDict").GetValue(game.EntityAtlasManager);
                var movedKeys = entityAtlasNames
                    .Where(kv => entityMoved.Contains(kv.Value))
                    .Select(kv => kv.Key)
                    .ToHashSet();
                int remeshed = 0;
                foreach (var e in capi.World.LoadedEntities.Values)
                {
                    if (e?.Properties?.Client == null) continue;
                    bool hit = EntityTextureIds(e.Properties.Client.Textures).Any(entityMoved.Contains)
                        || (e.Code != null && game.EntityClassesByCode.TryGetValue(e.Code, out var et) && EntityTextureIds(et.Client?.Textures).Any(entityMoved.Contains))
                        || (e.Properties.Client.LoadedShapeForEntity?.Textures?.Values.Any(v => v != null && movedKeys.Contains(v)) == true);
                    if (!hit) continue;
                    e.MarkShapeModified();
                    remeshed++;
                }
                if (remeshed > 0) lines.Add($"entity texture atlas moved ({remeshed} loaded remeshed)");
            }
            if (blocks.Count > 0 || moved.Count > 0) game.TerrainChunkTesselator?.ReloadTextures();
            Part("textures");

            // Meshes, in the world and in hand.
            var fallbackBlocks = new List<Block>();
            var tesselateBlock = EngineAccess.Method(typeof(ShapeTesselatorManager), "TesselateBlock");
            foreach (var b in redo)
            {
                int id = b.BlockId;
                tm.blockModelDatas[id] = null;
                tm.altblockModelDatasLod0[id] = null;
                tm.altblockModelDatasLod1[id] = null;
                tm.altblockModelDatasLod2[id] = null;
                if (UsesMissingObj(CompositesOf(b), tm))
                {
                    if (tm.blockModelRefsInventory != null && id >= 0 && id < tm.blockModelRefsInventory.Length)
                    {
                        var oldRef = tm.blockModelRefsInventory[id];
                        if (oldRef != null && !ReferenceEquals(oldRef, tm.unknownBlockModelRef))
                            oldRef.Dispose();
                        tm.blockModelRefsInventory[id] = tm.unknownBlockModelRef;
                    }
                    if (tm.blockModelDatas != null && id >= 0 && id < tm.blockModelDatas.Length)
                        tm.blockModelDatas[id] = tm.unknownBlockModelData;
                    fallbackBlocks.Add(b);
                    continue;
                }
                if (tm.blockModelRefsInventory != null && id >= 0 && id < tm.blockModelRefsInventory.Length &&
                    ReferenceEquals(tm.blockModelRefsInventory[id], tm.unknownBlockModelRef))
                    tm.blockModelRefsInventory[id] = null;
                ShapeTesselatorManager.CreateFastTextureAlternates(b);
                tesselateBlock.Invoke(tm, new object[] { b, true });
                tm.TesselateBlocksForInventory(game.Blocks, id, id + 1);
                b.LoadTextureSubIdForBlockColor();
            }
            var fallbackItems = new List<Item>();
            foreach (var i in redoItems)
            {
                if (i.Shape != null && !i.Shape.VoxelizeTexture && i.Shape.Alternates != null && i.Shape.BakedAlternates == null)
                    i.Shape.LoadAlternates(capi.Assets, capi.Logger);
                if (tm.altItemModelRefsInventory != null && i.ItemId >= 0 && i.ItemId < tm.altItemModelRefsInventory.Length &&
                    tm.altItemModelRefsInventory[i.ItemId] is { } priorAlts)
                {
                    var invRef = tm.itemModelRefsInventory != null && i.ItemId < tm.itemModelRefsInventory.Length
                        ? tm.itemModelRefsInventory[i.ItemId]
                        : null;
                    tm.altItemModelRefsInventory[i.ItemId] = null;
                    foreach (var altMesh in priorAlts)
                        if (altMesh != null && altMesh != invRef && altMesh != tm.unknownItemModelRef)
                            altMesh.Dispose();
                }
                if (UsesMissingObj(CompositesOf(i), tm) || HasMissingVoxelTexture(am, i))
                {
                    if (tm.itemModelRefsInventory != null && i.ItemId >= 0 && i.ItemId < tm.itemModelRefsInventory.Length)
                    {
                        var oldRef = tm.itemModelRefsInventory[i.ItemId];
                        if (oldRef != null && !ReferenceEquals(oldRef, tm.unknownItemModelRef))
                            oldRef.Dispose();
                        tm.itemModelRefsInventory[i.ItemId] = tm.unknownItemModelRef;
                    }
                    fallbackItems.Add(i);
                    continue;
                }
                if (tm.itemModelRefsInventory != null && i.ItemId >= 0 && i.ItemId < tm.itemModelRefsInventory.Length &&
                    ReferenceEquals(tm.itemModelRefsInventory[i.ItemId], tm.unknownItemModelRef))
                    tm.itemModelRefsInventory[i.ItemId] = null;
                tm.TesselateItems(game.Items, i.ItemId, i.ItemId + 1);
            }
            if (fallbackBlocks.Count > 0 || fallbackItems.Count > 0)
            {
                undo.Add(() =>
                {
                    foreach (var (k, oldAsset) in restoredObjs) tm.objs[k] = oldAsset;
                    foreach (var b in fallbackBlocks)
                    {
                        int id = b.BlockId;
                        if (tm.blockModelRefsInventory != null && id >= 0 && id < tm.blockModelRefsInventory.Length &&
                            ReferenceEquals(tm.blockModelRefsInventory[id], tm.unknownBlockModelRef))
                            tm.blockModelRefsInventory[id] = null;
                        tm.blockModelDatas[id] = null;
                        ShapeTesselatorManager.CreateFastTextureAlternates(b);
                        tesselateBlock.Invoke(tm, new object[] { b, true });
                        tm.TesselateBlocksForInventory(game.Blocks, id, id + 1);
                    }
                    foreach (var i in fallbackItems)
                    {
                        if (tm.itemModelRefsInventory != null && i.ItemId >= 0 && i.ItemId < tm.itemModelRefsInventory.Length &&
                            ReferenceEquals(tm.itemModelRefsInventory[i.ItemId], tm.unknownItemModelRef))
                            tm.itemModelRefsInventory[i.ItemId] = null;
                        tm.TesselateItems(game.Items, i.ItemId, i.ItemId + 1);
                    }
                });
            }
            foreach (var c in items.Cast<CollectibleObject>().Concat(blocks)) c.OnLoadedNative(capi);
            AttachHandbookBehavior(capi, items, blocks);
            Part("meshes");

            // What was already in the world: block entities, decors and stacks of the replaced types.
            var ba = capi.World.BlockAccessor;
            foreach (var (pos, op, cls) in sent.BlockEntityOps)
            {
                var be = ba.GetBlockEntity(pos);
                var chunk = ba.GetChunkAtBlockPos(pos);
                Quietly(() =>
                {
                    switch (op)
                    {
                        case "remove": if (be != null) ba.RemoveBlockEntity(pos); break;
                        case "spawn": ba.SpawnBlockEntity(cls, pos); break;
                        case "block": if (be != null) be.Block = ba.GetBlock(pos); break;
                        case "rebuild":
                            if (be != null && chunk != null) Rebuild(capi, chunk, be, ba.GetBlock(pos), cls);
                            else ba.SpawnBlockEntity(cls, pos);
                            break;
                    }
                });
            }
            var chunks = ClientChunks(game);
            if (sent.ReplacedBlockIds.Count + sent.ReplacedItemIds.Count > 0)
            {
                foreach (var (_, chunk) in chunks) RepointDecors(chunk, game, sent.ReplacedBlockIds.Contains);
                Repoint(game, capi.World.AllOnlinePlayers, capi.World.LoadedEntities.Values, chunks.Select(c => c.Chunk), sent.ReplacedBlockIds, sent.ReplacedItemIds);
            }

            // Grid and specialist recipes.
            if (sent.RecipeFilesOut.Count > 0) RemoveRecipes(game, sent.RecipeFilesOut);
            if (sent.RecipeData != null) game.GetRecipeRegistry("gridrecipes").FromBytes(game, sent.RecipeCount, sent.RecipeData);
            ApplySpecialistRecipesClient(capi, game, sent, undo);
            if (sent.ReplacedBlockIds.Count + sent.ReplacedItemIds.Count > 0)
            {
                RepointRecipes(game, sent.ReplacedBlockIds, sent.ReplacedItemIds);
                RepointHandbookStacks(capi, sent.ReplacedBlockIds, sent.ReplacedItemIds);
            }
            RecipeBase.CollectiblePreSearchResultsCache.Clear();

            bool clientLangChanged = changes.Any(c => IsJson(c.Loc, "lang/"));
            bool langChanged = sent.LangChanged || clientLangChanged;
            var langDomains = sent.LangDomains == null ? null : new HashSet<string>(sent.LangDomains, StringComparer.Ordinal);
            if (clientLangChanged)
            {
                bool all = langDomains == null;
                foreach (var c in changes.Where(c => IsJson(c.Loc, "lang/")))
                {
                    if (all) break;
                    CollectLangSearchImpact(c.Loc.Domain, c.Old, langDomains, ref all);
                    CollectLangSearchImpact(c.Loc.Domain, c.New, langDomains, ref all);
                    if (all) langDomains = null;
                }
            }
            if (langChanged)
            {
                RefreshTranslations(capi, changes);
                if (clientLangChanged && !sent.LangChanged) lines.Add("client names updated");
            }
            bool charConfigReloaded = false;
            if (changes.FirstOrDefault(c => IsCharacterConfig(c.Loc)) is { } charCfg &&
                ReloadCharacterSystem(capi, isServer: false, charCfg.Loc, out var charRollback))
            {
                charConfigReloaded = true;
                sent.ClientCharacterRollback = charRollback;
                undo.Add(() => sent.ClientCharacterRollback = null);
                undo.Add(charRollback);
                Part("classes");
                lines.Add("client character classes/traits reloaded");
            }
            if (langChanged && !charConfigReloaded)
                RefreshCharacterDialogs(capi);
            if (sent.WorldConfigChanged)
            {
                var wcRollback = ApplyModWorldConfig(capi, sent.WorldConfigModId, sent.NewWorldConfig, updateScreenManager: true);
                sent.ClientWorldConfigRollback = wcRollback;
                undo.Add(() => sent.ClientWorldConfigRollback = null);
                undo.Add(wcRollback);
                Part("worldconfig");
                lines.Add(sent.NewWorldConfig != null ? "client world config updated" : "client world config removed");
            }

            foreach (var (pos, id, oldHsv) in sent.LightChanges) Relight(game.WorldMap, pos, id, oldHsv);

            // Chunks that hold a block drawn differently now are drawn again: those the server found copies of a
            // replaced type in. A changed shape or a texture that moved can be used by any block, so then all are.
            if (shapeKeys.Count > 0 || moved.Count > 0) game.RedrawAllBlocks();
            else
            {
                foreach (var key in sent.ChunksWithCopies)
                {
                    var cp = game.WorldMap.ChunkPosFromChunkIndex3D(key);
                    game.WorldMap.MarkChunkDirty(cp.X, cp.InternalY, cp.Z, priority: true);
                }
            }

            if (items.Count + blocks.Count > 0 || langChanged)
            {
                RebuildCreative(capi.World.Player.InventoryManager.GetOwnInventory(GlobalConstants.creativeInvClassName), game, client: true,
                                items.Select(i => i.Code).Concat(blocks.Select(b => b.Code)).ToHashSet(),
                                langDomains, everyName: langChanged && langDomains == null);
                foreach (var dialog in capi.Gui.LoadedGuis.OfType<GuiDialogInventory>()) dialog.ComposeGui(false);
                Part("creative");
            }
            if (items.Count + blocks.Count > 0 || sent.RecipeData != null || sent.RecipeFilesOut.Count > 0) Rematch(capi.World.Player);
            Part("rematch");
            var soundChanges = changes.Where(c => !c.Deleted && IsSoundAsset(c.Loc)).ToList();
            var loadedSounds = new List<(AssetLocation Loc, AudioMetaData Data)>();
            foreach (var c in soundChanges)
            {
                if (!am.Assets.TryGetValue(c.Loc, out var asset) || asset?.Data == null)
                    throw new Failures.FileError(c.Loc.ToString(), new InvalidDataException("Sound asset missing from client manager."));
                AudioData raw;
                try
                {
                    ValidateOggVorbisHeaders(asset.Data);
                    raw = ScreenManager.Platform.CreateAudioData(asset);
                }
                catch (Exception e) { throw new Failures.FileError(c.Loc.ToString(), e); }
                if (raw is not AudioMetaData decoded || decoded.Pcm == null || decoded.Pcm.Length == 0 ||
                    decoded.Channels is < 1 or > 2 || decoded.Rate <= 0)
                    throw new Failures.FileError(c.Loc.ToString(), new InvalidDataException("Invalid or empty Ogg Vorbis audio data."));
                loadedSounds.Add((c.Loc, decoded));
            }
            foreach (var (loc, decoded) in loadedSounds)
            {
                bool hadPrior = ScreenManager.soundAudioData.TryGetValue(loc, out var prior);
                undo.Add(() =>
                {
                    if (hadPrior) ScreenManager.soundAudioData[loc] = prior;
                    else ScreenManager.soundAudioData.Remove(loc);
                });
                ScreenManager.soundAudioData[loc] = decoded;
            }
            if (loadedSounds.Count > 0)
            {
                Part("sounds");
                lines.Add($"sound{(loadedSounds.Count == 1 ? "" : "s")} {(joining ? "loaded" : "reloaded")} ({loadedSounds.Count} file{(loadedSounds.Count == 1 ? "" : "s")})");
            }
            var deletedSounds = changes.Where(c => c.Deleted && IsSoundAsset(c.Loc)).ToList();
            if (deletedSounds.Count > 0)
            {
                foreach (var c in deletedSounds)
                {
                    if (ScreenManager.soundAudioData.TryGetValue(c.Loc, out var prior))
                    {
                        undo.Add(() => ScreenManager.soundAudioData[c.Loc] = prior);
                        ScreenManager.soundAudioData.Remove(c.Loc);
                    }
                }
                Part("sounds");
                lines.Add($"sound{(deletedSounds.Count == 1 ? "" : "s")} removed ({deletedSounds.Count} file{(deletedSounds.Count == 1 ? "" : "s")})");
            }
            var shaderFiles = changes.Where(c => IsShaderAsset(c.Loc)).ToList();
            if (shaderFiles.Count > 0 && !joining)
            {
                var deletedShaders = shaderFiles.Where(c => c.Deleted).ToList();
                if (deletedShaders.Count > 0) ValidateShaderDeletions(am, deletedShaders);
                if (!ReloadShadersCore(game, out var failed))
                    throw new Failures.FileError(failed, new InvalidOperationException("Shader compilation failed."));
                Part("shaders");
                lines.Add(shaderFiles.All(c => c.Deleted)
                    ? $"shader{(shaderFiles.Count == 1 ? "" : "s")} removed ({shaderFiles.Count} file{(shaderFiles.Count == 1 ? "" : "s")})"
                    : $"shader{(shaderFiles.Count == 1 ? "" : "s")} reloaded ({shaderFiles.Count} file{(shaderFiles.Count == 1 ? "" : "s")})");
            }
            if (deletedSounds.Count > 0 && !joining)
            {
                RefreshActiveAmbientSounds(game, deletedSounds.Select(c => c.Loc).ToHashSet(), triggerRescan: false);
                undo.Add(() => TriggerAmbientBlockRescan(game));
            }
            if (loadedSounds.Count > 0 && !joining)
            {
                RefreshActiveAmbientSounds(game, loadedSounds.Select(s => s.Loc).ToHashSet(), triggerRescan: false);
                TriggerAmbientBlockRescan(game);
            }
            if (blocks.Count > 0 && (blocks.Any(b => b.Sounds?.Ambient != null) || sent.ReplacedBlockIds.Count > 0))
                TriggerAmbientBlockRescan(game);
            if (slowParts.Count > 0) lines.Add("client ms: " + string.Join(", ", slowParts));
            // The old types go only once the new ones work: a failed pass puts them back.
            foreach (var old in unloaded) Quietly(() => old.OnUnloaded(capi));
            return lines;
        }

        static void RefreshActiveAmbientSounds(ClientMain game, HashSet<AssetLocation> changedLocs, bool triggerRescan = true)
        {
            if (changedLocs.Count == 0 || ClientSystemsField?.GetValue(game) is not ClientSystem[] systems) return;
            var ps = systems.OfType<SystemPlayerSounds>().FirstOrDefault();
            if (ps == null || AmbientSoundsField?.GetValue(ps) is not IDictionary ambientDict) return;
            bool Changed(AssetLocation sound) => sound != null && changedLocs.Contains(sound.Clone().WithPathPrefixOnce("sounds/").WithPathAppendixOnce(".ogg"));
            var old = ambientDict.Keys.Cast<object>().Where(k => ambientDict[k] is AmbientSound a && (Changed(a.AssetLoc) || Changed(a.Sound?.Params?.Location))).ToList();
            foreach (var key in old)
            {
                var sound = ((AmbientSound)ambientDict[key]).Sound;
                ambientDict.Remove(key);
                Quietly(() => { sound?.Stop(); sound?.Dispose(); });
            }
            // The game looks for sounding blocks around the player anew, and starts those that are missing with the new file.
            if (triggerRescan && old.Count > 0) TriggerAmbientBlockRescan(game);
        }

        static void TriggerAmbientBlockRescan(ClientMain game)
        {
            if (ClientSystemsField?.GetValue(game) is not ClientSystem[] systems) return;
            var ctb = systems.OfType<SystemClientTickingBlocks>().FirstOrDefault();
            if (ctb == null || ShouldStartScanningField == null) return;
            var gate = ShouldStartScanningLockField?.GetValue(ctb);
            if (gate != null)
            {
                lock (gate) ShouldStartScanningField.SetValue(ctb, true);
            }
            else
            {
                ShouldStartScanningField.SetValue(ctb, true);
            }
        }

        internal static bool IsObjShape(AssetLocation loc) =>
            loc.Path.StartsWith("shapes/", StringComparison.Ordinal) && loc.Path.EndsWith(".obj", StringComparison.Ordinal);

        static void ValidateShaderDeletions(AssetManager am, List<AssetChange> deletedShaders)
        {
            var programs = ShaderProgramsField?.GetValue(null) as ShaderProgram[];
            var includeRegex = new Regex(@"^\s*#include\s+([^\r\n]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var remainingIncludeNames = am.Assets.Keys
                .Where(IsShaderAsset)
                .Select(k => Path.GetFileName(k.Path).ToLowerInvariant())
                .ToHashSet(StringComparer.Ordinal);

            foreach (var c in deletedShaders)
            {
                if (c.Loc.Domain == "game") continue;
                string fileName = Path.GetFileName(c.Loc.Path).ToLowerInvariant();
                if (programs != null)
                {
                    foreach (var p in programs)
                    {
                        if (p == null || p.Disposed || p.ProgramId <= 0) continue;
                        string progDomain = string.IsNullOrEmpty(p.AssetDomain) ? "game" : p.AssetDomain;
                        if (p.LoadFromFile && string.Equals(progDomain, c.Loc.Domain, StringComparison.OrdinalIgnoreCase))
                        {
                            if (c.Loc.Path.Equals($"shaders/{p.PassName}.vsh", StringComparison.OrdinalIgnoreCase) ||
                                c.Loc.Path.Equals($"shaders/{p.PassName}.fsh", StringComparison.OrdinalIgnoreCase) ||
                                (p.GeometryShader != null && c.Loc.Path.Equals($"shaders/{p.PassName}.gsh", StringComparison.OrdinalIgnoreCase)))
                            {
                                throw new Failures.FileError(c.Loc.ToString(),
                                    new InvalidOperationException($"Active shader program '{progDomain}:{p.PassName}' requires '{c.Loc}'. Remove its registration before deleting this shader file."));
                            }
                        }
                        if (!p.LoadFromFile && !remainingIncludeNames.Contains(fileName) && p.includes != null && p.includes.Contains(fileName))
                        {
                            throw new Failures.FileError(c.Loc.ToString(),
                                new InvalidOperationException($"Active shader program '{progDomain}:{p.PassName}' includes '{fileName}' from '{c.Loc}'. Remove the #include before deleting this file."));
                        }
                    }
                }
                if (remainingIncludeNames.Contains(fileName)) continue;
                foreach (var (otherLoc, asset) in am.Assets)
                {
                    if (!IsShaderAsset(otherLoc) || asset?.Data == null) continue;
                    string code = System.Text.Encoding.UTF8.GetString(asset.Data);
                    foreach (Match m in includeRegex.Matches(code))
                    {
                        if (string.Equals(m.Groups[1].Value.Trim(), fileName, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new Failures.FileError(c.Loc.ToString(),
                                new InvalidOperationException($"Shader '{otherLoc}' still includes '{fileName}' from '{c.Loc}'. Remove the #include before deleting this file."));
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Reloads engine shaders and mod shader subscribers, checking both return flags and inspecting the shader
        /// registry because <see cref="ShaderAPI.ReloadShaders"/> discards subscriber return values.
        /// </summary>
        static bool ReloadShadersCore(ClientMain game, out string failedShader)
        {
            CleanupUnlinkedPrograms();
            (ShaderIncludesField?.GetValue(null) as IDictionary)?.Clear();
            bool engineOk = ShaderRegistry.ReloadShaders();
            bool modsOk = game.eventManager?.TriggerReloadShaders() ?? true;
            var broken = new List<string>();
            if (ShaderProgramsField?.GetValue(null) is ShaderProgram[] programs)
            {
                foreach (var p in programs)
                {
                    if (p == null || p.Disposed) continue;
                    if (p.LoadError || p.ProgramId <= 0)
                        broken.Add(string.IsNullOrEmpty(p.AssetDomain) ? p.PassName : $"{p.AssetDomain}:shaders/{p.PassName}");
                }
            }
            if (broken.Count > 0 || !engineOk || !modsOk)
            {
                failedShader = broken.Count > 0 ? string.Join(", ", broken.Distinct(StringComparer.Ordinal)) : "shaders";
                CleanupUnlinkedPrograms();
                // ShaderProgram.Compile calls GL.GetUniformLocation(0, ...) even when shader compile fails;
                // drain the resulting InvalidValue so rollback leaves the client GL error state clean.
                for (int n = 0; n < 32 && OpenTK.Graphics.OpenGL.GL.GetError() == OpenTK.Graphics.OpenGL.ErrorCode.InvalidValue; n++) { }
                return false;
            }
            failedShader = null;
            return true;
        }

        static void CleanupUnlinkedPrograms()
        {
            if (ShaderProgramsField?.GetValue(null) is not ShaderProgram[] programs) return;
            static void Delete(ref Shader shader)
            {
                if (shader == null) return;
                if (shader.ShaderId > 0)
                {
                    try { OpenTK.Graphics.OpenGL.GL.DeleteShader(shader.ShaderId); } catch (Exception) { }
                    shader.ShaderId = 0;
                }
                shader = null;
            }
            for (int i = 0; i < programs.Length; i++)
            {
                var p = programs[i];
                if (p == null || p.Disposed || p.ProgramId > 0) continue;
                Delete(ref p.VertexShader);
                Delete(ref p.FragmentShader);
                Delete(ref p.GeometryShader);
                try { p.Dispose(); } catch (Exception) { }
                programs[i] = null;
            }
        }

        internal static async System.Threading.Tasks.Task RestoreShadersOnClient()
        {
            if (!GameAccess.InWorld || GameAccess.ClientWorld == null) return;
            await GameAccess.OnClient(_ =>
            {
                var game = (ClientMain)GameAccess.ClientWorld;
                if (!ReloadShadersCore(game, out var failed))
                    throw new InvalidOperationException($"Shader rollback reload failed for {failed}.");
                return true;
            }, PassWaitMs);
        }

        internal static void RestoreClientTranslationsCore(ICoreClientAPI capi, List<AssetChange> langChanges,
            HashSet<string> baseDomains = null, bool forceAllDomains = false)
        {
            if (capi == null || langChanges == null || langChanges.Count == 0) return;
            RefreshTranslations(capi, langChanges, rollback: true);
            var domains = forceAllDomains
                ? null
                : (baseDomains != null ? new HashSet<string>(baseDomains, StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal));
            if (domains != null)
            {
                bool all = false;
                foreach (var lc in langChanges)
                {
                    CollectLangSearchImpact(lc.Loc.Domain, lc.Old, domains, ref all);
                    CollectLangSearchImpact(lc.Loc.Domain, lc.New, domains, ref all);
                    if (all) { domains = null; break; }
                }
            }
            if (capi.World?.Player?.InventoryManager != null)
            {
                RebuildCreative(capi.World.Player.InventoryManager.GetOwnInventory(GlobalConstants.creativeInvClassName),
                    capi.World, client: true, Array.Empty<AssetLocation>(), domains, everyName: domains == null);
                foreach (var dialog in capi.Gui.LoadedGuis.OfType<GuiDialogInventory>()) dialog.ComposeGui(false);
            }
            RefreshCharacterDialogs(capi);
        }

        internal static async System.Threading.Tasks.Task RestoreTranslationsOnClient(IEnumerable<AssetChange> changes)
        {
            var langChanges = changes?.Where(c => IsJson(c.Loc, "lang/")).ToList();
            if (langChanges == null || langChanges.Count == 0 || !GameAccess.InWorld || GameAccess.ClientWorld == null) return;
            await GameAccess.OnClient(capi =>
            {
                RestoreClientTranslationsCore(capi, langChanges);
                return true;
            }, PassWaitMs);
        }

        static IEnumerable<AssetLocation> ShapesOf(Block b) => CompositesOf(b).Select(s => s.Base);

        static IEnumerable<CompositeShape> CompositesOf(Block b)
        {
            foreach (var s in new[] { b.Shape, b.ShapeInventory, b.Lod0Shape, b.Lod2Shape })
            {
                if (s?.Base == null) continue;
                yield return s;
                var alts = s.BakedAlternates ?? s.Alternates;
                if (alts != null) foreach (var a in alts) if (a?.Base != null) yield return a;
                if (s.Overlays != null) foreach (var o in s.Overlays) if (o?.Base != null) yield return o;
            }
        }

        static IEnumerable<CompositeShape> CompositesOf(Item i)
        {
            var s = i?.Shape;
            if (s == null) yield break;
            if (s.Base != null) yield return s;
            var alts = s.BakedAlternates ?? s.Alternates;
            if (alts != null)
                foreach (var a in alts)
                    if (a?.Base != null) yield return a;
            if (s.Overlays != null)
                foreach (var o in s.Overlays)
                    if (o?.Base != null) yield return o;
        }

        static IEnumerable<int> TextureIds(CollectibleObject c) =>
            EntityTextureIds(c is Block b ? b.Textures : (c as Item)?.Textures);

        static IEnumerable<int> EntityTextureIds(IDictionary<string, CompositeTexture> textures)
        {
            if (textures == null) yield break;
            foreach (var t in textures.Values)
            {
                if (t?.Baked == null) continue;
                yield return t.Baked.TextureSubId;
                if (t.Baked.BakedVariants != null) foreach (var v in t.Baked.BakedVariants) if (v != null) yield return v.TextureSubId;
            }
        }

        static bool UsesMissingObj(IEnumerable<CompositeShape> shapes, ShapeTesselatorManager tm) =>
            shapes.Any(s => s?.Base != null && s.Format == EnumShapeFormat.Obj && !tm.objs.ContainsKey(s.Base));

        static bool AnyTextureMissing(AssetManager am, AssetLocation bakedOrComposite)
        {
            if (bakedOrComposite == null || bakedOrComposite.Path.Equals("unknown", StringComparison.Ordinal)) return false;
            foreach (var segment in bakedOrComposite.ToString().Split("++", StringSplitOptions.None))
            {
                int tilde = segment.IndexOf('~');
                string raw = tilde >= 0 ? segment[(tilde + 1)..] : segment;
                AssetLocation texAsset = TextureAtlasManager.ToTextureAssetLocation(
                    new AssetLocationAndSource(AssetLocation.Create(raw, bakedOrComposite.Domain)));
                if (am.TryGet(texAsset) == null) return true;
            }
            return false;
        }

        static bool HasMissingVoxelTexture(AssetManager am, Item i)
        {
            if (i.Shape != null && !i.Shape.VoxelizeTexture) return false;
            var ct = i.FirstTexture;
            if (i.Shape?.Base != null && i.Textures != null && i.Textures.TryGetValue(i.Shape.Base.ToShortString(), out var named))
                ct = named;
            return ct?.Baked?.BakedName != null && AnyTextureMissing(am, ct.Baked.BakedName);
        }

        static BakedBitmap LoadAtlasBitmap(ClientMain game, AssetLocationAndSource loc, bool quietFallback) =>
            quietFallback && AnyTextureMissing((AssetManager)game.AssetManager, loc)
                ? TextureAtlasManager.LoadCompositeBitmap(game, new AssetLocationAndSource("unknown"))
                : TextureAtlasManager.LoadCompositeBitmap(game, loc);

        /// <summary>
        /// Redraws every atlas texture made from <paramref name="name"/> (on its own or as part of a composite) from
        /// the new picture. Same size: in its place. New size: in a new place under the same id, recorded in
        /// <paramref name="moved"/> so the meshes that use it are rebuilt.
        /// </summary>
        static int RedrawTexture(ClientMain game, TextureAtlasManager atlas, AssetLocation name, HashSet<int> moved, bool quietFallback = false)
        {
            var names = (ApiDict)EngineAccess.Field(typeof(TextureAtlasManager), "textureNamesDict").GetValue(atlas);
            var update = EngineAccess.Method(typeof(TextureAtlasManager), "runtimeUpdateTexture");
            string wanted = name.ToString();
            int count = 0;
            foreach (var (key, subId) in names.Select(kv => (kv.Key, kv.Value)).ToList())
            {
                if (!Mentions(key.ToString(), wanted)) continue;
                var loc = key as AssetLocationAndSource ?? new AssetLocationAndSource(key);
                var bmp = LoadAtlasBitmap(game, loc, quietFallback);
                var pos = atlas.TextureAtlasPositionsByTextureSubId[subId];
                int w = (int)Math.Round((pos.x2 - pos.x1) * atlas.Size.Width), h = (int)Math.Round((pos.y2 - pos.y1) * atlas.Size.Height);
                if (w != bmp.Width || h != bmp.Height)
                {
                    atlas.FreeTextureSpace(subId);
                    atlas.AllocateTextureSpace(bmp.Width, bmp.Height, out _, out pos, loc);
                    moved.Add(subId);
                }
                // The engine's own runtime update: pixels, mipmaps and the colours the world map reads.
                update.Invoke(atlas, new object[] { bmp, pos, 0f });
                count++;
            }
            return count;
        }

        /// <summary>Whether an atlas name (maybe a composite such as a++b) uses the texture <paramref name="wanted"/>.</summary>
        static bool Mentions(string key, string wanted)
        {
            for (int at = key.IndexOf(wanted, StringComparison.Ordinal); at >= 0; at = key.IndexOf(wanted, at + 1, StringComparison.Ordinal))
            {
                bool startOk = at == 0 || !char.IsLetterOrDigit(key[at - 1]) && key[at - 1] != '/' && key[at - 1] != '_';
                int end = at + wanted.Length;
                bool endOk = end == key.Length || !char.IsLetterOrDigit(key[end]) && key[end] != '/' && key[end] != '_' && key[end] != '-';
                if (startOk && endOk) return true;
            }
            return false;
        }

        /// <summary>The client's loaded chunks (ClientWorldMap keeps them in an internal map under its own lock).</summary>
        static List<(long Key, IWorldChunk Chunk)> ClientChunks(ClientMain game)
        {
            var map = game.WorldMap;
            var gate = EngineAccess.Field(map.GetType(), "chunksLock").GetValue(map);
            var dict = (IDictionary)EngineAccess.Field(map.GetType(), "chunks").GetValue(map);
            lock (gate)
            {
                var list = new List<(long, IWorldChunk)>();
                foreach (DictionaryEntry e in dict) list.Add(((long)e.Key, (IWorldChunk)e.Value));
                return list;
            }
        }

        /// <summary>The tables the client sized by block or item count at startup.</summary>
        static void GrowClientTables(ClientMain game, int oldBlockCount, List<Block> newBlocks, List<Item> newItems)
        {
            int blocks = game.Blocks.Count;
            for (int id = oldBlockCount; id < blocks; id++) _ = game.Blocks[id];   // empty ids become the engine's "no block"

            var faces = game.FastBlockTextureSubidsByBlockAndFace;
            if (faces.Length < blocks)
            {
                int old = faces.Length;
                Array.Resize(ref faces, blocks);
                for (int i = old; i < blocks; i++) faces[i] = new int[7];
                game.FastBlockTextureSubidsByBlockAndFace = faces;
            }
            var bleed = game.BleedOverlayTextureSubIdsByBlockId;
            if (bleed.Length < blocks)
            {
                int old = bleed.Length;
                Array.Resize(ref bleed, blocks);
                for (int i = old; i < blocks; i++) bleed[i] = -1;
                game.BleedOverlayTextureSubIdsByBlockId = bleed;
            }

            var tm = game.TesselatorManager;
            Grow(ref tm.blockModelDatas, blocks);
            Grow(ref tm.altblockModelDatasLod0, blocks);
            Grow(ref tm.altblockModelDatasLod1, blocks);
            Grow(ref tm.altblockModelDatasLod2, blocks);
            Grow(ref tm.blockModelRefsInventory, blocks);
            Grow(ref tm.itemModelRefsInventory, game.Items.Count);
            Grow(ref tm.altItemModelRefsInventory, game.Items.Count);

            // Each new or replaced id starts clean. A placeholder's slots point at the engine's shared "unknown" mesh
            // and face table; the tesselators dispose what is in a slot before replacing it.
            foreach (var b in newBlocks)
            {
                int id = b.BlockId;
                faces[id] = new int[7];
                bleed[id] = -1;
                tm.blockModelDatas[id] = null;
                tm.altblockModelDatasLod0[id] = null;
                tm.altblockModelDatasLod1[id] = null;
                tm.altblockModelDatasLod2[id] = null;
                if (tm.blockModelRefsInventory[id] == tm.unknownBlockModelRef) tm.blockModelRefsInventory[id] = null;
            }
            foreach (var i in newItems)
            {
                if (tm.itemModelRefsInventory[i.ItemId] == tm.unknownItemModelRef) tm.itemModelRefsInventory[i.ItemId] = null;
            }

            // Chunk tesselation and visibility keep their own reference to the block array, which the block list
            // replaced when it grew, and per-id flags read from each type.
            var fast = ((BlockList)game.Blocks).BlocksFast;
            for (int i = 0; i < fast.Length; i++) fast[i] ??= fast[0];
            var ct = game.TerrainChunkTesselator;
            if (ct != null)
            {
                EngineAccess.Field(typeof(ChunkTesselator), "blocksFast").SetValue(ct, fast);
                foreach (var (field, of) in new (string, System.Func<Block, bool>)[] { ("isPartiallyTransparent", b => !b.AllSidesOpaque), ("isLiquidBlock", b => b.MatterState == EnumMatterState.Liquid) })
                {
                    var f = EngineAccess.Field(typeof(ChunkTesselator), field);
                    var arr = (bool[])f.GetValue(ct);
                    if (arr == null) continue;
                    if (arr.Length < blocks)
                    {
                        int old = arr.Length;
                        Array.Resize(ref arr, blocks);
                        for (int i = old; i < blocks; i++) arr[i] = of(game.Blocks[i]);
                        f.SetValue(ct, arr);
                    }
                    foreach (var b in newBlocks) arr[b.BlockId] = of(b);
                }
            }
            foreach (var system in game.clientSystems)
            {
                if (system is SystemChunkVisibilityCalc) EngineAccess.Field(typeof(SystemChunkVisibilityCalc), "blocksFast").SetValue(system, fast);
            }
            if (game.decalSystem != null)
            {
                var f = EngineAccess.Field(typeof(SystemRenderDecals), "decalModeldatas");
                var arr = (MeshData[][])f.GetValue(game.decalSystem);
                if (arr != null && arr.Length < blocks) { Array.Resize(ref arr, blocks); f.SetValue(game.decalSystem, arr); }
            }
            GrowWorldMapColors(game, blocks, newBlocks);
        }

        static void Grow<T>(ref T[] array, int length)
        {
            if (array != null && array.Length < length) Array.Resize(ref array, length);
        }

        /// <summary>The world map's colour per block id (VSEssentials ChunkMapLayer.block2Color).</summary>
        static void GrowWorldMapColors(ClientMain game, int blocks, List<Block> newBlocks)
        {
            var manager = game.api.ModLoader.GetModSystem("Vintagestory.GameContent.WorldMapManager");
            if (manager == null) return;
            var layers = EngineAccess.Field(manager.GetType(), "MapLayers")?.GetValue(manager) as IEnumerable;
            if (layers == null) return;
            foreach (var layer in layers)
            {
                if (layer.GetType().Name != "ChunkMapLayer") continue;
                var f = EngineAccess.Field(layer.GetType(), "block2Color");
                var arr = (byte[])f.GetValue(layer);
                if (arr == null) continue;
                int old = arr.Length;
                if (arr.Length < blocks) Array.Resize(ref arr, blocks);
                var colorsByCode = EngineAccess.Field(layer.GetType(), "colorsByCode").GetValue(layer);
                var indexOf = EngineAccess.Method(colorsByCode.GetType(), "IndexOfKey");
                var defaults = EngineAccess.Field(layer.GetType(), "defaultMapColorCodes")?.GetValue(layer) as IDictionary<EnumBlockMaterial, string>;
                foreach (int i in Enumerable.Range(old, Math.Max(0, blocks - old)).Concat(newBlocks.Select(nb => nb.BlockId)))
                {
                    var b = game.Blocks[i];
                    string code = b?.Attributes?["mapColorCode"].AsString(null);
                    if (code == null && (defaults == null || !defaults.TryGetValue(b.BlockMaterial, out code))) code = "land";
                    int idx = (int)indexOf.Invoke(colorsByCode, new object[] { code });
                    if (idx < 0) idx = (int)indexOf.Invoke(colorsByCode, new object[] { "land" });
                    arr[i] = (byte)Math.Max(0, idx);
                }
                f.SetValue(layer, arr);
            }
        }

        static void ResolveOnClient(IWorldAccessor world, CollectibleObject c)
        {
            if (c is Block block && block.Drops != null)
                foreach (var d in block.Drops) d.ResolvedItemstack?.ResolveBlockOrItem(world);
            c.CombustibleProps?.SmeltedStack?.ResolvedItemstack?.ResolveBlockOrItem(world);
            c.NutritionProps?.EatenStack?.ResolvedItemstack?.ResolveBlockOrItem(world);
            if (c.TransitionableProps != null)
                foreach (var t in c.TransitionableProps) t.TransitionedStack?.ResolvedItemstack?.ResolveBlockOrItem(world);
            c.GrindingProps?.GroundStack?.ResolvedItemstack?.ResolveBlockOrItem(world);
            c.CrushingProps?.CrushedStack?.ResolvedItemstack?.ResolveBlockOrItem(world);
        }

        // Mirrors ModSystemSurvivalHandbook.SetupBehaviorAndGetItemStacks so live-loaded collectibles carry handbook behavior.
        static void AttachHandbookBehavior(ICoreClientAPI capi, List<Item> items, List<Block> blocks)
        {
            if (items.Count + blocks.Count == 0) return;
            var hbSys = capi.ModLoader.GetModSystem("Vintagestory.GameContent.ModSystemSurvivalHandbook");
            var hbType = hbSys == null ? null : EngineAccess.TypeIn(hbSys.GetType().Assembly, "Vintagestory.GameContent.CollectibleBehaviorHandbookTextAndExtraInfo");
            if (hbType == null) return;
            foreach (var c in items.Cast<CollectibleObject>().Concat(blocks))
            {
                if (c == null || c.IsMissing || c.Code == null) continue;
                if (c.CollectibleBehaviors != null && c.CollectibleBehaviors.Any(b => hbType.IsInstanceOfType(b))) continue;
                var beh = (CollectibleBehavior)Activator.CreateInstance(hbType, c);
                beh.OnLoaded(capi);
                c.CollectibleBehaviors = Vintagestory.API.Util.ArrayExtensions.Append(c.CollectibleBehaviors ?? Array.Empty<CollectibleBehavior>(), beh);
            }
        }

        /// <summary>
        /// Loads the shapes the caches do not have, each by its format. Block and item JSON shapes share one cache after
        /// startup; OBJ and glTF shapes have their own. At startup the engine loads OBJ and glTF shapes only for blocks;
        /// here items get theirs too.
        /// </summary>
        static void LoadMissingShapes(ShapeTesselatorManager tm, IEnumerable<CompositeShape> wanted, string source,
            ISet<AssetLocation> deletedObjs = null)
        {
            var all = wanted.Where(s => s?.Base != null).ToList();
            HashSet<AssetLocationAndSource> Missing(EnumShapeFormat format, System.Func<AssetLocation, bool> has) =>
                new(all.Where(s => s.Format == format && !has(s.Base) &&
                    !(format == EnumShapeFormat.Obj && deletedObjs != null && deletedObjs.Contains(s.Base)))
                    .Select(s => new AssetLocationAndSource(s.Base, source, s.Base)));
            var json = Missing(EnumShapeFormat.VintageStory, tm.shapes.ContainsKey);
            var obj = Missing(EnumShapeFormat.Obj, tm.objs.ContainsKey);
            var gltf = Missing(EnumShapeFormat.GltfEmbedded, tm.gltfs.ContainsKey);
            var methods = EngineAccess.Methods(typeof(ShapeTesselatorManager), "LoadShapes");
            if (json.Count > 0) methods.First(m => m.GetParameters().Length == 3).Invoke(tm, new object[] { json, tm.shapes, source });
            if (obj.Count + gltf.Count > 0) methods.First(m => m.GetParameters().Length == 2).Invoke(tm, new object[] { obj, gltf });
        }

        /// <summary>
        /// Runs the engine's own texture collection for the new types, which reserves an id per texture, then gives
        /// each new id a place in the atlas and uploads its pixels. Collection alone leaves the ids without a place.
        /// </summary>
        static void PlaceNewTextures(ClientMain game, TextureAtlasManager atlas, Action collect)
        {
            var names = (ApiDict)EngineAccess.Field(typeof(TextureAtlasManager), "textureNamesDict").GetValue(atlas);
            // The engine's own runtime update uploads the pixels and computes the colours the world map, particles
            // and block tinting read. Uploading alone leaves them empty, and the world map thread crashes.
            var update = EngineAccess.Method(typeof(TextureAtlasManager), "runtimeUpdateTexture");
            var before = new HashSet<AssetLocation>(names.Select(kv => kv.Key));
            collect();
            foreach (var key in names.Select(kv => kv.Key).Where(k => !before.Contains(k)).ToList())
            {
                var loc = key as AssetLocationAndSource ?? new AssetLocationAndSource(key);
                var bmp = TextureAtlasManager.LoadCompositeBitmap(game, loc);
                atlas.AllocateTextureSpace(bmp.Width, bmp.Height, out _, out var pos, loc);
                update.Invoke(atlas, new object[] { bmp, pos, 0f });
            }
        }
    }
}
