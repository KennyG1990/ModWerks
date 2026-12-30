using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsLive.Checks;
using SysJsonObject = System.Text.Json.Nodes.JsonObject;
using SysJsonArray = System.Text.Json.Nodes.JsonArray;
using SysJsonNode = System.Text.Json.Nodes.JsonNode;

namespace VsLive.Authoring
{
    internal static class AssetModel
    {
        public static readonly JsonLoadSettings RelaxedJson = new()
        {
            CommentHandling = CommentHandling.Ignore,
            DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Replace
        };

        static readonly Regex ModIdRegex = new(@"^[a-z][a-z0-9]{1,31}$", RegexOptions.CultureInvariant);
        static readonly Regex FolderRegex = new(@"^[A-Za-z][A-Za-z0-9_-]{0,47}$", RegexOptions.CultureInvariant);
        static readonly Regex CodeRegex = new(@"^[a-z][a-z0-9-]{0,47}$", RegexOptions.CultureInvariant);
        static readonly Regex SemVerRegex = new(@"^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant);

        public static string SafeResolveInside(string rootDir, string relPath)
        {
            if (string.IsNullOrWhiteSpace(rootDir))
                throw new ArgumentException("Open or select a mod folder first.");
            if (string.IsNullOrWhiteSpace(relPath))
                throw new ArgumentException("Asset path is required.");
            var cleanRel = relPath.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(cleanRel))
                throw new ArgumentException($"Asset path must be relative to the mod folder: '{relPath}'.");
            foreach (var part in cleanRel.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                if (part is "." or "..")
                    throw new ArgumentException($"Path traversal is not allowed: '{relPath}'.");

            var rootFull = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var targetFull = Path.GetFullPath(Path.Combine(rootFull, cleanRel));
            if (!targetFull.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(targetFull, rootFull, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Asset path escapes mod root: '{relPath}'.");

            // Reject existing symlinks/junctions anywhere from root down to target.
            var cursor = targetFull;
            while (cursor.Length >= rootFull.Length)
            {
                if (File.Exists(cursor) || Directory.Exists(cursor))
                {
                    var attrs = File.GetAttributes(cursor);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        throw new ArgumentException($"Refusing reparse point inside mod path: '{relPath}'.");
                }
                var parent = Path.GetDirectoryName(cursor);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase)) break;
                cursor = parent;
            }
            return targetFull;
        }

        public static string ForwardRel(string rootDir, string fullPath) =>
            Path.GetRelativePath(Path.GetFullPath(rootDir), Path.GetFullPath(fullPath)).Replace('\\', '/');

        public static ModProjectInfo ReadProjectInfo(string modDir)
        {
            if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
                return null;
            var infoPath = Path.Combine(modDir, "modinfo.json");
            if (!File.Exists(infoPath))
                return null;
            var root = JObject.Parse(File.ReadAllText(infoPath, Encoding.UTF8), RelaxedJson);
            var modId = ((string)GetIgnoreCase(root, "modid") ?? Path.GetFileName(modDir)).Trim().ToLowerInvariant();
            return new ModProjectInfo(
                Path.GetFullPath(modDir),
                modId,
                (string)GetIgnoreCase(root, "name") ?? Path.GetFileName(modDir),
                (string)GetIgnoreCase(root, "version") ?? "0.0.1",
                ((string)GetIgnoreCase(root, "type") ?? "code").ToLowerInvariant(),
                (string)GetIgnoreCase(root, "side") ?? "Universal",
                (string)GetIgnoreCase(root, "description") ?? "");
        }

        static readonly HashSet<string> ListedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".json", ".png", ".ogg", ".obj", ".gltf", ".glb", ".vsh", ".fsh", ".gsh", ".glsl", ".cs"
        };

        public static bool IsSupportedAssetPath(string path) =>
            !string.IsNullOrEmpty(path) && ListedExtensions.Contains(Path.GetExtension(path));

        public static string ClassifyAsset(string relPath)
        {
            var norm = relPath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
            if (norm == "modinfo.json") return "modinfo";
            if (norm == "worldconfig.json") return "worldconfig";
            if (norm.EndsWith(".cs")) return "code";
            if (norm.Contains("/blocktypes/")) return "block";
            if (norm.Contains("/itemtypes/")) return "item";
            if (norm.Contains("/recipes/")) return "recipe";
            if (norm.Contains("/entities/")) return "creature";
            if (norm.Contains("/patches/")) return "patch";
            if (norm.Contains("/config/characterclasses.json") || norm.Contains("/config/characterclasses/")) return "characterclass";
            if (norm.Contains("/config/traits.json") || norm.Contains("/config/traits/")) return "trait";
            if (norm.Contains("/config/handbook/")) return "handbook";
            if (norm.Contains("/worldgen/")) return "worldgen";
            if (norm.Contains("/lang/")) return "lang";
            if (norm.Contains("/shaders/") || norm.EndsWith(".vsh") || norm.EndsWith(".fsh") || norm.EndsWith(".glsl")) return "shader";
            if (norm.Contains("/shapes/") || norm.EndsWith(".gltf") || norm.EndsWith(".glb") || norm.EndsWith(".obj")) return "shape";
            if (norm == "modicon.png" || norm.EndsWith(".png") || norm.Contains("/textures/")) return "texture";
            if (norm.EndsWith(".ogg") || norm.Contains("/sounds/")) return "sound";
            return "json";
        }

        public static List<AssetListEntry> ListModAssets(string modDir)
        {
            var list = new List<AssetListEntry>();
            if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
                return list;
            foreach (var file in Directory.GetFiles(modDir, "*", SearchOption.AllDirectories))
            {
                if (!ListedExtensions.Contains(Path.GetExtension(file)))
                    continue;
                var rel = ForwardRel(modDir, file);
                var segments = rel.Split('/');
                if (segments.Any(s => s.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                                      s.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                                      s.StartsWith('.')))
                    continue;
                list.Add(new AssetListEntry(rel, ClassifyAsset(rel), Path.GetFileNameWithoutExtension(file)));
            }
            return list.OrderBy(a => a.Path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static InspectedAsset InspectAsset(string modDir, string relPath, AssetUndoHistory history, EngineSchemaSnapshot schema = null, string gameDir = null)
        {
            var info = ReadProjectInfo(modDir) ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");
            var fullPath = SafeResolveInside(modDir, relPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Asset not found: {relPath}", fullPath);
            var normRel = ForwardRel(modDir, fullPath);
            var kind = ClassifyAsset(normRel);
            var ext = Path.GetExtension(fullPath).ToLowerInvariant();
            var (undoCount, redoCount) = history.Counts(fullPath);
            var findings = ModDoctor.Check(modDir).Select(f => f.ToString()).ToList();

            if (ext == ".png")
            {
                var bytes = File.ReadAllBytes(fullPath);
                var (w, h) = ReadPngDimensions(bytes);
                var assetRef = ComputeAssetRef(normRel, info.ModId, "textures");
                var media = new AssetMediaInfo("png", assetRef, bytes.Length, Width: w, Height: h,
                    Summary: $"PNG texture · {w}×{h} px · {FormatSize(bytes.Length)}");
                return new InspectedAsset(normRel, fullPath, kind, info.ModId, "", Array.Empty<AssetField>(), findings,
                    undoCount > 0, redoCount > 0, undoCount, redoCount, Media: media);
            }
            if (ext == ".ogg")
            {
                var bytes = File.ReadAllBytes(fullPath);
                var (sr, ch) = ReadOggInfo(bytes);
                var assetRef = ComputeAssetRef(normRel, info.ModId, "sounds");
                var chText = ch == 1 ? "Mono" : ch == 2 ? "Stereo" : ch.HasValue ? $"{ch} ch" : "audio";
                var srText = sr.HasValue ? $"{sr} Hz" : "unknown rate";
                var media = new AssetMediaInfo("ogg", assetRef, bytes.Length, SampleRate: sr, Channels: ch,
                    Summary: $"Ogg Vorbis audio · {srText} · {chText} · {FormatSize(bytes.Length)}");
                return new InspectedAsset(normRel, fullPath, kind, info.ModId, "", Array.Empty<AssetField>(), findings,
                    undoCount > 0, redoCount > 0, undoCount, redoCount, Media: media);
            }
            if (ext is ".obj" or ".gltf" or ".glb")
            {
                var bytes = File.ReadAllBytes(fullPath);
                var fmt = ext.TrimStart('.');
                var assetRef = ComputeAssetRef(normRel, info.ModId, "shapes");
                var rawMediaText = ext == ".glb" ? "" : Encoding.UTF8.GetString(bytes);
                var media = new AssetMediaInfo(fmt, assetRef, bytes.Length,
                    Summary: $"{fmt.ToUpperInvariant()} 3D shape · {FormatSize(bytes.Length)}");
                return new InspectedAsset(normRel, fullPath, kind, info.ModId, rawMediaText, Array.Empty<AssetField>(), findings,
                    undoCount > 0, redoCount > 0, undoCount, redoCount, Media: media);
            }
            if (kind == "shader")
            {
                var rawShaderText = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(fullPath, Encoding.UTF8));
                int linesCount = string.IsNullOrEmpty(rawShaderText) ? 0 : rawShaderText.Split('\n').Length;
                var assetRef = ComputeAssetRef(normRel, info.ModId, "shaders");
                var media = new AssetMediaInfo("glsl", assetRef, new FileInfo(fullPath).Length,
                    Summary: $"GLSL shader · {linesCount} lines · {FormatSize(new FileInfo(fullPath).Length)}");
                return new InspectedAsset(normRel, fullPath, kind, info.ModId, rawShaderText, Array.Empty<AssetField>(), findings,
                    undoCount > 0, redoCount > 0, undoCount, redoCount, Media: media);
            }
            if (kind == "code" || ext == ".cs")
            {
                var rawCode = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(fullPath, Encoding.UTF8));
                int linesCount = string.IsNullOrEmpty(rawCode) ? 0 : rawCode.Split('\n').Length;
                var cs = CodeTemplateService.SummarizeCSharp(rawCode);
                var typeList = cs.DeclaredTypes.Length > 0 ? string.Join(", ", cs.DeclaredTypes.Take(4)) : Path.GetFileNameWithoutExtension(fullPath);
                var modSysNote = cs.ModSystems.Length > 0 ? $" · ModSystem: {string.Join(", ", cs.ModSystems)}" : "";
                var media = new AssetMediaInfo("csharp", cs.Namespace, new FileInfo(fullPath).Length,
                    Summary: $"C# source ({typeList}{modSysNote}) · {linesCount} lines · {FormatSize(new FileInfo(fullPath).Length)}");
                return new InspectedAsset(normRel, fullPath, "code", info.ModId, rawCode, Array.Empty<AssetField>(), findings,
                    undoCount > 0, redoCount > 0, undoCount, redoCount, Media: media);
            }

            var rawText = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(fullPath, Encoding.UTF8));
            var parsed = JToken.Parse(rawText, RelaxedJson);
            var fields = BuildFields(modDir, info.ModId, kind, normRel, parsed, schema);
            if (parsed is JObject whole && EngineFields.For(gameDir) is { } engine)
                fields = engine.Complete(kind, whole, fields);
            AssetMediaInfo jsonMedia = null;
            if (kind == "shape" && parsed is JObject shapeObj)
            {
                int elemCount = (GetIgnoreCase(shapeObj, "elements") as JArray)?.Count ?? 0;
                int animCount = (GetIgnoreCase(shapeObj, "animations") as JArray)?.Count ?? 0;
                int? tw = GetIgnoreCase(shapeObj, "textureWidth")?.Value<int?>();
                int? th = GetIgnoreCase(shapeObj, "textureHeight")?.Value<int?>();
                var dimSuffix = tw.HasValue && th.HasValue ? $" · {tw}×{th}" : "";
                jsonMedia = new AssetMediaInfo(
                    "shape-json",
                    ComputeAssetRef(normRel, info.ModId, "shapes"),
                    new FileInfo(fullPath).Length,
                    Width: tw,
                    Height: th,
                    ElementCount: elemCount,
                    AnimationCount: animCount,
                    Summary: $"VS JSON shape · {elemCount} elements · {animCount} animations{dimSuffix}");
            }
            else if (kind == "worldgen")
            {
                jsonMedia = WorldgenAuthoringService.SummarizeWorldgen(modDir, normRel, rawText);
            }
            string previewCode = null;
            VariantExpansion variants = null;
            if (kind is "block" or "item" or "creature" && parsed is JObject previewObj)
            {
                variants = VariantModel.ExpandVariants(previewObj, info.ModId, modDir, gameDir);
                previewCode = variants.SampleCodes.FirstOrDefault() ?? ResolvePreviewCode(info.ModId, normRel, previewObj);
            }

            return new InspectedAsset(normRel, fullPath, kind, info.ModId, rawText, fields.ToArray(), findings,
                undoCount > 0, redoCount > 0, undoCount, redoCount, Media: jsonMedia, PreviewCode: previewCode, Variants: variants);
        }

