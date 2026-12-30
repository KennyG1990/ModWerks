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
    internal sealed record WorldConfigAttrSummary(
        string Code,
        string Category,
        string DataType,
        string DefaultValue,
        string[] Values,
        string[] Names,
        bool OnCustomizeScreen,
        bool OnlyDuringWorldCreate,
        string LabelEn,
        string LabelFr,
        string DescriptionEn);

    internal sealed record WorldConfigState(
        bool Exists,
        string Path,
        int PlayStyleCount,
        WorldConfigAttrSummary[] Attributes,
        string[] Findings);

    /// <summary>
    /// Reads and updates root worldconfig.json plus EN/FR worldconfig localization files safely with
    /// ModDoctor VSL011 guarantees and undo history.
    /// </summary>
    internal static class WorldConfigService
    {
        static readonly Regex CodeRx = new(@"\A[A-Za-z][A-Za-z0-9_-]*\z", RegexOptions.Compiled);
        static readonly HashSet<string> ValidDataTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "bool", "intinput", "doubleinput", "intrange", "doublerange", "string", "dropdown", "stringrange"
        };

        public static string LangPath(string modDir, string modId, string locale)
        {
            string safeModId = (modId ?? "").Trim().ToLowerInvariant();
            string safeLoc = (locale ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(safeModId) || safeModId.IndexOfAny(new[] { '/', '\\', '.' }) >= 0)
                throw new ArgumentException($"Invalid modId '{modId}' for worldconfig lang path.");
            if (string.IsNullOrEmpty(safeLoc) || safeLoc.IndexOfAny(new[] { '/', '\\', '.' }) >= 0)
                throw new ArgumentException($"Invalid locale '{locale}' for worldconfig lang path.");
            return AssetModel.SafeResolveInside(modDir, $"assets/game/lang/{safeModId}/worldconfig-{safeLoc}.json");
        }

        public static WorldConfigState Load(string modDir)
        {
            var project = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("Open a valid mod with modinfo.json before inspecting worldconfig.");
            var wcPath = AssetModel.SafeResolveInside(modDir, "worldconfig.json");
            var findings = ModDoctor.Check(modDir).Select(f => f.ToString()).ToArray();
            if (!File.Exists(wcPath))
                return new WorldConfigState(false, wcPath, 0, Array.Empty<WorldConfigAttrSummary>(), findings);

            var raw = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(wcPath, Encoding.UTF8));
            var root = JToken.Parse(raw, AssetModel.RelaxedJson) as JObject
                ?? throw new InvalidDataException("worldconfig.json must be a JSON object.");
            var ps = AssetModel.GetIgnoreCase(root, "playStyles") as JArray;
            var attrs = AssetModel.GetIgnoreCase(root, "worldConfigAttributes") as JArray ?? new JArray();

            var enMap = ReadLangMap(LangPath(modDir, project.ModId, "en"));
            var frMap = ReadLangMap(LangPath(modDir, project.ModId, "fr"));

            var list = new List<WorldConfigAttrSummary>();
            foreach (var item in attrs.OfType<JObject>())
            {
                string code = ((string)AssetModel.GetIgnoreCase(item, "code") ?? "").Trim();
                if (string.IsNullOrEmpty(code)) continue;
                string cat = ((string)AssetModel.GetIgnoreCase(item, "category") ?? "").Trim();
                string dt = ((string)AssetModel.GetIgnoreCase(item, "dataType") ?? "string").Trim();
                var defTok = AssetModel.GetIgnoreCase(item, "default");
                string defVal = defTok == null ? "" : (defTok.Type == JTokenType.Boolean ? (defTok.Value<bool>() ? "true" : "false") : defTok.ToString());
                var vals = (AssetModel.GetIgnoreCase(item, "values") as JArray)?.Select(x => x.ToString()).ToArray() ?? Array.Empty<string>();
                var names = (AssetModel.GetIgnoreCase(item, "names") as JArray)?.Select(x => x.ToString()).ToArray() ?? Array.Empty<string>();
                bool onCust = AssetModel.GetIgnoreCase(item, "onCustomizeScreen")?.Value<bool>() ?? true;
                bool onlyCreate = AssetModel.GetIgnoreCase(item, "onlyDuringWorldCreate")?.Value<bool>() ?? false;

                list.Add(new WorldConfigAttrSummary(
                    code,
                    cat,
                    dt,
                    defVal,
                    vals,
                    names,
                    onCust,
                    onlyCreate,
                    enMap.GetValueOrDefault("worldattribute-" + code) ?? "",
                    frMap.GetValueOrDefault("worldattribute-" + code) ?? "",
                    enMap.GetValueOrDefault("worldattribute-" + code + "-desc") ?? ""));
            }

            return new WorldConfigState(true, wcPath, ps?.Count ?? 0, list.ToArray(), findings);
        }

        public static (string RelPath, string FullPath, string Code, WorldConfigState State) UpsertAttribute(
            string modDir, JsonObject spec, AssetUndoHistory history)
        {
            var project = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("Open a valid mod with modinfo.json before editing worldconfig.json.");
            string modId = project.ModId.Trim().ToLowerInvariant();

            string code = (Str(spec, "code") ?? $"{modId}Setting").Trim();
            if (!CodeRx.IsMatch(code))
                throw new ArgumentException($"Invalid worldconfig code '{code}'. Start with a letter and use letters, digits, '-' or '_'.");

            string dataType = NormalizeDataType(Str(spec, "dataType") ?? Str(spec, "data_type") ?? "dropdown");
            string category = (Str(spec, "category") ?? modId).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(category)) category = modId;

            string[] values = ReadStringList(spec?["values"]);
            string[] names = ReadStringList(spec?["names"]);
            if (dataType is "dropdown" or "stringrange" && values.Length == 0)
                values = new[] { "standard", "rich", "abundant" };
            if (dataType is "dropdown" or "stringrange" && names.Length != values.Length)
                names = values;

            double? minOpt = Dbl(spec, "min");
            double? maxOpt = Dbl(spec, "max");
            double? stepOpt = Dbl(spec, "step");
            if (dataType is "intrange" or "doublerange")
            {
                minOpt ??= 0;
                maxOpt ??= Math.Max(10, minOpt.Value + 10);
                stepOpt ??= 1;
            }
            if (stepOpt.HasValue && stepOpt.Value <= 0)
                throw new ArgumentException($"World config '{code}' requires step > 0.");
            if (minOpt.HasValue && maxOpt.HasValue && minOpt.Value > maxOpt.Value)
                throw new ArgumentException($"World config '{code}' requires min <= max.");

            JToken defToken = BuildDefaultToken(dataType, spec?["default"], values);
            bool onCustomize = Bool(spec, "onCustomizeScreen", Bool(spec, "on_customize_screen", true));
            bool onlyDuringCreate = Bool(spec, "onlyDuringWorldCreate", Bool(spec, "only_during_world_create", false));

            var attrObj = new JObject
            {
                ["category"] = category,
                ["code"] = code,
                ["dataType"] = dataType,
            };
            if (dataType is "intinput" or "intrange" or "doubleinput" or "doublerange")
            {
                if (minOpt is double minV) attrObj["min"] = minV;
                if (maxOpt is double maxV) attrObj["max"] = maxV;
                if (stepOpt is double stepV) attrObj["step"] = stepV;
            }
            if (values.Length > 0)
            {
                attrObj["values"] = new JArray(values.Cast<object>().ToArray());
                attrObj["names"] = new JArray(names.Cast<object>().ToArray());
            }
            attrObj["default"] = defToken;
            attrObj["onCustomizeScreen"] = onCustomize;
            attrObj["onlyDuringWorldCreate"] = onlyDuringCreate;

            var wcPath = AssetModel.SafeResolveInside(modDir, "worldconfig.json");
            byte[] oldBytes = File.Exists(wcPath) ? File.ReadAllBytes(wcPath) : null;
            string nextText;
            if (oldBytes != null)
            {
                var raw = CommentPreservingJson.StripUtf8Bom(Encoding.UTF8.GetString(oldBytes));
                var root = JToken.Parse(raw, AssetModel.RelaxedJson) as JObject
                    ?? throw new InvalidDataException("worldconfig.json must be a JSON object.");
                var attrs = AssetModel.GetIgnoreCase(root, "worldConfigAttributes") as JArray ?? new JArray();
                int hitIdx = -1;
                for (int i = 0; i < attrs.Count; i++)
                {
                    if (attrs[i] is JObject existing &&
                        string.Equals(((string)AssetModel.GetIgnoreCase(existing, "code") ?? "").Trim(), code, StringComparison.OrdinalIgnoreCase))
                    {
                        hitIdx = i;
                        break;
                    }
                }
                if (hitIdx >= 0) attrs[hitIdx] = attrObj;
                else attrs.Add(attrObj);

                var updates = new List<KeyValuePair<string, JToken>>
                {
                    new("worldConfigAttributes", attrs)
                };
                if (AssetModel.GetIgnoreCase(root, "playStyles") is not JArray)
                    updates.Add(new KeyValuePair<string, JToken>("playStyles", new JArray()));
                nextText = CommentPreservingJson.ApplyUpdates(raw, updates);
            }
            else
            {
                var root = new JObject
                {
                    ["playStyles"] = new JArray(),
                    ["worldConfigAttributes"] = new JArray(attrObj),
                };
                nextText = "// Mod world configuration attributes (made with ModWerks)\n" +
                           root.ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n";
            }

            var nextBytes = new UTF8Encoding(false).GetBytes(nextText);
            if (oldBytes != null && !oldBytes.AsSpan().SequenceEqual(nextBytes))
                history?.RecordEdit(wcPath, oldBytes, nextBytes);
            AssetUndoHistory.WriteAtomic(wcPath, nextBytes);

            string catLabel = Str(spec, "categoryLabel") ?? Str(spec, "category_label") ?? project.Name;
            string labelEn = Str(spec, "label") ?? Str(spec, "display_name") ?? HumanLabel(code);
            string labelFr = Str(spec, "label_fr") ?? Str(spec, "display_name_fr") ?? labelEn;
            string descEn = Str(spec, "description") ?? $"Configure {labelEn}.";
            string descFr = Str(spec, "description_fr") ?? descEn;
            string[] optLabelsEn = ReadStringList(spec?["optionLabels"] ?? spec?["option_labels"]);
            string[] optLabelsFr = ReadStringList(spec?["optionLabelsFr"] ?? spec?["option_labels_fr"]);

            WriteWorldConfigLangEntry(modDir, modId, "en", "worldconfig-category-" + category, catLabel);
            WriteWorldConfigLangEntry(modDir, modId, "fr", "worldconfig-category-" + category, catLabel);
            WriteWorldConfigLangEntry(modDir, modId, "en", "worldattribute-" + code, labelEn);
            WriteWorldConfigLangEntry(modDir, modId, "fr", "worldattribute-" + code, labelFr);
            WriteWorldConfigLangEntry(modDir, modId, "en", "worldattribute-" + code + "-desc", descEn);
            WriteWorldConfigLangEntry(modDir, modId, "fr", "worldattribute-" + code + "-desc", descFr);

            if (names.Length > 0)
            {
                for (int i = 0; i < names.Length; i++)
                {
                    string n = names[i];
                    string valEn = i < optLabelsEn.Length ? optLabelsEn[i] : HumanLabel(n);
                    string valFr = i < optLabelsFr.Length ? optLabelsFr[i] : valEn;
                    WriteWorldConfigLangEntry(modDir, modId, "en", $"worldconfig-{code}-{n}", valEn);
                    WriteWorldConfigLangEntry(modDir, modId, "fr", $"worldconfig-{code}-{n}", valFr);
                }
            }

            return ("worldconfig.json", wcPath, code, Load(modDir));
        }

        public static WorldConfigState RemoveAttribute(string modDir, string code, AssetUndoHistory history)
        {
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("World config attribute code is required.");
            var project = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("Open a valid mod with modinfo.json before editing worldconfig.json.");
            var wcPath = AssetModel.SafeResolveInside(modDir, "worldconfig.json");
            if (!File.Exists(wcPath))
                throw new FileNotFoundException("worldconfig.json was not found in the active mod.", wcPath);

            var oldBytes = File.ReadAllBytes(wcPath);
            var raw = CommentPreservingJson.StripUtf8Bom(Encoding.UTF8.GetString(oldBytes));
            var root = JToken.Parse(raw, AssetModel.RelaxedJson) as JObject
                ?? throw new InvalidDataException("worldconfig.json must be a JSON object.");
            var attrs = AssetModel.GetIgnoreCase(root, "worldConfigAttributes") as JArray
                ?? throw new InvalidDataException("worldConfigAttributes array not found.");

            var trimmed = code.Trim();
            JObject removed = null;
            var kept = new JArray();
            foreach (var tok in attrs)
            {
                if (removed == null && tok is JObject jo &&
                    string.Equals(((string)AssetModel.GetIgnoreCase(jo, "code") ?? "").Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    removed = jo;
                    continue;
                }
                kept.Add(tok);
            }
            if (removed == null)
                throw new KeyNotFoundException($"World config attribute '{trimmed}' was not found.");

            var nextText = CommentPreservingJson.ApplyUpdates(raw, new[]
            {
                new KeyValuePair<string, JToken>("worldConfigAttributes", kept)
            });
            var nextBytes = new UTF8Encoding(false).GetBytes(nextText);
            history?.RecordEdit(wcPath, oldBytes, nextBytes);
            AssetUndoHistory.WriteAtomic(wcPath, nextBytes);

            string modId = project.ModId.Trim().ToLowerInvariant();
            WriteWorldConfigLangEntry(modDir, modId, "en", "worldattribute-" + trimmed, null);
            WriteWorldConfigLangEntry(modDir, modId, "fr", "worldattribute-" + trimmed, null);
            WriteWorldConfigLangEntry(modDir, modId, "en", "worldattribute-" + trimmed + "-desc", null);
            WriteWorldConfigLangEntry(modDir, modId, "fr", "worldattribute-" + trimmed + "-desc", null);
            if (AssetModel.GetIgnoreCase(removed, "names") is JArray remNames)
            {
                foreach (var n in remNames)
                {
                    WriteWorldConfigLangEntry(modDir, modId, "en", $"worldconfig-{trimmed}-{n}", null);
                    WriteWorldConfigLangEntry(modDir, modId, "fr", $"worldconfig-{trimmed}-{n}", null);
                }
            }

            return Load(modDir);
        }

        static string NormalizeDataType(string raw)
        {
            var dt = (raw ?? "string").Trim().ToLowerInvariant() switch
            {
                "boolean" => "bool",
                "int" or "integer" => "intinput",
                "float" or "double" or "number" => "doubleinput",
                "select" or "enum" or "choice" => "dropdown",
                var x => x
            };
            if (!ValidDataTypes.Contains(dt))
                throw new ArgumentException($"Unsupported worldconfig dataType '{raw}'. Use bool, intinput, doubleinput, intrange, doublerange, string, dropdown, or stringrange.");
            return dt;
        }

        static JToken BuildDefaultToken(string dataType, JsonNode rawDefault, string[] values)
        {
            if (dataType == "bool")
            {
                bool bVal = false;
                if (rawDefault is JsonValue jv && jv.TryGetValue(out bool b)) bVal = b;
                else if (rawDefault != null)
                {
                    if (!bool.TryParse(rawDefault.ToString(), out bVal))
                        throw new ArgumentException($"Invalid boolean default '{rawDefault}'. Use true or false.");
                }
                return new JValue(bVal ? "true" : "false");
            }
            if (dataType is "intinput" or "intrange")
            {
                int iv = 1;
                if (rawDefault != null && !int.TryParse(rawDefault.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                    throw new ArgumentException($"Invalid integer default '{rawDefault}'.");
                return new JValue(iv.ToString(CultureInfo.InvariantCulture));
            }
            if (dataType is "doubleinput" or "doublerange")
            {
                double dv = 1.0;
                if (rawDefault != null && (!double.TryParse(rawDefault.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out dv) || !double.IsFinite(dv)))
                    throw new ArgumentException($"Invalid numeric default '{rawDefault}'.");
                return new JValue(dv.ToString("0.################", CultureInfo.InvariantCulture));
            }
            var s = rawDefault == null ? (values.FirstOrDefault() ?? "") : (rawDefault is JsonValue sv && sv.TryGetValue(out string str) ? str : rawDefault.ToString());
            if (dataType is "dropdown" or "stringrange" && values.Length > 0)
            {
                if (!values.Contains(s, StringComparer.Ordinal))
                {
                    var ciMatch = values.FirstOrDefault(v => string.Equals(v, s, StringComparison.OrdinalIgnoreCase));
                    s = ciMatch ?? values[0];
                }
            }
            return new JValue(s);
        }

        static Dictionary<string, string> ReadLangMap(string path)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(path)) return dict;
            try
            {
                var raw = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(path, Encoding.UTF8));
                if (JToken.Parse(raw, AssetModel.RelaxedJson) is JObject jo)
                    foreach (var prop in jo.Properties())
                        dict[prop.Name] = prop.Value?.ToString() ?? "";
            }
            catch { }
            return dict;
        }

        static void WriteWorldConfigLangEntry(string modDir, string modId, string locale, string key, string value)
        {
            var path = LangPath(modDir, modId, locale);
            byte[] oldBytes = File.Exists(path) ? File.ReadAllBytes(path) : null;
            if (oldBytes == null && value == null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string nextText;
            if (oldBytes != null)
            {
                var oldText = CommentPreservingJson.StripUtf8Bom(Encoding.UTF8.GetString(oldBytes));
                nextText = value == null
                    ? CommentPreservingJson.ApplyDirectKey(oldText, key, CommentPreservingJson.RemovePropertySentinel)
                    : CommentPreservingJson.ApplyDirectKey(oldText, key, new JValue(value));
            }
            else
            {
                nextText = new JObject { [key] = value ?? "" }.ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n";
            }
            var nextBytes = new UTF8Encoding(false).GetBytes(nextText);
            if (oldBytes != null && oldBytes.AsSpan().SequenceEqual(nextBytes)) return;
            AssetUndoHistory.WriteAtomic(path, nextBytes);
        }

        static string[] ReadStringList(JsonNode node)
        {
            if (node == null) return Array.Empty<string>();
            if (node is JsonArray arr)
                return arr.Select(x => (x is JsonValue jv && jv.TryGetValue(out string s) ? s : x?.ToString())?.Trim())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToArray();
            return node.ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => s.Length > 0)
                .ToArray();
        }

        static string HumanLabel(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return "Setting";
            var spaced = Regex.Replace(code.Replace('-', ' ').Replace('_', ' '), "([a-z])([A-Z])", "$1 $2");
            return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(spaced.ToLowerInvariant());
        }

        static string Str(JsonObject obj, string key) =>
            obj != null && obj.TryGetPropertyValue(key, out var node) && node != null
                ? (node is JsonValue jv && jv.TryGetValue(out string s) ? s : node.ToString())
                : null;

        static bool Bool(JsonObject obj, string key, bool fallback) =>
            obj != null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.TryGetValue(out bool b) ? b : fallback;

        static double? Dbl(JsonObject obj, string key) =>
            obj != null && obj.TryGetPropertyValue(key, out var node) && node != null &&
            double.TryParse(node.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d)
                ? d
                : null;
    }
}
