using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.Common;
using Vintagestory.Common.Database;
using Vintagestory.Server;

namespace VsLive
{
    public static partial class LiveContent
    {
        sealed class StationUpdatePlan
        {
            public readonly List<(BlockPos Pos, int RecipeId, object NewRecipe)> ClayForms = new();
            public readonly List<(BlockPos Pos, object NewRecipe, int NewOutSize, bool Sealed)> Barrels = new();
        }

        enum EditImpact
        {
            Unchanged,
            NonBreaking,
            BreakingOrRemoved
        }

        static StationUpdatePlan PlanStationUpdates(
            ICoreServerAPI sapi,
            ServerMain server,
            List<(SpecialistFamily Family, FamilyState State, HashSet<AssetLocation> Files,
                List<RecipeEntry> OldFileEntries, List<RecipeEntry> Surviving, List<(RecipeEntry Meta, object Recipe)> Incoming,
                HashSet<(string Owner, AssetLocation SourceFile, string Identity, int Ordinal)> ReclaimedKeys,
                byte[] Data, int Count, string PacketOwner)> plans)
        {
            var changes = plans.Select(p => (p.Family, p.OldFileEntries, p.Incoming.ToArray())).ToList();
            string loadedRefusal = FindLoadedUnfinishedWork(sapi, server, changes, out var stationPlan);
            if (loadedRefusal != null) throw new InvalidOperationException(loadedRefusal);

            var breaking = CollectBreakingTargets(changes, out bool anyBreaking);
            if (anyBreaking)
            {
                string unloadedRefusal = FindPersistedUnfinishedWork(sapi, server, breaking);
                if (unloadedRefusal != null) throw new InvalidOperationException(unloadedRefusal);
            }
            return stationPlan;
        }

        sealed class BreakingTargets
        {
            public readonly HashSet<int> SmithingIds = new();
            public readonly HashSet<int> KnappingIds = new();
            public readonly HashSet<int> ClayFormingIds = new();
            public readonly HashSet<string> RemovedCookingCodes = new(StringComparer.Ordinal);
            public readonly List<(RecipeEntry Entry, bool Removed, object NextRecipe)> Barrels = new();
            public readonly List<(RecipeEntry Entry, bool Removed, object NextRecipe)> Cooking = new();
        }

        static BreakingTargets CollectBreakingTargets(
            List<(SpecialistFamily Family, List<RecipeEntry> OldEntries, (RecipeEntry Meta, object Recipe)[] Incoming)> changes,
            out bool anyBreaking)
        {
            var targets = new BreakingTargets();
            anyBreaking = false;
            foreach (var (f, oldEntries, incoming) in changes)
            {
                foreach (var old in oldEntries)
                {
                    var match = incoming.FirstOrDefault(x => x.Meta.Identity == old.Identity && x.Meta.VariantOrdinal == old.VariantOrdinal).Recipe
                        ?? incoming.FirstOrDefault(x => x.Meta.Identity == old.Identity).Recipe;
                    var impact = ClassifyImpact(f, old.Recipe, match);
                    if (impact != EditImpact.BreakingOrRemoved) continue;
                    anyBreaking = true;
                    switch (f)
                    {
                        case SpecialistFamily.Smithing: targets.SmithingIds.Add(old.RecipeId); break;
                        case SpecialistFamily.Knapping: targets.KnappingIds.Add(old.RecipeId); break;
                        case SpecialistFamily.ClayForming: targets.ClayFormingIds.Add(old.RecipeId); break;
                        case SpecialistFamily.Barrel: targets.Barrels.Add((old, match == null, match)); break;
                        case SpecialistFamily.Cooking:
                            targets.Cooking.Add((old, match == null, match));
                            if (match == null && SR.CookCodeField.GetValue(old.Recipe) is string cc)
                                targets.RemovedCookingCodes.Add(cc);
                            break;
                    }
                }
            }
            return targets;
        }