        internal static string ComputeAssetRef(string normRel, string modId, string category)
        {
            var norm = normRel.Replace('\\', '/').TrimStart('/');
            if (string.Equals(norm, "modicon.png", StringComparison.OrdinalIgnoreCase))
                return "modicon.png";
            var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 4 && string.Equals(parts[0], "assets", StringComparison.OrdinalIgnoreCase)
                && string.Equals(parts[2], category, StringComparison.OrdinalIgnoreCase))
            {
                var sub = string.Join('/', parts.Skip(3));
                int dot = sub.LastIndexOf('.');
                int slash = sub.LastIndexOf('/');
                if (dot > slash && dot > 0) sub = sub[..dot];
                return $"{parts[1]}:{sub}";
            }
            return norm;
        }

        internal static (int Width, int Height) ReadPngDimensions(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 24
                || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47
                || bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A
                || bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
                throw new ArgumentException("File is not a valid PNG image.");
            int w = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            int h = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
            if (w <= 0 || h <= 0 || w > 16384 || h > 16384)
                throw new ArgumentException($"Invalid PNG image dimensions ({w}x{h}).");
            return (w, h);
        }

        internal static (int? SampleRate, int? Channels) ReadOggInfo(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 28
                || bytes[0] != (byte)'O' || bytes[1] != (byte)'g' || bytes[2] != (byte)'g' || bytes[3] != (byte)'S')
                throw new ArgumentException("File is not a valid Ogg Vorbis audio file.");
            int limit = Math.Min(bytes.Length, 8192) - 16;
            for (int i = 0; i <= limit; i++)
            {
                if (bytes[i] == (byte)'O' && bytes[i + 1] == (byte)'p' && bytes[i + 2] == (byte)'u' && bytes[i + 3] == (byte)'s'
                    && bytes[i + 4] == (byte)'H' && bytes[i + 5] == (byte)'e' && bytes[i + 6] == (byte)'a' && bytes[i + 7] == (byte)'d')
                    throw new ArgumentException("Ogg Opus audio is not supported by Vintage Story; convert to Ogg Vorbis.");

                if (bytes[i] == 0x01 && bytes[i + 1] == (byte)'v' && bytes[i + 2] == (byte)'o' && bytes[i + 3] == (byte)'r'
                    && bytes[i + 4] == (byte)'b' && bytes[i + 5] == (byte)'i' && bytes[i + 6] == (byte)'s')
                {
                    if (i + 29 >= bytes.Length)
                        throw new ArgumentException("Malformed Ogg Vorbis identification header.");
                    uint version = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i + 7, 4));
                    int ch = bytes[i + 11];
                    int sr = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i + 12, 4));
                    if (version != 0 || ch is < 1 or > 2 || sr <= 0 || (bytes[i + 29] & 1) == 0)
                        throw new ArgumentException("Unsupported Ogg Vorbis stream parameters.");
                    return (sr, ch);
                }
            }
            throw new ArgumentException("File is not a valid Ogg Vorbis audio file (missing Vorbis header).");
        }

        static string FormatSize(long bytes) =>
            bytes < 1024 ? $"{bytes} B" : $"{bytes / 1024.0:0.0} KB";

        static string ResolvePreviewCode(string modId, string relPath, JObject obj)
        {
            var code = (string)GetIgnoreCase(obj, "code") ?? Path.GetFileNameWithoutExtension(relPath);
            if (string.IsNullOrWhiteSpace(code)) return null;
            var sb = new StringBuilder(code);
            if (GetIgnoreCase(obj, "variantgroups") is JArray vg)
            {
                foreach (var group in vg.OfType<JObject>())
                {
                    if (GetIgnoreCase(group, "states") is JArray states && states.Count > 0)
                    {
                        var first = (string)states[0];
                        if (!string.IsNullOrWhiteSpace(first))
                            sb.Append('-').Append(first);
                    }
                }
            }
            return code.Contains(':') ? sb.ToString() : $"{modId}:{sb}";
        }

        public static InspectedAsset ApplyEditsFromRequest(
            string modDir,
            string relPath,
            SysJsonObject updatesNode,
            string rawText,
            string displayNameEn,
            string displayNameFr,
            AssetUndoHistory history,
            EngineSchemaSnapshot schema = null,
            string gameDir = null)
        {
            var info = ReadProjectInfo(modDir) ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");
            var fullPath = SafeResolveInside(modDir, relPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Asset not found: {relPath}", fullPath);

            var normRel = ForwardRel(modDir, fullPath);
            if (!normRel.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Only JSON assets can be edited; '{normRel}' is read-only media.");
            var kind = ClassifyAsset(normRel);
            var oldBytes = File.ReadAllBytes(fullPath);
            var oldText = CommentPreservingJson.StripUtf8Bom(Encoding.UTF8.GetString(oldBytes));
            string codeForLang = null;
            try
            {
                var cur = JToken.Parse(oldText, RelaxedJson);
                codeForLang = cur is JObject jo ? (string)GetIgnoreCase(jo, "code") : null;
            }
            catch { }
            codeForLang ??= Path.GetFileNameWithoutExtension(normRel);

            var pendingLang = new List<(string Locale, string Slot, string Value)>();
            string nextText;
            if (rawText != null)
            {
                var normalizedRaw = CommentPreservingJson.StripUtf8Bom(rawText);
                JToken.Parse(normalizedRaw, RelaxedJson);
                nextText = normalizedRaw;
            }
            else if (updatesNode != null && updatesNode.Count > 0)
            {
                var parsedOld = JToken.Parse(oldText, RelaxedJson);
                var codeKv = updatesNode.FirstOrDefault(kv => string.Equals(kv.Key, "code", StringComparison.OrdinalIgnoreCase));
                if (codeKv.Key != null)
                {
                    var nextCode = codeKv.Value?.ToString()?.Trim() ?? "";
                    if (kind is "block" or "item" or "creature")
                        ValidateCode(nextCode);
                    if (!string.IsNullOrEmpty(nextCode))
                        codeForLang = nextCode;
                }

                var engine = EngineFields.For(gameDir);
                var form = BuildFields(modDir, info.ModId, kind, normRel, parsedOld, schema);
                var byHand = form.Select(f => f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (engine != null && parsedOld is JObject whole) form = engine.Complete(kind, whole, form);
                var shown = form.GroupBy(f => f.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Value ?? "", StringComparer.OrdinalIgnoreCase);
                var jsonUpdates = new List<KeyValuePair<string, JToken>>();
                bool settingSmeltedCode = false;
                string smeltedTypeOverride = null;
                string smeltedCodeValue = null;
                bool settingMeltingPoint = false;
                bool touchedCombustible = false;
                bool touchedNutrition = false;
                bool touchedSpawn = false;
                foreach (var kv in updatesNode)
                {
                    var existingTok = GetPath(parsedOld, kv.Key);
                    // Sent back as the form showed it: nothing was edited. The form shows some values in short, so
                    // writing one back would take away what it left out.
                    var sent = kv.Value is System.Text.Json.Nodes.JsonValue sv && sv.TryGetValue(out string st) ? st : kv.Value?.ToJsonString() ?? "";
                    bool isName = kv.Key.StartsWith("displayName", StringComparison.OrdinalIgnoreCase) || kv.Key.StartsWith("itemDesc", StringComparison.OrdinalIgnoreCase);
                    if (!isName && kv.Value != null && shown.TryGetValue(kv.Key, out var was) && sent == was && (existingTok != null || sent.Length == 0)) continue;
                    if (kv.Key.StartsWith("combustibleProps.", StringComparison.OrdinalIgnoreCase))
                        touchedCombustible = true;
                    if (kv.Key.StartsWith("nutritionProps.", StringComparison.OrdinalIgnoreCase))
                        touchedNutrition = true;
                    if (kv.Key.StartsWith("server.spawnConditions.", StringComparison.OrdinalIgnoreCase))
                        touchedSpawn = true;
                    if (string.Equals(kv.Key, "displayNameEn", StringComparison.OrdinalIgnoreCase))
                    {
                        pendingLang.Add(("en", "name", kv.Value?.ToString()));
                        continue;
                    }
                    if (string.Equals(kv.Key, "displayNameFr", StringComparison.OrdinalIgnoreCase))
                    {
                        pendingLang.Add(("fr", "name", kv.Value?.ToString()));
                        continue;
                    }
                    if (string.Equals(kv.Key, "itemDescEn", StringComparison.OrdinalIgnoreCase))
                    {
                        pendingLang.Add(("en", "desc", kv.Value?.ToString()));
                        continue;
                    }
                    if (string.Equals(kv.Key, "combustibleProps.smeltedStack.code", StringComparison.OrdinalIgnoreCase))
                    {
                        if (kv.Value == null)
                        {
                            jsonUpdates.Add(new KeyValuePair<string, JToken>("combustibleProps.smeltedStack", CommentPreservingJson.RemovePropertySentinel));
                            continue;
                        }
                        var scRaw = (kv.Value.ToString() ?? "").Trim();
                        if (string.IsNullOrEmpty(scRaw))
                        {
                            jsonUpdates.Add(new KeyValuePair<string, JToken>("combustibleProps.smeltedStack", CommentPreservingJson.RemovePropertySentinel));
                            continue;
                        }
                        if (scRaw.StartsWith("block:", StringComparison.OrdinalIgnoreCase))
                        {
                            smeltedTypeOverride = "block";
                            scRaw = scRaw["block:".Length..].Trim();
                            if (string.IsNullOrEmpty(scRaw))
                                throw new ArgumentException("combustibleProps.smeltedStack.code requires a collectible code after 'block:'.");
                        }
                        else if (scRaw.StartsWith("item:", StringComparison.OrdinalIgnoreCase))
                        {
                            smeltedTypeOverride = "item";
                            scRaw = scRaw["item:".Length..].Trim();
                            if (string.IsNullOrEmpty(scRaw))
                                throw new ArgumentException("combustibleProps.smeltedStack.code requires a collectible code after 'item:'.");
                        }
                        settingSmeltedCode = true;
                        smeltedCodeValue = scRaw;
                        jsonUpdates.Add(new KeyValuePair<string, JToken>(kv.Key, new JValue(scRaw)));
                        continue;
                    }
                    if (string.Equals(kv.Key, "combustibleProps.meltingPoint", StringComparison.OrdinalIgnoreCase))
                        settingMeltingPoint = true;

                    if (kv.Value == null)   // null takes a setting, or an entry of a list, out of the file
                    {
                        if (existingTok != null) jsonUpdates.Add(new(kv.Key, CommentPreservingJson.RemovePropertySentinel));
                        continue;
                    }
                    var field = engine?.Find(kind, kv.Key);
                    if (sent.Trim() == "null" && (field == null || field.Holds is EngineFields.Holds.Json or EngineFields.Holds.Text))   // the word: the value null
                    {
                        jsonUpdates.Add(new(kv.Key, JValue.CreateNull()));
                        continue;
                    }
                    if (field != null && existingTok is JValue && string.IsNullOrWhiteSpace(sent) && !kv.Key.Equals("code", StringComparison.OrdinalIgnoreCase))
                    {
                        jsonUpdates.Add(new(kv.Key, CommentPreservingJson.RemovePropertySentinel));
                        continue;
                    }
                    if (field != null && !byHand.Contains(kv.Key))
                    {
                        var typed = EngineFields.Read(kv.Key, field, existingTok, kv.Value);
                        bool removing = ReferenceEquals(typed, CommentPreservingJson.RemovePropertySentinel);
                        if (removing ? existingTok != null : !JToken.DeepEquals(typed, existingTok)) jsonUpdates.Add(new(kv.Key, typed));
                        continue;
                    }
                    JToken coerced;
                    try { coerced = CoerceFieldValue(kv.Key, existingTok, kv.Value); }
                    catch (JsonException e) { throw new ArgumentException($"Field '{kv.Key}' expects JSON, got '{kv.Value}': {e.Message}"); }
                    if (coerced != null)
                        jsonUpdates.Add(new KeyValuePair<string, JToken>(kv.Key, coerced));
                }

                if (settingSmeltedCode &&
                    !updatesNode.Any(u => string.Equals(u.Key, "combustibleProps.smeltedStack.type", StringComparison.OrdinalIgnoreCase)))
                {
                    var inferredType = smeltedTypeOverride ?? QuickCreate.InferCollectibleType(modDir, info.ModId, smeltedCodeValue, gameDir);
                    jsonUpdates.Add(new KeyValuePair<string, JToken>("combustibleProps.smeltedStack.type", new JValue(inferredType)));
                }
                if (settingMeltingPoint &&
                    GetPath(parsedOld, "combustibleProps.meltingDuration") == null &&
                    !updatesNode.Any(u => string.Equals(u.Key, "combustibleProps.meltingDuration", StringComparison.OrdinalIgnoreCase)) &&
                    jsonUpdates.Any(u => string.Equals(u.Key, "combustibleProps.meltingPoint", StringComparison.OrdinalIgnoreCase) && u.Value != CommentPreservingJson.RemovePropertySentinel))
                {
                    jsonUpdates.Add(new KeyValuePair<string, JToken>("combustibleProps.meltingDuration", new JValue(30)));
                }

                // What is taken out goes last, and from the end, so the numbers of all entries stay what they were when they were sent.
                bool Goes(KeyValuePair<string, JToken> u) => ReferenceEquals(u.Value, CommentPreservingJson.RemovePropertySentinel);
                jsonUpdates = jsonUpdates.Where(u => !Goes(u)).Concat(jsonUpdates.Where(Goes).OrderBy(u => u.Key, Comparer<string>.Create(LastEntryFirst))).ToList();
                nextText = jsonUpdates.Count > 0 ? CommentPreservingJson.ApplyUpdates(oldText, jsonUpdates) : oldText;
                if (touchedCombustible &&
                    JToken.Parse(nextText, RelaxedJson) is JObject nextObj &&
                    GetIgnoreCase(nextObj, "combustibleProps") is JObject cp)
                {
                    bool explicitMeltingDur = updatesNode.Any(u =>
                        string.Equals(u.Key, "combustibleProps.meltingDuration", StringComparison.OrdinalIgnoreCase) &&
                        u.Value != null &&
                        !string.IsNullOrWhiteSpace(u.Value.ToString()));
                    if (cp.Count == 0 || (cp.Count == 1 && GetIgnoreCase(cp, "meltingDuration") != null && !explicitMeltingDur))
                        nextText = CommentPreservingJson.ApplyDirectKey(nextText, "combustibleProps", CommentPreservingJson.RemovePropertySentinel);
                }
                if (touchedNutrition &&
                    JToken.Parse(nextText, RelaxedJson) is JObject nutObj &&
                    GetIgnoreCase(nutObj, "nutritionProps") is JObject np &&
                    np.Count == 0)
                {
                    nextText = CommentPreservingJson.ApplyDirectKey(nextText, "nutritionProps", CommentPreservingJson.RemovePropertySentinel);
                }
                if (touchedSpawn)
                    nextText = PruneEmptySpawnConditions(nextText);
            }
            else
            {
                nextText = oldText;
            }

            if (displayNameEn != null)
                pendingLang.Add(("en", "name", displayNameEn));
            if (displayNameFr != null)
                pendingLang.Add(("fr", "name", displayNameFr));

            var nextBytes = new UTF8Encoding(false).GetBytes(nextText);
            if (!oldBytes.AsSpan().SequenceEqual(nextBytes))
            {
                history.RecordEdit(fullPath, oldBytes, nextBytes);
                AssetUndoHistory.WriteAtomic(fullPath, nextBytes);
            }
            foreach (var (locale, slot, value) in pendingLang)
                WriteInspectorLangField(modDir, info.ModId, kind, codeForLang, locale, slot, value, history);

            return InspectAsset(modDir, normRel, history, schema, gameDir);
        }

        static void WriteInspectorLangField(string modDir, string modId, string kind, string code, string locale, string slot, string value, AssetUndoHistory history)
        {
            string key = (kind, slot) switch
            {
                ("block", "name") => "block-" + code,
                ("item", "name") => "item-" + code,
                ("item", "desc") => "itemdesc-" + code,
                ("creature", "name") => "item-creature-" + code,
                _ => null
            };
            if (key != null)
                CommentPreservingJson.WriteLangEntry(modDir, modId, locale, key, value, history);
        }

        static List<AssetField> BuildFields(string modDir, string modId, string kind, string relPath, JToken parsed, EngineSchemaSnapshot schema = null)
        {
            var fields = new List<AssetField>();
            var obj = parsed as JObject;
            var arr = parsed as JArray;

            void AddStr(string key, string label, string value, string group = "Common", string help = null) =>
                fields.Add(new AssetField(key, label, "string", value ?? "", group, null, help));

            void AddNum(string key, string label, JToken tok, string group = "Common", string help = null) =>
                fields.Add(new AssetField(key, label, "number", tok == null || tok.Type == JTokenType.Null ? "" : Convert.ToString(tok, CultureInfo.InvariantCulture), group, null, help));

            void AddBool(string key, string label, JToken tok, string group = "Common", string help = null) =>
                fields.Add(new AssetField(key, label, "bool", tok != null && tok.Type == JTokenType.Boolean ? tok.Value<bool>().ToString().ToLowerInvariant() : "false", group, new[] { "false", "true" }, help));

            void AddChoice(string key, string label, string value, string[] choices, string group = "Common", string help = null) =>
                fields.Add(new AssetField(key, label, "choice", value ?? "", group, choices, help));

            void AddCombo(string key, string label, string value, string[] choices, string group = "Common", string help = null) =>
                fields.Add(new AssetField(key, label, "combo", value ?? "", group, choices, help));

            void AddMulti(string key, string label, string value, string group = "Common", string help = null) =>
                fields.Add(new AssetField(key, label, "multiline", value ?? "", group, null, help));

            // Any of these can hold an object, as a sound or a texture may. A cast would keep the whole file from opening.
            string Str(JToken tok) => tok is JContainer ? tok.ToString(Formatting.None) : (string)tok;

            string ShortCode(JObject o) => Str(GetIgnoreCase(o, "code")) ?? Path.GetFileNameWithoutExtension(relPath);

            switch (kind)
            {
                case "block" when obj != null:
                {
                    var code = ShortCode(obj);
                    AddStr("code", "Block Code", code, help: "Unique block code inside this mod domain.");
                    AddChoice("blockmaterial", "Material", Str(GetIgnoreCase(obj, "blockmaterial")),
                        schema?.BlockMaterials is { Length: > 0 } ? new[] { "" }.Concat(schema.BlockMaterials).ToArray() : new[] { "", "Stone", "Wood", "Soil", "Metal", "Glass", "Cloth", "Ceramic", "Plant", "Other" });
                    AddChoice("drawtype", "Draw Type", Str(GetIgnoreCase(obj, "drawtype")),
                        schema?.DrawTypes is { Length: > 0 } ? new[] { "" }.Concat(schema.DrawTypes).ToArray() : new[] { "", "Cube", "JSON", "Empty", "SurfaceLayer", "Cross", "Liquid" });
                    AddNum("resistance", "Resistance", GetPath(obj, "resistance"), help: "Time to break (0.5 fast, 2+ stone, 5+ hard).");
                    AddNum("lightAbsorption", "Light Absorption", GetPath(obj, "lightAbsorption"));
                    var hsv = GetPath(obj, "lightHsv") as JArray;
                    AddStr("lightHsv", "Light HSV", hsv == null ? "" : string.Join(", ", hsv.Select(x => Convert.ToString(x, CultureInfo.InvariantCulture))),
                        help: "Optional [hue 0-63, sat 0-7, val 0-31], e.g. 7, 5, 18.");
                    AddStr("textures.all.base", "All Texture", Str(GetPath(obj, "textures.all.base")));
                    AddStr("displayNameEn", "Display Name (EN)", CommentPreservingJson.ReadLangEntry(modDir, modId, "en", "block-" + code));

                    AddMulti("variantgroups", "Variant Groups", VariantModel.FormatVariantGroups(GetIgnoreCase(obj, "variantgroups")), "Variants",
                        "One group per line: 'tier: clay, iron, steel' or 'wood: @block/wood'.");
                    AddMulti("lightHsvByType", "Light HSV By Type", VariantModel.FormatByTypeMap(GetIgnoreCase(obj, "lightHsvByType"), "lightHsv"), "Variants",
                        "Variant pattern per line: '*-steel: 7, 5, 18'.");
                    AddMulti("resistanceByType", "Resistance By Type", VariantModel.FormatByTypeMap(GetIgnoreCase(obj, "resistanceByType"), "number"), "Variants",
                        "Variant pattern per line: '*-steel: 5.0'.");
                    AddMulti("texturesByType", "Textures By Type", VariantModel.FormatByTypeMap(GetIgnoreCase(obj, "texturesByType"), "block-texture"), "Variants",
                        "Variant pattern per line: '*-steel: game:block/metal/sheet/steel1' or 'side=ref'.");

                    AddMulti("drops", "Drops", VariantModel.FormatDrops(GetIgnoreCase(obj, "drops")), "Gameplay",
                        "One drop per line: 'item:mymod:shard x 2' or 'block:mymod:brick x 1'.");
                    AddStr("behaviors", "Block Behaviors", VariantModel.FormatBehaviors(GetIgnoreCase(obj, "behaviors")), "Gameplay",
                        "Comma-separated behavior names, e.g. HorizontalOrientable, RightClickPickup.");
                    var beClassVal = Str(GetPath(obj, "entityClass"));
                    if (schema?.BlockEntityClasses is { Length: > 0 })
                        AddCombo("entityClass", "C# BlockEntity Class", beClassVal, new[] { "" }.Concat(schema.BlockEntityClasses).ToArray(), "Gameplay");
                    else
                        AddStr("entityClass", "C# BlockEntity Class", beClassVal, "Gameplay");
                    AddNum("combustibleProps.burnTemperature", "Burn Temp (°C)", GetPath(obj, "combustibleProps.burnTemperature"), "Gameplay");
                    AddNum("combustibleProps.burnDuration", "Burn Duration (s)", GetPath(obj, "combustibleProps.burnDuration"), "Gameplay");
                    AddNum("combustibleProps.meltingPoint", "Melting Point (°C)", GetPath(obj, "combustibleProps.meltingPoint"), "Gameplay");
                    AddStr("combustibleProps.smeltedStack.code", "Smelts Into Code", FormatSmeltedStackField(obj), "Gameplay",
                        "Optional smelted output code, e.g. mymod:ingot or block:mymod:brick.");

                    AddStr("sounds.place", "Place Sound", Str(GetPath(obj, "sounds.place")), "Advanced",
                        help: "Optional sound asset ref, e.g. game:block/ceramicplace.");
                    AddStr("sounds.break", "Break Sound", Str(GetPath(obj, "sounds.break")), "Advanced");
                    AddStr("sounds.hit", "Hit Sound", Str(GetPath(obj, "sounds.hit")), "Advanced");
                    AddStr("sounds.walk", "Walk Sound", Str(GetPath(obj, "sounds.walk")), "Advanced");
                    AddStr("shape.base", "Shape", Str(GetPath(obj, "shape.base")), "Advanced");
                    var blkClassVal = Str(GetPath(obj, "class"));
                    if (schema?.BlockClasses is { Length: > 0 })
                        AddCombo("class", "C# Block Class", blkClassVal, new[] { "" }.Concat(schema.BlockClasses).ToArray(), "Advanced");
                    else
                        AddStr("class", "C# Block Class", blkClassVal, "Advanced");
                    AddStr("displayNameFr", "Display Name (FR)", CommentPreservingJson.ReadLangEntry(modDir, modId, "fr", "block-" + code), "Advanced");
                    break;
                }
                case "item" when obj != null:
                {
                    var code = ShortCode(obj);
                    AddStr("code", "Item Code", code);
                    AddNum("maxstacksize", "Max Stack Size", GetPath(obj, "maxstacksize"));
                    AddNum("durability", "Durability", GetPath(obj, "durability"));
                    AddNum("attackpower", "Attack Power", GetPath(obj, "attackpower"));
                    AddChoice("tool", "Tool Type", Str(GetPath(obj, "tool")) ?? "",
                        schema?.Tools is { Length: > 0 } ? new[] { "" }.Concat(schema.Tools).ToArray() : new[] { "", "pickaxe", "axe", "shovel", "sword", "knife", "hammer", "saw", "chisel", "shears", "hoe", "scythe" });
                    AddNum("tooltier", "Tool Tier", GetPath(obj, "tooltier"));
                    AddStr("texture.base", "Texture", Str(GetPath(obj, "texture.base")));
                    AddStr("displayNameEn", "Display Name (EN)", CommentPreservingJson.ReadLangEntry(modDir, modId, "en", "item-" + code));
                    AddStr("itemDescEn", "Description (EN)", CommentPreservingJson.ReadLangEntry(modDir, modId, "en", "itemdesc-" + code));

                    AddMulti("variantgroups", "Variant Groups", VariantModel.FormatVariantGroups(GetIgnoreCase(obj, "variantgroups")), "Variants",
                        "One group per line: 'metal: copper, iron'.");
                    AddMulti("durabilityByType", "Durability By Type", VariantModel.FormatByTypeMap(GetIgnoreCase(obj, "durabilityByType"), "number"), "Variants",
                        "Variant pattern per line: '*-iron: 450'.");
                    AddMulti("attackpowerByType", "Attack Power By Type", VariantModel.FormatByTypeMap(GetIgnoreCase(obj, "attackpowerByType"), "number"), "Variants");
                    AddMulti("maxstacksizeByType", "Max Stack By Type", VariantModel.FormatByTypeMap(GetIgnoreCase(obj, "maxstacksizeByType"), "number"), "Variants");
                    AddMulti("texturesByType", "Textures By Type", VariantModel.FormatByTypeMap(GetIgnoreCase(obj, "texturesByType"), "block-texture"), "Variants",
                        "Variant pattern per line: '*-iron: game:item/resource/ironbloom' or 'key=ref'.");

                    AddStr("behaviors", "Item Behaviors", VariantModel.FormatBehaviors(GetIgnoreCase(obj, "behaviors")), "Gameplay");
                    AddStr("miningSpeed", "Mining Speed", VariantModel.FormatMiningSpeed(GetIgnoreCase(obj, "miningSpeed")), "Gameplay",
                        "Material multipliers, e.g. 'Stone: 6, Ceramic: 5'.");
                    AddNum("combustibleProps.burnTemperature", "Burn Temp (°C)", GetPath(obj, "combustibleProps.burnTemperature"), "Gameplay");
                    AddNum("combustibleProps.burnDuration", "Burn Duration (s)", GetPath(obj, "combustibleProps.burnDuration"), "Gameplay");
                    AddNum("combustibleProps.meltingPoint", "Melting Point (°C)", GetPath(obj, "combustibleProps.meltingPoint"), "Gameplay");
                    AddStr("combustibleProps.smeltedStack.code", "Smelts Into Code", FormatSmeltedStackField(obj), "Gameplay",
                        "Optional smelted output code, e.g. mymod:ingot or block:mymod:brick.");

                    AddNum("nutritionProps.satiety", "Food Satiety", GetPath(obj, "nutritionProps.satiety"), "Nutrition & Spoilage");
                    AddChoice("nutritionProps.foodcategory", "Food Category", Str(GetPath(obj, "nutritionProps.foodcategory")) ?? "",
                        schema?.FoodCategories is { Length: > 0 } ? new[] { "" }.Concat(schema.FoodCategories).ToArray() : new[] { "", "Fruit", "Vegetable", "Grain", "Protein", "Dairy" },
                        "Nutrition & Spoilage");
                    AddNum("nutritionProps.health", "Health Gain", GetPath(obj, "nutritionProps.health"), "Nutrition & Spoilage");
                    AddNum("nutritionProps.intoxication", "Intoxication", GetPath(obj, "nutritionProps.intoxication"), "Nutrition & Spoilage");
                    AddStr("transitionableProps", "Perish Props", VariantModel.FormatPerishProps(GetIgnoreCase(obj, "transitionableProps")), "Nutrition & Spoilage",
                        "e.g. 'fresh=48, transition=24, into=game:rot'.");

                    AddStr("shape.base", "Shape", Str(GetPath(obj, "shape.base")), "Advanced");
                    var itemClassVal = Str(GetPath(obj, "class"));
                    if (schema?.ItemClasses is { Length: > 0 })
                        AddCombo("class", "C# Item Class", itemClassVal, new[] { "" }.Concat(schema.ItemClasses).ToArray(), "Advanced");
                    else
                        AddStr("class", "C# Item Class", itemClassVal, "Advanced");
                    break;
                }
                case "recipe":
                {
                    var rObj = obj ?? (arr != null && arr.Count > 0 ? arr[0] as JObject : null);
                    if (rObj == null) break;
                    string pfx = obj == null ? "0." : "";
                    if (GetPath(rObj, "ingredientPattern") != null)
                        AddStr(pfx + "ingredientPattern", "Grid Pattern", (string)GetPath(rObj, "ingredientPattern"));
                    if (GetPath(rObj, "width") != null)
                        AddNum(pfx + "width", "Width", GetPath(rObj, "width"));
                    if (GetPath(rObj, "height") != null)
                        AddNum(pfx + "height", "Height", GetPath(rObj, "height"));
                    if (GetPath(rObj, "shapeless") != null)
                        AddBool(pfx + "shapeless", "Shapeless", GetPath(rObj, "shapeless"));
                    if (GetPath(rObj, "code") != null)
                        AddStr(pfx + "code", "Recipe Code", (string)GetPath(rObj, "code"));
                    if (GetPath(rObj, "name") != null)
                        AddStr(pfx + "name", "Recipe Name", (string)GetPath(rObj, "name"), "Advanced");
                    if (GetPath(rObj, "isFood") != null)
                        AddBool(pfx + "isFood", "Is Food", GetPath(rObj, "isFood"));
                    if (GetPath(rObj, "sealHours") != null)
                        AddNum(pfx + "sealHours", "Seal Hours", GetPath(rObj, "sealHours"));
                    if (GetPath(rObj, "ingredient.code") != null)
                    {
                        AddStr(pfx + "ingredient.code", "Ingredient Code", (string)GetPath(rObj, "ingredient.code"));
                        if (GetPath(rObj, "ingredient.quantity") != null)
                            AddNum(pfx + "ingredient.quantity", "Ingredient Quantity", GetPath(rObj, "ingredient.quantity"));
                    }
                    if (GetPath(rObj, "pattern") is JArray patLayers)
                    {
                        var patText = string.Join("\n---\n", patLayers.OfType<JArray>().Select(layer => string.Join("\n", layer.Select(r => (string)r ?? ""))));
                        AddMulti(pfx + "pattern", "Voxel Pattern (# / _)", patText, help: "Rows use '#' and '_' per layer; separate multiple vertical layers with '---'.");
                    }
                    var ingTok = GetIgnoreCase(rObj, "ingredients");
                    if (ingTok is JObject ingMap)
                    {
                        foreach (var prop in ingMap.Properties().Take(12))
                        {
                            if (GetIgnoreCase(prop.Value as JObject, "code") != null)
                                AddStr($"{pfx}ingredients.{prop.Name}.code", $"Ingredient {prop.Name} Code", (string)GetIgnoreCase(prop.Value as JObject, "code"));
                            if (GetIgnoreCase(prop.Value as JObject, "quantity") != null)
                                AddNum($"{pfx}ingredients.{prop.Name}.quantity", $"Ingredient {prop.Name} Qty", GetIgnoreCase(prop.Value as JObject, "quantity"), "Advanced");
                        }
                    }
                    else if (ingTok is JArray ingArr)
                    {
                        for (int i = 0; i < Math.Min(12, ingArr.Count); i++)
                        {
                            if (ingArr[i] is not JObject ingItem) continue;
                            if (GetPath(ingItem, "validStacks.0.code") != null)
                            {
                                AddStr($"{pfx}ingredients.{i}.validStacks.0.code", $"Slot {i + 1} Stack", (string)GetPath(ingItem, "validStacks.0.code"));
                                if (GetIgnoreCase(ingItem, "minQuantity") != null)
                                    AddNum($"{pfx}ingredients.{i}.minQuantity", $"Slot {i + 1} Min Qty", GetIgnoreCase(ingItem, "minQuantity"), "Advanced");
                                if (GetIgnoreCase(ingItem, "maxQuantity") != null)
                                    AddNum($"{pfx}ingredients.{i}.maxQuantity", $"Slot {i + 1} Max Qty", GetIgnoreCase(ingItem, "maxQuantity"), "Advanced");
                            }
                            else if (GetIgnoreCase(ingItem, "code") != null)
                            {
                                AddStr($"{pfx}ingredients.{i}.code", $"Ingredient {i + 1} Code", (string)GetIgnoreCase(ingItem, "code"));
                                if (GetIgnoreCase(ingItem, "quantity") != null)
                                    AddNum($"{pfx}ingredients.{i}.quantity", $"Ingredient {i + 1} Qty", GetIgnoreCase(ingItem, "quantity"));
                                if (GetIgnoreCase(ingItem, "minratio") != null)
                                    AddNum($"{pfx}ingredients.{i}.minratio", $"Ingredient {i + 1} Min Ratio", GetIgnoreCase(ingItem, "minratio"));
                                if (GetIgnoreCase(ingItem, "maxratio") != null)
                                    AddNum($"{pfx}ingredients.{i}.maxratio", $"Ingredient {i + 1} Max Ratio", GetIgnoreCase(ingItem, "maxratio"), "Advanced");
                            }
                        }
                    }
                    if (GetPath(rObj, "perishableProps.freshHours.avg") != null)
                        AddNum(pfx + "perishableProps.freshHours.avg", "Fresh Hours", GetPath(rObj, "perishableProps.freshHours.avg"), "Advanced");
                    if (GetPath(rObj, "perishableProps.transitionHours.avg") != null)
                        AddNum(pfx + "perishableProps.transitionHours.avg", "Transition Hours", GetPath(rObj, "perishableProps.transitionHours.avg"), "Advanced");
                    if (GetPath(rObj, "output.code") != null)
                        AddStr(pfx + "output.code", "Output Code", (string)GetPath(rObj, "output.code"));
                    if (GetPath(rObj, "output.quantity") != null)
                        AddNum(pfx + "output.quantity", "Output Quantity", GetPath(rObj, "output.quantity"));
                    if (GetPath(rObj, "cooksInto.code") != null)
                        AddStr(pfx + "cooksInto.code", "Cooks Into Code", (string)GetPath(rObj, "cooksInto.code"));
                    if (GetPath(rObj, "cooksInto.quantity") != null)
                        AddNum(pfx + "cooksInto.quantity", "Cooks Into Quantity", GetPath(rObj, "cooksInto.quantity"));
                    break;
                }
                case "creature" when obj != null:
                {
                    var code = ShortCode(obj);
                    AddStr("code", "Creature Code", code);
                    var entClassVal = Str(GetPath(obj, "class"));
                    if (schema?.EntityClasses is { Length: > 0 })
                        AddCombo("class", "Entity Class", entClassVal, schema.EntityClasses);
                    else
                        AddStr("class", "Entity Class", entClassVal);
                    AddNum("weight", "Spawn Weight", GetPath(obj, "weight"));
                    AddNum("eyeHeight", "Eye Height", GetPath(obj, "eyeHeight"));
                    if (GetPath(obj, "collisionBoxSize") == null && GetPath(obj, "hitboxSize") != null)
                    {
                        AddNum("hitboxSize.x", "Hitbox Width", GetPath(obj, "hitboxSize.x"));
                        AddNum("hitboxSize.y", "Hitbox Height", GetPath(obj, "hitboxSize.y"));
                    }
                    else
                    {
                        AddNum("collisionBoxSize.x", "Hitbox Width", GetPath(obj, "collisionBoxSize.x"));
                        AddNum("collisionBoxSize.y", "Hitbox Height", GetPath(obj, "collisionBoxSize.y"));
                    }
                    if (GetPath(obj, "server.behaviors") is JArray sBeh)
                    {
                        for (int i = 0; i < sBeh.Count; i++)
                        {
                            if (sBeh[i] is not JObject bo) continue;
                            var bCode = Str(GetIgnoreCase(bo, "code"));
                            if (string.Equals(bCode, "health", StringComparison.OrdinalIgnoreCase))
                            {
                                AddNum($"server.behaviors.{i}.maxhealth", "Max Health", GetIgnoreCase(bo, "maxhealth"));
                                AddNum($"server.behaviors.{i}.currenthealth", "Current Health", GetIgnoreCase(bo, "currenthealth"), "Advanced");
                            }
                            else if (string.Equals(bCode, "taskai", StringComparison.OrdinalIgnoreCase) && GetIgnoreCase(bo, "aitasks") is JArray aiArr && aiArr.Count > 0)
                            {
                                var aiCode = Str(GetPath(bo, "aitasks.0.code"));
                                if (schema?.AiTasks is { Length: > 0 })
                                    AddCombo($"server.behaviors.{i}.aitasks.0.code", "Primary AI Task", aiCode, schema.AiTasks);
                                else
                                    AddStr($"server.behaviors.{i}.aitasks.0.code", "Primary AI Task", aiCode);
                                AddNum($"server.behaviors.{i}.aitasks.0.movespeed", "AI Move Speed", GetPath(bo, "aitasks.0.movespeed"));
                                AddNum($"server.behaviors.{i}.aitasks.0.wanderChance", "AI Wander Chance", GetPath(bo, "aitasks.0.wanderChance"), "Advanced");
                            }
                        }
                    }

                    AddMulti("variantgroups", "Variant Groups", VariantModel.FormatVariantGroups(GetIgnoreCase(obj, "variantgroups")), "Variants",
                        "One group per line: 'coat: brown, white, spotted'.");

                    AddMulti("drops", "Drops", VariantModel.FormatDrops(GetIgnoreCase(obj, "drops")), "Gameplay",
                        "One drop per line: 'item:game:poultry-raw x 1' or 'item:mymod:pelt x 1 +/- 0.5'.");
                    AddStr("tags", "Entity Tags", FormatStringList(GetIgnoreCase(obj, "tags")), "Gameplay",
                        "Comma-separated creature tags, e.g. 'animal, habitat-land'.");
                    AddNum("selectionBoxSize.x", "Selection Box Width", GetPath(obj, "selectionBoxSize.x"), "Gameplay");
                    AddNum("selectionBoxSize.y", "Selection Box Height", GetPath(obj, "selectionBoxSize.y"), "Gameplay");
                    AddNum("deadHitboxSize.x", "Dead Hitbox Width", GetPath(obj, "deadHitboxSize.x"), "Gameplay");
                    AddNum("deadHitboxSize.y", "Dead Hitbox Height", GetPath(obj, "deadHitboxSize.y"), "Gameplay");

                    AddNum("server.spawnConditions.climate.minTemp", "Climate Min Temp (°C)",
                        GetPath(obj, "server.spawnConditions.climate.minTemp"), "Spawn Rules");
                    AddNum("server.spawnConditions.climate.maxTemp", "Climate Max Temp (°C)",
                        GetPath(obj, "server.spawnConditions.climate.maxTemp"), "Spawn Rules");
                    AddNum("server.spawnConditions.climate.minRain", "Climate Min Rain (0-1)",
                        GetPath(obj, "server.spawnConditions.climate.minRain"), "Spawn Rules");
                    AddNum("server.spawnConditions.climate.maxRain", "Climate Max Rain (0-1)",
                        GetPath(obj, "server.spawnConditions.climate.maxRain"), "Spawn Rules");
                    AddNum("server.spawnConditions.climate.minForest", "Climate Min Forest (0-1)",
                        GetPath(obj, "server.spawnConditions.climate.minForest"), "Spawn Rules");
                    AddNum("server.spawnConditions.climate.maxForest", "Climate Max Forest (0-1)",
                        GetPath(obj, "server.spawnConditions.climate.maxForest"), "Spawn Rules");
                    AddNum("server.spawnConditions.climate.minY", "Climate Min Y Ratio",
                        GetPath(obj, "server.spawnConditions.climate.minY"), "Spawn Rules");
                    AddNum("server.spawnConditions.climate.maxY", "Climate Max Y Ratio",
                        GetPath(obj, "server.spawnConditions.climate.maxY"), "Spawn Rules");

                    AddNum("server.spawnConditions.worldgen.triesPerChunk.avg", "Worldgen Tries/Chunk (Avg)",
                        GetPath(obj, "server.spawnConditions.worldgen.triesPerChunk.avg"), "Spawn Rules");
                    AddNum("server.spawnConditions.worldgen.triesPerChunk.var", "Worldgen Tries/Chunk (Var)",
                        GetPath(obj, "server.spawnConditions.worldgen.triesPerChunk.var"), "Spawn Rules");
                    var surfTok = GetPath(obj, "server.spawnConditions.worldgen.tryOnlySurface");
                    AddChoice("server.spawnConditions.worldgen.tryOnlySurface", "Worldgen Surface Only",
                        surfTok == null || surfTok.Type == JTokenType.Null ? "" : (surfTok.Value<bool>() ? "true" : "false"),
                        new[] { "", "true", "false" }, "Spawn Rules");
                    AddChoice("server.spawnConditions.worldgen.group", "Worldgen Spawn Group",
                        Str(GetPath(obj, "server.spawnConditions.worldgen.group")) ?? "",
                        new[] { "", "passive", "neutral", "hostile" }, "Spawn Rules");
                    AddStr("server.spawnConditions.worldgen.companions", "Worldgen Companions",
                        FormatStringList(GetPath(obj, "server.spawnConditions.worldgen.companions")), "Spawn Rules",
                        "Comma-separated companion creature codes.");

                    AddChoice("server.spawnConditions.runtime.group", "Runtime Spawn Group",
                        Str(GetPath(obj, "server.spawnConditions.runtime.group")) ?? "",
                        new[] { "", "passive", "neutral", "hostile" },
                        "Spawn Rules",
                        "Optional runtime spawn category (leave blank to disable runtime spawning).");
                    AddNum("server.spawnConditions.runtime.chance", "Runtime Spawn Chance",
                        GetPath(obj, "server.spawnConditions.runtime.chance"), "Spawn Rules");
                    AddNum("server.spawnConditions.runtime.maxQuantity", "Runtime Max Quantity",
                        GetPath(obj, "server.spawnConditions.runtime.maxQuantity"), "Spawn Rules");
                    AddNum("server.spawnConditions.runtime.minLightLevel", "Runtime Min Light",
                        GetPath(obj, "server.spawnConditions.runtime.minLightLevel"), "Spawn Rules");
                    AddNum("server.spawnConditions.runtime.maxLightLevel", "Runtime Max Light",
                        GetPath(obj, "server.spawnConditions.runtime.maxLightLevel"), "Spawn Rules");
                    AddStr("server.spawnConditions.runtime.companions", "Runtime Companions",
                        FormatStringList(GetPath(obj, "server.spawnConditions.runtime.companions")), "Spawn Rules",
                        "Comma-separated companion creature codes.");

                    AddStr("client.shape.base", "Client Shape", Str(GetPath(obj, "client.shape.base")), "Advanced");
                    if (GetPath(obj, "client.textures") is JObject texObj && texObj.Properties().FirstOrDefault() is { } firstTex)
                        AddStr($"client.textures.{firstTex.Name}.base", "Client Texture", Str(GetIgnoreCase(firstTex.Value as JObject, "base")), "Advanced");
                    AddStr("displayNameEn", "Display Name (EN)", CommentPreservingJson.ReadLangEntry(modDir, modId, "en", "item-creature-" + code));
                    AddStr("displayNameFr", "Display Name (FR)", CommentPreservingJson.ReadLangEntry(modDir, modId, "fr", "item-creature-" + code), "Advanced");
                    break;
                }
                case "worldgen" when arr != null && arr.Count > 0 && arr[0] is JObject wg0:
                {
                    if (GetIgnoreCase(wg0, "blockCodes") != null)
                    {
                        AddStr("0.blockCodes.0", "Block Code", (string)GetPath(wg0, "blockCodes.0"));
                        AddChoice("0.placement", "Placement", (string)GetIgnoreCase(wg0, "placement") ?? "OnSurface",
                            new[] { "OnSurface", "UnderGround", "UnderWater", "NearWater", "UnderSeaWater", "UnderTrees", "OnTrees", "Anywhere" });
                        AddNum("0.chance", "Spawn Chance", GetIgnoreCase(wg0, "chance"));
                        AddNum("0.quantity.avg", "Avg Quantity", GetPath(wg0, "quantity.avg"));
                        AddNum("0.minTemp", "Min Temp", GetIgnoreCase(wg0, "minTemp"), "Advanced");
                        AddNum("0.maxTemp", "Max Temp", GetIgnoreCase(wg0, "maxTemp"), "Advanced");
                        AddNum("0.minRain", "Min Rain", GetIgnoreCase(wg0, "minRain"), "Advanced");
                        AddNum("0.maxRain", "Max Rain", GetIgnoreCase(wg0, "maxRain"), "Advanced");
                    }
                    else if (GetIgnoreCase(wg0, "generator") != null)
                    {
                        AddStr("0.code", "Deposit Code", (string)GetIgnoreCase(wg0, "code"));
                        AddChoice("0.generator", "Generator", (string)GetIgnoreCase(wg0, "generator") ?? "disc-followsurface",
                            new[] { "disc-followsurface", "disc-avgdepth", "disc-anywhere", "childdeposit-pointcloud" });
                        AddNum("0.triesPerChunk", "Tries Per Chunk", GetIgnoreCase(wg0, "triesPerChunk"));
                        AddStr("0.attributes.placeblock.code", "Place Block", (string)GetPath(wg0, "attributes.placeblock.code"));
                        AddNum("0.attributes.radius.avg", "Avg Radius", GetPath(wg0, "attributes.radius.avg"));
                        AddStr("0.attributes.inblock.code", "Host Rock Pattern", (string)GetPath(wg0, "attributes.inblock.code"), "Advanced");
                        AddNum("0.attributes.thickness.avg", "Avg Thickness", GetPath(wg0, "attributes.thickness.avg"), "Advanced");
                        AddNum("0.attributes.yPosRel.avg", "Rel Y Height", GetPath(wg0, "attributes.yPosRel.avg"), "Advanced");
                        AddBool("0.withOreMap", "Use Ore Map", GetIgnoreCase(wg0, "withOreMap"), "Advanced");
                    }
                    break;
                }
                case "worldgen" when obj != null && GetIgnoreCase(obj, "structures") is JArray stArr && stArr.Count > 0 && stArr[0] is JObject st0:
                {
                    AddStr("structures.0.code", "Structure Code", (string)GetIgnoreCase(st0, "code"));
                    AddStr("structures.0.group", "Group", (string)GetIgnoreCase(st0, "group"));
                    AddStr("structures.0.name", "Display Name", (string)GetIgnoreCase(st0, "name"));
                    AddChoice("structures.0.placement", "Placement", (string)GetIgnoreCase(st0, "placement") ?? "surfaceruin",
                        new[] { "surfaceruin", "surface", "underground", "underwater", "shallowwater" });
                    AddNum("structures.0.chance", "Spawn Chance", GetIgnoreCase(st0, "chance"));
                    AddNum("structures.0.minGroupDistance", "Min Group Distance", GetIgnoreCase(st0, "minGroupDistance"));
                    AddStr("structures.0.schematics.0", "First Schematic", (string)GetPath(st0, "schematics.0"));
                    AddNum("structures.0.maxYDiff", "Max Y Diff", GetIgnoreCase(st0, "maxYDiff"), "Advanced");
                    AddNum("structures.0.offsetY", "Offset Y", GetIgnoreCase(st0, "offsetY"), "Advanced");
                    AddNum("structures.0.minTemp", "Min Temp", GetIgnoreCase(st0, "minTemp"), "Advanced");
                    AddNum("structures.0.maxTemp", "Max Temp", GetIgnoreCase(st0, "maxTemp"), "Advanced");
                    break;
                }
                case "worldgen" when obj != null && GetIgnoreCase(obj, "BlockCodes") is JObject bcObj:
                {
                    AddNum("ReplaceMode", "Replace Mode", GetIgnoreCase(obj, "ReplaceMode"));
                    foreach (var p in bcObj.Properties().Take(12))
                        AddStr($"BlockCodes.{p.Name}", $"Palette #{p.Name}", p.Value?.ToString() ?? "");
                    break;
                }
                case "patch" when arr != null:
                {
                    for (int i = 0; i < Math.Min(16, arr.Count); i++)
                    {
                        if (arr[i] is not JObject entry) continue;
                        string grp = i == 0 ? "Common" : "Patch Entries";
                        string labelPfx = i == 0 ? "" : $"Entry {i + 1} ";
                        string opVal = ((string)GetIgnoreCase(entry, "op") ?? "replace").Trim();
                        AddChoice($"{i}.op", labelPfx + "Op", opVal,
                            new[] { "add", "addEach", "remove", "replace", "copy", "move", "addMerge" }, grp);
                        AddStr($"{i}.file", labelPfx + "Target File", (string)GetIgnoreCase(entry, "file"), grp);
                        AddStr($"{i}.path", labelPfx + "JSON Path", (string)GetIgnoreCase(entry, "path"), grp);
                        var fromTok = GetIgnoreCase(entry, "frompath") ?? GetIgnoreCase(entry, "fromPath");
                        if (opVal.Equals("copy", StringComparison.OrdinalIgnoreCase) || opVal.Equals("move", StringComparison.OrdinalIgnoreCase) || fromTok != null)
                            AddStr($"{i}.frompath", labelPfx + "From Path", (string)fromTok, grp);
                        AddChoice($"{i}.side", labelPfx + "Side", (string)GetIgnoreCase(entry, "side") ?? "Server",
                            new[] { "Universal", "Server", "Client" }, grp);
                        if (!opVal.Equals("remove", StringComparison.OrdinalIgnoreCase) || GetIgnoreCase(entry, "value") != null)
                        {
                            var val = GetIgnoreCase(entry, "value");
                            AddStr($"{i}.value", labelPfx + "Value",
                                val == null ? "" : (val.Type == JTokenType.String ? (string)val : val.ToString(Formatting.None)), grp);
                        }
                    }
                    break;
                }
                case "handbook" when obj != null:
                {
                    AddStr("pageCode", "Page Code", (string)GetPath(obj, "pageCode"));
                    AddStr("title", "Title Key", (string)GetPath(obj, "title"));
                    AddStr("text", "Text Key", (string)GetPath(obj, "text"));
                    break;
                }
                case "modinfo" when obj != null:
                {
                    AddStr("modid", "Mod ID", (string)GetIgnoreCase(obj, "modid"), help: "Lowercase alphanumeric identifier used as domain prefix.");
                    AddStr("name", "Name", (string)GetIgnoreCase(obj, "name"), help: "Human-readable display title shown in Mod Manager & ModDB.");
                    AddStr("version", "Version (SemVer)", (string)GetIgnoreCase(obj, "version"), help: "Semantic Version (e.g. 1.0.0 or 1.0.0-rc.1).");
                    AddChoice("type", "Type", (string)GetIgnoreCase(obj, "type") ?? "code", new[] { "code", "content", "theme" });
                    AddChoice("side", "Side", (string)GetIgnoreCase(obj, "side") ?? "Universal", new[] { "Universal", "Server", "Client" });
                    AddStr("description", "Description", (string)GetIgnoreCase(obj, "description"));
                    AddStr("dependencies.game", "Game Dependency", (string)GetPath(obj, "dependencies.game"), help: "Minimum required Vintage Story SemVer (e.g. 1.22.0 or *).");
                    AddStr("authors", "Authors", FormatStringList(GetIgnoreCase(obj, "authors")), "Distribution", "Comma-separated author names.");
                    AddStr("contributors", "Contributors", FormatStringList(GetIgnoreCase(obj, "contributors")), "Distribution", "Comma-separated contributor names.");
                    AddStr("website", "Website / Repository URL", (string)GetIgnoreCase(obj, "website"), "Distribution", "Project homepage or GitHub URL.");
                    AddStr("networkVersion", "Network Version", (string)GetIgnoreCase(obj, "networkVersion"), "Distribution", "Optional SemVer for multiplayer protocol compatibility.");
                    AddBool("requiredOnClient", "Required on Client", GetIgnoreCase(obj, "requiredOnClient") ?? new JValue(true), "Distribution");
                    AddBool("requiredOnServer", "Required on Server", GetIgnoreCase(obj, "requiredOnServer") ?? new JValue(true), "Distribution");
                    break;
                }
                case "shape" when obj != null:
                {
                    AddNum("textureWidth", "Texture Width", GetIgnoreCase(obj, "textureWidth"));
                    AddNum("textureHeight", "Texture Height", GetIgnoreCase(obj, "textureHeight"));
                    if (GetIgnoreCase(obj, "textures") is JObject shapeTex)
                    {
                        foreach (var prop in shapeTex.Properties().Take(16))
                            AddStr($"textures.{prop.Name}", $"Texture: {prop.Name}", prop.Value?.ToString() ?? "");
                    }
                    break;
                }
                case "trait":
                case "characterclass":
                    break;
                default:
                {
                    if (obj != null)
                    {
                        foreach (var prop in obj.Properties().Take(40))
                        {
                            if (prop.Value is JValue jv)
                                fields.Add(new AssetField(prop.Name, prop.Name, jv.Type is JTokenType.Integer or JTokenType.Float ? "number" : "string",
                                    Convert.ToString(jv.Value, CultureInfo.InvariantCulture) ?? ""));
                        }
                    }
                    else if (arr != null && arr.Count > 0 && arr[0] is JObject item0)
                    {
                        foreach (var prop in item0.Properties().Take(20))
                        {
                            if (prop.Value is JValue jv)
                                fields.Add(new AssetField("0." + prop.Name, "[0] " + prop.Name,
                                    jv.Type is JTokenType.Integer or JTokenType.Float ? "number" : "string",
                                    Convert.ToString(jv.Value, CultureInfo.InvariantCulture) ?? ""));
                        }
                    }
                    break;
                }
            }
            return fields;
        }

        static string FormatStringList(JToken tok) =>
            tok is JArray arr && arr.Count > 0
                ? string.Join(", ", arr.Select(x => x?.ToString()?.Trim()).Where(s => !string.IsNullOrEmpty(s)))
                : "";

        static JToken ParseStringList(SysJsonNode rawNode)
        {
            if (rawNode == null) return CommentPreservingJson.RemovePropertySentinel;
            if (rawNode is SysJsonArray directArr)
                return directArr.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : JArray.Parse(directArr.ToJsonString());
            var text = (rawNode.GetValue<string>() ?? "").Replace("\r\n", "\n").Trim();
            if (string.IsNullOrEmpty(text)) return CommentPreservingJson.RemovePropertySentinel;
            if (text.StartsWith('['))
            {
                var parsed = JToken.Parse(text, RelaxedJson) as JArray
                    ?? throw new ArgumentException("String array field must be a JSON array.");
                return parsed.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : parsed;
            }
            var items = text.Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToArray();
            return items.Length == 0 ? CommentPreservingJson.RemovePropertySentinel : new JArray(items);
        }

        static string PruneEmptySpawnConditions(string jsonText)
        {
            static string RemovePath(string txt, string dotPath) =>
                CommentPreservingJson.ApplyUpdates(txt, new[] { new KeyValuePair<string, JToken>(dotPath, CommentPreservingJson.RemovePropertySentinel) });

            if (JToken.Parse(jsonText, RelaxedJson) is JObject r0 &&
                GetPath(r0, "server.spawnConditions.worldgen.triesPerChunk") is JObject tpc && tpc.Count == 0)
                jsonText = RemovePath(jsonText, "server.spawnConditions.worldgen.triesPerChunk");

            foreach (var sub in new[] { "climate", "worldgen", "runtime" })
            {
                if (JToken.Parse(jsonText, RelaxedJson) is JObject r1 &&
                    GetPath(r1, "server.spawnConditions." + sub) is JObject subObj && subObj.Count == 0)
                    jsonText = RemovePath(jsonText, "server.spawnConditions." + sub);
            }
            if (JToken.Parse(jsonText, RelaxedJson) is JObject r2 &&
                GetPath(r2, "server.spawnConditions") is JObject scObj && scObj.Count == 0)
                jsonText = RemovePath(jsonText, "server.spawnConditions");
            return jsonText;
        }

        static string FormatSmeltedStackField(JObject obj)
        {
            var code = ((string)GetPath(obj, "combustibleProps.smeltedStack.code") ?? "").Trim();
            if (string.IsNullOrEmpty(code)) return "";
            var kind = ((string)GetPath(obj, "combustibleProps.smeltedStack.type") ?? "").Trim();
            return string.Equals(kind, "block", StringComparison.OrdinalIgnoreCase) && !code.StartsWith("block:", StringComparison.OrdinalIgnoreCase)
                ? "block:" + code
                : code;
        }

        internal static JToken GetIgnoreCase(JObject obj, string key) =>
            obj?.Properties().FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase))?.Value;

        /// <summary>Of two paths into a file: the one with the later entry first, and what is inside an entry before the entry.</summary>
        static int LastEntryFirst(string a, string b)
        {
            var (x, y) = (a.Split('.'), b.Split('.'));
            for (int i = 0; i < Math.Min(x.Length, y.Length); i++)
            {
                int order = int.TryParse(x[i], out int m) && int.TryParse(y[i], out int n) ? n.CompareTo(m) : string.CompareOrdinal(x[i], y[i]);
                if (order != 0) return order;
            }
            return y.Length.CompareTo(x.Length);
        }

        internal static JToken GetPath(JToken root, string dotPath)
        {
            if (root == null || string.IsNullOrEmpty(dotPath)) return null;
            var cur = root;
            foreach (var seg in dotPath.Split('.'))
            {
                if (cur is JObject obj)
                    cur = GetIgnoreCase(obj, seg);
                else if (cur is JArray arr && int.TryParse(seg, out int idx) && idx >= 0 && idx < arr.Count)
                    cur = arr[idx];
                else
                    return null;
                if (cur == null) return null;
            }
            return cur;
        }

        public static JToken CoerceFieldValue(string fieldKey, JToken existingValue, SysJsonNode rawNode)
        {
            if (string.Equals(fieldKey, "variantgroups", StringComparison.OrdinalIgnoreCase))
                return VariantModel.ParseVariantGroups(rawNode, existingValue);
            if (string.Equals(fieldKey, "lightHsvByType", StringComparison.OrdinalIgnoreCase))
                return VariantModel.ParseByTypeMap(rawNode, "lightHsv");
            if (fieldKey.Equals("resistanceByType", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.Equals("durabilityByType", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.Equals("attackpowerByType", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.Equals("maxstacksizeByType", StringComparison.OrdinalIgnoreCase))
                return VariantModel.ParseByTypeMap(rawNode, "number");
            if (string.Equals(fieldKey, "texturesByType", StringComparison.OrdinalIgnoreCase))
                return VariantModel.ParseByTypeMap(rawNode, "block-texture");
            if (string.Equals(fieldKey, "drops", StringComparison.OrdinalIgnoreCase))
                return VariantModel.ParseDrops(rawNode, existingValue);
            if (string.Equals(fieldKey, "behaviors", StringComparison.OrdinalIgnoreCase))
                return VariantModel.ParseBehaviors(rawNode, existingValue);
            if (string.Equals(fieldKey, "miningSpeed", StringComparison.OrdinalIgnoreCase))
                return VariantModel.ParseMiningSpeed(rawNode);
            if (string.Equals(fieldKey, "transitionableProps", StringComparison.OrdinalIgnoreCase))
                return VariantModel.ParsePerishProps(rawNode, existingValue);
            if (string.Equals(fieldKey, "tags", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fieldKey, "authors", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fieldKey, "contributors", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.EndsWith(".companions", StringComparison.OrdinalIgnoreCase))
                return ParseStringList(rawNode);

            if (string.Equals(fieldKey, "requiredOnClient", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fieldKey, "requiredOnServer", StringComparison.OrdinalIgnoreCase))
            {
                if (rawNode is System.Text.Json.Nodes.JsonValue bjv && bjv.TryGetValue(out bool bDirect))
                    return new JValue(bDirect);
                var rawBoolText = rawNode?.ToString()?.Trim() ?? "";
                if (bool.TryParse(rawBoolText, out bool bParsed))
                    return new JValue(bParsed);
                throw new ArgumentException($"Field '{fieldKey}' expects true or false, got '{rawBoolText}'.");
            }

            if (rawNode == null)
            {
                if (fieldKey.Equals("entityClass", StringComparison.OrdinalIgnoreCase) ||
                    fieldKey.Equals("class", StringComparison.OrdinalIgnoreCase) ||
                    fieldKey.Equals("shape.base", StringComparison.OrdinalIgnoreCase) ||
                    fieldKey.Equals("website", StringComparison.OrdinalIgnoreCase) ||
                    fieldKey.Equals("networkVersion", StringComparison.OrdinalIgnoreCase) ||
                    fieldKey.Equals("iconPath", StringComparison.OrdinalIgnoreCase) ||
                    fieldKey.Equals("description", StringComparison.OrdinalIgnoreCase) ||
                    fieldKey.StartsWith("sounds.", StringComparison.OrdinalIgnoreCase) ||
                    fieldKey.StartsWith("combustibleProps.", StringComparison.OrdinalIgnoreCase) ||
                    fieldKey.StartsWith("nutritionProps.", StringComparison.OrdinalIgnoreCase) ||
                    fieldKey.StartsWith("server.spawnConditions.", StringComparison.OrdinalIgnoreCase))
                    return CommentPreservingJson.RemovePropertySentinel;
                return JValue.CreateNull();
            }
            var rawJson = rawNode.ToJsonString();

            if (string.Equals(fieldKey, "lightHsv", StringComparison.OrdinalIgnoreCase))
            {
                if (rawNode is SysJsonArray arr)
                {
                    var parsedArr = JArray.Parse(arr.ToJsonString());
                    if (parsedArr.Count != 3 || parsedArr.Any(t => t.Type != JTokenType.Integer))
                        throw new ArgumentException("lightHsv requires exactly 3 integers [H, S, V].");
                    return parsedArr;
                }
                var s = rawNode.GetValue<string>().Trim();
                if (string.IsNullOrEmpty(s)) return CommentPreservingJson.RemovePropertySentinel;
                if (s.StartsWith('['))
                {
                    var parsed = JArray.Parse(s);
                    if (parsed.Count != 3 || parsed.Any(t => t.Type != JTokenType.Integer))
                        throw new ArgumentException("lightHsv requires exactly 3 integers [H, S, V].");
                    return parsed;
                }
                var parts = s.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 3
                    || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)
                    || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sat)
                    || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                    throw new ArgumentException("lightHsv must be 3 integers, e.g. '7, 5, 18'.");
                return new JArray(h, sat, v);
            }

            if (string.Equals(fieldKey, "pattern", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.EndsWith(".pattern", StringComparison.OrdinalIgnoreCase))
            {
                if (rawNode is SysJsonArray patArr)
                    return JArray.Parse(patArr.ToJsonString());
                return ParseVoxelPattern(rawNode.GetValue<string>());
            }

            if (rawNode is System.Text.Json.Nodes.JsonValue val)
            {
                if (val.TryGetValue<bool>(out var b)) return new JValue(b);
                if (val.TryGetValue<int>(out var i)) return new JValue(i);
                if (val.TryGetValue<double>(out var d)) return new JValue(d);
                if (val.TryGetValue<string>(out var s))
                    return CoerceString(fieldKey, existingValue, s);
            }
            return JToken.Parse(rawJson, RelaxedJson);
        }

        public static JToken CoerceString(string fieldKey, JToken existingValue, string text)
        {
            var leaf = (fieldKey.Split(new[] { '.', '/' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "").ToLowerInvariant();
            if (string.Equals(fieldKey, "lightHsv", StringComparison.OrdinalIgnoreCase))
                return CoerceFieldValue(fieldKey, existingValue, System.Text.Json.Nodes.JsonValue.Create(text));
            if (string.Equals(fieldKey, "pattern", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.EndsWith(".pattern", StringComparison.OrdinalIgnoreCase))
                return ParseVoxelPattern(text);

            var trimmed = (text ?? "").Trim();
            if (string.IsNullOrEmpty(trimmed) && (
                fieldKey.Equals("entityClass", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.Equals("class", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.Equals("shape.base", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.Equals("website", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.Equals("networkVersion", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.Equals("iconPath", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.Equals("description", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.StartsWith("sounds.", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.StartsWith("combustibleProps.", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.StartsWith("nutritionProps.", StringComparison.OrdinalIgnoreCase) ||
                fieldKey.StartsWith("server.spawnConditions.", StringComparison.OrdinalIgnoreCase)))
                return CommentPreservingJson.RemovePropertySentinel;
            if (Regex.IsMatch(fieldKey, @"^\d+\.value$", RegexOptions.CultureInvariant))
            {
                if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
                    return JToken.Parse(trimmed, RelaxedJson);
                if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pvInt))
                    return new JValue(pvInt);
                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double pvDbl))
                    return new JValue(pvDbl);
                if (bool.TryParse(trimmed, out bool pvBool))
                    return new JValue(pvBool);
                return new JValue(text);
            }
            if (existingValue?.Type is JTokenType.Integer or JTokenType.Float)
            {
                if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                    return new JValue(iv);
                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                    return new JValue(dv);
                throw new ArgumentException($"Field '{fieldKey}' expects a number, got '{text}'.");
            }
            if (existingValue?.Type == JTokenType.Boolean)
            {
                if (bool.TryParse(trimmed, out bool bv))
                    return new JValue(bv);
                throw new ArgumentException($"Field '{fieldKey}' expects true or false, got '{text}'.");
            }
            if (existingValue?.Type is JTokenType.Object or JTokenType.Array && (trimmed.StartsWith('{') || trimmed.StartsWith('[')))
                return JToken.Parse(trimmed, RelaxedJson);

            if (leaf is "resistance" or "lightabsorption" or "maxstacksize" or "durability" or "attackpower" or "tooltier"
                or "satiety" or "health" or "intoxication" or "weight" or "eyeheight" or "x" or "y" or "width" or "height" or "quantity" or "sealhours"
                or "burntemperature" or "burnduration" or "meltingpoint" or "meltingduration"
                or "maxhealth" or "currenthealth" or "movespeed" or "wanderchance" or "priority" or "triesperchunk"
                or "chance" or "mintemp" or "maxtemp" or "minrain" or "maxrain" or "minforest" or "maxforest" or "miny" or "maxy"
                or "avg" or "var" or "minratio" or "maxratio" or "minquantity" or "maxquantity" or "minlightlevel" or "maxlightlevel"
                or "texturewidth" or "textureheight")
            {
                if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intVal))
                    return new JValue(intVal);
                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double dblVal))
                    return new JValue(dblVal);
                throw new ArgumentException($"Field '{fieldKey}' expects a number, got '{text}'.");
            }
            if (leaf is "shapeless" or "isfood" or "withoremap" or "tryonlysurface" && bool.TryParse(trimmed, out bool boolVal))
                return new JValue(boolVal);
            return new JValue(text);
        }

        static JArray ParseVoxelPattern(string text)
        {
            var layers = new JArray();
            var currentRows = new List<string>();
            void FlushLayer()
            {
                if (currentRows.Count == 0) return;
                int expectedLen = currentRows[0].Length;
                foreach (var row in currentRows)
                {
                    if (row.Length != expectedLen)
                        throw new ArgumentException("Every row in a voxel pattern layer must have the same width.");
                    if (row.Any(c => c != '#' && c != '_'))
                        throw new ArgumentException("Voxel pattern rows may only contain '#' and '_' characters.");
                }
                layers.Add(new JArray(currentRows));
                currentRows.Clear();
            }
            foreach (var rawLine in (text ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line == "---")
                {
                    if (currentRows.Count == 0)
                        throw new ArgumentException("Empty layer before '---' in voxel pattern.");
                    FlushLayer();
                    continue;
                }
                currentRows.Add(line);
            }
            FlushLayer();
            if (layers.Count == 0)
                throw new ArgumentException("Voxel pattern requires at least one layer of '#' / '_' rows.");
            return layers;
        }

        public static void ValidateNewModId(string modId)
        {
            if (string.IsNullOrWhiteSpace(modId) || !ModIdRegex.IsMatch(modId))
                throw new ArgumentException("Mod ID must be 2–32 lowercase letters or digits starting with a letter (e.g. 'quickcraft').");
        }

        public static void ValidateNewFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !FolderRegex.IsMatch(folder))
                throw new ArgumentException("Folder name must use letters, digits, '-' or '_' (no spaces or path separators).");
        }

        public static void ValidateCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code) || !CodeRegex.IsMatch(code))
                throw new ArgumentException("Code must use lowercase letters, digits, or '-' starting with a letter (e.g. 'sunbrick').");
        }

        public static void ValidateSemVer(string version)
        {
            if (string.IsNullOrWhiteSpace(version) || !SemVerRegex.IsMatch(version))
                throw new ArgumentException($"Version '{version}' must follow SemVer like '0.0.1'.");
        }
    }
}
