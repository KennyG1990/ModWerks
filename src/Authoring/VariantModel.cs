using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using SysJsonArray = System.Text.Json.Nodes.JsonArray;
using SysJsonNode = System.Text.Json.Nodes.JsonNode;
using SysJsonObject = System.Text.Json.Nodes.JsonObject;

namespace VsLive.Authoring
{
    internal sealed record VariantGroupSummary(
        string Code,
        string[] States,
        string LoadFromProperties,
        string Combine);

    internal sealed record VariantExpansion(
        int TotalCount,
        VariantGroupSummary[] Groups,
        string[] SampleCodes,
        string[] ByTypeKeys);

    /// <summary>
    /// Parses, formats, and expands Vintage Story variantgroups, *ByType overrides, drops,
    /// tool miningSpeed maps, block/item behaviors, and transitionableProps cleanly.
    /// </summary>
    internal static class VariantModel
    {
        const int MaxVariantCount = 1_000_000;
        const int ExactEnumCap = 8192;

        public static string[] LoadWorldPropertyStates(string modDir, string gameDir, string propRef)
        {
            if (string.IsNullOrWhiteSpace(propRef))
                return Array.Empty<string>();

            var clean = propRef.Trim().Replace('\\', '/');
            int colon = clean.IndexOf(':');
            string domain = colon > 0 ? clean[..colon].Trim().ToLowerInvariant() : "game";
            string sub = colon >= 0 ? clean[(colon + 1)..].Trim() : clean;
            sub = sub.TrimStart('/');
            if (sub.StartsWith("worldproperties/", StringComparison.OrdinalIgnoreCase))
                sub = sub["worldproperties/".Length..];
            if (!sub.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                sub += ".json";

            var candidates = new List<(string Root, string Rel)>();
            if (!string.IsNullOrWhiteSpace(modDir) && Directory.Exists(modDir))
                candidates.Add((modDir, $"assets/{domain}/worldproperties/{sub}"));
            if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(Path.Combine(gameDir, "assets")))
            {
                var assetsRoot = Path.Combine(gameDir, "assets");
                if (domain == "game")
                {
                    candidates.Add((assetsRoot, $"survival/worldproperties/{sub}"));
                    candidates.Add((assetsRoot, $"game/worldproperties/{sub}"));
                }
                else
                {
                    candidates.Add((assetsRoot, $"{domain}/worldproperties/{sub}"));
                }
            }

            foreach (var (root, rel) in candidates)
            {
                try
                {
                    var full = AssetModel.SafeResolveInside(root, rel);
                    if (!File.Exists(full)) continue;
                    var parsed = JToken.Parse(File.ReadAllText(full, Encoding.UTF8), AssetModel.RelaxedJson) as JObject;
                    if (AssetModel.GetIgnoreCase(parsed, "variants") is not JArray arr) continue;

                    var states = new List<string>();
                    foreach (var item in arr)
                    {
                        var s = item is JObject vo
                            ? (string)AssetModel.GetIgnoreCase(vo, "code")
                            : item?.ToString();
                        if (!string.IsNullOrWhiteSpace(s))
                            states.Add(s.Trim());
                    }
                    if (states.Count > 0)
                        return states.Distinct(StringComparer.Ordinal).ToArray();
                }
                catch
                {
                    // Skip invalid or out-of-root candidates cleanly.
                }
            }
            return Array.Empty<string>();
        }

