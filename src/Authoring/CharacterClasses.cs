using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsLive.Checks;
using SysJsonNode = System.Text.Json.Nodes.JsonNode;

namespace VsLive.Authoring
{
    internal sealed record TraitEntry(
        string Code,
        string Type,
        Dictionary<string, double> Attributes,
        string DisplayNameEn);

    internal sealed record CharacterGearEntry(string Type, string Code, JObject ExtraProps = null);

    internal sealed record CharacterClassEntry(
        string Code,
        bool Enabled,
        string[] Traits,
        CharacterGearEntry[] Gear,
        string DisplayNameEn,
        string DescriptionEn);

    internal sealed record CharacterConfigSummary(
        string ModId,
        string TraitsPath,
        string ClassesPath,
        TraitEntry[] Traits,
        CharacterClassEntry[] Classes,
        string[] VanillaTraitCodes,
        string[] Warnings);

    /// <summary>
    /// Reads, validates (against mod + vanilla trait catalogs), and updates player traits and character classes.
    /// </summary>
    internal static class CharacterConfigService
    {
        static readonly object VanillaCacheGate = new();
        static string cachedGameDir;
        static string[] cachedVanillaTraits;

        public static string[] ReadVanillaTraitCodes(string gameDir)
        {
            if (string.IsNullOrWhiteSpace(gameDir))
                return Array.Empty<string>();
            var fullGameDir = Path.GetFullPath(gameDir);
            lock (VanillaCacheGate)
            {
                if (cachedVanillaTraits != null && string.Equals(cachedGameDir, fullGameDir, StringComparison.OrdinalIgnoreCase))
                    return cachedVanillaTraits;

                var path = Path.Combine(fullGameDir, "assets", "survival", "config", "traits.json");
                if (!File.Exists(path))
                    return cachedVanillaTraits = Array.Empty<string>();
                try
                {
                    var text = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(path, Encoding.UTF8));
                    var arr = JToken.Parse(text, AssetModel.RelaxedJson) as JArray;
                    cachedGameDir = fullGameDir;
                    return cachedVanillaTraits = arr?
                        .OfType<JObject>()
                        .Select(o => ((string)AssetModel.GetIgnoreCase(o, "code") ?? "").Trim())
                        .Where(s => !string.IsNullOrEmpty(s))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                        .ToArray() ?? Array.Empty<string>();
                }
                catch
                {
                    return Array.Empty<string>();
                }
            }
        }

        static string ResolveConfigRelPath(string modDir, string modId, string overrideRelPath, string expectedKind, string defaultFileName)
        {
            if (!string.IsNullOrWhiteSpace(overrideRelPath))
            {
                var full = AssetModel.SafeResolveInside(modDir, overrideRelPath);
                var norm = AssetModel.ForwardRel(modDir, full);
                if (string.Equals(AssetModel.ClassifyAsset(norm), expectedKind, StringComparison.OrdinalIgnoreCase))
                    return norm;
            }
            return $"assets/{modId}/config/{defaultFileName}";
        }

