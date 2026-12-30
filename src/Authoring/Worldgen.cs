using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsLive.Checks;

namespace VsLive.Authoring
{
    internal static class WorldgenAuthoringService
    {
        public static AssetMediaInfo SummarizeWorldgen(string modDir, string normRel, string rawText)
        {
            try
            {
                var tok = JToken.Parse(CommentPreservingJson.StripUtf8Bom(rawText), AssetModel.RelaxedJson);
                long size = File.Exists(Path.Combine(modDir, normRel.Replace('/', Path.DirectorySeparatorChar)))
                    ? new FileInfo(Path.Combine(modDir, normRel.Replace('/', Path.DirectorySeparatorChar))).Length
                    : rawText.Length;

                var lower = normRel.Replace('\\', '/').ToLowerInvariant();
                if (lower.Contains("/worldgen/deposits/") && tok is JArray depArr)
                {
                    var codes = depArr.OfType<JObject>().Select(d => (string)AssetModel.GetIgnoreCase(d, "code") ?? "?").Take(4);
                    return new AssetMediaInfo("worldgen-deposit", normRel, size, ElementCount: depArr.Count,
                        Summary: $"Worldgen Deposit ({depArr.Count} variant(s)): {string.Join(", ", codes)}");
                }
                if (lower.Contains("/worldgen/blockpatches/") && tok is JArray bpArr)
                {
                    var first = bpArr.OfType<JObject>().FirstOrDefault();
                    var blk = (first != null ? (AssetModel.GetIgnoreCase(first, "blockCodes") as JArray)?.FirstOrDefault()?.ToString() : null) ?? "?";
                    return new AssetMediaInfo("worldgen-blockpatch", normRel, size, ElementCount: bpArr.Count,
                        Summary: $"Worldgen BlockPatch ({bpArr.Count} entry/entries) · first block: {blk}");
                }
                if (lower.EndsWith("/worldgen/structures.json") && tok is JObject stObj)
                {
                    var stArr = AssetModel.GetIgnoreCase(stObj, "structures") as JArray ?? new JArray();
                    var codes = stArr.OfType<JObject>().Select(s => (string)AssetModel.GetIgnoreCase(s, "code") ?? "?").Take(4);
                    return new AssetMediaInfo("worldgen-structures", normRel, size, ElementCount: stArr.Count,
                        Summary: $"Worldgen Structures ({stArr.Count} definition(s)): {string.Join(", ", codes)}");
                }
                if (lower.Contains("/worldgen/schematics/") && tok is JObject schObj)
                {
                    int sx = AssetModel.GetIgnoreCase(schObj, "SizeX")?.Value<int>() ?? 0;
                    int sy = AssetModel.GetIgnoreCase(schObj, "SizeY")?.Value<int>() ?? 0;
                    int sz = AssetModel.GetIgnoreCase(schObj, "SizeZ")?.Value<int>() ?? 0;
                    int placed = (AssetModel.GetIgnoreCase(schObj, "BlockIds") as JArray)?.Count ?? 0;
                    int palette = (AssetModel.GetIgnoreCase(schObj, "BlockCodes") as JObject)?.Count ?? 0;
                    return new AssetMediaInfo("worldgen-schematic", normRel, size, Width: sx, Height: sy, ElementCount: placed,
                        Summary: $"Worldgen Schematic · {sx}×{sy}×{sz} · {placed} block(s) across {palette} palette code(s)");
                }
                if (tok is JObject tObj)
                {
                    var count = (AssetModel.GetIgnoreCase(tObj, "variants") as JArray)?.Count
                             ?? (AssetModel.GetIgnoreCase(tObj, "blocklayers") as JArray)?.Count ?? 0;
                    return new AssetMediaInfo("worldgen-terrain", normRel, size, ElementCount: count,
                        Summary: $"Worldgen Terrain config · {count} entry/variant(s)");
                }
            }
            catch { }
            return null;
        }

