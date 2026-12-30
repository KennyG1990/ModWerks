using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Server;

namespace VsLive
{
    public static partial class LiveContent
    {
        static readonly JsonLoadSettings RelaxedWorldgenJson = new()
        {
            CommentHandling = CommentHandling.Ignore,
            DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Replace,
        };

        internal static bool IsWorldgenAsset(AssetLocation loc) =>
            loc != null && loc.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
            (loc.Path.Equals("worldgen/structures.json", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.Equals("worldgen/blocklayers.json", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.Equals("worldgen/rockstrata.json", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.Equals("worldgen/landforms.json", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.StartsWith("worldgen/deposits/", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.StartsWith("worldgen/blockpatches/", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.StartsWith("worldgen/schematics/", StringComparison.OrdinalIgnoreCase));

        internal static bool HasWorldgenDelegates(object serverManager, Assembly asm)
        {
            if (serverManager == null || asm == null) return false;
            var events = serverManager as ServerEventManager;
            if (events == null) return false;
            if (events.WorldgenBlockAccessor.Any(d => d != null && ModSwap.FromOld(d, asm))) return true;
            if (events.WorldgenHandlers == null) return false;
            foreach (var wg in events.WorldgenHandlers.Values)
            {
                if (wg == null) continue;
                if (wg.OnInitWorldGen.Any(d => d != null && ModSwap.FromOld(d, asm))) return true;
                if (wg.OnMapRegionGen.Any(d => d != null && ModSwap.FromOld(d, asm))) return true;
                if (wg.OnMapRegionNeighborsLoaded.Any(d => d != null && ModSwap.FromOld(d, asm))) return true;
                if (wg.OnMapChunkGen.Any(d => d != null && ModSwap.FromOld(d, asm))) return true;
                if (wg.OnChunkColumnGen != null)
                    foreach (var list in wg.OnChunkColumnGen)
                        if (list != null && list.Any(d => d != null && ModSwap.FromOld(d, asm))) return true;
                if (wg.SpecialHooks != null && wg.SpecialHooks.Values.Any(d => d != null && ModSwap.FromOld(d, asm))) return true;
            }
            return false;
        }

        internal static void WithWorldgenPaused(ServerMain server, Action action)
        {
            if (action == null) return;
            var chunkThread = server == null
                ? null
                : EngineAccess.Field(typeof(ServerMain), "chunkThread")?.GetValue(server) as ServerThread;
            if (chunkThread == null || !chunkThread.Alive)
            {
                action();
                return;
            }

            var pausedField = EngineAccess.Field(typeof(ServerThread), "paused");
            bool prev = chunkThread.ShouldPause;
            chunkThread.ShouldPause = true;
            Thread.MemoryBarrier();
            try
            {
                var sw = Stopwatch.StartNew();
                while (chunkThread.Alive && !(bool)(pausedField?.GetValue(chunkThread) ?? true))
                {
                    if (sw.ElapsedMilliseconds >= 5000)
                        throw new TimeoutException("Timed out waiting for worldgen threads to pause.");
                    Thread.Sleep(5);
                    Thread.MemoryBarrier();
                }
                action();
            }
            finally
            {
                chunkThread.ShouldPause = prev;
                Thread.MemoryBarrier();
            }
        }

        static JToken ParseWorldgenJson(string text) => JToken.Parse(text, RelaxedWorldgenJson);

        /// <summary>A file that nobody can read has nothing in it that others could use.</summary>
        static JObject ReadableWorldgen(byte[] data)
        {
            try { return ParseWorldgenJson(new UTF8Encoding(false, true).GetString(data).TrimStart('\uFEFF')) as JObject; }
            catch (Exception e) when (e is Newtonsoft.Json.JsonException or DecoderFallbackException) { return null; }
        }

        static JToken WorldgenField(JObject o, string name) =>
            o?.Properties().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;

        static void CheckBlockResolve(ICoreServerAPI sapi, string context, string domain, string rawCode)
        {
            if (string.IsNullOrWhiteSpace(rawCode))
                throw new FormatException($"{context}: empty block code.");
            if (rawCode.Contains('{')) return;
            var loc = AssetLocation.Create(rawCode, domain);
            if (loc.Path.Contains('*'))
            {
                if (sapi.World.SearchBlocks(loc).Length == 0)
                    throw new FormatException($"{context}: wildcard '{loc}' matched no registered block.");
            }
            else if (sapi.World.GetBlock(loc) == null)
            {
                throw new FormatException($"{context}: block '{loc}' is not registered.");
            }
        }

        internal static void ValidateWorldgenAssets(ICoreServerAPI sapi, List<AssetChange> wgChanges, IEnumerable<AssetChange> allChanges)
        {
            foreach (var c in wgChanges)
            {
                if (c.Deleted)
                {
                    if (c.Loc.Domain == "game" && c.Loc.Path.Equals("worldgen/structures.json", StringComparison.OrdinalIgnoreCase))
                        throw new Failures.FileError(c.Loc.ToString(), new InvalidOperationException("Cannot delete the built-in game worldgen/structures.json."));
                    continue;
                }

                var doctorProblem = Checks.ModDoctor.WorldgenProblem(c.Loc.Path, c.New);
                if (doctorProblem != null)
                    throw new Failures.FileError(c.Loc.ToString(), new FormatException(doctorProblem));

                try
                {
                    var text = new UTF8Encoding(false, true).GetString(c.New).TrimStart('\uFEFF');
                    var token = ParseWorldgenJson(text);
                    var path = c.Loc.Path;

                    if (path.StartsWith("worldgen/deposits/", StringComparison.OrdinalIgnoreCase))
                    {
                        var depArrType = EngineAccess.TypeByName("Vintagestory.ServerMods.DepositVariant[]");
                        if (depArrType != null)
                        {
                            using var sr = new JsonTextReader(new StringReader(text));
                            if (JsonUtil.CreateSerializerForDomain(c.Loc.Domain).Deserialize(sr, depArrType) == null)
                                throw new FormatException("Deposits file deserialized to null.");
                        }
                        var regType = EngineAccess.TypeByName("Vintagestory.ServerMods.DepositGeneratorRegistry");
                        if (regType != null) System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(regType.TypeHandle);
                        var generators = regType == null ? null : EngineAccess.Field(regType, "Generators")?.GetValue(null) as IDictionary;
                        void ValidateDeposit(JObject dep, string label)
                        {
                            var code = WorldgenField(dep, "code")?.ToString();
                            var gen = WorldgenField(dep, "generator")?.ToString();
                            if (generators != null && !string.IsNullOrEmpty(gen) && !generators.Contains(gen))
                                throw new FormatException($"{label} ('{code}') uses unknown generator '{gen}'.");
                            if (WorldgenField(dep, "attributes") is JObject attrs)
                            {
                                if (gen != null && gen.StartsWith("disc", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (WorldgenField(attrs, "thickness") is not JObject)
                                        throw new FormatException($"{label} ('{code}') disc generator requires attributes.thickness.");
                                    if (WorldgenField(attrs, "radius") is not JObject)
                                        throw new FormatException($"{label} ('{code}') disc generator requires attributes.radius.");
                                    if ((gen.Equals("disc-followsurface", StringComparison.OrdinalIgnoreCase) ||
                                         gen.Equals("disc-anywhere", StringComparison.OrdinalIgnoreCase) ||
                                         gen.Equals("disc-followsealevel", StringComparison.OrdinalIgnoreCase)) &&
                                        WorldgenField(attrs, "yPosRel") is not JObject)
                                        throw new FormatException($"{label} ('{code}') '{gen}' requires attributes.yPosRel.");
                                    if (gen.Equals("disc-followsurfacebelow", StringComparison.OrdinalIgnoreCase) &&
                                        WorldgenField(attrs, "depth") is not JObject)
                                        throw new FormatException($"{label} ('{code}') '{gen}' requires attributes.depth.");
                                }
                                if (!(gen != null && gen.Equals("disc-alluvialdeposit", StringComparison.OrdinalIgnoreCase)))
                                {
                                    if (WorldgenField(attrs, "inblock") is JObject inObj &&
                                        WorldgenField(inObj, "code")?.ToString() is { } inCode)
                                        CheckBlockResolve(sapi, $"{label} ('{code}') inblock", c.Loc.Domain, inCode);
                                    if (WorldgenField(attrs, "placeblock") is JObject placeObj &&
                                        WorldgenField(placeObj, "code")?.ToString() is { } placeCode)
                                        CheckBlockResolve(sapi, $"{label} ('{code}') placeblock", c.Loc.Domain, placeCode);
                                }
                                if (WorldgenField(attrs, "surfaceBlock") is JObject surfObj &&
                                    WorldgenField(surfObj, "code")?.ToString() is { } surfCode)
                                {
                                    CheckBlockResolve(sapi, $"{label} ('{code}') surfaceBlock", c.Loc.Domain, surfCode);
                                }
                            }
                            if (WorldgenField(dep, "childDeposits") is JArray children)
                            {
                                for (int j = 0; j < children.Count; j++)
                                {
                                    if (children[j] is JObject childObj)
                                        ValidateDeposit(childObj, $"{label}.childDeposits[{j}]");
                                }
                            }
                        }
                        var depArr = (JArray)token;
                        for (int i = 0; i < depArr.Count; i++)
                        {
                            if (depArr[i] is JObject dep) ValidateDeposit(dep, $"Deposit[{i}]");
                        }
                    }
                    else if (path.StartsWith("worldgen/blockpatches/", StringComparison.OrdinalIgnoreCase))
                    {
                        var bpArrType = EngineAccess.TypeByName("Vintagestory.ServerMods.NoObf.BlockPatch[]");
                        if (bpArrType != null)
                        {
                            using var sr = new JsonTextReader(new StringReader(text));
                            if (JsonUtil.CreateSerializerForDomain(c.Loc.Domain).Deserialize(sr, bpArrType) == null)
                                throw new FormatException("Block patches file deserialized to null.");
                        }
                        foreach (var patch in ((JArray)token).OfType<JObject>())
                        {
                            foreach (var codeTok in (JArray)WorldgenField(patch, "blockCodes"))
                                CheckBlockResolve(sapi, "Block patch blockCodes", c.Loc.Domain, codeTok.Value<string>());
                        }
                    }
                    else if (path.Equals("worldgen/structures.json", StringComparison.OrdinalIgnoreCase))
                    {
                        var cfgType = EngineAccess.TypeByName("Vintagestory.ServerMods.WorldGenStructuresConfig");
                        if (cfgType != null)
                        {
                            using var sr = new JsonTextReader(new StringReader(text));
                            if (JsonUtil.CreateSerializerForDomain(c.Loc.Domain).Deserialize(sr, cfgType) == null)
                                throw new FormatException("structures.json deserialized to null.");
                        }
                        var root = (JObject)token;
                        var mergedRemapGroups = new HashSet<string>(StringComparer.Ordinal);
                        void AddRemapKeys(JObject stRoot)
                        {
                            if (WorldgenField(stRoot, "rocktypeRemapGroups") is JObject remaps)
                                foreach (var prop in remaps.Properties())
                                    mergedRemapGroups.Add(prop.Name);
                        }
                        foreach (var stAsset in sapi.Assets.GetMany("worldgen/structures.json"))
                        {
                            if (wgChanges.Any(ch => ch.Loc != null && ch.Loc.Equals(stAsset.Location))) continue;
                            if (stAsset?.Data != null && ReadableWorldgen(stAsset.Data) is { } loadedRoot) AddRemapKeys(loadedRoot);
                        }
                        foreach (var stChange in wgChanges)
                        {
                            if (!stChange.Deleted && stChange.New != null &&
                                stChange.Loc.Path.Equals("worldgen/structures.json", StringComparison.OrdinalIgnoreCase))
                            {
                                var stText = new UTF8Encoding(false, true).GetString(stChange.New).TrimStart('\uFEFF');
                                if (ParseWorldgenJson(stText) is JObject stagedRoot) AddRemapKeys(stagedRoot);
                            }
                        }
                        foreach (var st in ((JArray)WorldgenField(root, "structures")).OfType<JObject>())
                        {
                            var stCode = WorldgenField(st, "code")?.ToString();
                            if (WorldgenField(st, "rockTypeRemapGroup") is JValue { Type: JTokenType.String } groupTok)
                            {
                                var group = groupTok.Value<string>();
                                if (!string.IsNullOrWhiteSpace(group) && !mergedRemapGroups.Contains(group))
                                    throw new FormatException($"Structure '{stCode}' references unknown rockTypeRemapGroup '{group}'.");
                            }
                            foreach (var s in (JArray)WorldgenField(st, "schematics"))
                            {
                                var val = AssetLocation.Create(s.Value<string>(), c.Loc.Domain);
                                if (val.Path.EndsWith('*'))
                                {
                                    var prefix = "schematics/" + val.Path[..^1];
                                    if (sapi.Assets.GetManyInCategory("worldgen", prefix, val.Domain, true).Count == 0)
                                        throw new FormatException($"Structure '{stCode}' wildcard '{val}' matched no schematic assets.");
                                }
                                else
                                {
                                    var schemLoc = val.Clone().WithPathPrefixOnce("worldgen/schematics/").WithPathAppendixOnce(".json");
                                    if (sapi.Assets.TryGet(schemLoc) == null)
                                        throw new FormatException($"Structure '{stCode}' references missing schematic '{schemLoc}'.");
                                }
                            }
                            if (WorldgenField(st, "replacewithblocklayers") is JArray layers)
                                foreach (var l in layers)
                                    CheckBlockResolve(sapi, $"Structure '{stCode}' replacewithblocklayers", c.Loc.Domain, l.Value<string>());
                            if (WorldgenField(st, "insideBlockCodes") is JArray inside)
                                foreach (var b in inside)
                                    CheckBlockResolve(sapi, $"Structure '{stCode}' insideBlockCodes", c.Loc.Domain, b.Value<string>());
                        }
                    }
                    else if (path.StartsWith("worldgen/schematics/", StringComparison.OrdinalIgnoreCase))
                    {
                        var bs = JsonUtil.ToObject<BlockSchematic>(text, c.Loc.Domain)
                            ?? throw new FormatException("Schematic deserialized to null.");
                        if (bs.SizeX <= 0 || bs.SizeY <= 0 || bs.SizeZ <= 0)
                            throw new FormatException("Schematic dimensions must be positive.");
                        if (bs.BlockCodes == null || bs.Indices == null || bs.BlockIds == null || bs.Indices.Count != bs.BlockIds.Count)
                            throw new FormatException("Schematic indices/blockIds/blockCodes are invalid.");
                        foreach (var kv in bs.BlockCodes)
                        {
                            if (kv.Value == null || sapi.World.GetBlock(kv.Value) == null)
                                throw new FormatException($"Schematic references unknown block '{kv.Value}'.");
                        }
                        foreach (int id in bs.BlockIds)
                        {
                            if (!bs.BlockCodes.ContainsKey(id))
                                throw new FormatException($"Schematic BlockIds references missing BlockCodes key {id}.");
                        }
                    }
                    else if (path.Equals("worldgen/blocklayers.json", StringComparison.OrdinalIgnoreCase) ||
                             path.Equals("worldgen/rockstrata.json", StringComparison.OrdinalIgnoreCase) ||
                             path.Equals("worldgen/landforms.json", StringComparison.OrdinalIgnoreCase))
                    {
                        if (token is not JObject terrainObj)
                            throw new FormatException($"{path} must be a JSON object.");
                        if (path.Equals("worldgen/blocklayers.json", StringComparison.OrdinalIgnoreCase) &&
                            WorldgenField(terrainObj, "blocklayers") is JToken blTok && blTok is not JArray)
                            throw new FormatException($"{path} must declare a 'blocklayers' array.");
                        if ((path.Equals("worldgen/rockstrata.json", StringComparison.OrdinalIgnoreCase) ||
                             path.Equals("worldgen/landforms.json", StringComparison.OrdinalIgnoreCase)) &&
                            WorldgenField(terrainObj, "variants") is JToken varTok && varTok is not JArray)
                            throw new FormatException($"{path} must declare a 'variants' array.");

                        var typeName = path.Equals("worldgen/blocklayers.json", StringComparison.OrdinalIgnoreCase)
                            ? "Vintagestory.ServerMods.BlockLayerConfig"
                            : path.Equals("worldgen/rockstrata.json", StringComparison.OrdinalIgnoreCase)
                                ? "Vintagestory.API.Common.RockStrataConfig"
                                : "Vintagestory.ServerMods.NoObf.LandformsWorldProperty";
                        var terrainType = EngineAccess.TypeByName(typeName);
                        if (terrainType != null)
                        {
                            using var sr = new JsonTextReader(new StringReader(text));
                            if (JsonUtil.CreateSerializerForDomain(c.Loc.Domain).Deserialize(sr, terrainType) == null)
                                throw new FormatException($"{path} deserialized to null.");
                        }
                    }
                }
                catch (Exception e) when (e is not Failures.FileError)
                {
                    throw new Failures.FileError(c.Loc.ToString(), e);
                }
            }

            // Catch deletion of schematics or structures.json leaving dangling exact, wildcard, or remap-group references across any remaining structures.json.
            bool anyDeletedStructureOrSchematic = wgChanges.Any(c =>
                c.Deleted && (IsJson(c.Loc, "worldgen/schematics/") || c.Loc.Path.Equals("worldgen/structures.json", StringComparison.OrdinalIgnoreCase)));
            if (anyDeletedStructureOrSchematic)
            {
                // Only what goes with these files counts. A mistake that another mod had before is not this deletion's fault.
                var gone = wgChanges.Where(c => c.Deleted).Select(c => c.Loc).ToHashSet();
                var goneGroups = new HashSet<string>(StringComparer.Ordinal);
                foreach (var c in wgChanges.Where(c => c.Deleted && c.Old != null && c.Loc.Path.Equals("worldgen/structures.json", StringComparison.OrdinalIgnoreCase)))
                    if (ReadableWorldgen(c.Old) is { } had && WorldgenField(had, "rocktypeRemapGroups") is JObject hadGroups)
                        goneGroups.UnionWith(hadGroups.Properties().Select(p => p.Name));
                var remainingStructures = sapi.Assets.GetMany("worldgen/structures.json");
                var parsedStructures = new List<(IAsset Asset, JObject Root)>();
                var remainingRemapGroups = new HashSet<string>(StringComparer.Ordinal);
                foreach (var stAsset in remainingStructures)
                {
                    if (stAsset?.Data == null || ReadableWorldgen(stAsset.Data) is not { } root) continue;
                    parsedStructures.Add((stAsset, root));
                    if (WorldgenField(root, "rocktypeRemapGroups") is JObject remaps)
                        foreach (var prop in remaps.Properties())
                            remainingRemapGroups.Add(prop.Name);
                }

                foreach (var (stAsset, root) in parsedStructures)
                {
                    var domain = stAsset.Location.Domain;
                    if (WorldgenField(root, "structures") is not JArray arr) continue;
                    foreach (var st in arr.OfType<JObject>())
                    {
                        var stCode = WorldgenField(st, "code")?.ToString();
                        if (WorldgenField(st, "rockTypeRemapGroup") is JValue { Type: JTokenType.String } groupTok)
                        {
                            var group = groupTok.Value<string>();
                            if (!string.IsNullOrWhiteSpace(group) && goneGroups.Contains(group) && !remainingRemapGroups.Contains(group))
                                throw new Failures.FileError(stAsset.Location.ToString(),
                                    new FormatException($"Structure '{stCode}' references unknown rockTypeRemapGroup '{group}'."));
                        }
                        if (WorldgenField(st, "schematics") is not JArray schems) continue;
                        foreach (var s in schems)
                        {
                            var raw = s?.Value<string>();
                            if (string.IsNullOrWhiteSpace(raw)) continue;
                            var val = AssetLocation.Create(raw.Trim(), domain);
                            if (val.Path.EndsWith('*'))
                            {
                                var prefix = "schematics/" + val.Path[..^1];
                                if (gone.Any(g => g.Domain == val.Domain && g.Path.StartsWith("worldgen/" + prefix, StringComparison.OrdinalIgnoreCase)) &&
                                    sapi.Assets.GetManyInCategory("worldgen", prefix, val.Domain, true).Count == 0)
                                    throw new Failures.FileError(stAsset.Location.ToString(),
                                        new FormatException($"Structure '{stCode}' wildcard '{val}' matched no schematic assets."));
                            }
                            else
                            {
                                var schemLoc = val.Clone().WithPathPrefixOnce("worldgen/schematics/").WithPathAppendixOnce(".json");
                                if (gone.Contains(schemLoc) && sapi.Assets.TryGet(schemLoc) == null)
                                    throw new Failures.FileError(stAsset.Location.ToString(),
                                        new FormatException($"Structure '{stCode}' references missing schematic '{schemLoc}'."));
                            }
                        }
                    }
                }
            }
        }

        internal static bool ReloadWorldgen(ICoreServerAPI sapi, ServerMain server, List<AssetChange> wgChanges,
            List<AssetChange> allChanges, out Action rollback, out string summary)
        {
            rollback = null;
            summary = null;
            if (sapi == null || server == null || wgChanges == null || wgChanges.Count == 0) return false;

            ValidateWorldgenAssets(sapi, wgChanges, allChanges);

            bool isStandard = string.Equals(sapi.WorldManager.SaveGame?.WorldType, "standard", StringComparison.OrdinalIgnoreCase);
            if (!isStandard)
            {
                summary = "worldgen assets updated (active world type is not standard)";
                return true;
            }

            bool reloadDeposits = wgChanges.Any(c => IsJson(c.Loc, "worldgen/deposits/"));
            bool reloadPatches = wgChanges.Any(c => IsJson(c.Loc, "worldgen/blockpatches/"));
            bool reloadStructures = wgChanges.Any(c =>
                c.Loc.Path.Equals("worldgen/structures.json", StringComparison.OrdinalIgnoreCase) ||
                IsJson(c.Loc, "worldgen/schematics/"));
            bool reloadBlockLayers = wgChanges.Any(c =>
                c.Loc.Path.Equals("worldgen/blocklayers.json", StringComparison.OrdinalIgnoreCase));
            bool reloadRockStrata = wgChanges.Any(c =>
                c.Loc.Path.Equals("worldgen/rockstrata.json", StringComparison.OrdinalIgnoreCase));
            bool reloadLandforms = wgChanges.Any(c =>
                c.Loc.Path.Equals("worldgen/landforms.json", StringComparison.OrdinalIgnoreCase));

            if (!reloadDeposits && !reloadPatches && !reloadStructures &&
                !reloadBlockLayers && !reloadRockStrata && !reloadLandforms) return false;

            var genDeposits = reloadDeposits ? sapi.ModLoader.GetModSystem("Vintagestory.ServerMods.GenDeposits") : null;
            var genPatches = reloadPatches ? sapi.ModLoader.GetModSystem("Vintagestory.ServerMods.GenVegetationAndPatches") : null;
            var genStructures = reloadStructures ? sapi.ModLoader.GetModSystem("Vintagestory.ServerMods.GenStructures") : null;
            var genBlockLayers = reloadBlockLayers ? sapi.ModLoader.GetModSystem("Vintagestory.ServerMods.GenBlockLayers") : null;
            var genRockStrata = reloadRockStrata ? sapi.ModLoader.GetModSystem("Vintagestory.ServerMods.GenRockStrataNew") : null;
            var genTerra = reloadLandforms ? sapi.ModLoader.GetModSystem("Vintagestory.ServerMods.GenTerra") : null;

            var undoSteps = new List<Action>();
            var reloadedNames = new List<string>();
            AssetLocation activeLoc = wgChanges[0].Loc;

            try
            {
                WithWorldgenPaused(server, () =>
                {
                    if (genDeposits != null)
                    {
                        activeLoc = wgChanges.First(c => IsJson(c.Loc, "worldgen/deposits/")).Loc;
                        var t = genDeposits.GetType();
                        var depositsF = EngineAccess.Field(t, "Deposits");
                        var noiseF = EngineAccess.Field(t, "depositShapeDistortNoise");
                        var topF = EngineAccess.Field(t, "verticalDistortTop");
                        var botF = EngineAccess.Field(t, "verticalDistortBottom");
                        var multF = EngineAccess.Field(t, "chanceMultiplier");
                        var randF = EngineAccess.Field(t, "depositRand");
                        var handbookF = EngineAccess.Field(t, "addHandbookAttributes");
                        var reloadM = EngineAccess.Method(t, "reloadWorldGen");
                        if (reloadM != null)
                        {
                            var oldDeposits = depositsF?.GetValue(genDeposits);
                            var oldNoise = noiseF?.GetValue(genDeposits);
                            var oldTop = topF?.GetValue(genDeposits);
                            var oldBot = botF?.GetValue(genDeposits);
                            var oldMult = multF?.GetValue(genDeposits);
                            var oldRand = randF?.GetValue(genDeposits);
                            bool oldHandbook = handbookF != null && (bool)handbookF.GetValue(genDeposits);

                            undoSteps.Add(() =>
                            {
                                depositsF?.SetValue(genDeposits, oldDeposits);
                                noiseF?.SetValue(genDeposits, oldNoise);
                                topF?.SetValue(genDeposits, oldTop);
                                botF?.SetValue(genDeposits, oldBot);
                                multF?.SetValue(genDeposits, oldMult);
                                randF?.SetValue(genDeposits, oldRand);
                            });

                            handbookF?.SetValue(genDeposits, false);
                            try { reloadM.Invoke(genDeposits, null); }
                            finally { handbookF?.SetValue(genDeposits, oldHandbook); }
                            reloadedNames.Add("deposits");
                        }
                    }

                    if (genPatches != null)
                    {
                        activeLoc = wgChanges.First(c => IsJson(c.Loc, "worldgen/blockpatches/")).Loc;
                        var t = genPatches.GetType();
                        var bpcF = EngineAccess.Field(t, "bpc");
                        var rockF = EngineAccess.Field(t, "RockBlockIdsByType");
                        var rndF = EngineAccess.Field(t, "rnd");
                        var mapGensF = EngineAccess.Field(t, "blockPatchMapGens");
                        var treeSupplierF = EngineAccess.Field(t, "treeSupplier");
                        var initM = EngineAccess.Method(t, "initWorldGen");
                        if (initM != null)
                        {
                            var oldBpc = bpcF?.GetValue(genPatches);
                            var oldRock = rockF?.GetValue(genPatches);
                            var oldRnd = rndF?.GetValue(genPatches);
                            var mapGensDict = mapGensF?.GetValue(genPatches) as IDictionary;
                            var savedMapGens = new Dictionary<object, object>();
                            if (mapGensDict != null)
                                foreach (DictionaryEntry e in mapGensDict)
                                    savedMapGens[e.Key] = e.Value;

                            var treeSupplier = treeSupplierF?.GetValue(genPatches);
                            var treeGens = treeSupplier == null ? null : EngineAccess.Field(treeSupplier.GetType(), "treeGenerators")?.GetValue(treeSupplier);
                            var forestFloor = treeGens == null ? null : EngineAccess.Field(treeGens.GetType(), "forestFloorSystem")?.GetValue(treeGens);
                            var setPatchesM = forestFloor == null ? null : EngineAccess.Method(forestFloor.GetType(), "SetBlockPatches");

                            undoSteps.Add(() =>
                            {
                                bpcF?.SetValue(genPatches, oldBpc);
                                rockF?.SetValue(genPatches, oldRock);
                                rndF?.SetValue(genPatches, oldRnd);
                                if (mapGensDict != null)
                                {
                                    mapGensDict.Clear();
                                    foreach (var kv in savedMapGens) mapGensDict[kv.Key] = kv.Value;
                                }
                                if (oldBpc != null && setPatchesM != null)
                                    setPatchesM.Invoke(forestFloor, new[] { oldBpc });
                            });

                            initM.Invoke(genPatches, null);
                            reloadedNames.Add("blockpatches");
                        }
                    }

                    if (genStructures != null)
                    {
                        activeLoc = wgChanges.First(c =>
                            c.Loc.Path.Equals("worldgen/structures.json", StringComparison.OrdinalIgnoreCase) ||
                            IsJson(c.Loc, "worldgen/schematics/")).Loc;
                        var t = genStructures.GetType();
                        var scfgF = EngineAccess.Field(t, "scfg");
                        var shuffledF = EngineAccess.Field(t, "shuffledStructures");
                        var strucRandF = EngineAccess.Field(t, "strucRand");
                        var loadM = EngineAccess.Method(t, "LoadStructures");
                        if (loadM != null)
                        {
                            var oldScfg = scfgF?.GetValue(genStructures);
                            var oldShuffled = shuffledF?.GetValue(genStructures);
                            var oldStrucRand = strucRandF?.GetValue(genStructures);

                            undoSteps.Add(() =>
                            {
                                scfgF?.SetValue(genStructures, oldScfg);
                                shuffledF?.SetValue(genStructures, oldShuffled);
                                strucRandF?.SetValue(genStructures, oldStrucRand);
                            });

                            loadM.Invoke(genStructures, null);
                            reloadedNames.Add("structures");
                        }
                    }

                    if (genBlockLayers != null)
                    {
                        activeLoc = wgChanges.First(c => c.Loc.Path.Equals("worldgen/blocklayers.json", StringComparison.OrdinalIgnoreCase)).Loc;
                        var t = genBlockLayers.GetType();
                        var cfgF = EngineAccess.Field(t, "blockLayerConfig");
                        var idsF = EngineAccess.Field(t, "BlockLayersIds");
                        var grassDensF = EngineAccess.Field(t, "grassDensity");
                        var grassHtF = EngineAccess.Field(t, "grassHeight");
                        var dxF = EngineAccess.Field(t, "distort2dx");
                        var dzF = EngineAccess.Field(t, "distort2dz");
                        var initM = EngineAccess.Method(t, "InitWorldGen");
                        if (initM != null)
                        {
                            var oldCfg = cfgF?.GetValue(genBlockLayers);
                            var oldIds = (idsF?.GetValue(genBlockLayers) as IList)?.Cast<object>().ToList();
                            var oldGD = grassDensF?.GetValue(genBlockLayers);
                            var oldGH = grassHtF?.GetValue(genBlockLayers);
                            var oldDx = dxF?.GetValue(genBlockLayers);
                            var oldDz = dzF?.GetValue(genBlockLayers);
                            bool hadLayerCache = sapi.ObjectCache.TryGetValue("BlockLayerConfig", out var oldLayerCacheVal);
                            undoSteps.Add(() =>
                            {
                                cfgF?.SetValue(genBlockLayers, oldCfg);
                                if (hadLayerCache) sapi.ObjectCache["BlockLayerConfig"] = oldLayerCacheVal;
                                else sapi.ObjectCache.Remove("BlockLayerConfig");
                                if (idsF?.GetValue(genBlockLayers) is IList curIds && oldIds != null)
                                {
                                    curIds.Clear();
                                    foreach (var item in oldIds) curIds.Add(item);
                                }
                                grassDensF?.SetValue(genBlockLayers, oldGD);
                                grassHtF?.SetValue(genBlockLayers, oldGH);
                                dxF?.SetValue(genBlockLayers, oldDx);
                                dzF?.SetValue(genBlockLayers, oldDz);
                            });
                            initM.Invoke(genBlockLayers, null);
                            reloadedNames.Add("blocklayers");
                        }
                    }

                    if (genRockStrata != null)
                    {
                        activeLoc = wgChanges.First(c => c.Loc.Path.Equals("worldgen/rockstrata.json", StringComparison.OrdinalIgnoreCase)).Loc;
                        var t = genRockStrata.GetType();
                        var strataF = EngineAccess.Field(t, "strata");
                        var noisesF = EngineAccess.Field(t, "strataNoises");
                        var dxF = EngineAccess.Field(t, "distort2dx");
                        var dzF = EngineAccess.Field(t, "distort2dz");
                        var provMapF = EngineAccess.Field(t, "ProvinceMapByRegion");
                        var initM = EngineAccess.Method(t, "initWorldGen");
                        if (initM != null)
                        {
                            var oldStrata = strataF?.GetValue(genRockStrata);
                            var oldNoises = noisesF?.GetValue(genRockStrata);
                            var oldDx = dxF?.GetValue(genRockStrata);
                            var oldDz = dzF?.GetValue(genRockStrata);
                            var provMap = provMapF?.GetValue(genRockStrata) as IDictionary;
                            var savedProv = provMap == null ? null : provMap.Keys.Cast<object>().ToDictionary(k => k, k => provMap[k]);
                            undoSteps.Add(() =>
                            {
                                strataF?.SetValue(genRockStrata, oldStrata);
                                noisesF?.SetValue(genRockStrata, oldNoises);
                                dxF?.SetValue(genRockStrata, oldDx);
                                dzF?.SetValue(genRockStrata, oldDz);
                                if (provMap != null && savedProv != null)
                                {
                                    provMap.Clear();
                                    foreach (var kv in savedProv) provMap[kv.Key] = kv.Value;
                                }
                            });
                            provMap?.Clear();
                            initM.Invoke(genRockStrata, null);
                            reloadedNames.Add("rockstrata");
                        }
                    }

                    if (genTerra != null)
                    {
                        activeLoc = wgChanges.First(c => c.Loc.Path.Equals("worldgen/landforms.json", StringComparison.OrdinalIgnoreCase)).Loc;
                        var nlType = EngineAccess.TypeByName("Vintagestory.ServerMods.NoiseLandforms");
                        var nlField = nlType == null ? null : EngineAccess.Field(nlType, "landforms");
                        var nlLoadM = nlType == null ? null : EngineAccess.Method(nlType, "LoadLandforms", new[] { typeof(ICoreServerAPI) });
                        var gtType = genTerra.GetType();
                        var gtLandF = EngineAccess.Field(gtType, "landforms");
                        var gtThreshF = EngineAccess.Field(gtType, "terrainYThresholds");
                        var gtMapF = EngineAccess.Field(gtType, "LandformMapByRegion");
                        var gtTempF = EngineAccess.Field(gtType, "tempDataThreadLocal");
                        var gtNoiseF = EngineAccess.Field(gtType, "terrainNoise");
                        var gtDxF = EngineAccess.Field(gtType, "distort2dx");
                        var gtDzF = EngineAccess.Field(gtType, "distort2dz");
                        var gtGeoF = EngineAccess.Field(gtType, "geoUpheavalNoise");
                        var gtTaperF = EngineAccess.Field(gtType, "taperMap");
                        var gtColsF = EngineAccess.Field(gtType, "columnResults");
                        var gtSolidF = EngineAccess.Field(gtType, "layerFullySolid");
                        var gtEmptyF = EngineAccess.Field(gtType, "layerFullyEmpty");
                        var gtBorderF = EngineAccess.Field(gtType, "borderIndicesByCardinal");
                        var gtScaleF = EngineAccess.Field(gtType, "noiseScale");
                        var gtOctF = EngineAccess.Field(gtType, "terrainGenOctaves");
                        var gtRegSizeF = EngineAccess.Field(gtType, "regionMapSize");
                        var gtInitM = EngineAccess.Method(gtType, "initWorldGen");
                        if (nlLoadM != null && gtInitM != null)
                        {
                            var oldStatic = nlField?.GetValue(null);
                            var oldInst = gtLandF?.GetValue(genTerra);
                            var oldThresh = gtThreshF?.GetValue(genTerra);
                            var oldTemp = gtTempF?.GetValue(genTerra);
                            var oldNoise = gtNoiseF?.GetValue(genTerra);
                            var oldDx = gtDxF?.GetValue(genTerra);
                            var oldDz = gtDzF?.GetValue(genTerra);
                            var oldGeo = gtGeoF?.GetValue(genTerra);
                            var oldTaper = gtTaperF?.GetValue(genTerra);
                            var oldCols = gtColsF?.GetValue(genTerra);
                            var oldSolid = gtSolidF?.GetValue(genTerra);
                            var oldEmpty = gtEmptyF?.GetValue(genTerra);
                            var oldBorder = gtBorderF?.GetValue(genTerra);
                            var oldScale = gtScaleF?.GetValue(genTerra);
                            var oldOct = gtOctF?.GetValue(genTerra);
                            var oldRegSize = gtRegSizeF?.GetValue(genTerra);
                            var lfMap = gtMapF?.GetValue(genTerra) as IDictionary;
                            var savedLf = lfMap == null ? null : lfMap.Keys.Cast<object>().ToDictionary(k => k, k => lfMap[k]);
                            undoSteps.Add(() =>
                            {
                                nlField?.SetValue(null, oldStatic);
                                gtLandF?.SetValue(genTerra, oldInst);
                                gtThreshF?.SetValue(genTerra, oldThresh);
                                gtTempF?.SetValue(genTerra, oldTemp);
                                gtNoiseF?.SetValue(genTerra, oldNoise);
                                gtDxF?.SetValue(genTerra, oldDx);
                                gtDzF?.SetValue(genTerra, oldDz);
                                gtGeoF?.SetValue(genTerra, oldGeo);
                                gtTaperF?.SetValue(genTerra, oldTaper);
                                gtColsF?.SetValue(genTerra, oldCols);
                                gtSolidF?.SetValue(genTerra, oldSolid);
                                gtEmptyF?.SetValue(genTerra, oldEmpty);
                                gtBorderF?.SetValue(genTerra, oldBorder);
                                if (oldScale != null) gtScaleF?.SetValue(genTerra, oldScale);
                                if (oldOct != null) gtOctF?.SetValue(genTerra, oldOct);
                                if (oldRegSize != null) gtRegSizeF?.SetValue(genTerra, oldRegSize);
                                if (lfMap != null && savedLf != null)
                                {
                                    lfMap.Clear();
                                    foreach (var kv in savedLf) lfMap[kv.Key] = kv.Value;
                                }
                            });
                            lfMap?.Clear();
                            nlLoadM.Invoke(null, new object[] { sapi });
                            gtInitM.Invoke(genTerra, null);
                            reloadedNames.Add("landforms");
                        }
                    }
                });
            }
            catch (Exception e)
            {
                if (undoSteps.Count > 0)
                {
                    Quietly(() => WithWorldgenPaused(server, () =>
                    {
                        for (int i = undoSteps.Count - 1; i >= 0; i--) undoSteps[i]();
                    }));
                }
                throw new Failures.FileError(activeLoc?.ToString() ?? "worldgen", e.InnerException ?? e);
            }

            if (reloadedNames.Count == 0) return false;
            rollback = () => WithWorldgenPaused(server, () =>
            {
                for (int i = undoSteps.Count - 1; i >= 0; i--) undoSteps[i]();
            });
            summary = "worldgen reloaded (" + string.Join(", ", reloadedNames) + ")";
            return true;
        }
    }
}