        public static CharacterConfigSummary Load(string modDir, string gameDir, string activeRelPath = null)
        {
            var info = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");

            string traitsRel = ResolveConfigRelPath(modDir, info.ModId, activeRelPath, "trait", "traits.json");
            string classesRel = ResolveConfigRelPath(modDir, info.ModId, activeRelPath, "characterclass", "characterclasses.json");
            string traitsFull = AssetModel.SafeResolveInside(modDir, traitsRel);
            string classesFull = AssetModel.SafeResolveInside(modDir, classesRel);

            var warnings = new List<string>();
            var traits = new List<TraitEntry>();
            if (File.Exists(traitsFull))
            {
                var token = JToken.Parse(CommentPreservingJson.StripUtf8Bom(File.ReadAllText(traitsFull, Encoding.UTF8)), AssetModel.RelaxedJson);
                var items = token is JArray ta ? ta.OfType<JObject>() : token is JObject to ? new[] { to } : Array.Empty<JObject>();
                foreach (var obj in items)
                {
                    var code = ((string)AssetModel.GetIgnoreCase(obj, "code") ?? "").Trim();
                    var trType = ((string)AssetModel.GetIgnoreCase(obj, "type") ?? "positive").Trim().ToLowerInvariant();
                    var attrs = new Dictionary<string, double>(StringComparer.Ordinal);
                    if (AssetModel.GetIgnoreCase(obj, "attributes") is JObject attrObj)
                    {
                        foreach (var p in attrObj.Properties())
                        {
                            if (p.Value is JValue jv && double.TryParse(Convert.ToString(jv.Value, CultureInfo.InvariantCulture),
                                NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) && double.IsFinite(dv))
                                attrs[p.Name] = dv;
                            else
                                warnings.Add($"Trait '{code}' attribute '{p.Name}' is not numeric.");
                        }
                    }
                    else
                    {
                        warnings.Add($"Trait '{code}' is missing an 'attributes' object.");
                    }
                    var en = CommentPreservingJson.ReadLangEntry(modDir, info.ModId, "en", "game:trait-" + code);
                    traits.Add(new TraitEntry(code, trType, attrs, en));
                }
            }

            var vanillaTraits = ReadVanillaTraitCodes(gameDir);
            var knownTraits = new HashSet<string>(vanillaTraits, StringComparer.Ordinal);
            foreach (var tr in traits)
                if (!string.IsNullOrEmpty(tr.Code)) knownTraits.Add(tr.Code);

            var classes = new List<CharacterClassEntry>();
            if (File.Exists(classesFull))
            {
                var token = JToken.Parse(CommentPreservingJson.StripUtf8Bom(File.ReadAllText(classesFull, Encoding.UTF8)), AssetModel.RelaxedJson);
                var items = token is JArray ca ? ca.OfType<JObject>() : token is JObject co ? new[] { co } : Array.Empty<JObject>();
                foreach (var obj in items)
                {
                    var code = ((string)AssetModel.GetIgnoreCase(obj, "code") ?? "").Trim();
                    var enabledTok = AssetModel.GetIgnoreCase(obj, "enabled");
                    bool enabled = enabledTok == null || (enabledTok.Type == JTokenType.Boolean && enabledTok.Value<bool>());
                    var traitCodes = (AssetModel.GetIgnoreCase(obj, "traits") as JArray)?
                        .Select(t => t?.ToString()?.Trim())
                        .Where(s => !string.IsNullOrEmpty(s))
                        .ToArray() ?? Array.Empty<string>();
                    if (enabled && vanillaTraits.Length > 0)
                    {
                        foreach (var tc in traitCodes)
                            if (!knownTraits.Contains(tc))
                                warnings.Add($"Class '{code}' references unknown trait '{tc}'.");
                    }

                    var gear = new List<CharacterGearEntry>();
                    if (AssetModel.GetIgnoreCase(obj, "gear") is JArray gearArr)
                    {
                        foreach (var g in gearArr.OfType<JObject>())
                        {
                            var gType = ((string)AssetModel.GetIgnoreCase(g, "type") ?? "item").Trim().ToLowerInvariant();
                            var gCode = ((string)AssetModel.GetIgnoreCase(g, "code") ?? "").Trim();
                            if (!string.IsNullOrEmpty(gCode))
                            {
                                var extra = new JObject();
                                foreach (var gp in g.Properties())
                                    if (!gp.Name.Equals("type", StringComparison.OrdinalIgnoreCase) &&
                                        !gp.Name.Equals("code", StringComparison.OrdinalIgnoreCase))
                                        extra[gp.Name] = gp.Value.DeepClone();
                                gear.Add(new CharacterGearEntry(gType, gCode, extra.Count > 0 ? extra : null));
                            }
                        }
                    }

                    var nameEn = CommentPreservingJson.ReadLangEntry(modDir, info.ModId, "en", "game:characterclass-" + code);
                    var descEn = CommentPreservingJson.ReadLangEntry(modDir, info.ModId, "en", "game:characterdesc-" + code);
                    classes.Add(new CharacterClassEntry(code, enabled, traitCodes, gear.ToArray(), nameEn, descEn));
                }
            }

            return new CharacterConfigSummary(
                info.ModId,
                File.Exists(traitsFull) ? traitsRel : null,
                File.Exists(classesFull) ? classesRel : null,
                traits.ToArray(),
                classes.ToArray(),
                vanillaTraits,
                warnings.Distinct(StringComparer.Ordinal).ToArray());
        }

