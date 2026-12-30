using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Server;
using SysJsonObject = System.Text.Json.Nodes.JsonObject;

namespace VsLive
{
    public static partial class AgentApi
    {
        // ------------------------------------------------------------ P09 worldgen, regen, settings & environment

        static object GetWorldGenInfo(ICoreServerAPI sapi, Dictionary<string, string> q)
        {
            var wm = sapi.WorldManager;
            var domainFilter = (q.GetValueOrDefault("domain") ?? "").Trim();
            var textFilter = (q.GetValueOrDefault("filter") ?? "").Trim();

            bool Matches(string domain, string text)
            {
                if (!string.IsNullOrEmpty(domainFilter) && !string.Equals(domain, domainFilter, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!string.IsNullOrEmpty(textFilter) &&
                    !(text?.Contains(textFilter, StringComparison.OrdinalIgnoreCase) ?? false) &&
                    !(domain?.Contains(textFilter, StringComparison.OrdinalIgnoreCase) ?? false))
                    return false;
                return true;
            }

            var depositsOut = new List<object>();
            var genDep = sapi.ModLoader.GetModSystem("Vintagestory.ServerMods.GenDeposits");
            if (genDep != null && EngineAccess.Field(genDep.GetType(), "Deposits")?.GetValue(genDep) is Array depArr)
            {
                foreach (var d in depArr)
                {
                    if (d == null) continue;
                    var dt = d.GetType();
                    string code = EngineAccess.Field(dt, "Code")?.GetValue(d) as string ?? "";
                    string fromFile = EngineAccess.Field(dt, "fromFile")?.GetValue(d) as string ?? "";
                    string dom = fromFile.Contains(':') ? fromFile.Split(':', 2)[0] : "game";
                    if (!Matches(dom, code + " " + fromFile)) continue;
                    string gen = EngineAccess.Field(dt, "Generator")?.GetValue(d) as string ?? "";
                    float tries = Convert.ToSingle(EngineAccess.Field(dt, "TriesPerChunk")?.GetValue(d) ?? 0f, CultureInfo.InvariantCulture);
                    bool withOreMap = EngineAccess.Field(dt, "WithOreMap")?.GetValue(d) is true;
                    depositsOut.Add(new { code, domain = dom, generator = gen, triesPerChunk = tries, withOreMap, fromFile });
                }
            }

            var patchesOut = new List<object>();
            var genPatches = sapi.ModLoader.GetModSystem("Vintagestory.ServerMods.GenVegetationAndPatches");
            var bpc = genPatches == null ? null : EngineAccess.Field(genPatches.GetType(), "bpc")?.GetValue(genPatches);
            if (bpc != null && EngineAccess.Field(bpc.GetType(), "Patches")?.GetValue(bpc) is Array patchArr)
            {
                foreach (var p in patchArr)
                {
                    if (p == null) continue;
                    var pt = p.GetType();
                    var blockCodes = (EngineAccess.Field(pt, "blockCodes")?.GetValue(p) as AssetLocation[])
                        ?.Where(x => x != null).Select(x => x.ToString()).ToArray() ?? Array.Empty<string>();
                    string dom = blockCodes.FirstOrDefault()?.Split(':', 2)[0] ?? "game";
                    string joined = string.Join(", ", blockCodes);
                    if (!Matches(dom, joined)) continue;
                    float chance = Convert.ToSingle(EngineAccess.Field(pt, "Chance")?.GetValue(p) ?? 0f, CultureInfo.InvariantCulture);
                    string placement = EngineAccess.Field(pt, "Placement")?.GetValue(p)?.ToString() ?? "";
                    patchesOut.Add(new { domain = dom, blockCodes, chance, placement });
                }
            }

            var structuresOut = new List<object>();
            var genStruc = sapi.ModLoader.GetModSystem("Vintagestory.ServerMods.GenStructures");
            var scfg = genStruc == null ? null : EngineAccess.Field(genStruc.GetType(), "scfg")?.GetValue(genStruc);
            if (scfg != null && EngineAccess.Field(scfg.GetType(), "Structures")?.GetValue(scfg) is Array stArr)
            {
                foreach (var s in stArr)
                {
                    if (s == null) continue;
                    var st = s.GetType();
                    string code = EngineAccess.Field(st, "Code")?.GetValue(s) as string ?? "";
                    string name = EngineAccess.Field(st, "Name")?.GetValue(s) as string ?? "";
                    string group = EngineAccess.Field(st, "Group")?.GetValue(s) as string ?? "";
                    var schems = (EngineAccess.Field(st, "Schematics")?.GetValue(s) as AssetLocation[])
                        ?.Where(x => x != null).Select(x => x.ToString()).ToArray() ?? Array.Empty<string>();
                    string dom = schems.FirstOrDefault()?.Split(':', 2)[0] ?? "game";
                    if (!Matches(dom, code + " " + name + " " + group)) continue;
                    float chance = Convert.ToSingle(EngineAccess.Field(st, "Chance")?.GetValue(s) ?? 0f, CultureInfo.InvariantCulture);
                    string placement = EngineAccess.Field(st, "Placement")?.GetValue(s)?.ToString() ?? "";
                    int minDist = Convert.ToInt32(EngineAccess.Field(st, "MinGroupDistance")?.GetValue(s) ?? 0, CultureInfo.InvariantCulture);
                    structuresOut.Add(new { code, name, group, domain = dom, chance, minGroupDistance = minDist, placement, schematics = schems });
                }
            }

            var landformsOut = new List<object>();
            var nlType = EngineAccess.TypeByName("Vintagestory.ServerMods.NoiseLandforms");
            var lfProp = nlType == null ? null : EngineAccess.Field(nlType, "landforms")?.GetValue(null);
            if (lfProp != null && EngineAccess.Field(lfProp.GetType(), "LandFormsByIndex")?.GetValue(lfProp) is Array lfArr)
            {
                foreach (var lf in lfArr)
                {
                    if (lf == null) continue;
                    var lt = lf.GetType();
                    var codeVal = EngineAccess.Property(lt, "Code")?.GetValue(lf)
                        ?? EngineAccess.Field(lt, "Code")?.GetValue(lf);
                    string code = codeVal?.ToString() ?? "";
                    string dom = (codeVal as AssetLocation)?.Domain ?? (code.Contains(':') ? code.Split(':', 2)[0] : "game");
                    if (!Matches(dom, code)) continue;
                    double weight = Convert.ToDouble(EngineAccess.Field(lt, "Weight")?.GetValue(lf) ?? 0d, CultureInfo.InvariantCulture);
                    string hexColor = EngineAccess.Field(lt, "HexColor")?.GetValue(lf) as string ?? "";
                    landformsOut.Add(new { code, domain = dom, weight, hexColor });
                }
            }

            var rockStrataOut = new List<object>();
            var genRock = sapi.ModLoader.GetModSystem("Vintagestory.ServerMods.GenRockStrataNew");
            var strata = genRock == null ? null : EngineAccess.Field(genRock.GetType(), "strata")?.GetValue(genRock);
            if (strata != null && EngineAccess.Field(strata.GetType(), "Variants")?.GetValue(strata) is Array rsArr)
            {
                foreach (var rs in rsArr)
                {
                    if (rs == null) continue;
                    var rst = rs.GetType();
                    var blockLoc = EngineAccess.Field(rst, "BlockCode")?.GetValue(rs) as AssetLocation
                        ?? EngineAccess.Property(rst, "BlockCode")?.GetValue(rs) as AssetLocation;
                    string bc = blockLoc?.ToString() ?? "";
                    if (!Matches(blockLoc?.Domain ?? "game", bc)) continue;
                    string rockGroup = (EngineAccess.Field(rst, "RockGroup")?.GetValue(rs)
                        ?? EngineAccess.Property(rst, "RockGroup")?.GetValue(rs))?.ToString() ?? "";
                    string genDir = (EngineAccess.Field(rst, "GenDir")?.GetValue(rs)
                        ?? EngineAccess.Property(rst, "GenDir")?.GetValue(rs))?.ToString() ?? "";
                    rockStrataOut.Add(new { blockCode = bc, rockGroup, genDir });
                }
            }

            int blockLayerCount = 0;
            var genLayers = sapi.ModLoader.GetModSystem("Vintagestory.ServerMods.GenBlockLayers");
            var blc = genLayers == null ? null : EngineAccess.Field(genLayers.GetType(), "blockLayerConfig")?.GetValue(genLayers);
            if (blc != null && EngineAccess.Field(blc.GetType(), "Blocklayers")?.GetValue(blc) is Array blArr)
                blockLayerCount = blArr.Length;

            int chunkSize = wm.ChunkSize;
            var sp = sapi.World.AllOnlinePlayers.FirstOrDefault();
            int? playerCx = sp?.Entity?.Pos != null ? (int)Math.Floor(sp.Entity.Pos.X / chunkSize) : null;
            int? playerCz = sp?.Entity?.Pos != null ? (int)Math.Floor(sp.Entity.Pos.Z / chunkSize) : null;

            return new
            {
                ok = true,
                worldName = wm.SaveGame?.WorldName,
                worldType = wm.SaveGame?.WorldType ?? "unknown",
                playStyle = wm.SaveGame?.PlayStyle,
                seed = wm.SaveGame?.Seed ?? 0,
                mapSizeX = wm.MapSizeX,
                mapSizeY = wm.MapSizeY,
                mapSizeZ = wm.MapSizeZ,
                chunkSize,
                regionSize = wm.RegionSize,
                playerChunk = playerCx.HasValue ? new { cx = playerCx.Value, cz = playerCz.Value } : null,
                queues = new
                {
                    generating = wm.CurrentGeneratingChunkCount,
                    deletions = wm.ChunkDeletionsInQueue,
                },
                loaded = new
                {
                    chunks = wm.AllLoadedChunks?.Count ?? 0,
                    mapChunks = wm.AllLoadedMapchunks?.Count ?? 0,
                    mapRegions = wm.AllLoadedMapRegions?.Count ?? 0,
                },
                counts = new
                {
                    deposits = depositsOut.Count,
                    blockPatches = patchesOut.Count,
                    structures = structuresOut.Count,
                    landforms = landformsOut.Count,
                    rockStrata = rockStrataOut.Count,
                    blockLayers = blockLayerCount,
                },
                deposits = depositsOut.Take(100).ToArray(),
                blockPatches = patchesOut.Take(100).ToArray(),
                structures = structuresOut.Take(100).ToArray(),
                landforms = landformsOut.Take(100).ToArray(),
                rockStrata = rockStrataOut.Take(100).ToArray(),
            };
        }