        static EditImpact ClassifyImpact(SpecialistFamily f, object oldRecipe, object newRecipe)
        {
            if (newRecipe == null) return EditImpact.BreakingOrRemoved;
            if (MetaOf(f).HasRecipeId)
            {
                var lo = (LayeredVoxelRecipe)oldRecipe;
                var ln = (LayeredVoxelRecipe)newRecipe;
                if (lo.RecipeId != ln.RecipeId ||
                    !Equals(lo.Ingredient?.Code, ln.Ingredient?.Code) ||
                    lo.Ingredient?.Quantity != ln.Ingredient?.Quantity ||
                    !lo.Voxels.Cast<bool>().SequenceEqual(ln.Voxels.Cast<bool>()))
                    return EditImpact.BreakingOrRemoved;
                return ReferenceEquals(oldRecipe, newRecipe) ? EditImpact.Unchanged : EditImpact.NonBreaking;
            }
            if (f == SpecialistFamily.Barrel)
            {
                double nextSeal = (double)SR.BarrelSealHoursProp.GetValue(newRecipe);
                if (nextSeal <= 0) return EditImpact.BreakingOrRemoved;
                var oi = (Array)SR.BarrelIngredientsProp.GetValue(oldRecipe);
                var ni = (Array)SR.BarrelIngredientsProp.GetValue(newRecipe);
                if (oi.Length != ni.Length) return EditImpact.BreakingOrRemoved;
                for (int i = 0; i < oi.Length; i++)
                {
                    var o = (CraftingRecipeIngredient)oi.GetValue(i);
                    var n = (CraftingRecipeIngredient)ni.GetValue(i);
                    if (!Equals(o.Code, n.Code) || o.Quantity != n.Quantity ||
                        !Equals(SR.BarrelIngConsumeQtyField.GetValue(o), SR.BarrelIngConsumeQtyField.GetValue(n)))
                        return EditImpact.BreakingOrRemoved;
                }
                return ReferenceEquals(oldRecipe, newRecipe) ? EditImpact.Unchanged : EditImpact.NonBreaking;
            }
            if (f == SpecialistFamily.Cooking)
            {
                var oi = (Array)SR.CookIngredientsField.GetValue(oldRecipe);
                var ni = (Array)SR.CookIngredientsField.GetValue(newRecipe);
                if (oi.Length != ni.Length) return EditImpact.BreakingOrRemoved;
                for (int i = 0; i < oi.Length; i++)
                {
                    var a = oi.GetValue(i);
                    var b = ni.GetValue(i);
                    if (!Equals(SR.CookIngCodeField.GetValue(a), SR.CookIngCodeField.GetValue(b)) ||
                        !Equals(SR.CookIngMinField.GetValue(a), SR.CookIngMinField.GetValue(b)) ||
                        !Equals(SR.CookIngMaxField.GetValue(a), SR.CookIngMaxField.GetValue(b)) ||
                        !Equals(SR.CookIngPortionField.GetValue(a), SR.CookIngPortionField.GetValue(b)))
                        return EditImpact.BreakingOrRemoved;
                    var ovs = (Array)SR.CookIngValidStacksField.GetValue(a);
                    var nvs = (Array)SR.CookIngValidStacksField.GetValue(b);
                    if (ovs.Length != nvs.Length) return EditImpact.BreakingOrRemoved;
                    for (int j = 0; j < ovs.Length; j++)
                    {
                        var os = (JsonItemStack)ovs.GetValue(j);
                        var ns = (JsonItemStack)nvs.GetValue(j);
                        if (!Equals(os.Code, ns.Code) || os.StackSize != ns.StackSize)
                            return EditImpact.BreakingOrRemoved;
                    }
                }
                return ReferenceEquals(oldRecipe, newRecipe) ? EditImpact.Unchanged : EditImpact.NonBreaking;
            }
            return EditImpact.NonBreaking;
        }

        // ------------------------------------------------------------ loaded world unfinished-work scan