        public static CharacterConfigSummary SaveTraits(
            string modDir,
            string gameDir,
            IReadOnlyList<TraitEntry> traits,
            AssetUndoHistory history,
            string targetRelPath = null)
        {
            var info = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");
            if (traits == null || traits.Count == 0)
                throw new ArgumentException("At least one trait entry is required.");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var validated = new List<(string Code, string Type, JObject Attrs)>();
            var langEdits = new List<(string Key, string Value)>();

            foreach (var tr in traits)
            {
                var code = (tr.Code ?? "").Trim().ToLowerInvariant();
                AssetModel.ValidateCode(code);
                if (!seen.Add(code))
                    throw new ArgumentException($"Duplicate trait code '{code}'.");
                var trType = string.IsNullOrWhiteSpace(tr.Type) ? "positive" : tr.Type.Trim().ToLowerInvariant();
                if (trType is not ("positive" or "negative" or "mixed"))
                    throw new ArgumentException($"Invalid trait type '{trType}' for '{code}'. Use positive, negative, or mixed.");

                var attrObj = new JObject();
                if (tr.Attributes != null)
                {
                    foreach (var (k, v) in tr.Attributes)
                    {
                        if (string.IsNullOrWhiteSpace(k)) continue;
                        if (!double.IsFinite(v))
                            throw new ArgumentException($"Trait '{code}' attribute '{k}' must be finite.");
                        attrObj[k.Trim()] = v;
                    }
                }
                if (attrObj.Count == 0)
                    throw new ArgumentException($"Trait '{code}' must define at least one numeric attribute.");

                validated.Add((code, trType, attrObj));

                var existingEn = CommentPreservingJson.ReadLangEntry(modDir, info.ModId, "en", "game:trait-" + code);
                var label = !string.IsNullOrWhiteSpace(tr.DisplayNameEn)
                    ? tr.DisplayNameEn
                    : (!string.IsNullOrWhiteSpace(existingEn) ? existingEn : DefaultTraitLangLabel(code, trType));
                langEdits.Add(("game:trait-" + code, label));
            }

            var relPath = ResolveConfigRelPath(modDir, info.ModId, targetRelPath, "trait", "traits.json");
            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
            var oldBytes = File.Exists(fullPath) ? File.ReadAllBytes(fullPath) : null;

            string nextText = null;
            if (oldBytes != null)
            {
                var oldText = CommentPreservingJson.StripUtf8Bom(Encoding.UTF8.GetString(oldBytes));
                if (JToken.Parse(oldText, AssetModel.RelaxedJson) is JArray oldArr)
                {
                    var currentText = oldText;
                    var currentItems = oldArr
                        .Select(t => (
                            Code: t is JObject o ? ((string)AssetModel.GetIgnoreCase(o, "code") ?? "").Trim().ToLowerInvariant() : "",
                            Obj: t as JObject))
                        .ToList();

                    for (int i = currentItems.Count - 1; i >= 0; i--)
                    {
                        if (string.IsNullOrEmpty(currentItems[i].Code) || !seen.Contains(currentItems[i].Code))
                        {
                            currentText = CommentPreservingJson.RemoveRootArrayElement(currentText, i);
                            currentItems.RemoveAt(i);
                        }
                    }

                    foreach (var (code, trType, attrObj) in validated)
                    {
                        int idx = currentItems.FindIndex(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0 && currentItems[idx].Obj is { } exObj)
                        {
                            var updates = new List<KeyValuePair<string, JToken>>();
                            var exType = ((string)AssetModel.GetIgnoreCase(exObj, "type") ?? "").Trim().ToLowerInvariant();
                            if (!string.Equals(exType, trType, StringComparison.Ordinal))
                                updates.Add(new KeyValuePair<string, JToken>($"{idx}.type", new JValue(trType)));

                            if (AssetModel.GetIgnoreCase(exObj, "attributes") is JObject exAttrs)
                            {
                                foreach (var ep in exAttrs.Properties())
                                {
                                    if (!attrObj.TryGetValue(ep.Name, StringComparison.OrdinalIgnoreCase, out _))
                                        updates.Add(new KeyValuePair<string, JToken>($"{idx}.attributes.{ep.Name}", CommentPreservingJson.RemovePropertySentinel));
                                }
                                foreach (var ap in attrObj.Properties())
                                {
                                    if (!exAttrs.TryGetValue(ap.Name, StringComparison.OrdinalIgnoreCase, out var exVal) ||
                                        !JToken.DeepEquals(exVal, ap.Value))
                                        updates.Add(new KeyValuePair<string, JToken>($"{idx}.attributes.{ap.Name}", ap.Value.DeepClone()));
                                }
                            }
                            else
                            {
                                updates.Add(new KeyValuePair<string, JToken>($"{idx}.attributes", attrObj));
                            }

                            if (updates.Count > 0)
                                currentText = CommentPreservingJson.ApplyUpdates(currentText, updates);
                        }
                        else
                        {
                            var newObj = new JObject
                            {
                                ["code"] = code,
                                ["type"] = trType,
                                ["attributes"] = attrObj
                            };
                            currentText = CommentPreservingJson.AppendRootArrayElement(currentText, newObj);
                            currentItems.Add((code, newObj));
                        }
                    }

                    nextText = currentText;
                }
            }

            if (nextText == null)
            {
                var arr = new JArray(validated.Select(v => new JObject
                {
                    ["code"] = v.Code,
                    ["type"] = v.Type,
                    ["attributes"] = v.Attrs
                }));
                nextText = arr.ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n";
            }

            var nextBytes = new UTF8Encoding(false).GetBytes(nextText);
            if (oldBytes == null || !oldBytes.AsSpan().SequenceEqual(nextBytes))
            {
                if (oldBytes != null) history?.RecordEdit(fullPath, oldBytes, nextBytes);
                AssetUndoHistory.WriteAtomic(fullPath, nextBytes);
            }

            foreach (var (k, v) in langEdits)
                CommentPreservingJson.WriteLangEntry(modDir, info.ModId, "en", k, v, history);

            return Load(modDir, gameDir, relPath);
        }

