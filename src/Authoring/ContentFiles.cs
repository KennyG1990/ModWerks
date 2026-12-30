using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsLive.Checks;

namespace VsLive.Authoring
{
    internal sealed record ContentBrowserItem(
        string Source,
        string Domain,
        string Path,
        string Kind,
        string Code,
        string DisplayName,
        int VariantCount,
        string ThumbnailPath);

    /// <summary>
    /// Unified Mod + read-only Vanilla asset index for the Content Browser, including PNG thumbnail
    /// resolution, vanilla-to-mod cloning with domain remapping, asset duplication, and safe deletion.
    /// </summary>
    internal static class ContentBrowserService
    {
        sealed record VanillaCache(string AssetsRoot, ContentBrowserItem[] Items, Dictionary<string, string> Lang);
        static VanillaCache cachedVanilla;
        static readonly object CacheGate = new();

        static readonly HashSet<string> TextureKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "textures", "texture", "texturesByType", "textureByType", "shape", "shapeByType", "shapeInventory"
        };

        public static List<ContentBrowserItem> Browse(
            string modDir,
            string gameDir,
            string source,
            string kind,
            string query,
            int limit = 100)
        {
            string normSource = string.IsNullOrWhiteSpace(source) ? "mod" : source.Trim().ToLowerInvariant();
            if (normSource is not ("mod" or "vanilla"))
                throw new ArgumentException($"Unsupported content browser source '{source}'. Use 'mod' or 'vanilla'.");
            string normKind = NormalizeKindFilter(kind);
            string q = (query ?? "").Trim();
            int safeLimit = Math.Clamp(limit, 1, 500);

            IEnumerable<ContentBrowserItem> pool = normSource == "vanilla"
                ? GetVanillaItems(gameDir)
                : BuildModItems(modDir, gameDir);

            if (normKind != "all")
                pool = pool.Where(i => MatchesKindFilter(i.Kind, normKind));

            if (!string.IsNullOrEmpty(q))
            {
                pool = pool.Where(i =>
                    i.Code.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    i.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    i.Path.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            return pool.Take(safeLimit).ToList();
        }

        static string NormalizeKindFilter(string kind)
        {
            var k = (kind ?? "all").Trim().ToLowerInvariant();
            return k switch
            {
                "" or "all" => "all",
                "block" or "blocks" or "blocktypes" => "block",
                "item" or "items" or "itemtypes" => "item",
                "creature" or "creatures" or "entity" or "entities" => "creature",
                "recipe" or "recipes" => "recipe",
                "patch" or "patches" => "patch",
                "media" => "media",
                "texture" or "textures" => "texture",
                "shape" or "shapes" => "shape",
                "sound" or "sounds" => "sound",
                "shader" or "shaders" => "shader",
                "worldgen" => "worldgen",
                "lang" => "lang",
                "character" or "characters" => "character",
                "trait" or "traits" => "trait",
                "characterclass" or "characterclasses" or "class" or "classes" => "characterclass",
                "code" or "cs" => "code",
                _ => k
            };
        }

        static bool MatchesKindFilter(string itemKind, string filterKind) => filterKind switch
        {
            "media" => itemKind is "texture" or "shape" or "sound" or "shader",
            "character" => itemKind is "trait" or "characterclass",
            _ => string.Equals(itemKind, filterKind, StringComparison.OrdinalIgnoreCase)
        };

        static IEnumerable<ContentBrowserItem> BuildModItems(string modDir, string gameDir)
        {
            if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
                yield break;
            var project = AssetModel.ReadProjectInfo(modDir);
            string modId = project?.ModId ?? Path.GetFileName(modDir).ToLowerInvariant();
            var langEn = ReadLangDictionary(Path.Combine(modDir, "assets", modId, "lang", "en.json"));
            var vanillaAssetsRoot = ResolveVanillaAssetsRoot(gameDir);

            var list = new List<ContentBrowserItem>();
            foreach (var file in Directory.GetFiles(modDir, "*", SearchOption.AllDirectories))
            {
                var rel = AssetModel.ForwardRel(modDir, file);
                var segs = rel.Split('/');
                if (segs.Any(s => s.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                                  s.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                                  s.StartsWith('.')))
                    continue;

                var ext = Path.GetExtension(file).ToLowerInvariant();
                bool isCode = ext == ".cs";
                if (!isCode && !AssetModel.IsSupportedAssetPath(file))
                    continue;

                string kind = isCode ? "code" : AssetModel.ClassifyAsset(rel);
                string domain = segs.Length >= 2 && string.Equals(segs[0], "assets", StringComparison.OrdinalIgnoreCase) ? segs[1] : modId;
                string shortName = Path.GetFileNameWithoutExtension(file);
                string code = shortName;
                string displayName = shortName;
                int variantCount = 1;
                string thumb = ext == ".png" ? file : null;

                if (ext == ".json" && kind is "block" or "item" or "creature")
                {
                    try
                    {
                        var parsed = JToken.Parse(File.ReadAllText(file, Encoding.UTF8), AssetModel.RelaxedJson) as JObject;
                        if (parsed != null)
                        {
                            var rawCode = ((string)AssetModel.GetIgnoreCase(parsed, "code") ?? shortName).Trim();
                            code = rawCode.Contains(':') ? rawCode : $"{domain}:{rawCode}";
                            var cleanShort = rawCode.Contains(':') ? rawCode[(rawCode.IndexOf(':') + 1)..] : rawCode;
                            var exp = VariantModel.ExpandVariants(parsed, domain, modDir, gameDir, 1);
                            variantCount = Math.Max(1, exp.TotalCount);
                            displayName = LookupDisplayName(kind, cleanShort, langEn) ?? shortName;
                            var texRef = ExtractFirstTextureRef(parsed, exp);
                            thumb = ResolveTexturePngPath(texRef, domain, modDir, vanillaAssetsRoot);
                        }
                    }
                    catch
                    {
                        // Keep listing malformed JSON so user can inspect and fix it.
                    }
                }
                else if (ext == ".json" && kind is "trait" or "characterclass")
                {
                    try
                    {
                        if (JToken.Parse(File.ReadAllText(file, Encoding.UTF8), AssetModel.RelaxedJson) is JArray arr)
                            variantCount = Math.Max(1, arr.Count);
                        code = kind == "trait" ? $"{domain}:traits" : $"{domain}:characterclasses";
                        displayName = kind == "trait" ? "Player Traits" : "Player Classes";
                    }
                    catch { }
                }
                else if (ext == ".json" && kind == "modinfo")
                {
                    code = modId;
                    displayName = project?.Name ?? shortName;
                    var iconPath = Path.Combine(modDir, "modicon.png");
                    if (File.Exists(iconPath)) thumb = iconPath;
                }

                list.Add(new ContentBrowserItem("mod", domain, rel, kind, code, displayName, variantCount, thumb));
            }

            foreach (var item in list.OrderBy(x => x.Kind).ThenBy(x => x.Code, StringComparer.OrdinalIgnoreCase))
                yield return item;
        }

        static string ResolveVanillaAssetsRoot(string gameDir)
        {
            if (string.IsNullOrWhiteSpace(gameDir)) return null;
            var assetsRoot = Path.Combine(Path.GetFullPath(gameDir), "assets");
            return Directory.Exists(assetsRoot) ? assetsRoot : null;
        }

        public static bool IsVanillaCached(string gameDir)
        {
            var assetsRoot = ResolveVanillaAssetsRoot(gameDir);
            if (assetsRoot == null) return true;
            lock (CacheGate)
                return cachedVanilla != null && string.Equals(cachedVanilla.AssetsRoot, assetsRoot, StringComparison.OrdinalIgnoreCase);
        }

        public static void WarmVanillaCache(string gameDir) => _ = GetVanillaCache(gameDir);

        static ContentBrowserItem[] GetVanillaItems(string gameDir) =>
            GetVanillaCache(gameDir)?.Items ?? Array.Empty<ContentBrowserItem>();

        static VanillaCache GetVanillaCache(string gameDir)
        {
            if (string.IsNullOrWhiteSpace(gameDir)) return null;
            var assetsRoot = Path.Combine(Path.GetFullPath(gameDir), "assets");
            if (!Directory.Exists(assetsRoot)) return null;

            lock (CacheGate)
            {
                if (cachedVanilla != null && string.Equals(cachedVanilla.AssetsRoot, assetsRoot, StringComparison.OrdinalIgnoreCase))
                    return cachedVanilla;

                var lang = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dom in new[] { "game", "survival", "creative" })
                {
                    foreach (var kv in ReadLangDictionary(Path.Combine(assetsRoot, dom, "lang", "en.json")))
                        lang.TryAdd(kv.Key, kv.Value);
                }

                var items = new List<ContentBrowserItem>();
                foreach (var dom in new[] { "survival", "game", "creative" })
                {
                    var domDir = Path.Combine(assetsRoot, dom);
                    if (!Directory.Exists(domDir)) continue;
                    foreach (var file in Directory.GetFiles(domDir, "*", SearchOption.AllDirectories))
                    {
                        if (!AssetModel.IsSupportedAssetPath(file)) continue;
                        var rel = AssetModel.ForwardRel(assetsRoot, file);
                        var kind = ClassifyVanillaAsset(rel);
                        if (kind == "json") continue;

                        string shortName = Path.GetFileNameWithoutExtension(file);
                        string code = shortName;
                        string displayName = shortName;
                        int variants = 1;
                        string thumb = Path.GetExtension(file).Equals(".png", StringComparison.OrdinalIgnoreCase) ? file : null;

                        if (kind is "block" or "item" or "creature")
                        {
                            try
                            {
                                var parsed = JToken.Parse(File.ReadAllText(file, Encoding.UTF8), AssetModel.RelaxedJson) as JObject;
                                if (parsed != null)
                                {
                                    var rawCode = ((string)AssetModel.GetIgnoreCase(parsed, "code") ?? shortName).Trim();
                                    var cleanShort = rawCode.Contains(':') ? rawCode[(rawCode.IndexOf(':') + 1)..] : rawCode;
                                    code = rawCode.Contains(':') ? rawCode : $"game:{cleanShort}";
                                    var exp = VariantModel.ExpandVariants(parsed, "game", null, gameDir, 1);
                                    variants = Math.Max(1, exp.TotalCount);
                                    displayName = LookupDisplayName(kind, cleanShort, lang) ?? shortName;
                                    var texRef = ExtractFirstTextureRef(parsed, exp);
                                    thumb = ResolveTexturePngPath(texRef, "game", null, assetsRoot);
                                }
                            }
                            catch { }
                        }

                        items.Add(new ContentBrowserItem("vanilla", dom, rel, kind, code, displayName, variants, thumb));
                    }
                }

                cachedVanilla = new VanillaCache(
                    assetsRoot,
                    items.OrderBy(x => x.Kind).ThenBy(x => x.Code, StringComparer.OrdinalIgnoreCase).ToArray(),
                    lang);
                return cachedVanilla;
            }
        }

        public static object CopyVanillaAssetToMod(
            string modDir,
            string gameDir,
            string vanillaPath,
            string newCode,
            AssetUndoHistory history,
            string dataPath = null)
        {
            var project = AssetModel.ReadProjectInfo(modDir) ?? throw new InvalidOperationException("Open a mod with modinfo.json before cloning vanilla assets.");
            if (string.IsNullOrWhiteSpace(gameDir))
                throw new DirectoryNotFoundException("Vintage Story installation folder is not configured.");
            var assetsRoot = Path.Combine(Path.GetFullPath(gameDir), "assets");
            var sourceFull = AssetModel.SafeResolveInside(assetsRoot, vanillaPath);
            if (!File.Exists(sourceFull))
                throw new FileNotFoundException($"Vanilla asset not found: {vanillaPath}", sourceFull);

            var normVanilla = AssetModel.ForwardRel(assetsRoot, sourceFull);
            if (!normVanilla.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Only JSON vanilla assets can be cloned directly: '{normVanilla}'.");

            var kind = ClassifyVanillaAsset(normVanilla);
            string subdir = kind switch
            {
                "block" => "blocktypes",
                "item" => "itemtypes",
                "creature" => "entities",
                "recipe" => "recipes/grid",
                "worldgen" => "worldgen",
                "patch" => "patches",
                _ => throw new ArgumentException($"Unsupported vanilla asset category '{kind}' for '{normVanilla}'.")
            };

            AssetModel.ValidateCode(newCode);
            var cleanNewCode = newCode.Trim().ToLowerInvariant();
            AssetRename.CheckNew(modDir, project.ModId, kind, cleanNewCode, dataPath);
            var targetRel = $"assets/{project.ModId}/{subdir}/{cleanNewCode}.json";
            var targetFull = AssetModel.SafeResolveInside(modDir, targetRel);
            if (File.Exists(targetFull))
                throw new InvalidOperationException($"Target asset already exists: {targetRel}");

            var root = JToken.Parse(CommentPreservingJson.StripUtf8Bom(File.ReadAllText(sourceFull, Encoding.UTF8)), AssetModel.RelaxedJson);
            string oldCode = Path.GetFileNameWithoutExtension(normVanilla);
            if (root is JObject obj)
            {
                oldCode = ((string)AssetModel.GetIgnoreCase(obj, "code") ?? oldCode).Trim();
                int c = oldCode.IndexOf(':');
                if (c >= 0) oldCode = oldCode[(c + 1)..];
                SetIgnoreCase(obj, "code", cleanNewCode);
                RemapVanillaReferences(obj, oldCode, project.ModId, cleanNewCode);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetFull));
            var jsonText = root.ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n";
            var bytes = new UTF8Encoding(false).GetBytes(jsonText);
            AssetUndoHistory.WriteAtomic(targetFull, bytes);

            var newDisplay = PrettyCode(cleanNewCode);
            string langKey = kind switch
            {
                "block" => $"block-{cleanNewCode}",
                "item" => $"item-{cleanNewCode}",
                "creature" => $"item-creature-{cleanNewCode}",
                _ => null
            };
            if (langKey != null)
                CommentPreservingJson.WriteLangEntry(modDir, project.ModId, "en", langKey, newDisplay, history);

            var findings = ModDoctor.Check(modDir).Select(f => f.ToString()).ToList();
            return new
            {
                ok = true,
                path = targetRel,
                fullPath = targetFull,
                kind,
                code = $"{project.ModId}:{cleanNewCode}",
                sourceVanillaPath = normVanilla,
                findings
            };
        }

        public static object DuplicateModAsset(string modDir, string relPath, string newCode, AssetUndoHistory history, string dataPath = null)
        {
            var project = AssetModel.ReadProjectInfo(modDir) ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");
            var sourceFull = AssetModel.SafeResolveInside(modDir, relPath);
            if (!File.Exists(sourceFull))
                throw new FileNotFoundException($"Asset not found: {relPath}", sourceFull);

            var normSource = AssetModel.ForwardRel(modDir, sourceFull);
            if (!normSource.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                !normSource.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Only mod JSON assets inside assets/ can be duplicated: '{normSource}'.");

            AssetModel.ValidateCode(newCode);
            var cleanNewCode = newCode.Trim().ToLowerInvariant();
            if (AssetModel.ReadProjectInfo(modDir) is { } mine) AssetRename.CheckNew(modDir, mine.ModId, AssetModel.ClassifyAsset(normSource), cleanNewCode, dataPath);
            var dirRel = Path.GetDirectoryName(normSource)?.Replace('\\', '/');
            var targetRel = string.IsNullOrEmpty(dirRel) ? $"{cleanNewCode}.json" : $"{dirRel}/{cleanNewCode}.json";
            var targetFull = AssetModel.SafeResolveInside(modDir, targetRel);
            if (File.Exists(targetFull))
                throw new InvalidOperationException($"Target asset already exists: {targetRel}");

            var sourceText = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(sourceFull, Encoding.UTF8));
            string oldCode = Path.GetFileNameWithoutExtension(normSource);
            try
            {
                if (JToken.Parse(sourceText, AssetModel.RelaxedJson) is JObject parsed)
                    oldCode = ((string)AssetModel.GetIgnoreCase(parsed, "code") ?? oldCode).Trim();
            }
            catch { }

            string nextText = sourceText;
            var kind = AssetModel.ClassifyAsset(normSource);
            if (kind is "block" or "item" or "creature")
                nextText = CommentPreservingJson.ApplyDirectKey(sourceText, "code", new JValue(cleanNewCode));

            Directory.CreateDirectory(Path.GetDirectoryName(targetFull));
            var bytes = new UTF8Encoding(false).GetBytes(nextText);
            AssetUndoHistory.WriteAtomic(targetFull, bytes);

            string langPrefix = kind switch
            {
                "block" => "block-",
                "item" => "item-",
                "creature" => "item-creature-",
                _ => null
            };
            if (langPrefix != null)
            {
                var oldEn = CommentPreservingJson.ReadLangEntry(modDir, project.ModId, "en", langPrefix + oldCode);
                var nextEn = string.IsNullOrWhiteSpace(oldEn) ? PrettyCode(cleanNewCode) : oldEn + " Copy";
                CommentPreservingJson.WriteLangEntry(modDir, project.ModId, "en", langPrefix + cleanNewCode, nextEn, history);
            }

            var findings = ModDoctor.Check(modDir).Select(f => f.ToString()).ToList();
            return new
            {
                ok = true,
                path = targetRel,
                fullPath = targetFull,
                kind,
                code = $"{project.ModId}:{cleanNewCode}",
                sourcePath = normSource,
                findings
            };
        }

        public static object DeleteModAsset(string modDir, string relPath, bool confirm)
        {
            if (!confirm)
                throw new ArgumentException("Set confirm=true to delete an asset from the mod.");
            var project = AssetModel.ReadProjectInfo(modDir) ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");
            var assetsDir = AssetModel.SafeResolveInside(modDir, "assets");
            var targetFull = AssetModel.SafeResolveInside(modDir, relPath);
            var normRel = AssetModel.ForwardRel(modDir, targetFull);

            if (!targetFull.StartsWith(assetsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Refusing to delete file outside assets/: '{normRel}'.");
            if (!File.Exists(targetFull))
                throw new FileNotFoundException($"Asset not found: {normRel}", targetFull);

            File.Delete(targetFull);
            var findings = ModDoctor.Check(modDir).Select(f => f.ToString()).ToList();
            return new { ok = true, deleted = normRel, modId = project.ModId, findings };
        }

        static string ClassifyVanillaAsset(string rel)
        {
            var norm = rel.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
            if (norm.Contains("/blocktypes/")) return "block";
            if (norm.Contains("/itemtypes/")) return "item";
            if (norm.Contains("/entities/")) return "creature";
            if (norm.Contains("/recipes/")) return "recipe";
            if (norm.Contains("/patches/")) return "patch";
            if (norm.Contains("/config/characterclasses.json") || norm.Contains("/config/characterclasses/")) return "characterclass";
            if (norm.Contains("/config/traits.json") || norm.Contains("/config/traits/")) return "trait";
            if (norm.Contains("/worldgen/")) return "worldgen";
            if (norm.Contains("/shaders/") || norm.Contains("/shaderincludes/") || norm.EndsWith(".vsh") || norm.EndsWith(".fsh") || norm.EndsWith(".glsl")) return "shader";
            if (norm.Contains("/shapes/") || norm.EndsWith(".gltf") || norm.EndsWith(".glb") || norm.EndsWith(".obj")) return "shape";
            if (norm.Contains("/textures/") || norm.EndsWith(".png")) return "texture";
            if (norm.Contains("/sounds/") || norm.EndsWith(".ogg")) return "sound";
            return "json";
        }

        static void RemapVanillaReferences(JObject root, string oldCode, string modId, string newCode)
        {
            RemapAssetProperties(root, oldCode, modId, newCode);
            if (AssetModel.GetIgnoreCase(root, "client") is JObject clientObj)
                RemapAssetProperties(clientObj, oldCode, modId, newCode);
            if (AssetModel.GetIgnoreCase(root, "server") is JObject serverObj)
                RemapAssetProperties(serverObj, oldCode, modId, newCode);

            if (AssetModel.GetPath(root, "attributes.handbook") is JObject hb &&
                AssetModel.GetIgnoreCase(hb, "groupBy") is JArray groupBy)
            {
                for (int i = 0; i < groupBy.Count; i++)
                {
                    if (groupBy[i]?.ToString() is string g &&
                        !string.IsNullOrEmpty(oldCode) &&
                        g.StartsWith(oldCode, StringComparison.OrdinalIgnoreCase))
                        groupBy[i] = newCode + g[oldCode.Length..];
                }
            }
        }

        static void RemapAssetProperties(JObject scope, string oldCode, string modId, string newCode)
        {
            foreach (var prop in scope.Properties().ToList())
            {
                if (TextureKeys.Contains(prop.Name))
                    RemapTextureOrShapeTree(prop.Value);
                else if (prop.Name.Equals("sounds", StringComparison.OrdinalIgnoreCase) ||
                         prop.Name.Equals("soundsByType", StringComparison.OrdinalIgnoreCase))
                    RemapAllStringsToGame(prop.Value);
                else if (prop.Name.Equals("variantgroups", StringComparison.OrdinalIgnoreCase) && prop.Value is JArray vgArr)
                {
                    foreach (var vg in vgArr.OfType<JObject>())
                    {
                        if (AssetModel.GetIgnoreCase(vg, "loadFromProperties") is JValue lv && lv.Value is string s)
                            SetIgnoreCase(vg, "loadFromProperties", PrefixGameIfBare(s));
                    }
                }
                else if (prop.Name.Equals("drops", StringComparison.OrdinalIgnoreCase) ||
                         prop.Name.Equals("dropsByType", StringComparison.OrdinalIgnoreCase))
                    RemapCodeTree(prop.Value, oldCode, modId, newCode);
                else if (prop.Name.Equals("combustibleProps", StringComparison.OrdinalIgnoreCase) ||
                         prop.Name.Equals("combustiblePropsByType", StringComparison.OrdinalIgnoreCase) ||
                         prop.Name.Equals("transitionableProps", StringComparison.OrdinalIgnoreCase))
                    RemapCodeTree(prop.Value, oldCode, modId, newCode);
            }
        }

        static void RemapTextureOrShapeTree(JToken tok)
        {
            if (tok is JObject obj)
            {
                foreach (var p in obj.Properties())
                {
                    if (p.Name.Equals("base", StringComparison.OrdinalIgnoreCase) && p.Value is JValue pv && pv.Value is string s)
                        p.Value = new JValue(PrefixGameIfBare(s));
                    else
                        RemapTextureOrShapeTree(p.Value);
                }
            }
            else if (tok is JArray arr)
            {
                foreach (var item in arr)
                    RemapTextureOrShapeTree(item);
            }
        }

        static void RemapAllStringsToGame(JToken tok)
        {
            if (tok is JObject obj)
            {
                foreach (var p in obj.Properties())
                {
                    if (p.Value is JValue pv && pv.Value is string s)
                        p.Value = new JValue(PrefixGameIfBare(s));
                    else
                        RemapAllStringsToGame(p.Value);
                }
            }
            else if (tok is JArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is JValue pv && pv.Value is string s)
                        arr[i] = new JValue(PrefixGameIfBare(s));
                    else
                        RemapAllStringsToGame(arr[i]);
                }
            }
        }

        static void RemapCodeTree(JToken tok, string oldCode, string modId, string newCode)
        {
            if (tok is JObject obj)
            {
                foreach (var p in obj.Properties())
                {
                    if (p.Name.Equals("code", StringComparison.OrdinalIgnoreCase) && p.Value is JValue pv && pv.Value is string s)
                    {
                        var trimmed = s.Trim();
                        if (!string.IsNullOrEmpty(oldCode) &&
                            (trimmed.Equals(oldCode, StringComparison.OrdinalIgnoreCase) ||
                             trimmed.StartsWith(oldCode + "-", StringComparison.OrdinalIgnoreCase)))
                            p.Value = new JValue($"{modId}:{newCode}{trimmed[oldCode.Length..]}");
                        else if (!trimmed.StartsWith('{') && !trimmed.Contains(':'))
                            p.Value = new JValue("game:" + trimmed);
                    }
                    else
                    {
                        RemapCodeTree(p.Value, oldCode, modId, newCode);
                    }
                }
            }
            else if (tok is JArray arr)
            {
                foreach (var item in arr)
                    RemapCodeTree(item, oldCode, modId, newCode);
            }
        }

        static string PrefixGameIfBare(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return value;
            var t = value.Trim();
            if (t.Contains(':') || t.StartsWith('{')) return t;
            return "game:" + t.TrimStart('/');
        }

        static void SetIgnoreCase(JObject obj, string key, string value)
        {
            var existing = obj.Properties().FirstOrDefault(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (existing != null) existing.Value = new JValue(value);
            else obj[key] = new JValue(value);
        }

        static string ExtractFirstTextureRef(JObject parsed, VariantExpansion exp)
        {
            static string TryFromTexMap(JObject map)
            {
                if (map == null) return null;
                foreach (var pref in new[] { "all", "sides", "up", "north", "south", "east", "west" })
                {
                    if (AssetModel.GetIgnoreCase(map, pref) is JObject sub &&
                        AssetModel.GetIgnoreCase(sub, "base") is JValue v && v.Value is string s)
                        return s;
                }
                foreach (var p in map.Properties())
                {
                    if (p.Value is JObject sub && AssetModel.GetIgnoreCase(sub, "base") is JValue v && v.Value is string s)
                        return s;
                }
                return null;
            }

            static string TryFromScope(JObject scope)
            {
                if (scope == null) return null;
                string hit = TryFromTexMap(AssetModel.GetIgnoreCase(scope, "textures") as JObject)
                    ?? (AssetModel.GetPath(scope, "texture.base") as JValue)?.Value as string;
                if (!string.IsNullOrEmpty(hit)) return hit;

                if (AssetModel.GetIgnoreCase(scope, "texturesByType") is JObject tbt)
                {
                    foreach (var entry in tbt.Properties())
                    {
                        hit = TryFromTexMap(entry.Value as JObject);
                        if (!string.IsNullOrEmpty(hit)) return hit;
                    }
                }
                if (AssetModel.GetIgnoreCase(scope, "textureByType") is JObject ibt)
                {
                    foreach (var entry in ibt.Properties())
                    {
                        if (entry.Value is JObject sub && AssetModel.GetIgnoreCase(sub, "base") is JValue v && v.Value is string s)
                            return s;
                    }
                }
                return null;
            }

            string candidate = TryFromScope(parsed)
                ?? TryFromScope(AssetModel.GetIgnoreCase(parsed, "client") as JObject);

            if (string.IsNullOrEmpty(candidate)) return null;
            if (candidate.Contains('{') && exp?.Groups != null)
            {
                foreach (var g in exp.Groups)
                {
                    if (!string.IsNullOrEmpty(g.Code) && g.States.Length > 0)
                        candidate = candidate.Replace("{" + g.Code + "}", g.States[0], StringComparison.OrdinalIgnoreCase);
                }
            }
            return candidate.Contains('*') || candidate.Contains('{') ? null : candidate;
        }

        static string ResolveTexturePngPath(string texRef, string defaultDomain, string modDir, string vanillaAssetsRoot)
        {
            if (string.IsNullOrWhiteSpace(texRef)) return null;
            var clean = texRef.Trim().Replace('\\', '/');
            int colon = clean.IndexOf(':');
            string domain = colon > 0 ? clean[..colon].ToLowerInvariant() : (defaultDomain ?? "game");
            string sub = colon >= 0 ? clean[(colon + 1)..] : clean;
            sub = sub.TrimStart('/');
            if (!sub.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                sub += ".png";
            if (sub.Contains("..", StringComparison.Ordinal)) return null;

            if (!string.IsNullOrWhiteSpace(modDir))
            {
                try
                {
                    var p = AssetModel.SafeResolveInside(modDir, $"assets/{domain}/textures/{sub}");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            if (!string.IsNullOrWhiteSpace(vanillaAssetsRoot))
            {
                var roots = domain == "game" ? new[] { "survival", "game", "creative" } : new[] { domain };
                foreach (var r in roots)
                {
                    try
                    {
                        var p = AssetModel.SafeResolveInside(vanillaAssetsRoot, $"{r}/textures/{sub}");
                        if (File.Exists(p)) return p;
                    }
                    catch { }
                }
            }
            return null;
        }

        static Dictionary<string, string> ReadLangDictionary(string langFile)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(langFile)) return dict;
            try
            {
                if (JToken.Parse(CommentPreservingJson.StripUtf8Bom(File.ReadAllText(langFile, Encoding.UTF8)), AssetModel.RelaxedJson) is JObject obj)
                {
                    foreach (var p in obj.Properties())
                    {
                        if (p.Value is JValue pv && pv.Value is string s)
                            dict.TryAdd(p.Name, s);
                    }
                }
            }
            catch { }
            return dict;
        }

        static string LookupDisplayName(string kind, string shortCode, Dictionary<string, string> lang)
        {
            if (lang == null || string.IsNullOrEmpty(shortCode)) return null;
            string prefix = kind switch
            {
                "block" => "block-",
                "item" => "item-",
                "creature" => "item-creature-",
                _ => null
            };
            if (prefix == null) return null;
            if (lang.TryGetValue(prefix + shortCode, out var exact)) return exact;
            var hit = lang.Keys.FirstOrDefault(k => k.StartsWith(prefix + shortCode + "-", StringComparison.OrdinalIgnoreCase));
            return hit != null ? lang[hit] : null;
        }

        static string PrettyCode(string code) =>
            string.Join(" ", (code ?? "").Split('-', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }
}