        static string FindLoadedUnfinishedWork(
            ICoreServerAPI sapi,
            ServerMain server,
            List<(SpecialistFamily Family, List<RecipeEntry> OldEntries, (RecipeEntry Meta, object Recipe)[] Incoming)> changes,
            out StationUpdatePlan stationPlan)
        {
            stationPlan = new StationUpdatePlan();
            var map = new Dictionary<(SpecialistFamily, int), (RecipeEntry Old, object Next, EditImpact Impact)>();
            var barrels = new Dictionary<string, (RecipeEntry Old, object Next, EditImpact Impact)>(StringComparer.Ordinal);
            var cooking = new Dictionary<string, (RecipeEntry Old, object Next, EditImpact Impact)>(StringComparer.Ordinal);

            foreach (var (f, oldEntries, incoming) in changes)
            {
                foreach (var old in oldEntries)
                {
                    var match = incoming.FirstOrDefault(x => x.Meta.Identity == old.Identity && x.Meta.VariantOrdinal == old.VariantOrdinal).Recipe
                        ?? incoming.FirstOrDefault(x => x.Meta.Identity == old.Identity).Recipe;
                    var impact = ClassifyImpact(f, old.Recipe, match);
                    if (MetaOf(f).HasRecipeId) map[(f, old.RecipeId)] = (old, match, impact);
                    else if (f == SpecialistFamily.Barrel && SR.BarrelCodeProp.GetValue(old.Recipe) is string bc)
                        barrels[bc] = (old, match, impact);
                    else if (f == SpecialistFamily.Cooking && SR.CookCodeField.GetValue(old.Recipe) is string cc)
                        cooking[cc] = (old, match, impact);
                }
            }

            string StackIssue(ItemStack st, string where)
            {
                if (st == null || st.Attributes == null) return null;
                if (st.Attributes.HasAttribute("selectedRecipeId"))
                {
                    int sid = st.Attributes.GetInt("selectedRecipeId", -1);
                    if (sid > 0 && map.TryGetValue((SpecialistFamily.Smithing, sid), out var info) &&
                        info.Impact == EditImpact.BreakingOrRemoved)
                        return $"Refused: unfinished smithing stack in {where} references recipeId {sid} ('{info.Old.Identity}'). Finish or clear it first.";
                }
                if (st.Attributes.GetString("recipeCode", null) is { Length: > 0 } rc &&
                    cooking.TryGetValue(rc, out var cinfo) && cinfo.Next == null)
                    return $"Refused: cooked food stack in {where} references cooking recipe '{rc}'. Consume or clear it before removing.";
                return null;
            }

            string foundStackIssue = null;
            var checkStack = IncludingContents(st => foundStackIssue ??= StackIssue(st, "world inventory/entity"));
            var chunks = PlacedScan.Loaded(sapi).Select(c => c.Chunk).ToList();
            VisitStacks(sapi.World.AllOnlinePlayers, sapi.World.LoadedEntities.Values, chunks, checkStack);
            if (foundStackIssue != null) return foundStackIssue;

            foreach (var chunk in chunks)
            {
                if (chunk?.BlockEntities == null) continue;
                foreach (var be in chunk.BlockEntities.Values)
                {
                    if (be == null) continue;
                    if (SR.BeAnvilType.IsInstanceOfType(be))
                    {
                        int id = (int)SR.AnvilSelectedIdField.GetValue(be);
                        var work = SR.AnvilWorkItemField.GetValue(be) as ItemStack;
                        if (work != null && id > 0 && map.TryGetValue((SpecialistFamily.Smithing, id), out var info) &&
                            info.Impact == EditImpact.BreakingOrRemoved)
                            return $"Refused: active anvil at {be.Pos} holds unfinished smithing recipeId {id} ('{info.Old.Identity}'). Complete or clear it before changing or removing this recipe.";
                        continue;
                    }
                    if (SR.BeKnappingType.IsInstanceOfType(be))
                    {
                        int id = (int)SR.KnapSelectedIdField.GetValue(be);
                        if (id > 0 && map.TryGetValue((SpecialistFamily.Knapping, id), out var info) &&
                            info.Impact == EditImpact.BreakingOrRemoved)
                            return $"Refused: active knapping surface at {be.Pos} holds unfinished recipeId {id} ('{info.Old.Identity}'). Complete or clear it first.";
                        continue;
                    }
                    if (SR.BeClayFormType.IsInstanceOfType(be))
                    {
                        int id = (int)SR.ClaySelectedIdField.GetValue(be);
                        var curObj = SR.ClaySelectedRecipeField.GetValue(be);
                        if (id > 0 || curObj != null)
                        {
                            if (map.TryGetValue((SpecialistFamily.ClayForming, id), out var info) ||
                                (curObj != null && TryFindByRef(map, SpecialistFamily.ClayForming, curObj, out info)))
                            {
                                if (info.Impact == EditImpact.BreakingOrRemoved)
                                    return $"Refused: active clay form at {be.Pos} holds unfinished recipeId {info.Old.RecipeId} ('{info.Old.Identity}'). Complete or clear it first.";
                                if (info.Next != null) stationPlan.ClayForms.Add((be.Pos.Copy(), info.Old.RecipeId, info.Next));
                            }
                        }
                        continue;
                    }
                    if (SR.BeBarrelType.IsInstanceOfType(be) && barrels.Count > 0)
                    {
                        bool isSealed = (bool)SR.BarrelSealedField.GetValue(be);
                        var cur = SR.BarrelCurrentRecipeField.GetValue(be);
                        if (cur == null) continue;
                        string bCode = SR.BarrelCodeProp.GetValue(cur) as string;
                        if (bCode == null || !barrels.TryGetValue(bCode, out var info)) continue;
                        if (isSealed)
                        {
                            if (info.Next == null)
                                return $"Refused: sealed barrel at {be.Pos} is actively processing '{bCode}'. Unseal or let it finish before removing.";
                            var inv = ((IBlockEntityContainer)be).Inventory;
                            var args = new object[] { new[] { inv[0], inv[1] }, 0 };
                            if ((double)SR.BarrelSealHoursProp.GetValue(info.Next) <= 0 || !(bool)SR.BarrelMatchesMethod.Invoke(info.Next, args))
                                return $"Refused: sealed barrel at {be.Pos} ('{bCode}') would no longer match or remain sealable under the edited recipe.";
                            stationPlan.Barrels.Add((be.Pos.Copy(), info.Next, (int)args[1], true));
                        }
                        else
                        {
                            stationPlan.Barrels.Add((be.Pos.Copy(), info.Next, 0, false));
                        }
                        continue;
                    }
                    if (SR.BeFirepitType.IsInstanceOfType(be) && cooking.Count > 0)
                    {
                        float cookTime = (float)SR.FirepitCookTimeField.GetValue(be);
                        var inv = SR.FirepitInventoryField.GetValue(be) as IInventory;
                        if (cookTime > 0f && inv != null && inv.Count >= 7 && inv[1]?.Itemstack?.Block is { } potBlock &&
                            SR.BlockCookingContainerType.IsInstanceOfType(potBlock))
                        {
                            var stacks = (ItemStack[])SR.ContainerGetCookingStacksMethod.Invoke(potBlock, new object[] { inv, true });
                            foreach (var (cc, cinfo) in cooking)
                            {
                                if (!(bool)SR.CookMatchesMethod.Invoke(cinfo.Old.Recipe, new object[] { stacks })) continue;
                                if (cinfo.Next == null || !(bool)SR.CookMatchesMethod.Invoke(cinfo.Next, new object[] { stacks }))
                                    return $"Refused: active firepit at {be.Pos} is cooking '{cc}', which would stop matching under this edit.";
                            }
                        }
                        continue;
                    }
                    if ((SR.BeMealType.IsInstanceOfType(be) && SR.MealRecipeCodeProp.GetValue(be) is string mealRc &&
                         cooking.TryGetValue(mealRc, out var mealInfo) && mealInfo.Next == null) ||
                        (SR.BeCookedContainerType.IsInstanceOfType(be) && SR.CookedRecipeCodeProp.GetValue(be) is string potRc &&
                         cooking.TryGetValue(potRc, out var potInfo) && potInfo.Next == null))
                    {
                        string rc = SR.BeMealType.IsInstanceOfType(be)
                            ? (string)SR.MealRecipeCodeProp.GetValue(be)
                            : (string)SR.CookedRecipeCodeProp.GetValue(be);
                        return $"Refused: meal container at {be.Pos} holds cooking recipe '{rc}'. Clear it before removing.";
                    }
                }
            }
            return null;
        }