        public static CharacterConfigSummary SaveClasses(
            string modDir,
            string gameDir,
            IReadOnlyList<CharacterClassEntry> classes,
            AssetUndoHistory history,
            bool validateTraits = true,
            string targetRelPath = null)
        {
            var info = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");
            if (classes == null || classes.Count == 0)
                throw new ArgumentException("At least one character class entry is required.");

            var relPath = ResolveConfigRelPath(modDir, info.ModId, targetRelPath, "characterclass", "characterclasses.json");
            var current = Load(modDir, gameDir, relPath);
            var validTraits = new HashSet<string>(current.VanillaTraitCodes, StringComparer.Ordinal);
            foreach (var t in current.Traits)
                validTraits.Add(t.Code);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var validated = new List<(string Code, bool Enabled, JArray Traits, CharacterGearEntry[] Gear)>();
            var langEdits = new List<(string Key, string Value)>();

            foreach (var cls in classes)
            {
                var code = (cls.Code ?? "").Trim().ToLowerInvariant();
                AssetModel.ValidateCode(code);
                if (!seen.Add(code))
                    throw new ArgumentException($"Duplicate character class code '{code}'.");

                var traitArr = new JArray();
                foreach (var tc in cls.Traits ?? Array.Empty<string>())
                {
                    var cleanTc = (tc ?? "").Trim();
                    if (string.IsNullOrEmpty(cleanTc)) continue;
                    if (validateTraits && cls.Enabled && validTraits.Count > 0 && !validTraits.Contains(cleanTc))
                        throw new ArgumentException($"Character class '{code}' references unknown trait '{cleanTc}'.");
                    traitArr.Add(cleanTc);
                }

                var gearSrc = cls.Gear is { Length: > 0 } ? cls.Gear : DefaultGear();
                var cleanGear = gearSrc
                    .Where(g => !string.IsNullOrWhiteSpace(g?.Code))
                    .Select(g => new CharacterGearEntry(
                        string.Equals(g.Type, "block", StringComparison.OrdinalIgnoreCase) ? "block" : "item",
                        g.Code.Trim(),
                        g.ExtraProps))
                    .ToArray();
                validated.Add((code, cls.Enabled, traitArr, cleanGear));

                var existingName = CommentPreservingJson.ReadLangEntry(modDir, info.ModId, "en", "game:characterclass-" + code);
                var nameVal = !string.IsNullOrWhiteSpace(cls.DisplayNameEn)
                    ? cls.DisplayNameEn
                    : (!string.IsNullOrWhiteSpace(existingName) ? existingName : PrettyName(code));
                langEdits.Add(("game:characterclass-" + code, nameVal));

                if (!string.IsNullOrWhiteSpace(cls.DescriptionEn))
                    langEdits.Add(("game:characterdesc-" + code, cls.DescriptionEn));
            }

            static JArray BuildGearArray(CharacterGearEntry[] entries, JArray existingGear)
            {
                var pool = existingGear?.OfType<JObject>().ToList() ?? new List<JObject>();
                var outArr = new JArray();
                foreach (var g in entries)
                {
                    int matchIdx = pool.FindIndex(po =>
                        string.Equals((string)AssetModel.GetIgnoreCase(po, "type") ?? "item", g.Type, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(((string)AssetModel.GetIgnoreCase(po, "code") ?? "").Trim(), g.Code, StringComparison.OrdinalIgnoreCase));
                    JObject itemObj;
                    if (matchIdx >= 0)
                    {
                        itemObj = (JObject)pool[matchIdx].DeepClone();
                        pool.RemoveAt(matchIdx);
                    }
                    else
                    {
                        itemObj = new JObject();
                    }
                    itemObj["type"] = g.Type;
                    itemObj["code"] = g.Code;
                    if (g.ExtraProps != null)
                    {
                        foreach (var ep in g.ExtraProps.Properties())
                            if (!ep.Name.Equals("type", StringComparison.OrdinalIgnoreCase) &&
                                !ep.Name.Equals("code", StringComparison.OrdinalIgnoreCase))
                                itemObj[ep.Name] = ep.Value.DeepClone();
                    }
                    outArr.Add(itemObj);
                }
                return outArr;
            }

            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
            var oldBytes = File.Exists(fullPath) ? File.ReadAllBytes(fullPath) : null;

            string nextText = null;
            if (oldBytes != null)
            {
                var oldText = CommentPreservingJson.StripUtf8Bom(Encoding.UTF8.GetString(oldBytes));
                if (JToken.Parse(oldText, AssetModel.RelaxedJson) is JArray oldArr)
                {
                    var currentText = oldText;
                    var currentItems = oldArr
                        .Select(t => (
                            Code: t is JObject o ? ((string)AssetModel.GetIgnoreCase(o, "code") ?? "").Trim().ToLowerInvariant() : "",
                            Obj: t as JObject))
                        .ToList();

                    for (int i = currentItems.Count - 1; i >= 0; i--)
                    {
                        if (string.IsNullOrEmpty(currentItems[i].Code) || !seen.Contains(currentItems[i].Code))
                        {
                            currentText = CommentPreservingJson.RemoveRootArrayElement(currentText, i);
                            currentItems.RemoveAt(i);
                        }
                    }

                    foreach (var (code, enabled, traitArr, cleanGear) in validated)
                    {
                        int idx = currentItems.FindIndex(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0 && currentItems[idx].Obj is { } exObj)
                        {
                            var updates = new List<KeyValuePair<string, JToken>>();
                            var exEnabled = AssetModel.GetIgnoreCase(exObj, "enabled");
                            if (exEnabled == null || exEnabled.Type != JTokenType.Boolean || exEnabled.Value<bool>() != enabled)
                                updates.Add(new KeyValuePair<string, JToken>($"{idx}.enabled", new JValue(enabled)));

                            var exTraits = AssetModel.GetIgnoreCase(exObj, "traits") as JArray;
                            if (exTraits == null || !JToken.DeepEquals(exTraits, traitArr))
                                updates.Add(new KeyValuePair<string, JToken>($"{idx}.traits", traitArr));

                            var exGear = AssetModel.GetIgnoreCase(exObj, "gear") as JArray;
                            var gearArr = BuildGearArray(cleanGear, exGear);
                            if (exGear == null || !JToken.DeepEquals(exGear, gearArr))
                                updates.Add(new KeyValuePair<string, JToken>($"{idx}.gear", gearArr));

                            if (updates.Count > 0)
                                currentText = CommentPreservingJson.ApplyUpdates(currentText, updates);
                        }
                        else
                        {
                            var newObj = new JObject
                            {
                                ["enabled"] = enabled,
                                ["code"] = code,
                                ["traits"] = traitArr,
                                ["gear"] = BuildGearArray(cleanGear, null)
                            };
                            currentText = CommentPreservingJson.AppendRootArrayElement(currentText, newObj);
                            currentItems.Add((code, newObj));
                        }
                    }

                    nextText = currentText;
                }
            }

            if (nextText == null)
            {
                var arr = new JArray(validated.Select(v => new JObject
                {
                    ["enabled"] = v.Enabled,
                    ["code"] = v.Code,
                    ["traits"] = v.Traits,
                    ["gear"] = BuildGearArray(v.Gear, null)
                }));
                nextText = arr.ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n";
            }

            var nextBytes = new UTF8Encoding(false).GetBytes(nextText);
            if (oldBytes == null || !oldBytes.AsSpan().SequenceEqual(nextBytes))
            {
                if (oldBytes != null) history?.RecordEdit(fullPath, oldBytes, nextBytes);
                AssetUndoHistory.WriteAtomic(fullPath, nextBytes);
            }

            foreach (var (k, v) in langEdits)
                CommentPreservingJson.WriteLangEntry(modDir, info.ModId, "en", k, v, history);

            return Load(modDir, gameDir, relPath);
        }

        public static string FormatAttributesInline(Dictionary<string, double> attrs) =>
            attrs == null || attrs.Count == 0
                ? ""
                : string.Join(", ", attrs.Select(kv => $"{kv.Key}={kv.Value.ToString(CultureInfo.InvariantCulture)}"));

        public static Dictionary<string, double> ParseAttributesInline(string text)
        {
            var dict = new Dictionary<string, double>(StringComparer.Ordinal);
            var trimmed = (text ?? "").Trim();
            if (trimmed.Length == 0) return dict;
            if (trimmed.StartsWith('{'))
            {
                var obj = JToken.Parse(trimmed, AssetModel.RelaxedJson) as JObject
                    ?? throw new ArgumentException("Trait attributes JSON must be an object.");
                foreach (var p in obj.Properties())
                {
                    if (p.Value is JValue jv && double.TryParse(Convert.ToString(jv.Value, CultureInfo.InvariantCulture),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) && double.IsFinite(dv))
                        dict[p.Name] = dv;
                    else
                        throw new ArgumentException($"Trait attribute '{p.Name}' must be a finite number.");
                }
                return dict;
            }
            foreach (var part in trimmed.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int sep = part.IndexOf('=');
                if (sep <= 0) sep = part.IndexOf(':');
                if (sep <= 0)
                    throw new ArgumentException($"Attribute '{part.Trim()}' must use 'name=value' (e.g. walkspeed=0.2).");
                var k = part[..sep].Trim();
                var vText = part[(sep + 1)..].Trim();
                if (!double.TryParse(vText, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) || !double.IsFinite(val))
                    throw new ArgumentException($"Attribute '{k}' expects a number, got '{vText}'.");
                dict[k] = val;
            }
            return dict;
        }

        public static string FormatGearInline(CharacterGearEntry[] gear) =>
            gear == null || gear.Length == 0
                ? ""
                : string.Join(", ", gear.Select(g => g.Type == "block" ? "block:" + g.Code : g.Code));

        public static CharacterGearEntry[] ParseGearInline(string text)
        {
            var list = new List<CharacterGearEntry>();
            foreach (var part in (text ?? "").Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var raw = part.Trim();
                if (raw.Length == 0) continue;
                string gType = "item";
                string gCode = raw;
                if (raw.StartsWith("block:", StringComparison.OrdinalIgnoreCase))
                {
                    gType = "block";
                    gCode = raw["block:".Length..].Trim();
                }
                else if (raw.StartsWith("item:", StringComparison.OrdinalIgnoreCase))
                {
                    gType = "item";
                    gCode = raw["item:".Length..].Trim();
                }
                if (!string.IsNullOrEmpty(gCode))
                    list.Add(new CharacterGearEntry(gType, gCode));
            }
            return list.ToArray();
        }

        public static string[] ParseCodeList(string text) =>
            (text ?? "").Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        public static CharacterGearEntry[] DefaultGear() => new[]
        {
            new CharacterGearEntry("item", "game:clothes-upperbody-commoner-shirt"),
            new CharacterGearEntry("item", "game:clothes-lowerbody-commoner-trousers"),
            new CharacterGearEntry("item", "game:clothes-foot-commoner-boots"),
        };

        public static string DefaultTraitLangLabel(string code, string trType)
        {
            string color = trType?.ToLowerInvariant() switch
            {
                "negative" => "#ff8484",
                "mixed" => "#ffe084",
                _ => "#84ff84"
            };
            return $"<font color=\"{color}\">• {PrettyName(code)} </font>";
        }

        public static string PrettyName(string code) =>
            string.Join(" ", (code ?? "").Split(new[] { '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => char.ToUpperInvariant(p[0]) + p[1..]));

        public static JObject ParseSysJsonObject(SysJsonNode node)
        {
            if (node == null) return null;
            var parsed = JToken.Parse(node.ToJsonString(), AssetModel.RelaxedJson);
            return parsed as JObject
                ?? throw new ArgumentException("Expected a JSON object for 'props'.");
        }
    }
}