        public static (string RelPath, string FullPath, string FullCode, List<string> Findings) CreateStructure(
            string modDir, string modId, string code, string blockCode, string displayName)
        {
            string schemRel = $"assets/{modId}/worldgen/schematics/{code}.json";
            var schemFull = AssetModel.SafeResolveInside(modDir, schemRel);
            if (File.Exists(schemFull))
                throw new InvalidOperationException($"Schematic already exists: {schemRel}");

            string markerBlock = string.IsNullOrWhiteSpace(blockCode) ? "game:cobblestone-granite" : blockCode.Trim();
            var schemObj = new JObject
            {
                ["GameVersion"] = "1.22.7",
                ["SizeX"] = 3,
                ["SizeY"] = 3,
                ["SizeZ"] = 3,
                ["BlockCodes"] = new JObject
                {
                    ["1"] = "game:cobblestone-granite",
                    ["2"] = markerBlock,
                },
                ["ItemCodes"] = new JObject(),
                ["Indices"] = new JArray(0, 1, 2, 1024, 1025, 1026, 2048, 2049, 2050, 1049601, 2098177),
                ["BlockIds"] = new JArray(1, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2),
                ["DecorIndices"] = new JArray(),
                ["DecorIds"] = new JArray(),
                ["BlockEntities"] = new JObject(),
                ["Entities"] = new JArray(),
                ["ReplaceMode"] = 2,
            };
            string structsRel = $"assets/{modId}/worldgen/structures.json";
            var structsFull = AssetModel.SafeResolveInside(modDir, structsRel);
            string fullStructureCode = $"{modId}-{code}";

            var stEntry = new JObject
            {
                ["code"] = fullStructureCode,
                ["group"] = $"{modId}-structures",
                ["minGroupDistance"] = 24,
                ["name"] = string.IsNullOrWhiteSpace(displayName) ? $"Custom structure {code}" : displayName,
                ["chance"] = 8.0,
                ["minTemp"] = -30,
                ["maxTemp"] = 40,
                ["minRain"] = 0.0,
                ["maxRain"] = 1.0,
                ["minForest"] = 0.0,
                ["maxForest"] = 1.0,
                ["placement"] = "surfaceruin",
                ["maxYDiff"] = 6,
                ["offsetY"] = 0,
                ["schematics"] = new JArray($"{modId}:{code}"),
            };

            string nextStructText;
            if (File.Exists(structsFull))
            {
                var raw = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(structsFull, Encoding.UTF8));
                var root = JToken.Parse(raw, AssetModel.RelaxedJson) as JObject
                    ?? throw new InvalidDataException("worldgen/structures.json must be a JSON object.");
                var arr = AssetModel.GetIgnoreCase(root, "structures") as JArray ?? new JArray();
                if (arr.OfType<JObject>().Any(s => string.Equals((string)AssetModel.GetIgnoreCase(s, "code"), fullStructureCode, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"Structure '{fullStructureCode}' already exists in {structsRel}.");
                arr.Add(stEntry);
                var updates = new List<KeyValuePair<string, JToken>> { new("structures", arr) };
                if (AssetModel.GetIgnoreCase(root, "rocktypeRemapGroups") == null)
                    updates.Add(new KeyValuePair<string, JToken>("rocktypeRemapGroups", new JObject()));
                if (AssetModel.GetIgnoreCase(root, "schematicYOffsets") == null)
                    updates.Add(new KeyValuePair<string, JToken>("schematicYOffsets", new JObject()));
                nextStructText = CommentPreservingJson.ApplyUpdates(raw, updates);
            }
            else
            {
                var root = new JObject
                {
                    ["rocktypeRemapGroups"] = new JObject(),
                    ["schematicYOffsets"] = new JObject(),
                    ["structures"] = new JArray(stEntry),
                };
                nextStructText = "// Created with ModWerks Quick Create (worldgen-structure)\n" +
                                 root.ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n";
            }

            Directory.CreateDirectory(Path.GetDirectoryName(schemFull));
            var schemJson = schemObj.ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n";
            AssetUndoHistory.WriteAtomic(schemFull, new UTF8Encoding(false).GetBytes(schemJson));
            Directory.CreateDirectory(Path.GetDirectoryName(structsFull));
            AssetUndoHistory.WriteAtomic(structsFull, new UTF8Encoding(false).GetBytes(nextStructText));

            var findings = ModDoctor.Check(modDir).Select(f => f.ToString()).ToList();
            return (AssetModel.ForwardRel(modDir, structsFull), structsFull, fullStructureCode, findings);
        }

        public static (string RelPath, string FullPath, string FullCode, List<string> Findings) CreateTerrainPatch(
            string modDir, string modId, string code, string targetKind, string blockCode)
        {
            string kind = (targetKind ?? "blocklayers").Trim().ToLowerInvariant();
            string useBlock = string.IsNullOrWhiteSpace(blockCode) ? "game:soil-medium-normal" : blockCode.Trim();
            JObject patchEntry = kind switch
            {
                "rockstrata" => new JObject
                {
                    ["op"] = "add",
                    ["path"] = "/variants/-",
                    ["file"] = "game:worldgen/rockstrata.json",
                    ["side"] = "Server",
                    ["value"] = new JObject
                    {
                        ["blockcode"] = useBlock == "game:soil-medium-normal" ? "game:rock-granite" : useBlock,
                        ["amplitudes"] = new JArray(2.0),
                        ["thresholds"] = new JArray(1.5),
                        ["frequencies"] = new JArray(0.05),
                        ["genDir"] = "TopDown",
                        ["rockGroup"] = "Sedimentary",
                    }
                },
                "landforms" => new JObject
                {
                    ["op"] = "replace",
                    ["path"] = "/variants/1/weight",
                    ["file"] = "game:worldgen/landforms.json",
                    ["side"] = "Server",
                    ["value"] = 4
                },
                "blocklayers" => new JObject
                {
                    ["op"] = "add",
                    ["path"] = "/blocklayers/0/blockCodeByMin/-",
                    ["file"] = "game:worldgen/blocklayers.json",
                    ["side"] = "Server",
                    ["value"] = new JObject
                    {
                        ["minTemp"] = -30,
                        ["minRain"] = 0.0,
                        ["minFertility"] = 0.99,
                        ["blockCode"] = useBlock,
                    }
                },
                _ => throw new ArgumentException($"Unsupported terrain patch target '{targetKind}'. Use blocklayers, rockstrata, or landforms.")
            };

            string relPath = $"assets/{modId}/patches/terrain-{code}.json";
            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            if (File.Exists(fullPath))
                throw new InvalidOperationException($"Terrain patch already exists: {relPath}");

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
            var content = "// Created with ModWerks Quick Create (worldgen-terrain)\n" +
                          new JArray(patchEntry).ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n";
            AssetUndoHistory.WriteAtomic(fullPath, new UTF8Encoding(false).GetBytes(content));

            var findings = ModDoctor.Check(modDir).Select(f => f.ToString()).ToList();
            return (AssetModel.ForwardRel(modDir, fullPath), fullPath, $"{modId}:terrain-{code}", findings);
        }
    }
}