        static bool TryFindByRef(
            Dictionary<(SpecialistFamily, int), (RecipeEntry Old, object Next, EditImpact Impact)> map,
            SpecialistFamily f, object target,
            out (RecipeEntry Old, object Next, EditImpact Impact) info)
        {
            foreach (var (k, v) in map)
            {
                if (k.Item1 == f && ReferenceEquals(v.Old.Recipe, target))
                {
                    info = v;
                    return true;
                }
            }
            info = default;
            return false;
        }

        // ------------------------------------------------------------ unloaded chunks & offline playerdata SQLite scan

        static string FindPersistedUnfinishedWork(ICoreServerAPI sapi, ServerMain server, BreakingTargets breaking)
        {
            var savePath = server.GetSaveFilepath();
            if (string.IsNullOrEmpty(savePath) || !File.Exists(savePath)) return null;

            var loadedCoords = new HashSet<(int X, int Y, int Z, int Dim)>();
            foreach (var k in sapi.WorldManager.AllLoadedChunks.Keys)
            {
                var cp = server.WorldMap.ChunkPosFromChunkIndex3D(k);
                loadedCoords.Add((cp.X, cp.Y, cp.Z, cp.Dimension));
            }
            var onlineUids = sapi.World.AllOnlinePlayers.Select(p => p.PlayerUID).ToHashSet(StringComparer.Ordinal);

            try
            {
                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = savePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 5
                };
                using var db = new SqliteConnection(csb.ToString());
                db.Open();
                using (var pragma = db.CreateCommand())
                {
                    pragma.CommandText = "PRAGMA busy_timeout = 5000;";
                    pragma.ExecuteNonQuery();
                }

                string chunkTable = TableExists(db, "chunk") ? "chunk" : TableExists(db, "chunks") ? "chunks" : null;
                if (chunkTable == null) throw new InvalidOperationException("Chunk table missing in save database.");

                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = $"SELECT position, data FROM {chunkTable}";
                    cmd.CommandTimeout = 10;
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var posIdx = (ulong)(long)reader["position"];
                        var cp = ChunkPos.FromChunkIndex_saveGamev2(posIdx);
                        if (loadedCoords.Contains((cp.X, cp.Y, cp.Z, cp.Dimension))) continue;
                        if (reader["data"] is not byte[] blob || blob.Length == 0) continue;
                        string issue = InspectSerializedChunk(sapi, server, cp, blob, breaking);
                        if (issue != null) return issue;
                    }
                }

