using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsLive.Checks;

namespace VsLive.Authoring
{
    internal sealed record TranslationRow(
        string Key,
        Dictionary<string, string> Values,
        bool IsExpected,
        string[] MissingLocales);

    internal sealed record TranslationTableResult(
        string ModId,
        string[] Locales,
        int TotalKeys,
        int MissingCount,
        Dictionary<string, int> MissingByLocale,
        TranslationRow[] Rows);

    /// <summary>
    /// Mod-wide multi-locale translation audit and atomic editing with ModDoctor parity.
    /// </summary>
    internal static class TranslationTableService
    {
        public static readonly Regex LocaleRegex = new(@"^[a-z]{2,3}(?:-[a-z0-9]{2,8})?$", RegexOptions.CultureInvariant);

        public static string NormalizeLocale(string locale)
        {
            var norm = (locale ?? "").Trim().ToLowerInvariant();
            if (!LocaleRegex.IsMatch(norm))
                throw new ArgumentException($"Invalid locale code '{locale}'. Use a tag like 'en', 'fr', 'de', or 'pt-br'.");
            return norm;
        }

        public static TranslationTableResult LoadTable(
            string modDir,
            string filterLocale = null,
            bool missingOnly = false,
            string query = null)
        {
            var info = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");

            string normFilterLocale = string.IsNullOrWhiteSpace(filterLocale) ? null : NormalizeLocale(filterLocale);
            string langDir = Path.Combine(modDir, "assets", info.ModId, "lang");

            var localeMaps = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(langDir))
            {
                foreach (var file in Directory.GetFiles(langDir, "*.json", SearchOption.TopDirectoryOnly))
                {
                    var code = Path.GetFileNameWithoutExtension(file).Trim().ToLowerInvariant();
                    if (!LocaleRegex.IsMatch(code)) continue;
                    localeMaps[code] = ReadLangMap(file);
                }
            }
            if (!localeMaps.ContainsKey("en"))
                localeMaps["en"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (normFilterLocale != null && !localeMaps.ContainsKey(normFilterLocale))
                localeMaps[normFilterLocale] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var locales = localeMaps.Keys
                .OrderBy(c => string.Equals(c, "en", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var expectedKeys = CollectExpectedKeys(modDir, info.ModId);
            var allKeys = new HashSet<string>(expectedKeys, StringComparer.OrdinalIgnoreCase);
            foreach (var map in localeMaps.Values)
            {
                foreach (var k in map.Keys)
                    allKeys.Add(k);
            }

            var missingByLocale = locales.ToDictionary(l => l, _ => 0, StringComparer.OrdinalIgnoreCase);
            var allRows = new List<TranslationRow>(allKeys.Count);

            foreach (var key in allKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                bool isExpected = expectedKeys.Contains(key);
                var vals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var missing = new List<string>();
                foreach (var loc in locales)
                {
                    var map = localeMaps[loc];
                    bool hasExact = map.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val);
                    vals[loc] = val ?? "";
                    bool satisfied = hasExact || (isExpected && HasVariantKeyMatch(map, key));
                    if (!satisfied)
                    {
                        missing.Add(loc);
                        missingByLocale[loc]++;
                    }
                }
                allRows.Add(new TranslationRow(key, vals, isExpected, missing.ToArray()));
            }

            int totalKeys = allRows.Count;
            int totalMissingRows = allRows.Count(r => r.MissingLocales.Length > 0);
            string q = (query ?? "").Trim();

            IEnumerable<TranslationRow> filtered = allRows;
            if (missingOnly)
            {
                filtered = normFilterLocale != null
                    ? filtered.Where(r => r.MissingLocales.Contains(normFilterLocale, StringComparer.OrdinalIgnoreCase))
                    : filtered.Where(r => r.MissingLocales.Length > 0);
            }
            if (!string.IsNullOrEmpty(q))
            {
                filtered = filtered.Where(r =>
                    r.Key.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Values.Values.Any(v => v.Contains(q, StringComparison.OrdinalIgnoreCase)));
            }

            return new TranslationTableResult(info.ModId, locales, totalKeys, totalMissingRows, missingByLocale, filtered.ToArray());
        }

        public static (TranslationTableResult Table, List<string> Findings, string[] TouchedFiles) SetTranslations(
            string modDir,
            IReadOnlyList<(string Locale, string Key, string Value)> edits,
            AssetUndoHistory history)
        {
            var info = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");
            if (edits == null || edits.Count == 0)
                throw new ArgumentException("At least one translation entry is required.");

            var grouped = new Dictionary<string, List<(string Key, string Value)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rawLoc, rawKey, value) in edits)
            {
                var loc = NormalizeLocale(rawLoc);
                var key = (rawKey ?? "").Trim();
                if (string.IsNullOrEmpty(key))
                    throw new ArgumentException("Translation key cannot be empty.");
                if (!grouped.TryGetValue(loc, out var list))
                    grouped[loc] = list = new List<(string, string)>();
                list.Add((key, value));
            }