        static (int x1, int z1, int x2, int z2, int cx, int cz, int radius) ChunkBoxBounds(
            IWorldManagerAPI wm, IServerPlayer sp, int? optCx, int? optCz, int radius, int maxRadius)
        {
            int size = wm.ChunkSize;
            int maxCx = (wm.MapSizeX / size) - 1;
            int maxCz = (wm.MapSizeZ / size) - 1;
            int cx = optCx ?? (sp?.Entity?.Pos != null
                ? (int)Math.Floor(sp.Entity.Pos.X / size)
                : (wm.SaveGame?.DefaultSpawn?.x / size ?? maxCx / 2));
            int cz = optCz ?? (sp?.Entity?.Pos != null
                ? (int)Math.Floor(sp.Entity.Pos.Z / size)
                : (wm.SaveGame?.DefaultSpawn?.z / size ?? maxCz / 2));
            cx = Math.Clamp(cx, 0, maxCx);
            cz = Math.Clamp(cz, 0, maxCz);
            int r = Math.Clamp(radius, 0, maxRadius);
            return (Math.Clamp(cx - r, 0, maxCx), Math.Clamp(cz - r, 0, maxCz), Math.Clamp(cx + r, 0, maxCx), Math.Clamp(cz + r, 0, maxCz), cx, cz, r);
        }