                if (TableExists(db, "playerdata"))
                {
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = "SELECT playeruid, data FROM playerdata";
                    cmd.CommandTimeout = 10;
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var uid = reader["playeruid"] as string;
                        if (uid != null && onlineUids.Contains(uid)) continue;
                        if (reader["data"] is not byte[] pblob || pblob.Length == 0) continue;
                        string issue = InspectOfflinePlayer(uid, pblob, breaking);
                        if (issue != null) return issue;
                    }
                }
                return null;
            }
            catch (Exception e) when (e is not InvalidOperationException)
            {
                throw new InvalidOperationException($"Cannot verify unloaded chunks/playerdata before breaking recipe edit: {e.Message}", e);
            }
        }

        static bool TableExists(SqliteConnection db, string name)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=@name LIMIT 1";
            cmd.Parameters.AddWithValue("@name", name);
            return cmd.ExecuteScalar() != null;
        }

        static readonly FieldInfo ChunkBlockEntitiesField = EngineAccess.Field(typeof(ServerChunk), "BlockEntitiesSerialized");
        static readonly FieldInfo ChunkEntitiesField = EngineAccess.Field(typeof(ServerChunk), "EntitiesSerialized");
        static readonly FieldInfo PlayerInventoriesField = EngineAccess.Field(typeof(ServerWorldPlayerData), "inventoriesSerialized");
        static readonly FieldInfo PlayerEntityField = EngineAccess.Field(typeof(ServerWorldPlayerData), "EntityPlayerSerialized");

        static string InspectSerializedChunk(ICoreServerAPI sapi, ServerMain server, ChunkPos cp, byte[] blob, BreakingTargets breaking)
        {
            var chunk = SerializerUtil.Deserialize<ServerChunk>(blob);
            if (ChunkBlockEntitiesField?.GetValue(chunk) is List<byte[]> beList)
            {
                foreach (var rawBe in beList)
                {
                    using var ms = new MemoryStream(rawBe);
                    using var reader = new BinaryReader(ms);
                    string cls = reader.ReadString();
                    var tree = new TreeAttribute();
                    tree.FromBytes(reader);

                    int posx = tree.GetInt("posx"), posy = tree.GetInt("posy"), posz = tree.GetInt("posz");
                    string at = $"unloaded block entity {cls} at ({posx},{posy},{posz}) in chunk ({cp.X},{cp.Y},{cp.Z})";
                    string lower = cls.ToLowerInvariant();

                    if (lower.Contains("anvil"))
                    {
                        int sid = tree.GetInt("selectedRecipeId", -1);
                        if (tree.GetItemstack("workItemStack") != null && breaking.SmithingIds.Contains(sid))
                            return $"Refused: {at} holds unfinished smithing recipeId {sid}.";
                    }
                    else if (lower.Contains("knapping"))
                    {
                        int sid = tree.GetInt("selectedRecipeId", -1);
                        if (breaking.KnappingIds.Contains(sid))
                            return $"Refused: {at} holds unfinished knapping recipeId {sid}.";
                    }
                    else if (lower.Contains("clayform"))
                    {
                        int sid = tree.GetInt("selectedRecipeId", -1);
                        if (breaking.ClayFormingIds.Contains(sid))
                            return $"Refused: {at} holds unfinished clay forming recipeId {sid}.";
                    }
                    else if (lower.Contains("barrel") && tree.GetBool("sealed", false) && breaking.Barrels.Count > 0)
                    {
                        var slots = ReadInventorySlotStacks(tree.GetTreeAttribute("inventory"), sapi.World);
                        if (slots.Length >= 1)
                        {
                            var slotArr = new ItemSlot[]
                            {
                                new DummySlot(slots[0]),
                                new DummySlot(slots.Length > 1 ? slots[1] : null)
                            };
                            foreach (var (oldEntry, removed, nextRecipe) in breaking.Barrels)
                            {
                                if (!(bool)SR.BarrelMatchesMethod.Invoke(oldEntry.Recipe, new object[] { slotArr, 0 })) continue;
                                if (removed || nextRecipe == null ||
                                    (double)SR.BarrelSealHoursProp.GetValue(nextRecipe) <= 0 ||
                                    !(bool)SR.BarrelMatchesMethod.Invoke(nextRecipe, new object[] { slotArr, 0 }))
                                    return $"Refused: sealed {at} is processing barrel recipe '{oldEntry.Identity}', which would break or be removed.";
                            }
                        }
                    }
                    else if ((lower.Contains("firepit") || lower.Contains("stove")) &&
                             tree.GetFloat("oreCookingTime", 0f) > 0f && breaking.Cooking.Count > 0)
                    {
                        var slots = ReadInventorySlotStacks(tree.GetTreeAttribute("inventory"), sapi.World);
                        if (slots.Length >= 7)
                        {
                            var cookStacks = slots.Skip(3).Take(4).Where(s => s != null).ToArray();
                            if (cookStacks.Length > 0)
                                foreach (var (oldEntry, removed, nextRecipe) in breaking.Cooking)
                                {
                                    if (!(bool)SR.CookMatchesMethod.Invoke(oldEntry.Recipe, new object[] { cookStacks })) continue;
                                    if (removed || nextRecipe == null || !(bool)SR.CookMatchesMethod.Invoke(nextRecipe, new object[] { cookStacks }))
                                        return $"Refused: active {at} is cooking '{oldEntry.Identity}', which would stop matching.";
                                }
                        }
                    }
                    else if ((lower.Contains("meal") || lower.Contains("cookedcontainer")) &&
                             tree.GetString("recipeCode", null) is { Length: > 0 } rc &&
                             breaking.RemovedCookingCodes.Contains(rc))
                    {
                        return $"Refused: {at} holds meal referencing removed cooking recipe '{rc}'.";
                    }

                    string treeIssue = InspectTreeForRecipeReferences(tree, at, breaking, isItemStackRoot: false);
                    if (treeIssue != null) return treeIssue;
                }
            }

            if (ChunkEntitiesField?.GetValue(chunk) is List<byte[]> entList)
            {
                foreach (var rawEnt in entList)
                {
                    using var ms = new MemoryStream(rawEnt);
                    using var reader = new BinaryReader(ms);
                    string cls = reader.ReadString();
                    var entity = ServerMain.ClassRegistry.CreateEntity(cls);
                    if (entity == null) continue;
                    entity.FromBytes(reader, false, server.RemappedEntities);
                    string at = $"unloaded entity {cls} in chunk ({cp.X},{cp.Y},{cp.Z})";
                    if (entity is EntityItem ei && ei.Itemstack != null)
                    {
                        string issue = InspectStackForRecipeReferences(ei.Itemstack, at, breaking);
                        if (issue != null) return issue;
                    }
                    string attrIssue = InspectTreeForRecipeReferences(entity.Attributes, at, breaking, isItemStackRoot: false)
                        ?? InspectTreeForRecipeReferences(entity.WatchedAttributes, at, breaking, isItemStackRoot: false);
                    if (attrIssue != null) return attrIssue;
                }
            }
            return null;
        }

        static string InspectOfflinePlayer(string uid, byte[] pblob, BreakingTargets breaking)
        {
            var swpd = SerializerUtil.Deserialize<ServerWorldPlayerData>(pblob);
            if (PlayerInventoriesField?.GetValue(swpd) is Dictionary<string, byte[]> invs)
            {
                foreach (var (invName, rawInv) in invs)
                {
                    if (rawInv == null) continue;
                    using var ms = new MemoryStream(rawInv);
                    using var reader = new BinaryReader(ms);
                    var tree = new TreeAttribute();
                    tree.FromBytes(reader);
                    string issue = InspectTreeForRecipeReferences(tree, $"offline player {uid} inventory '{invName}'", breaking, isItemStackRoot: false);
                    if (issue != null) return issue;
                }
            }
            if (PlayerEntityField?.GetValue(swpd) is byte[] entBytes && entBytes.Length > 0)
            {
                using var ms = new MemoryStream(entBytes);
                using var reader = new BinaryReader(ms);
                string cls = reader.ReadString();
                if (ServerMain.ClassRegistry.CreateEntity(cls) is Entity entity)
                {
                    entity.FromBytes(reader, false);
                    string issue = InspectTreeForRecipeReferences(entity.Attributes, $"offline player {uid}", breaking, isItemStackRoot: false)
                        ?? InspectTreeForRecipeReferences(entity.WatchedAttributes, $"offline player {uid}", breaking, isItemStackRoot: false);
                    if (issue != null) return issue;
                }
            }
            return null;
        }

        static ItemStack[] ReadInventorySlotStacks(ITreeAttribute invTree, IWorldAccessor resolveWorld)
        {
            if (invTree == null) return Array.Empty<ItemStack>();
            var slotsTree = invTree.GetTreeAttribute("slots");
            int maxIdx = invTree.GetInt("qslots", 0) - 1;
            if (slotsTree != null)
            {
                foreach (var kv in slotsTree)
                    if (int.TryParse(kv.Key, out int i) && i > maxIdx) maxIdx = i;
            }
            if (maxIdx < 0) return Array.Empty<ItemStack>();
            var arr = new ItemStack[maxIdx + 1];
            if (slotsTree == null) return arr;
            for (int i = 0; i <= maxIdx; i++)
            {
                var st = slotsTree.GetItemstack(i.ToString());
                if (st != null && st.ResolveBlockOrItem(resolveWorld)) arr[i] = st;
            }
            return arr;
        }

        static string InspectStackForRecipeReferences(ItemStack stack, string where, BreakingTargets breaking)
        {
            if (stack == null) return null;
            return InspectTreeForRecipeReferences(stack.Attributes, where, breaking, isItemStackRoot: true);
        }

        static string InspectTreeForRecipeReferences(ITreeAttribute root, string where, BreakingTargets breaking, bool isItemStackRoot)
        {
            if (root == null) return null;
            var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<(object Node, bool StackRoot)>();
            stack.Push((root, isItemStackRoot));
            while (stack.TryPop(out var entry))
            {
                var (node, stackRoot) = entry;
                if (node == null || !seen.Add(node)) continue;
                switch (node)
                {
                    case ItemStack item:
                        if (item.Attributes != null) stack.Push((item.Attributes, true));
                        break;
                    case ItemstackAttribute isa:
                        stack.Push((isa.value, false));
                        break;
                    case TreeArrayAttribute taa when taa.value != null:
                        foreach (var child in taa.value) stack.Push((child, false));
                        break;
                    case ITreeAttribute tree:
                        if (stackRoot)
                        {
                            if (tree.HasAttribute("selectedRecipeId"))
                            {
                                int sid = tree.GetInt("selectedRecipeId", -1);
                                if (breaking.SmithingIds.Contains(sid))
                                    return $"Refused: {where} holds unfinished smithing item with recipeId {sid}.";
                            }
                            if (tree.GetString("recipeCode", null) is { Length: > 0 } rc && breaking.RemovedCookingCodes.Contains(rc))
                                return $"Refused: {where} holds meal referencing removed cooking recipe '{rc}'.";
                        }
                        foreach (var kv in tree)
                            if (kv.Value is ITreeAttribute or TreeArrayAttribute or ItemstackAttribute)
                                stack.Push((kv.Value, false));
                        break;
                }
            }
            return null;
        }

        // ------------------------------------------------------------ station live reference updates & rollback

        static Action ApplyServerStationUpdates(ICoreServerAPI sapi, StationUpdatePlan plan, Sent sent)
        {
            if (plan.ClayForms.Count == 0 && plan.Barrels.Count == 0) return null;
            var undo = new List<Action>();
            var ba = sapi.World.BlockAccessor;

            foreach (var (pos, recipeId, nextRecipe) in plan.ClayForms)
            {
                var be = ba.GetBlockEntity(pos);
                if (be == null || !SR.BeClayFormType.IsInstanceOfType(be)) continue;
                var prev = SR.ClaySelectedRecipeField.GetValue(be);
                int prevId = (int)SR.ClaySelectedIdField.GetValue(be);
                undo.Add(() =>
                {
                    SR.ClaySelectedRecipeField.SetValue(be, prev);
                    SR.ClaySelectedIdField.SetValue(be, prevId);
                });
                SR.ClaySelectedRecipeField.SetValue(be, nextRecipe);
                SR.ClaySelectedIdField.SetValue(be, recipeId);
                sent.ClayFormUpdates.Add((pos, recipeId));
            }

            foreach (var (pos, nextRecipe, nextOut, isSealed) in plan.Barrels)
            {
                var be = ba.GetBlockEntity(pos);
                if (be == null || !SR.BeBarrelType.IsInstanceOfType(be)) continue;
                var prevRecipe = SR.BarrelCurrentRecipeField.GetValue(be);
                int prevOut = (int)SR.BarrelCurrentOutSizeField.GetValue(be);
                undo.Add(() =>
                {
                    SR.BarrelCurrentRecipeField.SetValue(be, prevRecipe);
                    SR.BarrelCurrentOutSizeField.SetValue(be, prevOut);
                });
                if (isSealed || (nextRecipe != null && (double)SR.BarrelSealHoursProp.GetValue(nextRecipe) > 0))
                {
                    if (nextRecipe != null && (double)SR.BarrelSealHoursProp.GetValue(nextRecipe) > 0)
                    {
                        var inv = ((IBlockEntityContainer)be).Inventory;
                        var args = new object[] { new[] { inv[0], inv[1] }, 0 };
                        if ((bool)SR.BarrelMatchesMethod.Invoke(nextRecipe, args))
                        {
                            SR.BarrelCurrentRecipeField.SetValue(be, nextRecipe);
                            SR.BarrelCurrentOutSizeField.SetValue(be, (int)args[1]);
                            sent.BarrelUpdates.Add((pos, isSealed, (string)SR.BarrelCodeProp.GetValue(nextRecipe)));
                            continue;
                        }
                    }
                    SR.BarrelCurrentRecipeField.SetValue(be, null);
                    SR.BarrelCurrentOutSizeField.SetValue(be, 0);
                    sent.BarrelUpdates.Add((pos, isSealed, null));
                }
                else
                {
                    SR.BarrelCurrentRecipeField.SetValue(be, null);
                    SR.BarrelCurrentOutSizeField.SetValue(be, 0);
                    sent.BarrelUpdates.Add((pos, false, null));
                }
            }

            return () => { for (int i = undo.Count - 1; i >= 0; i--) undo[i](); };
        }

        static void ApplyClientStationUpdates(ICoreClientAPI capi, Sent sent, List<Action> undo)
        {
            if (sent.ClayFormUpdates.Count == 0 && sent.BarrelUpdates.Count == 0) return;
            var ba = capi.World.BlockAccessor;
            var clayList = ((IWorldAccessor)capi.World).Api is ICoreAPI ? SR.LiveList(capi, (GameMain)capi.World, SpecialistFamily.ClayForming) : null;
            var barrelList = ((IWorldAccessor)capi.World).Api is ICoreAPI ? SR.LiveList(capi, (GameMain)capi.World, SpecialistFamily.Barrel) : null;

            foreach (var (pos, recipeId) in sent.ClayFormUpdates)
            {
                var be = ba.GetBlockEntity(pos);
                if (be == null || !SR.BeClayFormType.IsInstanceOfType(be)) continue;
                var prev = SR.ClaySelectedRecipeField.GetValue(be);
                int prevId = (int)SR.ClaySelectedIdField.GetValue(be);
                undo.Add(() =>
                {
                    SR.ClaySelectedRecipeField.SetValue(be, prev);
                    SR.ClaySelectedIdField.SetValue(be, prevId);
                });
                var next = clayList?.Cast<LayeredVoxelRecipe>().FirstOrDefault(r => r.RecipeId == recipeId);
                SR.ClaySelectedRecipeField.SetValue(be, next);
                SR.ClaySelectedIdField.SetValue(be, recipeId);
                Quietly(() =>
                {
                    SR.ClayRegenMeshMethod.Invoke(be, null);
                    be.MarkDirty(true);
                });
            }

            foreach (var (pos, isSealed, code) in sent.BarrelUpdates)
            {
                var be = ba.GetBlockEntity(pos);
                if (be == null || !SR.BeBarrelType.IsInstanceOfType(be)) continue;
                var prevRecipe = SR.BarrelCurrentRecipeField.GetValue(be);
                int prevOut = (int)SR.BarrelCurrentOutSizeField.GetValue(be);
                undo.Add(() =>
                {
                    SR.BarrelCurrentRecipeField.SetValue(be, prevRecipe);
                    SR.BarrelCurrentOutSizeField.SetValue(be, prevOut);
                });
                if (code != null)
                {
                    var next = barrelList?.Cast<object>().FirstOrDefault(r => string.Equals(SR.BarrelCodeProp.GetValue(r) as string, code, StringComparison.Ordinal));
                    if (next != null && (double)SR.BarrelSealHoursProp.GetValue(next) > 0)
                    {
                        var inv = ((IBlockEntityContainer)be).Inventory;
                        var args = new object[] { new[] { inv[0], inv[1] }, 0 };
                        if ((bool)SR.BarrelMatchesMethod.Invoke(next, args))
                        {
                            SR.BarrelCurrentRecipeField.SetValue(be, next);
                            SR.BarrelCurrentOutSizeField.SetValue(be, (int)args[1]);
                        }
                        else
                        {
                            SR.BarrelCurrentRecipeField.SetValue(be, null);
                            SR.BarrelCurrentOutSizeField.SetValue(be, 0);
                        }
                    }
                    else
                    {
                        SR.BarrelCurrentRecipeField.SetValue(be, null);
                        SR.BarrelCurrentOutSizeField.SetValue(be, 0);
                    }
                }
                else
                {
                    SR.BarrelCurrentRecipeField.SetValue(be, null);
                    SR.BarrelCurrentOutSizeField.SetValue(be, 0);
                }
                SR.BarrelCurrentMeshField?.SetValue(be, null);
                Quietly(() => be.MarkDirty(true));
            }
        }
    }
}
