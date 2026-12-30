using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsLive.Authoring
{
    internal sealed record MediaReferenceEntry(
        string Path,
        string Kind,
        string Code);

    /// <summary>
    /// Scans the active mod to discover which blocks, items, creatures, or shapes reference a given
    /// shape, texture, or sound asset ("Used by"), supporting both UI labels and shape live preview.
    /// </summary>
    internal static class MediaReferenceService
    {
        static readonly Regex QuotedStringRx = new("\"(?<val>(?:\\\\.|[^\"\\\\])*)\"", RegexOptions.Compiled);

        public static List<MediaReferenceEntry> FindReferences(string modDir, string mediaAssetRef)
        {
            var results = new List<MediaReferenceEntry>();
            if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir) || string.IsNullOrWhiteSpace(mediaAssetRef))
                return results;

            var info = AssetModel.ReadProjectInfo(modDir);
            string modId = info?.ModId ?? "";
            var targetFull = mediaAssetRef.Trim();
            int colon = targetFull.IndexOf(':');
            string targetShort = colon >= 0 ? targetFull[(colon + 1)..] : targetFull;
            string targetDomain = colon > 0 ? targetFull[..colon] : modId;

            if (!string.IsNullOrEmpty(targetDomain) && !string.Equals(targetDomain, modId, StringComparison.OrdinalIgnoreCase))
                return results;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in AssetModel.ListModAssets(modDir))
            {
                if (asset.Kind is not ("block" or "item" or "creature" or "patch" or "shape"))
                    continue;
                if (!asset.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (asset.Kind == "shape" &&
                    string.Equals(AssetModel.ComputeAssetRef(asset.Path, modId, "shapes"), targetFull, StringComparison.OrdinalIgnoreCase))
                    continue;

                string full;
                try { full = AssetModel.SafeResolveInside(modDir, asset.Path); }
                catch { continue; }

                string text;
                try { text = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(full, Encoding.UTF8)); }
                catch { continue; }

                bool matched = false;
                foreach (Match m in QuotedStringRx.Matches(text))
                {
                    if (MatchesMediaRef(m.Groups["val"].Value, targetFull, targetShort, modId))
                    {
                        matched = true;
                        break;
                    }
                }
                if (!matched) continue;

                string code = asset.Name;
                try
                {
                    if (JToken.Parse(text, AssetModel.RelaxedJson) is JObject jo &&
                        ((string)AssetModel.GetIgnoreCase(jo, "code"))?.Trim() is { Length: > 0 } c)
                    {
                        code = c.Contains(':') ? c : (string.IsNullOrEmpty(modId) ? c : $"{modId}:{c}");
                    }
                }
                catch { }

                if (seen.Add(asset.Path))
                    results.Add(new MediaReferenceEntry(asset.Path, asset.Kind, code));
            }

            return results
                .OrderBy(r => r.Kind switch { "block" => 0, "item" => 1, "creature" => 2, "shape" => 3, _ => 4 })
                .ThenBy(r => r.Code, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        static bool MatchesMediaRef(string rawCandidate, string targetFull, string targetShort, string modId)
        {
            if (string.IsNullOrWhiteSpace(rawCandidate))
                return false;
            var candidate = rawCandidate.Trim();
            bool isWildcard = candidate.EndsWith('*');
            if (isWildcard)
                candidate = candidate.TrimEnd('*');
            if (candidate.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
                candidate = candidate[..^4];
            if (string.IsNullOrEmpty(candidate))
                return false;

            int colon = candidate.IndexOf(':');
            string normalized;
            if (colon > 0)
            {
                var dom = candidate[..colon];
                var path = StripSoundsPrefix(candidate[(colon + 1)..]);
                normalized = $"{dom}:{path}";
            }
            else if (colon == 0)
            {
                var path = StripSoundsPrefix(candidate[1..]);
                normalized = string.IsNullOrEmpty(modId) ? path : $"{modId}:{path}";
            }
            else
            {
                normalized = StripSoundsPrefix(candidate);
            }

            if (isWildcard)
                return targetFull.StartsWith(normalized, StringComparison.OrdinalIgnoreCase) ||
                       targetShort.StartsWith(normalized, StringComparison.OrdinalIgnoreCase);

            return string.Equals(normalized, targetFull, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(normalized, targetShort, StringComparison.OrdinalIgnoreCase);
        }

        static string StripSoundsPrefix(string path) =>
            path.StartsWith("sounds/", StringComparison.OrdinalIgnoreCase) ? path["sounds/".Length..] : path;
    }
}