        public static VariantExpansion ExpandVariants(JObject obj, string modId, string modDir, string gameDir, int maxPreview = 200)
        {
            if (obj == null)
                return new VariantExpansion(0, Array.Empty<VariantGroupSummary>(), Array.Empty<string>(), Array.Empty<string>());

            var baseCode = ((string)AssetModel.GetIgnoreCase(obj, "code") ?? "").Trim();
            var prefix = string.IsNullOrEmpty(baseCode)
                ? ""
                : (baseCode.Contains(':') || string.IsNullOrEmpty(modId) ? baseCode : $"{modId}:{baseCode}");

            var byTypeKeys = obj.Properties()
                .Where(p => p.Name.EndsWith("ByType", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (AssetModel.GetIgnoreCase(obj, "variantgroups") is not JArray vgArr || vgArr.Count == 0)
            {
                var single = string.IsNullOrEmpty(prefix) ? Array.Empty<string>() : new[] { prefix };
                return new VariantExpansion(single.Length, Array.Empty<VariantGroupSummary>(), single, byTypeKeys);
            }

            var groups = new List<VariantGroupSummary>();
            var expandedSuffixes = new List<string> { "" };
            long totalCount = string.IsNullOrEmpty(prefix) ? 0 : 1;
            bool hasSelective = vgArr.OfType<JObject>().Any(g =>
                string.Equals(((string)AssetModel.GetIgnoreCase(g, "combine") ?? "").Trim(), "SelectiveMultiply", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace((string)AssetModel.GetIgnoreCase(g, "onVariant")));
            bool hasSkips = AssetModel.GetIgnoreCase(obj, "skipVariants") is JArray skipCheck && skipCheck.Count > 0;
            int workCap = (hasSelective || hasSkips) ? Math.Max(maxPreview, ExactEnumCap) : Math.Max(1, maxPreview);
            bool suffixesTruncated = false;

            foreach (var grpTok in vgArr.OfType<JObject>())
            {
                var gCode = ((string)AssetModel.GetIgnoreCase(grpTok, "code") ?? "").Trim();
                var loadProps = ((string)AssetModel.GetIgnoreCase(grpTok, "loadFromProperties") ?? "").Trim();
                var combine = ((string)AssetModel.GetIgnoreCase(grpTok, "combine") ?? "Multiply").Trim();
                var onVariant = ((string)AssetModel.GetIgnoreCase(grpTok, "onVariant") ?? "").Trim();

                var states = (AssetModel.GetIgnoreCase(grpTok, "states") as JArray)?
                    .Select(s => s?.ToString()?.Trim())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList() ?? new List<string>();

                if (!string.IsNullOrEmpty(loadProps))
                {
                    foreach (var loaded in LoadWorldPropertyStates(modDir, gameDir, loadProps))
                    {
                        if (!states.Contains(loaded, StringComparer.Ordinal))
                            states.Add(loaded);
                    }
                }

                var gSummary = new VariantGroupSummary(gCode, states.ToArray(), loadProps, combine);
                groups.Add(gSummary);
                if (states.Count == 0) continue;

                bool selective = string.Equals(combine, "SelectiveMultiply", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(onVariant);
                var nextSuffixes = new List<string>();
                if (selective)
                {
                    var pattern = "^" + Regex.Escape(onVariant).Replace("\\*", ".*") + "$";
                    var rx = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    long added = 0;
                    foreach (var cur in expandedSuffixes)
                    {
                        var trimmed = cur.TrimStart('-');
                        if (rx.IsMatch(baseCode + cur) || rx.IsMatch(cur) || rx.IsMatch(trimmed))
                        {
                            added += states.Count;
                            foreach (var st in states)
                            {
                                if (nextSuffixes.Count < workCap)
                                    nextSuffixes.Add(cur + "-" + st);
                            }
                        }
                        else
                        {
                            added += 1;
                            if (nextSuffixes.Count < workCap)
                                nextSuffixes.Add(cur);
                        }
                    }
                    if (added > workCap) suffixesTruncated = true;
                    totalCount = Math.Min(MaxVariantCount, added);
                }
                else
                {
                    totalCount = Math.Min(MaxVariantCount, Math.Max(1L, totalCount) * states.Count);
                    if (totalCount > workCap) suffixesTruncated = true;
                    foreach (var cur in expandedSuffixes)
                    {
                        foreach (var st in states)
                        {
                            if (nextSuffixes.Count >= workCap) break;
                            nextSuffixes.Add(cur + "-" + st);
                        }
                        if (nextSuffixes.Count >= workCap) break;
                    }
                }

                if (nextSuffixes.Count > 0)
                    expandedSuffixes = nextSuffixes;
            }

            if (AssetModel.GetIgnoreCase(obj, "skipVariants") is JArray skips && skips.Count > 0)
            {
                var skipRegexes = skips.Select(s => s?.ToString()?.Trim())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .Select(s => new Regex("^" + Regex.Escape(s).Replace("\\*", ".*") + "$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    .ToArray();
                if (skipRegexes.Length > 0)
                {
                    int beforeSkip = expandedSuffixes.Count;
                    expandedSuffixes = expandedSuffixes
                        .Where(suf => !skipRegexes.Any(rx => rx.IsMatch(baseCode + suf) || rx.IsMatch(suf) || rx.IsMatch(suf.TrimStart('-'))))
                        .ToList();
                    int removed = beforeSkip - expandedSuffixes.Count;
                    totalCount = !suffixesTruncated
                        ? expandedSuffixes.Count
                        : Math.Max(expandedSuffixes.Count, totalCount - removed);
                }
            }

            var sampleCodes = string.IsNullOrEmpty(prefix)
                ? Array.Empty<string>()
                : expandedSuffixes.Take(maxPreview).Select(s => prefix + s).ToArray();

            return new VariantExpansion((int)totalCount, groups.ToArray(), sampleCodes, byTypeKeys);
        }

        public static string FormatVariantGroups(JToken token)
        {
            if (token is not JArray arr || arr.Count == 0) return "";
            var lines = new List<string>();
            foreach (var grp in arr.OfType<JObject>())
            {
                var code = ((string)AssetModel.GetIgnoreCase(grp, "code") ?? "").Trim();
                if (string.IsNullOrEmpty(code)) continue;
                var loadProps = ((string)AssetModel.GetIgnoreCase(grp, "loadFromProperties") ?? "").Trim();
                var states = (AssetModel.GetIgnoreCase(grp, "states") as JArray)?
                    .Select(s => s?.ToString()?.Trim())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToArray() ?? Array.Empty<string>();
                if (!string.IsNullOrEmpty(loadProps) && states.Length == 0)
                    lines.Add($"{code}: @{loadProps}");
                else if (!string.IsNullOrEmpty(loadProps))
                    lines.Add($"{code}: @{loadProps}, {string.Join(", ", states)}");
                else
                    lines.Add($"{code}: {string.Join(", ", states)}");
            }
            return string.Join("\n", lines);
        }

        public static JToken ParseVariantGroups(SysJsonNode rawNode, JToken existing = null)
        {
            if (rawNode == null) return CommentPreservingJson.RemovePropertySentinel;
            if (rawNode is SysJsonArray directArr)
                return directArr.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : JArray.Parse(directArr.ToJsonString());

            var text = (rawNode.GetValue<string>() ?? "").Replace("\r\n", "\n").Trim();
            if (string.IsNullOrEmpty(text)) return CommentPreservingJson.RemovePropertySentinel;
            if (text.StartsWith('['))
            {
                var parsed = JToken.Parse(text, AssetModel.RelaxedJson) as JArray
                    ?? throw new ArgumentException("variantgroups JSON value must be an array.");
                return parsed.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : parsed;
            }

            var existingByCode = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            if (existing is JArray exArr)
            {
                foreach (var eg in exArr.OfType<JObject>())
                {
                    var ec = ((string)AssetModel.GetIgnoreCase(eg, "code") ?? "").Trim();
                    if (!string.IsNullOrEmpty(ec)) existingByCode.TryAdd(ec, eg);
                }
            }

            var result = new JArray();
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                int colon = line.IndexOf(':');
                if (colon <= 0)
                    throw new ArgumentException($"Variant group '{line}' must use 'code: state1, state2' or 'code: @worldproperties'.");
                var code = line[..colon].Trim();
                var rest = line[(colon + 1)..].Trim();
                var grp = existingByCode.TryGetValue(code, out var prevGrp)
                    ? (JObject)prevGrp.DeepClone()
                    : new JObject();
                grp["code"] = code;
                var stateList = new JArray();
                string loadFrom = null;
                foreach (var part in rest.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var item = part.Trim();
                    if (item.StartsWith('@') && item.Length > 1)
                        loadFrom = item[1..];
                    else if (item.StartsWith("loadFromProperties=", StringComparison.OrdinalIgnoreCase))
                        loadFrom = item["loadFromProperties=".Length..];
                    else
                        stateList.Add(item);
                }
                if (!string.IsNullOrEmpty(loadFrom))
                    grp["loadFromProperties"] = loadFrom;
                else
                    grp.Remove("loadFromProperties");
                if (stateList.Count > 0 || string.IsNullOrEmpty(loadFrom))
                {
                    if (stateList.Count == 0)
                        throw new ArgumentException($"Variant group '{code}' requires at least one state or @worldproperty.");
                    grp["states"] = stateList;
                }
                else
                {
                    grp.Remove("states");
                }
                result.Add(grp);
            }
            return result.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : result;
        }

        public static string FormatByTypeMap(JToken token, string valueKind)
        {
            if (token is not JObject obj || !obj.HasValues) return "";
            var lines = new List<string>();
            foreach (var prop in obj.Properties())
            {
                string valText = valueKind switch
                {
                    "lightHsv" when prop.Value is JArray arr && arr.Count >= 3 =>
                        string.Join(", ", arr.Take(3).Select(v => Convert.ToString(v, CultureInfo.InvariantCulture))),
                    "number" => Convert.ToString(prop.Value, CultureInfo.InvariantCulture) ?? "",
                    "block-texture" when prop.Value is JObject texObj => FormatBlockTextureEntry(texObj),
                    "item-texture" when prop.Value is JObject itemTex => (string)AssetModel.GetIgnoreCase(itemTex, "base") ?? itemTex.ToString(Newtonsoft.Json.Formatting.None),
                    _ => prop.Value?.ToString(Newtonsoft.Json.Formatting.None) ?? ""
                };
                lines.Add($"{prop.Name}: {valText}");
            }
            return string.Join("\n", lines);
        }

        static string FormatBlockTextureEntry(JObject texObj)
        {
            if (texObj.Count == 1 && AssetModel.GetIgnoreCase(texObj, "all") is JObject allObj &&
                AssetModel.GetIgnoreCase(allObj, "base") is JToken b)
                return b.ToString();

            var pairs = new List<string>();
            foreach (var side in texObj.Properties())
            {
                var baseRef = side.Value is JObject so ? (string)AssetModel.GetIgnoreCase(so, "base") : side.Value?.ToString();
                if (!string.IsNullOrEmpty(baseRef))
                    pairs.Add($"{side.Name}={baseRef}");
            }
            return pairs.Count > 0 ? string.Join(", ", pairs) : texObj.ToString(Newtonsoft.Json.Formatting.None);
        }

        public static JToken ParseByTypeMap(SysJsonNode rawNode, string valueKind)
        {
            if (rawNode == null) return CommentPreservingJson.RemovePropertySentinel;
            if (rawNode is SysJsonObject directObj)
                return directObj.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : JObject.Parse(directObj.ToJsonString());

            var text = (rawNode.GetValue<string>() ?? "").Replace("\r\n", "\n").Trim();
            if (string.IsNullOrEmpty(text)) return CommentPreservingJson.RemovePropertySentinel;
            if (text.StartsWith('{'))
            {
                var parsed = JToken.Parse(text, AssetModel.RelaxedJson) as JObject
                    ?? throw new ArgumentException("*ByType JSON value must be an object.");
                return parsed.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : parsed;
            }

            var result = new JObject();
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                int colon = line.IndexOf(':');
                if (colon <= 0)
                    throw new ArgumentException($"*ByType entry '{line}' must use 'pattern: value'.");
                var key = line[..colon].Trim();
                var valRaw = line[(colon + 1)..].Trim();

                JToken mapped = valueKind switch
                {
                    "lightHsv" => ParseHsv(valRaw),
                    "number" => ParseNumber(key, valRaw),
                    "block-texture" => ParseBlockTextureEntry(valRaw),
                    "item-texture" => valRaw.StartsWith('{') ? JToken.Parse(valRaw, AssetModel.RelaxedJson) : new JObject { ["base"] = valRaw },
                    _ => valRaw.StartsWith('{') || valRaw.StartsWith('[') ? JToken.Parse(valRaw, AssetModel.RelaxedJson) : new JValue(valRaw)
                };
                result[key] = mapped;
            }
            return result.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : result;
        }

        static JArray ParseHsv(string valRaw)
        {
            if (valRaw.StartsWith('['))
            {
                var parsed = JToken.Parse(valRaw, AssetModel.RelaxedJson) as JArray;
                if (parsed != null && parsed.Count == 3 && parsed.All(x => x.Type == JTokenType.Integer)) return parsed;
            }
            var parts = valRaw.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3
                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int s)
                || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                throw new ArgumentException($"lightHsv override must be 3 integers, got '{valRaw}'.");
            return new JArray(h, s, v);
        }

        static JValue ParseNumber(string key, string valRaw)
        {
            if (int.TryParse(valRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                return new JValue(iv);
            if (double.TryParse(valRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                return new JValue(dv);
            throw new ArgumentException($"ByType override '{key}' expects a number, got '{valRaw}'.");
        }

        static JToken ParseBlockTextureEntry(string valRaw)
        {
            if (valRaw.StartsWith('{'))
                return JToken.Parse(valRaw, AssetModel.RelaxedJson);
            if (valRaw.Contains('='))
            {
                var map = new JObject();
                foreach (var pair in valRaw.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = pair.IndexOf('=');
                    if (eq <= 0)
                        throw new ArgumentException($"Expected 'side=textureRef' in '{pair.Trim()}'.");
                    map[pair[..eq].Trim()] = new JObject { ["base"] = pair[(eq + 1)..].Trim() };
                }
                return map;
            }
            return new JObject { ["all"] = new JObject { ["base"] = valRaw } };
        }

        public static string FormatDrops(JToken token)
        {
            if (token is not JArray arr || arr.Count == 0) return "";
            var lines = new List<string>();
            foreach (var d in arr.OfType<JObject>())
            {
                var type = ((string)AssetModel.GetIgnoreCase(d, "type") ?? "block").Trim().ToLowerInvariant();
                var code = ((string)AssetModel.GetIgnoreCase(d, "code") ?? "").Trim();
                if (string.IsNullOrEmpty(code)) continue;
                var q = AssetModel.GetIgnoreCase(d, "quantity") as JObject;
                var avg = q != null ? AssetModel.GetIgnoreCase(q, "avg") : null;
                var varTok = q != null ? AssetModel.GetIgnoreCase(q, "var") : null;
                string qtyText = avg == null ? "" : " x " + Convert.ToString(avg, CultureInfo.InvariantCulture);
                if (varTok != null && double.TryParse(Convert.ToString(varTok, CultureInfo.InvariantCulture),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0)
                    qtyText += " +/- " + v.ToString(CultureInfo.InvariantCulture);
                lines.Add($"{type}:{code}{qtyText}");
            }
            return string.Join("\n", lines);
        }

        public static JToken ParseDrops(SysJsonNode rawNode, JToken existing = null)
        {
            if (rawNode == null) return CommentPreservingJson.RemovePropertySentinel;
            if (rawNode is SysJsonArray directArr)
                return directArr.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : JArray.Parse(directArr.ToJsonString());

            var text = (rawNode.GetValue<string>() ?? "").Replace("\r\n", "\n").Trim();
            if (string.IsNullOrEmpty(text)) return CommentPreservingJson.RemovePropertySentinel;
            if (text.StartsWith('['))
            {
                var parsed = JToken.Parse(text, AssetModel.RelaxedJson) as JArray
                    ?? throw new ArgumentException("drops JSON value must be an array.");
                return parsed.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : parsed;
            }

            var existingDrops = (existing as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
            var used = new bool[existingDrops.Count];

            var drops = new JArray();
            var qtyRx = new Regex(@"^(?<head>.+?)\s+x\s+(?<avg>\d+(?:\.\d+)?)(?:\s*(?:\+/-|±)\s*(?<var>\d+(?:\.\d+)?))?\s*$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                string head = line;
                JToken avgTok = new JValue(1);
                JToken varTok = null;
                var m = qtyRx.Match(line);
                if (m.Success)
                {
                    head = m.Groups["head"].Value.Trim();
                    avgTok = ParseNumber("drops.avg", m.Groups["avg"].Value);
                    if (m.Groups["var"].Success)
                        varTok = ParseNumber("drops.var", m.Groups["var"].Value);
                }

                string kind = "block";
                string code = head;
                if (head.StartsWith("item:", StringComparison.OrdinalIgnoreCase))
                {
                    kind = "item";
                    code = head["item:".Length..].Trim();
                }
                else if (head.StartsWith("block:", StringComparison.OrdinalIgnoreCase))
                {
                    kind = "block";
                    code = head["block:".Length..].Trim();
                }
                if (string.IsNullOrWhiteSpace(code))
                    throw new ArgumentException($"Drop entry '{line}' must specify a collectible code.");

                JObject dropObj = null;
                for (int i = 0; i < existingDrops.Count; i++)
                {
                    if (used[i]) continue;
                    var ex = existingDrops[i];
                    var exType = ((string)AssetModel.GetIgnoreCase(ex, "type") ?? "block").Trim();
                    var exCode = ((string)AssetModel.GetIgnoreCase(ex, "code") ?? "").Trim();
                    if (string.Equals(exType, kind, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(exCode, code, StringComparison.OrdinalIgnoreCase))
                    {
                        used[i] = true;
                        dropObj = (JObject)ex.DeepClone();
                        break;
                    }
                }
                dropObj ??= new JObject();
                var qObj = (AssetModel.GetIgnoreCase(dropObj, "quantity") as JObject)?.DeepClone() as JObject ?? new JObject();
                qObj["avg"] = avgTok;
                if (varTok != null) qObj["var"] = varTok;
                else qObj.Remove("var");
                dropObj["type"] = kind;
                dropObj["code"] = code;
                dropObj["quantity"] = qObj;
                drops.Add(dropObj);
            }
            return drops.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : drops;
        }

        public static string FormatBehaviors(JToken token)
        {
            if (token is not JArray arr || arr.Count == 0) return "";
            return string.Join(", ", arr.OfType<JObject>()
                .Select(b => ((string)AssetModel.GetIgnoreCase(b, "name") ?? (string)AssetModel.GetIgnoreCase(b, "code") ?? "").Trim())
                .Where(n => !string.IsNullOrEmpty(n)));
        }

        public static JToken ParseBehaviors(SysJsonNode rawNode, JToken existing)
        {
            if (rawNode == null) return CommentPreservingJson.RemovePropertySentinel;
            if (rawNode is SysJsonArray directArr)
                return directArr.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : JArray.Parse(directArr.ToJsonString());

            var text = (rawNode.GetValue<string>() ?? "").Replace("\r\n", "\n").Trim();
            if (string.IsNullOrEmpty(text)) return CommentPreservingJson.RemovePropertySentinel;
            if (text.StartsWith('['))
            {
                var parsed = JToken.Parse(text, AssetModel.RelaxedJson) as JArray
                    ?? throw new ArgumentException("behaviors JSON value must be an array.");
                return parsed.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : parsed;
            }

            var existingByName = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            if (existing is JArray exArr)
            {
                foreach (var bo in exArr.OfType<JObject>())
                {
                    var name = (string)AssetModel.GetIgnoreCase(bo, "name") ?? (string)AssetModel.GetIgnoreCase(bo, "code");
                    if (!string.IsNullOrWhiteSpace(name))
                        existingByName.TryAdd(name.Trim(), bo);
                }
            }

            var result = new JArray();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in text.Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var name = part.Trim();
                if (name.Length == 0 || !seen.Add(name)) continue;
                result.Add(existingByName.TryGetValue(name, out var preserved)
                    ? preserved.DeepClone()
                    : new JObject { ["name"] = name });
            }
            return result.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : result;
        }

        public static string FormatMiningSpeed(JToken token)
        {
            if (token is not JObject obj || !obj.HasValues) return "";
            return string.Join(", ", obj.Properties()
                .Select(p => $"{p.Name}: {Convert.ToString(p.Value, CultureInfo.InvariantCulture)}"));
        }

        public static JToken ParseMiningSpeed(SysJsonNode rawNode)
        {
            if (rawNode == null) return CommentPreservingJson.RemovePropertySentinel;
            if (rawNode is SysJsonObject directObj)
                return directObj.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : JObject.Parse(directObj.ToJsonString());

            var text = (rawNode.GetValue<string>() ?? "").Replace("\r\n", "\n").Trim();
            if (string.IsNullOrEmpty(text)) return CommentPreservingJson.RemovePropertySentinel;
            if (text.StartsWith('{'))
            {
                var parsed = JToken.Parse(text, AssetModel.RelaxedJson) as JObject
                    ?? throw new ArgumentException("miningSpeed JSON value must be an object.");
                return parsed.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : parsed;
            }

            var result = new JObject();
            foreach (var part in text.Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int colon = part.IndexOf(':');
                if (colon <= 0)
                    throw new ArgumentException($"Mining speed '{part.Trim()}' must use 'Material: multiplier', e.g. 'Stone: 6'.");
                var mat = part[..colon].Trim();
                var numText = part[(colon + 1)..].Trim();
                result[mat] = ParseNumber($"miningSpeed.{mat}", numText);
            }
            return result.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : result;
        }

        public static string FormatPerishProps(JToken token)
        {
            if (token is not JArray arr) return "";
            var perish = arr.OfType<JObject>()
                .FirstOrDefault(o => string.Equals((string)AssetModel.GetIgnoreCase(o, "type"), "Perish", StringComparison.OrdinalIgnoreCase));
            if (perish == null) return "";

            var parts = new List<string>();
            if (AssetModel.GetPath(perish, "freshHours.avg") is JToken fresh)
                parts.Add("fresh=" + Convert.ToString(fresh, CultureInfo.InvariantCulture));
            if (AssetModel.GetPath(perish, "transitionHours.avg") is JToken trans)
                parts.Add("transition=" + Convert.ToString(trans, CultureInfo.InvariantCulture));
            if (AssetModel.GetPath(perish, "transitionedStack.code") is JToken into)
            {
                var t = (string)AssetModel.GetPath(perish, "transitionedStack.type");
                var prefix = string.IsNullOrEmpty(t) || t.Equals("item", StringComparison.OrdinalIgnoreCase) ? "" : t + ":";
                parts.Add("into=" + prefix + into);
            }
            return string.Join(", ", parts);
        }

        public static JToken ParsePerishProps(SysJsonNode rawNode, JToken existing)
        {
            if (rawNode == null) return CommentPreservingJson.RemovePropertySentinel;
            if (rawNode is SysJsonArray directArr)
                return directArr.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : JArray.Parse(directArr.ToJsonString());

            var text = (rawNode.GetValue<string>() ?? "").Replace("\r\n", "\n").Trim();
            var preservedNonPerish = (existing as JArray)?.OfType<JObject>()
                .Where(o => !string.Equals((string)AssetModel.GetIgnoreCase(o, "type"), "Perish", StringComparison.OrdinalIgnoreCase))
                .Select(o => o.DeepClone())
                .ToList() ?? new List<JToken>();

            if (string.IsNullOrEmpty(text))
            {
                if (preservedNonPerish.Count == 0) return CommentPreservingJson.RemovePropertySentinel;
                return new JArray(preservedNonPerish);
            }
            if (text.StartsWith('['))
            {
                var parsed = JToken.Parse(text, AssetModel.RelaxedJson) as JArray
                    ?? throw new ArgumentException("transitionableProps JSON value must be an array.");
                return parsed.Count == 0 ? CommentPreservingJson.RemovePropertySentinel : parsed;
            }

            var existingPerish = (existing as JArray)?.OfType<JObject>()
                .FirstOrDefault(o => string.Equals((string)AssetModel.GetIgnoreCase(o, "type"), "Perish", StringComparison.OrdinalIgnoreCase))
                ?.DeepClone() as JObject ?? new JObject { ["type"] = "Perish" };

            foreach (var part in text.Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0)
                    throw new ArgumentException($"Perish field '{part.Trim()}' must use 'fresh=48, transition=24, into=game:rot'.");
                var k = part[..eq].Trim().ToLowerInvariant();
                var v = part[(eq + 1)..].Trim();
                switch (k)
                {
                    case "fresh":
                    case "freshhours":
                        existingPerish["freshHours"] = new JObject { ["avg"] = ParseNumber("freshHours", v) };
                        break;
                    case "transition":
                    case "transitionhours":
                        existingPerish["transitionHours"] = new JObject { ["avg"] = ParseNumber("transitionHours", v) };
                        break;
                    case "into":
                    case "code":
                        string stackType = "item";
                        string stackCode = v;
                        if (v.StartsWith("block:", StringComparison.OrdinalIgnoreCase))
                        {
                            stackType = "block";
                            stackCode = v["block:".Length..].Trim();
                        }
                        else if (v.StartsWith("item:", StringComparison.OrdinalIgnoreCase))
                        {
                            stackType = "item";
                            stackCode = v["item:".Length..].Trim();
                        }
                        existingPerish["transitionedStack"] = new JObject { ["type"] = stackType, ["code"] = stackCode };
                        break;
                    default:
                        throw new ArgumentException($"Unknown perish key '{k}'. Use fresh=, transition=, into=.");
                }
            }

            var result = new JArray { existingPerish };
            foreach (var extra in preservedNonPerish) result.Add(extra);
            return result;
        }
    }
}