            var touched = new List<string>();
            foreach (var (loc, entries) in grouped)
            {
                var relPath = $"assets/{info.ModId}/lang/{loc}.json";
                var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
                byte[] oldBytes = File.Exists(fullPath) ? File.ReadAllBytes(fullPath) : null;
                if (oldBytes == null && entries.All(e => e.Value == null))
                    continue;

                Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
                string text;
                if (oldBytes != null)
                {
                    text = CommentPreservingJson.StripUtf8Bom(Encoding.UTF8.GetString(oldBytes));
                    foreach (var (k, v) in entries)
                    {
                        var tok = v == null ? CommentPreservingJson.RemovePropertySentinel : new JValue(v);
                        text = CommentPreservingJson.ApplyDirectKey(text, k, tok);
                    }
                }
                else
                {
                    var obj = new JObject();
                    foreach (var (k, v) in entries)
                    {
                        if (v != null) obj[k] = v;
                    }
                    text = obj.ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n";
                }

                JToken.Parse(text, AssetModel.RelaxedJson);
                var nextBytes = new UTF8Encoding(false).GetBytes(text);
                if (oldBytes == null || !oldBytes.AsSpan().SequenceEqual(nextBytes))
                {
                    // Never push empty 0-byte undo frames for newly created lang files.
                    if (oldBytes != null)
                        history?.RecordEdit(fullPath, oldBytes, nextBytes);
                    AssetUndoHistory.WriteAtomic(fullPath, nextBytes);
                    touched.Add(relPath);
                }
            }

            var table = LoadTable(modDir);
            var findings = ModDoctor.Check(modDir).Select(f => f.ToString()).ToList();
            return (table, findings, touched.ToArray());
        }

        static bool HasVariantKeyMatch(Dictionary<string, string> map, string baseKey)
        {
            if (string.IsNullOrEmpty(baseKey)) return false;
            var prefix = baseKey + "-";
            return map.Any(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value));
        }

        static Dictionary<string, string> ReadLangMap(string file)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var raw = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(file, Encoding.UTF8));
                if (JToken.Parse(raw, AssetModel.RelaxedJson) is JObject obj)
                {
                    foreach (var p in obj.Properties())
                    {
                        if (p.Value is JValue v && v.Type != JTokenType.Null)
                            dict[p.Name] = v.Value?.ToString() ?? "";
                    }
                }
            }
            catch
            {
                // Leave unreadable lang files empty so user can repair them in the Inspector.
            }
            return dict;
        }

        static HashSet<string> CollectExpectedKeys(string modDir, string modId)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var assetsRoot = Path.Combine(modDir, "assets", modId);

            void ScanKind(string subFolder, string keyPrefix)
            {
                var dir = Path.Combine(assetsRoot, subFolder);
                if (!Directory.Exists(dir)) return;
                foreach (var file in Directory.GetFiles(dir, "*.json", SearchOption.AllDirectories))
                {
                    try
                    {
                        var tok = JToken.Parse(CommentPreservingJson.StripUtf8Bom(File.ReadAllText(file, Encoding.UTF8)), AssetModel.RelaxedJson);
                        if (tok is JObject obj)
                        {
                            var rawCode = ((string)AssetModel.GetIgnoreCase(obj, "code") ?? Path.GetFileNameWithoutExtension(file)).Trim();
                            var clean = rawCode.Contains(':') ? rawCode[(rawCode.IndexOf(':') + 1)..] : rawCode;
                            if (!string.IsNullOrEmpty(clean))
                                keys.Add(keyPrefix + clean);
                        }
                    }
                    catch { }
                }
            }

            ScanKind("blocktypes", "block-");
            ScanKind("itemtypes", "item-");
            ScanKind("entities", "item-creature-");

            var handbookDir = Path.Combine(assetsRoot, "config", "handbook");
            if (Directory.Exists(handbookDir))
            {
                foreach (var file in Directory.GetFiles(handbookDir, "*.json", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (JToken.Parse(CommentPreservingJson.StripUtf8Bom(File.ReadAllText(file, Encoding.UTF8)), AssetModel.RelaxedJson) is JObject obj)
                        {
                            foreach (var propName in new[] { "title", "text" })
                            {
                                var k = ((string)AssetModel.GetIgnoreCase(obj, propName) ?? "").Trim();
                                if (string.IsNullOrEmpty(k) || k.StartsWith("game:", StringComparison.OrdinalIgnoreCase)) continue;
                                int colon = k.IndexOf(':');
                                if (colon > 0 && string.Equals(k[..colon], modId, StringComparison.OrdinalIgnoreCase))
                                    k = k[(colon + 1)..];
                                else if (colon > 0)
                                    continue;
                                if (!string.IsNullOrEmpty(k)) keys.Add(k);
                            }
                        }
                    }
                    catch { }
                }
            }

            return keys;
        }
    }
}