        static List<string> ParseCodesArg(JsonNode node, string queryCommaSeparated = null)
        {
            var list = new List<string>();
            if (node is JsonArray arr)
            {
                foreach (var item in arr)
                    if (item is JsonValue jv && jv.TryGetValue(out string s) && !string.IsNullOrWhiteSpace(s))
                        list.Add(s.Trim());
            }
            else if (node is JsonValue jsv && jsv.TryGetValue(out string single) && !string.IsNullOrWhiteSpace(single))
            {
                foreach (var part in single.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    list.Add(part);
            }
            if (!string.IsNullOrWhiteSpace(queryCommaSeparated))
            {
                foreach (var part in queryCommaSeparated.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    list.Add(part);
            }
            return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        static object ScanWorldCore(ICoreServerAPI sapi, int? optCx, int? optCz, int radius, List<string> codes, string structureFilter)
        {
            var wm = sapi.WorldManager;
            var sp = sapi.World.AllOnlinePlayers.FirstOrDefault() as IServerPlayer;
            var (x1, z1, x2, z2, cx, cz, r) = ChunkBoxBounds(wm, sp, optCx, optCz, radius, 6);
            int size = wm.ChunkSize;
            int chunkMapY = wm.MapSizeY / size;
            int expected = (x2 - x1 + 1) * (z2 - z1 + 1);

            var resolvedBlocks = new Dictionary<int, (string Code, int Count, BlockPos SamplePos)>();
            var requestedResults = new List<(string Code, int BlockId)>();
            var missingCodes = new List<string>();
            foreach (var raw in codes)
            {
                var loc = AssetLocation.Create(raw, "game");
                var blk = sapi.World.GetBlock(loc);
                if (blk == null || blk.Id == 0)
                {
                    missingCodes.Add(loc.ToString());
                    continue;
                }
                requestedResults.Add((blk.Code.ToString(), blk.Id));
                resolvedBlocks.TryAdd(blk.Id, (blk.Code.ToString(), 0, null));
            }

            int loaded = 0;
            var seenRegions = new HashSet<IMapRegion>();
            var targetIds = resolvedBlocks.Keys.ToList();

            for (int x = x1; x <= x2; x++)
            {
                for (int z = z1; z <= z2; z++)
                {
                    var mc = wm.GetMapChunk(x, z);
                    var c0 = wm.GetChunk(x, 0, z);
                    if (mc == null || c0 == null) continue;
                    loaded++;
                    if (mc.MapRegion != null) seenRegions.Add(mc.MapRegion);
                    if (targetIds.Count == 0) continue;

                    for (int cy = 0; cy < chunkMapY; cy++)
                    {
                        var chunk = wm.GetChunk(x, cy, z);
                        if (chunk == null || chunk.Empty) continue;
                        chunk.Unpack_ReadOnly();
                        var data = chunk.Data;
                        if (data == null) continue;
                        bool anyHere = false;
                        foreach (int tid in targetIds)
                        {
                            if (data.ContainsBlock(tid)) { anyHere = true; break; }
                        }
                        if (!anyHere) continue;

                        for (int i = 0; i < size * size * size; i++)
                        {
                            int bid = data.GetBlockId(i, BlockLayersAccess.Default);
                            if (bid == 0 || !resolvedBlocks.TryGetValue(bid, out var cur)) continue;
                            var pos = cur.SamplePos ?? new BlockPos(
                                x * size + (i % size),
                                cy * size + (i / (size * size)),
                                z * size + ((i / size) % size));
                            resolvedBlocks[bid] = (cur.Code, cur.Count + 1, pos);
                        }
                    }
                }
            }

            int minBx = x1 * size, maxBx = (x2 + 1) * size - 1;
            int minBz = z1 * size, maxBz = (z2 + 1) * size - 1;
            var structures = new List<object>();
            foreach (var reg in seenRegions)
            {
                if (reg?.GeneratedStructures == null) continue;
                foreach (var gs in reg.GeneratedStructures)
                {
                    if (gs?.Location == null) continue;
                    if (gs.Location.X2 < minBx || gs.Location.X1 > maxBx || gs.Location.Z2 < minBz || gs.Location.Z1 > maxBz)
                        continue;
                    if (!string.IsNullOrEmpty(structureFilter) &&
                        !(gs.Code?.Contains(structureFilter, StringComparison.OrdinalIgnoreCase) ?? false) &&
                        !(gs.Group?.Contains(structureFilter, StringComparison.OrdinalIgnoreCase) ?? false))
                        continue;
                    structures.Add(new
                    {
                        code = gs.Code,
                        group = gs.Group,
                        x1 = gs.Location.X1,
                        y1 = gs.Location.Y1,
                        z1 = gs.Location.Z1,
                        x2 = gs.Location.X2,
                        y2 = gs.Location.Y2,
                        z2 = gs.Location.Z2,
                    });
                }
            }

            var blockRows = requestedResults.Select(rInfo =>
            {
                var entry = resolvedBlocks[rInfo.BlockId];
                return new
                {
                    code = entry.Code,
                    blockId = rInfo.BlockId,
                    count = entry.Count,
                    samplePos = entry.SamplePos == null ? null : new { x = entry.SamplePos.X, y = entry.SamplePos.Y, z = entry.SamplePos.Z },
                };
            }).ToArray();

            return new
            {
                ok = true,
                center = new { cx, cz },
                radius = r,
                bounds = new { x1, z1, x2, z2 },
                loaded,
                expected,
                blocks = blockRows,
                missingCodes,
                structureCount = structures.Count,
                structures = structures.Take(100).ToArray(),
            };
        }

        static async Task<object> RegenWorldChunks(JsonNode body)
        {
            int? optCx = IntOpt(body, "cx");
            int? optCz = IntOpt(body, "cz");
            int radius = Math.Clamp(Int(body, "radius", 1), 0, 4);
            bool wait = Bool(body, "wait", true);
            int timeoutMs = Math.Clamp(Int(body, "timeout_ms", 30_000), 2_000, 120_000);
            var scanCodes = ParseCodesArg(body?["scan_codes"] ?? body?["codes"]);
            string structureFilter = Str(body, "structure_filter") ?? Str(body, "structureFilter");

            var init = await GameAccess.OnServer(sapi =>
            {
                var wm = sapi.WorldManager;
                var sp = sapi.World.AllOnlinePlayers.FirstOrDefault() as IServerPlayer;
                var box = ChunkBoxBounds(wm, sp, optCx, optCz, radius, 4);
                int total = (box.x2 - box.x1 + 1) * (box.z2 - box.z1 + 1);
                for (int x = box.x1; x <= box.x2; x++)
                    for (int z = box.z1; z <= box.z2; z++)
                        wm.DeleteChunkColumn(x, z);
                return (box.x1, box.z1, box.x2, box.z2, box.cx, box.cz, box.radius, total, size: wm.ChunkSize, mapY: wm.MapSizeY);
            }, 15_000);

            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            var delCap = DateTime.UtcNow.AddMilliseconds(Math.Min(timeoutMs, 15_000));
            bool deletedAll = false;
            while (DateTime.UtcNow < delCap)
            {
                deletedAll = await GameAccess.OnServer(sapi =>
                {
                    var wm = sapi.WorldManager;
                    if (wm.ChunkDeletionsInQueue > 0) return false;
                    for (int x = init.x1; x <= init.x2; x++)
                        for (int z = init.z1; z <= init.z2; z++)
                            if (wm.GetMapChunk(x, z) != null)
                                return false;
                    return true;
                }, 5_000);
                if (deletedAll) break;
                await Task.Delay(50);
            }
            if (!deletedAll)
                throw new ApiError(504, "Timed out waiting for target chunk columns to finish unloading/deletion before regeneration.");

            await GameAccess.OnServer(sapi =>
            {
                sapi.WorldManager.LoadChunkColumnPriority(init.x1, init.z1, init.x2, init.z2, new ChunkLoadOptions
                {
                    KeepLoaded = true,
                });
                return true;
            }, 15_000);

            bool timedOut = false;
            if (wait)
            {
                while (true)
                {
                    bool ready = await GameAccess.OnServer(sapi =>
                    {
                        var wm = sapi.WorldManager;
                        int topCy = Math.Max(0, (wm.MapSizeY / wm.ChunkSize) - 1);
                        for (int x = init.x1; x <= init.x2; x++)
                        {
                            for (int z = init.z1; z <= init.z2; z++)
                            {
                                var mc = wm.GetMapChunk(x, z);
                                if (mc == null || mc.CurrentPass < EnumWorldGenPass.Done ||
                                    wm.GetChunk(x, 0, z) == null || wm.GetChunk(x, topCy, z) == null)
                                    return false;
                            }
                        }
                        return true;
                    }, 10_000);
                    if (ready) break;
                    if (DateTime.UtcNow >= deadline)
                    {
                        timedOut = true;
                        break;
                    }
                    await Task.Delay(100);
                }
            }

            var finalize = await GameAccess.OnServer(sapi =>
            {
                var wm = sapi.WorldManager;
                int chunkMapY = wm.MapSizeY / wm.ChunkSize;
                int loadedCols = 0;
                int sentChunks = 0;
                for (int x = init.x1; x <= init.x2; x++)
                {
                    for (int z = init.z1; z <= init.z2; z++)
                    {
                        if (wm.GetMapChunk(x, z) != null && wm.GetChunk(x, 0, z) != null)
                            loadedCols++;
                        wm.ResendMapChunk(x, z, false);
                        for (int cy = 0; cy < chunkMapY; cy++)
                        {
                            if (wm.GetChunk(x, cy, z) != null)
                            {
                                wm.BroadcastChunk(x, cy, z, false);
                                sentChunks++;
                            }
                        }
                    }
                }

                bool liftedPlayer = false;
                foreach (var player in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>())
                {
                    var pos = player?.Entity?.Pos;
                    if (pos == null) continue;
                    int pcx = (int)Math.Floor(pos.X / wm.ChunkSize);
                    int pcz = (int)Math.Floor(pos.Z / wm.ChunkSize);
                    if (pcx < init.x1 || pcx > init.x2 || pcz < init.z1 || pcz > init.z2) continue;
                    var mc = wm.GetMapChunk(pcx, pcz);
                    if (mc?.RainHeightMap == null) continue;
                    int lx = Math.Clamp((int)Math.Floor(pos.X) - pcx * wm.ChunkSize, 0, wm.ChunkSize - 1);
                    int lz = Math.Clamp((int)Math.Floor(pos.Z) - pcz * wm.ChunkSize, 0, wm.ChunkSize - 1);
                    int bx = (int)Math.Floor(pos.X);
                    int by = (int)Math.Floor(pos.Y);
                    int bz = (int)Math.Floor(pos.Z);
                    var feetBlk = sapi.World.BlockAccessor.GetBlock(new BlockPos(bx, by, bz));
                    var headBlk = sapi.World.BlockAccessor.GetBlock(new BlockPos(bx, by + 1, bz));
                    if ((feetBlk != null && feetBlk.Id != 0 && feetBlk.Replaceable < 6000) ||
                        (headBlk != null && headBlk.Id != 0 && headBlk.Replaceable < 6000))
                    {
                        int surfY = mc.RainHeightMap[lz * wm.ChunkSize + lx];
                        if (surfY > 0 && surfY + 1 < wm.MapSizeY - 2)
                        {
                            player.Entity.TeleportToDouble(pos.X, surfY + 1.15, pos.Z);
                            liftedPlayer = true;
                        }
                    }
                }

                object scan = scanCodes.Count > 0 || !string.IsNullOrEmpty(structureFilter)
                    ? ScanWorldCore(sapi, init.cx, init.cz, init.radius, scanCodes, structureFilter)
                    : null;

                return new
                {
                    ok = !timedOut,
                    timedOut,
                    center = new { cx = init.cx, cz = init.cz },
                    radius = init.radius,
                    bounds = new { x1 = init.x1, z1 = init.z1, x2 = init.x2, z2 = init.z2 },
                    columns = init.total,
                    loaded = loadedCols,
                    broadcastChunks = sentChunks,
                    liftedPlayer,
                    scan,
                };
            }, 20_000);

            return finalize;
        }

        static object ReadTypedConfigAttr(ITreeAttribute config, WorldConfigurationAttribute attr)
        {
            if (config == null || attr == null) return null;
            if (!config.HasAttribute(attr.Code)) return attr.TypedDefault;
            return attr.DataType switch
            {
                EnumDataType.Bool => config.GetBool(attr.Code),
                EnumDataType.IntInput or EnumDataType.IntRange => config.GetInt(attr.Code),
                EnumDataType.DoubleInput or EnumDataType.DoubleRange => config.GetDouble(attr.Code),
                _ => config.GetAsString(attr.Code, attr.Default),
            };
        }

        static object BuildWorldSettingsSnapshot(ICoreServerAPI sapi, string modFilter, string textFilter)
        {
            var cfg = sapi.World.Config;
            var sg = sapi.WorldManager.SaveGame;
            var attrsOut = new List<object>();

            foreach (var mc in sapi.ModLoader.Mods.OfType<ModContainer>().OrderBy(m => m.Info?.ModID ?? "", StringComparer.OrdinalIgnoreCase))
            {
                var modId = mc.Info?.ModID ?? "";
                if (!string.IsNullOrWhiteSpace(modFilter) && !string.Equals(modId, modFilter, StringComparison.OrdinalIgnoreCase))
                    continue;
                var list = mc.WorldConfig?.WorldConfigAttributes;
                if (list == null) continue;
                foreach (var attr in list)
                {
                    if (attr == null || string.IsNullOrWhiteSpace(attr.Code)) continue;
                    if (!string.IsNullOrWhiteSpace(textFilter) &&
                        !attr.Code.Contains(textFilter, StringComparison.OrdinalIgnoreCase) &&
                        !(attr.Category?.Contains(textFilter, StringComparison.OrdinalIgnoreCase) ?? false))
                        continue;

                    string[] optLabels = (attr.Values != null && attr.Names != null && attr.Names.Length == attr.Values.Length)
                        ? attr.Names.Select(n => Lang.Get("worldconfig-" + attr.Code + "-" + n)).ToArray()
                        : null;
                    attrsOut.Add(new
                    {
                        modId,
                        code = attr.Code,
                        category = attr.Category,
                        categoryLabel = string.IsNullOrEmpty(attr.Category) ? null : Lang.Get("worldconfig-category-" + attr.Category),
                        label = Lang.Get("worldattribute-" + attr.Code),
                        description = Lang.GetIfExists("worldattribute-" + attr.Code + "-desc"),
                        dataType = attr.DataType.ToString(),
                        currentValue = ReadTypedConfigAttr(cfg, attr),
                        defaultValue = attr.Default,
                        onCustomizeScreen = attr.OnCustomizeScreen,
                        onlyDuringWorldCreate = attr.OnlyDuringWorldCreate,
                        values = attr.Values,
                        names = attr.Names,
                        optionLabels = optLabels,
                    });
                }
            }

            return new
            {
                ok = true,
                worldName = sg?.WorldName,
                worldType = sg?.WorldType,
                playStyle = sg?.PlayStyle,
                seed = sg?.Seed ?? 0,
                attributeCount = attrsOut.Count,
                attributes = attrsOut,
            };
        }

        static void ApplyConfigAttributeValue(ITreeAttribute cfg, WorldConfigurationAttribute meta, string code, JsonNode rawVal)
        {
            if (cfg == null) return;
            if (rawVal == null) throw new ApiError(400, $"Value for world setting '{code}' cannot be null.");

            if (meta != null)
            {
                switch (meta.DataType)
                {
                    case EnumDataType.Bool:
                    {
                        bool b;
                        if (rawVal is JsonValue bv && bv.TryGetValue(out bool bb)) b = bb;
                        else if (!bool.TryParse(rawVal.ToString(), out b))
                            throw new ApiError(400, $"World setting '{code}' requires a boolean.");
                        cfg.SetBool(code, b);
                        return;
                    }
                    case EnumDataType.IntInput:
                    case EnumDataType.IntRange:
                    {
                        if (!int.TryParse(rawVal.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                            throw new ApiError(400, $"World setting '{code}' requires an integer.");
                        if (meta.Max > meta.Min && (iv < meta.Min || iv > meta.Max))
                            throw new ApiError(400, $"World setting '{code}' must be between {meta.Min} and {meta.Max}.");
                        cfg.SetInt(code, iv);
                        return;
                    }
                    case EnumDataType.DoubleInput:
                    case EnumDataType.DoubleRange:
                    {
                        if (!double.TryParse(rawVal.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) || !double.IsFinite(dv))
                            throw new ApiError(400, $"World setting '{code}' requires a finite number.");
                        if (meta.Max > meta.Min && (dv < meta.Min || dv > meta.Max))
                            throw new ApiError(400, $"World setting '{code}' must be between {meta.Min} and {meta.Max}.");
                        cfg.SetDouble(code, dv);
                        return;
                    }
                    case EnumDataType.DropDown:
                    case EnumDataType.StringRange:
                    {
                        string sv = rawVal is JsonValue sNode && sNode.TryGetValue(out string s) ? s : rawVal.ToString();
                        if (meta.Values is { Length: > 0 })
                        {
                            var match = meta.Values.FirstOrDefault(v => string.Equals(v, sv, StringComparison.OrdinalIgnoreCase));
                            if (match == null)
                                throw new ApiError(400, $"World setting '{code}' must be one of: {string.Join(", ", meta.Values)}.");
                            sv = match;
                        }
                        cfg.SetString(code, sv);
                        return;
                    }
                    default:
                    {
                        string sv = rawVal is JsonValue sNode && sNode.TryGetValue(out string s) ? s : rawVal.ToString();
                        cfg.SetString(code, sv);
                        return;
                    }
                }
            }

            if (rawVal is JsonValue jv)
            {
                if (jv.TryGetValue(out bool b)) cfg.SetBool(code, b);
                else if (jv.TryGetValue(out int i)) cfg.SetInt(code, i);
                else if (jv.TryGetValue(out double d) && double.IsFinite(d)) cfg.SetDouble(code, d);
                else if (jv.TryGetValue(out string s)) cfg.SetString(code, s);
                else cfg.SetString(code, jv.ToString());
            }
            else
            {
                cfg.SetString(code, rawVal.ToString());
            }
        }

        static async Task<object> SetWorldSettings(JsonNode body)
        {
            if (body is not SysJsonObject obj) throw new ApiError(400, "JSON object body expected.");
            var updates = new List<(string Code, JsonNode Value)>();
            if (obj["updates"] is SysJsonObject map)
            {
                foreach (var kv in map)
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                        updates.Add((kv.Key.Trim(), kv.Value));
            }
            else if (Str(obj, "code") is { Length: > 0 } singleCode)
            {
                updates.Add((singleCode.Trim(), obj["value"] ?? throw new ApiError(400, "value is required.")));
            }
            if (updates.Count == 0)
                throw new ApiError(400, "Provide 'code' + 'value' or 'updates'.");

            var updatedCodes = new List<string>();
            var metaByCode = new Dictionary<string, WorldConfigurationAttribute>(StringComparer.OrdinalIgnoreCase);

            var snapshot = await GameAccess.OnServer(sapi =>
            {
                foreach (var mc in sapi.ModLoader.Mods.OfType<ModContainer>())
                {
                    if (mc.WorldConfig?.WorldConfigAttributes == null) continue;
                    foreach (var a in mc.WorldConfig.WorldConfigAttributes)
                        if (a != null && !string.IsNullOrWhiteSpace(a.Code))
                            metaByCode[a.Code] = a;
                }

                var matchedUpdates = new List<(string ActualCode, WorldConfigurationAttribute Meta, JsonNode Value)>();
                foreach (var (rawCode, val) in updates)
                {
                    metaByCode.TryGetValue(rawCode, out var meta);
                    string actualCode = meta?.Code ?? rawCode;
                    ApplyConfigAttributeValue(sapi.World.Config, meta, actualCode, val);
                    matchedUpdates.Add((actualCode, meta, val));
                    updatedCodes.Add(actualCode);
                }

                return (Snapshot: BuildWorldSettingsSnapshot(sapi, null, null), Matched: matchedUpdates);
            }, 10_000);

            await GameAccess.OnClient(capi =>
            {
                if (capi?.World?.Config != null)
                {
                    foreach (var (actualCode, meta, val) in snapshot.Matched)
                        ApplyConfigAttributeValue(capi.World.Config, meta, actualCode, val);
                }
                return true;
            }, 5_000);

            return new
            {
                ok = true,
                updated = updatedCodes.ToArray(),
                settings = snapshot.Snapshot,
            };
        }

        static object BuildEnvironmentSnapshot(ICoreServerAPI sapi)
        {
            var cal = sapi.World.Calendar as GameCalendar;
            var sp = sapi.World.AllOnlinePlayers.FirstOrDefault() as IServerPlayer;
            var pos = sp?.Entity?.Pos?.AsBlockPos ?? sapi.World.DefaultSpawnPosition?.AsBlockPos ?? new BlockPos(0, 110, 0);
            var vec = sp?.Entity?.Pos?.XYZ ?? new Vec3d(pos.X, pos.Y, pos.Z);

            ClimateCondition climate = null;
            try { climate = sapi.World.BlockAccessor.GetClimateAt(pos, EnumGetClimateMode.NowValues); } catch { }

            var ws = sapi.ModLoader.GetModSystem("Vintagestory.GameContent.WeatherSystemServer");
            string[] weatherPatterns = Array.Empty<string>();
            string[] windPatterns = Array.Empty<string>();
            string[] weatherEvents = Array.Empty<string>();
            string activeWeather = null, activeWeatherName = null;
            string activeWind = null, activeWindName = null;
            float? activeWindStrength = null;
            string activeEvent = null, activeEventName = null;
            float? overridePrecip = null;
            bool autoChange = true;
            double precipLevel = 0;
            string precipType = null;

            if (ws != null)
            {
                var baseType = ws.GetType().BaseType ?? ws.GetType();
                weatherPatterns = (EngineAccess.Field(baseType, "WeatherConfigs")?.GetValue(ws) as Array)
                    ?.Cast<object>()
                    .Where(c => c != null)
                    .Select(c => EngineAccess.Field(c.GetType(), "Code")?.GetValue(c) as string)
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToArray() ?? Array.Empty<string>();
                windPatterns = (EngineAccess.Field(baseType, "WindConfigs")?.GetValue(ws) as Array)
                    ?.Cast<object>()
                    .Where(c => c != null)
                    .Select(c => EngineAccess.Field(c.GetType(), "Code")?.GetValue(c) as string)
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToArray() ?? Array.Empty<string>();
                weatherEvents = (EngineAccess.Field(baseType, "WeatherEventConfigs")?.GetValue(ws) as Array)
                    ?.Cast<object>()
                    .Where(c => c != null)
                    .Select(c => EngineAccess.Field(c.GetType(), "Code")?.GetValue(c) as string)
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToArray() ?? Array.Empty<string>();

                overridePrecip = EngineAccess.Property(ws.GetType(), "OverridePrecipitation")?.GetValue(ws) as float?;
                autoChange = EngineAccess.Field(baseType, "autoChangePatterns")?.GetValue(ws) is bool ac ? ac : true;

                var getPrecipState = EngineAccess.Method(baseType, "GetPrecipitationState", new[] { typeof(Vec3d) });
                if (getPrecipState?.Invoke(ws, new object[] { vec }) is { } pState)
                {
                    var pst = pState.GetType();
                    precipLevel = Convert.ToDouble(EngineAccess.Field(pst, "Level")?.GetValue(pState) ?? 0d, CultureInfo.InvariantCulture);
                    precipType = EngineAccess.Field(pst, "Type")?.GetValue(pState)?.ToString();
                }

                int regSize = Math.Max(1, sapi.WorldManager.RegionSize);
                int regX = (int)Math.Floor((double)pos.X / regSize);
                int regZ = (int)Math.Floor((double)pos.Z / regSize);
                var getSim = EngineAccess.Method(baseType, "getOrCreateWeatherSimForRegion", new[] { typeof(int), typeof(int) });
                if (getSim?.Invoke(ws, new object[] { regX, regZ }) is { } wsr)
                {
                    var rt = wsr.GetType();
                    if (EngineAccess.Field(rt, "NewWePattern")?.GetValue(wsr) is { } nwp)
                    {
                        var cfg = EngineAccess.Field(nwp.GetType(), "config")?.GetValue(nwp);
                        if (cfg != null)
                        {
                            activeWeather = EngineAccess.Field(cfg.GetType(), "Code")?.GetValue(cfg) as string;
                            activeWeatherName = EngineAccess.Field(cfg.GetType(), "Name")?.GetValue(cfg) as string;
                        }
                    }
                    if (EngineAccess.Field(rt, "CurWindPattern")?.GetValue(wsr) is { } cwp)
                    {
                        var cfg = EngineAccess.Field(cwp.GetType(), "config")?.GetValue(cwp);
                        if (cfg != null)
                        {
                            activeWind = EngineAccess.Field(cfg.GetType(), "Code")?.GetValue(cfg) as string;
                            activeWindName = EngineAccess.Field(cfg.GetType(), "Name")?.GetValue(cfg) as string;
                        }
                        if (EngineAccess.Field(cwp.GetType(), "Strength")?.GetValue(cwp) is float wsVal)
                            activeWindStrength = wsVal;
                    }
                    if (EngineAccess.Field(rt, "CurWeatherEvent")?.GetValue(wsr) is { } cwe)
                    {
                        var cfg = EngineAccess.Field(cwe.GetType(), "config")?.GetValue(cwe);
                        if (cfg != null)
                        {
                            activeEvent = EngineAccess.Field(cfg.GetType(), "Code")?.GetValue(cfg) as string;
                            activeEventName = EngineAccess.Field(cfg.GetType(), "Name")?.GetValue(cfg) as string;
                        }
                    }
                }
            }

            return new
            {
                ok = true,
                time = cal == null ? null : new
                {
                    hourOfDay = Math.Round(cal.HourOfDay, 3),
                    fullHourOfDay = cal.FullHourOfDay,
                    totalHours = Math.Round(cal.TotalHours, 3),
                    totalDays = Math.Round(cal.TotalDays, 3),
                    dayOfMonth = cal.DayOfMonth,
                    month = cal.Month,
                    monthName = cal.MonthName.ToString(),
                    monthsPerYear = cal.MonthsPerYear,
                    year = cal.Year,
                    yearRel = Math.Round(cal.YearRel, 4),
                    isPaused = !cal.IsRunning,
                    speedOfTime = Math.Round(cal.SpeedOfTime, 3),
                    calendarSpeedMul = Math.Round(cal.CalendarSpeedMul, 3),
                    timelapse = Math.Round(cal.Timelapse, 3),
                    prettyDate = cal.PrettyDate(),
                    dayLightStrength = Math.Round(cal.GetDayLightStrength(pos), 3),
                    moonPhase = cal.MoonPhase.ToString(),
                },
                season = cal == null ? null : new
                {
                    current = cal.GetSeason(pos).ToString(),
                    seasonRel = Math.Round(cal.GetSeasonRel(pos), 4),
                    seasonOverride = cal.SeasonOverride,
                    hemisphere = cal.GetHemisphere(pos).ToString(),
                },
                climate = climate == null ? null : new
                {
                    temperature = Math.Round(climate.Temperature, 2),
                    rainfall = Math.Round(climate.Rainfall, 3),
                    fertility = Math.Round(climate.Fertility, 3),
                    forestDensity = Math.Round(climate.ForestDensity, 3),
                },
                weather = new
                {
                    activePattern = activeWeather,
                    activePatternName = activeWeatherName,
                    activeWindPattern = activeWind,
                    activeWindName,
                    activeWindStrength,
                    activeEvent,
                    activeEventName,
                    overridePrecipitation = overridePrecip,
                    autoChangePatterns = autoChange,
                    precipitationLevel = Math.Round(precipLevel, 3),
                    precipitationType = precipType,
                    availableWeatherPatterns = weatherPatterns,
                    availableWindPatterns = windPatterns,
                    availableWeatherEvents = weatherEvents,
                },
            };
        }

        static async Task<object> SetWorldEnvironment(JsonNode body)
        {
            if (body is not SysJsonObject obj) throw new ApiError(400, "JSON object body expected.");

            float? targetHour = null;
            if ((Str(obj, "timePreset") ?? Str(obj, "time_preset")) is string presetRaw && !string.IsNullOrWhiteSpace(presetRaw))
            {
                targetHour = presetRaw.Trim().ToLowerInvariant() switch
                {
                    "dawn" or "sunrise" => 6f,
                    "morning" => 8f,
                    "noon" or "day" or "midday" => 12f,
                    "afternoon" => 15f,
                    "dusk" or "sunset" => 18.5f,
                    "night" => 22f,
                    "midnight" => 0f,
                    _ => throw new ApiError(400, $"Unknown timePreset '{presetRaw}'. Choose dawn, morning, noon, day, afternoon, dusk, night, or midnight.")
                };
            }
            if (Dbl(obj, "hour") is double hVal)
            {
                if (!double.IsFinite(hVal) || hVal < 0 || hVal > 24)
                    throw new ApiError(400, "hour must be between 0 and 24.");
                targetHour = (float)hVal;
            }

            double? addHours = Dbl(obj, "addHours") ?? Dbl(obj, "add_hours");
            double? addDays = Dbl(obj, "addDays") ?? Dbl(obj, "add_days");
            bool? paused = obj["paused"] is null ? null : Bool(obj, "paused", false);
            double? speedOfTime = Dbl(obj, "speedOfTime") ?? Dbl(obj, "speed_of_time");
            double? calendarSpeedMul = Dbl(obj, "calendarSpeedMul") ?? Dbl(obj, "calendar_speed_mul");
            double? timelapse = Dbl(obj, "timelapse");
            int? month = IntOpt(obj, "month");
            if (month.HasValue && (month.Value < 1 || month.Value > 12))
                throw new ApiError(400, "month must be between 1 and 12.");

            bool setSeasonOverride = false;
            float? seasonOverrideVal = null;
            if (obj.ContainsKey("seasonOverride") || obj.ContainsKey("season_override"))
            {
                var node = obj["seasonOverride"] ?? obj["season_override"];
                setSeasonOverride = true;
                if (node == null) seasonOverrideVal = null;
                else if (node is JsonValue jv && jv.TryGetValue(out double sv) && double.IsFinite(sv))
                    seasonOverrideVal = Math.Clamp((float)sv, 0f, 1f);
                else if (string.Equals(node.ToString().Trim(), "auto", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(node.ToString().Trim(), "clear", StringComparison.OrdinalIgnoreCase))
                    seasonOverrideVal = null;
                else
                    throw new ApiError(400, "seasonOverride must be a number in [0, 1] or null.");
            }
            if (Str(obj, "season") is string seasonRaw && !string.IsNullOrWhiteSpace(seasonRaw))
            {
                setSeasonOverride = true;
                seasonOverrideVal = seasonRaw.Trim().ToLowerInvariant() switch
                {
                    "winter" => 0.125f,
                    "spring" => 0.375f,
                    "summer" => 0.625f,
                    "fall" or "autumn" => 0.875f,
                    "auto" or "clear" or "none" => (float?)null,
                    _ => throw new ApiError(400, $"Unknown season '{seasonRaw}'. Choose spring, summer, fall, winter, or auto.")
                };
            }

            string weatherPattern = Str(obj, "weatherPattern") ?? Str(obj, "weather_pattern");
            string windPattern = Str(obj, "windPattern") ?? Str(obj, "wind_pattern");
            string weatherEvent = Str(obj, "weatherEvent") ?? Str(obj, "weather_event");
            bool? autoChangePatterns = (obj["autoChangePatterns"] ?? obj["auto_change_patterns"]) is null
                ? null
                : (bool?)Bool(obj, obj.ContainsKey("autoChangePatterns") ? "autoChangePatterns" : "auto_change_patterns", true);
            bool stopRain = Bool(obj, "stopRain", false) || Bool(obj, "stop_rain", false);

            bool setOverridePrecip = false;
            float? overridePrecipVal = null;
            if (obj.ContainsKey("overridePrecipitation") || obj.ContainsKey("override_precipitation"))
            {
                var pNode = obj["overridePrecipitation"] ?? obj["override_precipitation"];
                setOverridePrecip = true;
                if (pNode == null) overridePrecipVal = null;
                else if (pNode is JsonValue pv && pv.TryGetValue(out double dv) && double.IsFinite(dv))
                    overridePrecipVal = Math.Clamp((float)dv, 0f, 1f);
                else if (string.Equals(pNode.ToString().Trim(), "auto", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(pNode.ToString().Trim(), "clear", StringComparison.OrdinalIgnoreCase))
                    overridePrecipVal = null;
                else
                    throw new ApiError(400, "overridePrecipitation must be a number in [0, 1] or null.");
            }
            if (stopRain)
            {
                setOverridePrecip = true;
                overridePrecipVal = null;
            }

            var serverOutcome = await GameAccess.OnServer(sapi =>
            {
                var server = (ServerMain)GameAccess.ServerWorld;
                var cal = sapi.World.Calendar as GameCalendar;
                bool calendarChanged = false;

                if (cal != null)
                {
                    if (paused.HasValue)
                    {
                        if (paused.Value) cal.Stop();
                        else cal.Start();
                        calendarChanged = true;
                    }
                    if (speedOfTime.HasValue)
                    {
                        cal.SetTimeSpeedModifier("baseline", Math.Max(0f, (float)speedOfTime.Value));
                        calendarChanged = true;
                    }
                    if (calendarSpeedMul.HasValue)
                    {
                        cal.CalendarSpeedMul = Math.Max(0f, (float)calendarSpeedMul.Value);
                        calendarChanged = true;
                    }
                    if (timelapse.HasValue)
                    {
                        cal.Timelapse = (float)timelapse.Value;
                        calendarChanged = true;
                    }
                    if (targetHour.HasValue)
                    {
                        cal.SetDayTime(targetHour.Value);
                        calendarChanged = true;
                    }
                    if (addHours.HasValue && double.IsFinite(addHours.Value))
                    {
                        cal.Add((float)addHours.Value);
                        calendarChanged = true;
                    }
                    if (addDays.HasValue && double.IsFinite(addDays.Value))
                    {
                        cal.Add((float)(addDays.Value * cal.HoursPerDay));
                        calendarChanged = true;
                    }
                    if (month.HasValue)
                    {
                        cal.SetMonth(month.Value - 1);
                        calendarChanged = true;
                    }
                    if (setSeasonOverride)
                    {
                        cal.SetSeasonOverride(seasonOverrideVal);
                        calendarChanged = true;
                    }
                    if (calendarChanged)
                        server.BroadcastPacket(cal.ToPacket());
                }

                bool weatherChanged = false;
                var ws = sapi.ModLoader.GetModSystem("Vintagestory.GameContent.WeatherSystemServer");
                if (ws != null)
                {
                    var baseType = ws.GetType().BaseType ?? ws.GetType();
                    var sp = sapi.World.AllOnlinePlayers.FirstOrDefault() as IServerPlayer;
                    var pos = sp?.Entity?.Pos?.AsBlockPos ?? sapi.World.DefaultSpawnPosition?.AsBlockPos ?? new BlockPos(0, 110, 0);
                    int regSize = Math.Max(1, sapi.WorldManager.RegionSize);
                    int regX = (int)Math.Floor((double)pos.X / regSize);
                    int regZ = (int)Math.Floor((double)pos.Z / regSize);
                    var wsr = EngineAccess.Method(baseType, "getOrCreateWeatherSimForRegion", new[] { typeof(int), typeof(int) })
                        ?.Invoke(ws, new object[] { regX, regZ });

                    string ResolvePatternCode(string fieldName, string wanted, string kindLabel)
                    {
                        var arr = EngineAccess.Field(baseType, fieldName)?.GetValue(ws) as Array;
                        var candidates = arr?.Cast<object>()
                            .Where(c => c != null)
                            .Select(c => EngineAccess.Field(c.GetType(), "Code")?.GetValue(c) as string)
                            .Where(s => !string.IsNullOrEmpty(s))
                            .ToList() ?? new List<string>();
                        var hit = candidates.FirstOrDefault(c => string.Equals(c, wanted.Trim(), StringComparison.OrdinalIgnoreCase));
                        if (hit == null)
                            throw new ApiError(400, $"Unknown {kindLabel} '{wanted}'. Available: {string.Join(", ", candidates)}.");
                        return hit;
                    }

                    if (autoChangePatterns.HasValue)
                    {
                        EngineAccess.Field(baseType, "autoChangePatterns")?.SetValue(ws, autoChangePatterns.Value);
                        weatherChanged = true;
                    }
                    if (setOverridePrecip)
                    {
                        EngineAccess.Property(ws.GetType(), "OverridePrecipitation")?.SetValue(ws, overridePrecipVal);
                        weatherChanged = true;
                    }
                    if (stopRain && string.IsNullOrWhiteSpace(weatherPattern) && wsr != null)
                    {
                        var arr = EngineAccess.Field(baseType, "WeatherConfigs")?.GetValue(ws) as Array;
                        var candidates = arr?.Cast<object>()
                            .Where(c => c != null)
                            .Select(c => EngineAccess.Field(c.GetType(), "Code")?.GetValue(c) as string)
                            .Where(s => !string.IsNullOrEmpty(s))
                            .ToList() ?? new List<string>();
                        var clearCode = candidates.FirstOrDefault(c => string.Equals(c, "clearsky", StringComparison.OrdinalIgnoreCase))
                            ?? candidates.FirstOrDefault(c => string.Equals(c, "clear", StringComparison.OrdinalIgnoreCase))
                            ?? candidates.FirstOrDefault(c => c.Contains("clear", StringComparison.OrdinalIgnoreCase));
                        if (clearCode != null)
                        {
                            EngineAccess.Method(wsr.GetType(), "SetWeatherPattern")?.Invoke(wsr, new object[] { clearCode, true });
                            weatherChanged = true;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(weatherPattern))
                    {
                        if (wsr == null) throw new ApiError(409, "No WeatherSimulationRegion available at current position.");
                        string code = ResolvePatternCode("WeatherConfigs", weatherPattern, "weather pattern");
                        EngineAccess.Method(wsr.GetType(), "SetWeatherPattern")?.Invoke(wsr, new object[] { code, true });
                        weatherChanged = true;
                    }
                    if (!string.IsNullOrWhiteSpace(windPattern))
                    {
                        if (wsr == null) throw new ApiError(409, "No WeatherSimulationRegion available at current position.");
                        string code = ResolvePatternCode("WindConfigs", windPattern, "wind pattern");
                        EngineAccess.Method(wsr.GetType(), "SetWindPattern")?.Invoke(wsr, new object[] { code, true });
                        weatherChanged = true;
                    }
                    if (!string.IsNullOrWhiteSpace(weatherEvent))
                    {
                        if (wsr == null) throw new ApiError(409, "No WeatherSimulationRegion available at current position.");
                        string code = ResolvePatternCode("WeatherEventConfigs", weatherEvent, "weather event");
                        EngineAccess.Method(wsr.GetType(), "SetWeatherEvent")?.Invoke(wsr, new object[] { code, true });
                        weatherChanged = true;
                    }
                    if (weatherChanged)
                    {
                        if (wsr != null)
                        {
                            EngineAccess.Method(wsr.GetType(), "UpdateWeatherData")?.Invoke(wsr, null);
                            EngineAccess.Method(wsr.GetType(), "sendState")?.Invoke(wsr, new object[] { true });
                        }
                        EngineAccess.Method(ws.GetType(), "broadCastConfigUpdate")?.Invoke(ws, null);
                    }
                }

                return (CalendarChanged: calendarChanged, SetSeasonOverride: setSeasonOverride, SeasonVal: seasonOverrideVal, Snapshot: BuildEnvironmentSnapshot(sapi));
            }, 15_000);

            if (serverOutcome.CalendarChanged && serverOutcome.SetSeasonOverride)
            {
                await GameAccess.OnClient(capi =>
                {
                    capi?.World?.Calendar?.SetSeasonOverride(serverOutcome.SeasonVal);
                    return true;
                }, 5_000);
            }

            return serverOutcome.Snapshot;
        }
    }
}
