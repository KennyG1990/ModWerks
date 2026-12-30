using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsLive.Checks;

namespace VsLive.Authoring
{
    internal sealed record PatchEntryPreview(
        int Index,
        string Op,
        string File,
        string Path,
        string Side,
        bool HasDependsOn,
        bool Ok,
        string Error,
        string Before,
        string After);

    internal sealed record PatchTargetPreview(
        string File,
        string ResolvedSource,
        bool Ok,
        int AppliedCount,
        int FailedCount,
        string Diff,
        string PatchedJson,
        bool Truncated);

    internal sealed record PatchPreviewResult(
        bool Ok,
        string Path,
        int TotalEntries,
        int AppliedCount,
        int FailedCount,
        string ErrorSummary,
        PatchEntryPreview[] Entries,
        PatchTargetPreview[] Targets);

    /// <summary>
    /// Simulates Vintage Story JSON patches (RFC-6901 + addEach/addMerge) read-only against mod or
    /// vanilla target files and emits a per-entry report + unified diff of the patched JSON.
    /// </summary>
    internal static class PatchPreviewService
    {
        const int MaxPatchedJsonChars = 32768;
        const int MaxDiffLines = 160;

        sealed class TargetDoc
        {
            public string File;
            public string ResolvedSource;
            public string BeforeText;
            public JToken Doc;
            public int Applied;
            public int Failed;
            public string LoadError;
        }

        public static PatchPreviewResult PreviewPatchFile(string modDir, string gameDir, string relPath)
        {
            var info = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");
            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Patch file not found: {relPath}", fullPath);

            var normRel = AssetModel.ForwardRel(modDir, fullPath);
            var rawText = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(fullPath, Encoding.UTF8));
            if (JToken.Parse(rawText, AssetModel.RelaxedJson) is not JArray patchArray)
                throw new ArgumentException($"Patch '{normRel}' must contain a top-level JSON array of patch operations.");

            var docs = new Dictionary<string, TargetDoc>(StringComparer.OrdinalIgnoreCase);
            var entryPreviews = new List<PatchEntryPreview>(patchArray.Count);
            int totalApplied = 0, totalFailed = 0;

            for (int idx = 0; idx < patchArray.Count; idx++)
            {
                if (patchArray[idx] is not JObject entry)
                {
                    totalFailed++;
                    entryPreviews.Add(new PatchEntryPreview(idx, "", "", "", "Universal", false, false,
                        $"Entry #{idx} is not a JSON object.", null, null));
                    continue;
                }

                string op = ((string)AssetModel.GetIgnoreCase(entry, "op") ?? "").Trim();
                string file = ((string)AssetModel.GetIgnoreCase(entry, "file") ?? "").Trim();
                string ptr = ((string)AssetModel.GetIgnoreCase(entry, "path") ?? "").Trim();
                string fromPtr = ((string)AssetModel.GetIgnoreCase(entry, "frompath")
                    ?? (string)AssetModel.GetIgnoreCase(entry, "fromPath")
                    ?? (string)AssetModel.GetIgnoreCase(entry, "from") ?? "").Trim();
                string side = ((string)AssetModel.GetIgnoreCase(entry, "side") ?? "Server").Trim();
                bool hasDepends = AssetModel.GetIgnoreCase(entry, "dependsOn") != null;
                var valTok = AssetModel.GetIgnoreCase(entry, "value");

                if (string.IsNullOrEmpty(file))
                {
                    totalFailed++;
                    entryPreviews.Add(new PatchEntryPreview(idx, op, file, ptr, side, hasDepends, false,
                        $"Entry #{idx}: missing target 'file'.", null, null));
                    continue;
                }

                if (!docs.TryGetValue(file, out var tdoc))
                {
                    tdoc = LoadTarget(modDir, gameDir, info.ModId, file);
                    docs[file] = tdoc;
                }

                if (tdoc.LoadError != null)
                {
                    tdoc.Failed++;
                    totalFailed++;
                    entryPreviews.Add(new PatchEntryPreview(idx, op, file, ptr, side, hasDepends, false,
                        tdoc.LoadError, null, null));
                    continue;
                }

                try
                {
                    var (before, after) = ApplyPatchOperation(ref tdoc.Doc, op, ptr, valTok, fromPtr);
                    tdoc.Applied++;
                    totalApplied++;
                    entryPreviews.Add(new PatchEntryPreview(idx, op, file, ptr, side, hasDepends, true, null, before, after));
                }
                catch (Exception ex)
                {
                    tdoc.Failed++;
                    totalFailed++;
                    entryPreviews.Add(new PatchEntryPreview(idx, op, file, ptr, side, hasDepends, false,
                        $"Entry #{idx} ({op} {ptr}): {ex.Message}", null, null));
                }
            }

            var targetPreviews = new List<PatchTargetPreview>(docs.Count);
            foreach (var tdoc in docs.Values)
            {
                if (tdoc.LoadError != null || tdoc.Doc == null)
                {
                    targetPreviews.Add(new PatchTargetPreview(tdoc.File, tdoc.ResolvedSource, false, tdoc.Applied, tdoc.Failed,
                        $"- {tdoc.LoadError}", "", false));
                    continue;
                }

                string afterText = tdoc.Doc.ToString(Formatting.Indented).Replace("\r\n", "\n");
                string diff = BuildUnifiedDiff(tdoc.BeforeText, afterText);
                bool truncated = afterText.Length > MaxPatchedJsonChars;
                string clipped = truncated ? afterText[..MaxPatchedJsonChars] : afterText;
                targetPreviews.Add(new PatchTargetPreview(tdoc.File, tdoc.ResolvedSource, tdoc.Failed == 0,
                    tdoc.Applied, tdoc.Failed, diff, clipped, truncated));
            }

            string errorSummary = totalFailed == 0
                ? ""
                : string.Join("\n", entryPreviews.Where(e => !e.Ok).Select(e => e.Error).Take(5));

            return new PatchPreviewResult(
                totalFailed == 0 && patchArray.Count > 0,
                normRel,
                patchArray.Count,
                totalApplied,
                totalFailed,
                errorSummary,
                entryPreviews.ToArray(),
                targetPreviews.ToArray());
        }

        static TargetDoc LoadTarget(string modDir, string gameDir, string modId, string targetFile)
        {
            var doc = new TargetDoc { File = targetFile };
            try
            {
                var clean = targetFile.Trim().Replace('\\', '/');
                int colon = clean.IndexOf(':');
                string domain = colon > 0 ? clean[..colon].Trim().ToLowerInvariant() : "game";
                string sub = (colon >= 0 ? clean[(colon + 1)..] : clean).Trim().TrimStart('/');
                if (string.IsNullOrEmpty(sub))
                    throw new ArgumentException($"Invalid patch target '{targetFile}'.");
                if (!sub.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    sub += ".json";

                string resolved = null;
                if (!string.IsNullOrWhiteSpace(modDir))
                {
                    var modCand = AssetModel.SafeResolveInside(modDir, $"assets/{domain}/{sub}");
                    if (File.Exists(modCand))
                    {
                        resolved = AssetModel.ForwardRel(modDir, modCand);
                        doc.ResolvedSource = $"mod:{resolved}";
                        doc.Doc = JToken.Parse(CommentPreservingJson.StripUtf8Bom(File.ReadAllText(modCand, Encoding.UTF8)), AssetModel.RelaxedJson);
                    }
                }

                if (doc.Doc == null && !string.IsNullOrWhiteSpace(gameDir))
                {
                    var assetsRoot = Path.Combine(Path.GetFullPath(gameDir), "assets");
                    var roots = domain == "game" ? new[] { "survival", "game", "creative" } : new[] { domain };
                    foreach (var r in roots)
                    {
                        var vanCand = AssetModel.SafeResolveInside(assetsRoot, $"{r}/{sub}");
                        if (File.Exists(vanCand))
                        {
                            doc.ResolvedSource = $"vanilla:{r}/{sub}";
                            doc.Doc = JToken.Parse(CommentPreservingJson.StripUtf8Bom(File.ReadAllText(vanCand, Encoding.UTF8)), AssetModel.RelaxedJson);
                            break;
                        }
                    }
                }

                if (doc.Doc == null)
                {
                    doc.LoadError = $"Target asset '{targetFile}' was not found in mod or vanilla assets.";
                    return doc;
                }

                doc.BeforeText = doc.Doc.ToString(Formatting.Indented).Replace("\r\n", "\n");
                return doc;
            }
            catch (Exception ex)
            {
                doc.LoadError = ex.Message;
                return doc;
            }
        }

        static (string Before, string After) ApplyPatchOperation(ref JToken doc, string op, string ptr, JToken value, string fromPtr)
        {
            string normOp = op.ToLowerInvariant();
            if (string.IsNullOrEmpty(normOp))
                throw new ArgumentException("Missing patch 'op'.");
            if (!ptr.StartsWith('/') && ptr.Length > 0)
                throw new ArgumentException($"Patch path '{ptr}' must start with '/' (RFC-6901 JSON Pointer).");

            var segments = ParsePointer(ptr);
            if (normOp is "copy" or "move")
            {
                if (string.IsNullOrEmpty(fromPtr))
                    throw new ArgumentException($"Patch op '{op}' requires 'frompath'.");
                if (!fromPtr.StartsWith('/'))
                    throw new ArgumentException($"Patch frompath '{fromPtr}' must start with '/' (RFC-6901 JSON Pointer).");
                var copied = ResolveToken(doc, ParsePointer(fromPtr))?.DeepClone()
                    ?? throw new InvalidOperationException($"Source frompath '{fromPtr}' not found.");
                if (normOp == "move")
                    RemoveAt(ref doc, ParsePointer(fromPtr));
                var prev = TryFormat(ResolveToken(doc, segments));
                SetAt(ref doc, segments, copied, mustExist: false, appendArray: true);
                return (prev, TryFormat(copied));
            }

            switch (normOp)
            {
                case "replace":
                {
                    var prev = TryFormat(ResolveToken(doc, segments) ?? throw new InvalidOperationException($"Target path '{ptr}' does not exist."));
                    var cloned = (value ?? JValue.CreateNull()).DeepClone();
                    SetAt(ref doc, segments, cloned, mustExist: true, appendArray: false);
                    return (prev, TryFormat(cloned));
                }
                case "add":
                {
                    var prev = TryFormat(ResolveToken(doc, segments));
                    var cloned = (value ?? JValue.CreateNull()).DeepClone();
                    SetAt(ref doc, segments, cloned, mustExist: false, appendArray: true);
                    return (prev, TryFormat(cloned));
                }
                case "addeach":
                {
                    var cur = ResolveToken(doc, segments);
                    var prev = TryFormat(cur);
                    var arr = cur as JArray;
                    if (arr == null && cur == null)
                    {
                        arr = new JArray();
                        SetAt(ref doc, segments, arr, mustExist: false, appendArray: false);
                    }
                    else if (arr == null)
                    {
                        throw new InvalidOperationException($"Target '{ptr}' for addEach is not a JSON array.");
                    }

                    if (value is JArray items)
                    {
                        foreach (var item in items) arr.Add(item.DeepClone());
                    }
                    else if (value != null)
                    {
                        arr.Add(value.DeepClone());
                    }
                    return (prev, TryFormat(arr));
                }
                case "addmerge":
                {
                    if (value is not JObject mergeObj)
                        throw new ArgumentException("addMerge requires an object 'value'.");
                    var cur = ResolveToken(doc, segments);
                    var prev = TryFormat(cur);
                    var targetObj = cur as JObject;
                    if (targetObj == null && cur == null)
                    {
                        targetObj = new JObject();
                        SetAt(ref doc, segments, targetObj, mustExist: false, appendArray: false);
                    }
                    else if (targetObj == null)
                    {
                        throw new InvalidOperationException($"Target '{ptr}' for addMerge is not a JSON object.");
                    }
                    foreach (var p in mergeObj.Properties())
                    {
                        var ex = targetObj.Properties().FirstOrDefault(tp => string.Equals(tp.Name, p.Name, StringComparison.OrdinalIgnoreCase));
                        if (ex != null) ex.Value = p.Value.DeepClone();
                        else targetObj[p.Name] = p.Value.DeepClone();
                    }
                    return (prev, TryFormat(targetObj));
                }
                case "remove":
                {
                    var prevTok = ResolveToken(doc, segments) ?? throw new InvalidOperationException($"Target path '{ptr}' does not exist.");
                    var prev = TryFormat(prevTok);
                    RemoveAt(ref doc, segments);
                    return (prev, "<removed>");
                }
                default:
                    throw new ArgumentException($"Unsupported patch op '{op}'. Supported: replace, add, addEach, addMerge, remove, copy, move.");
            }
        }

        static string[] ParsePointer(string ptr)
        {
            if (string.IsNullOrEmpty(ptr) || ptr == "/") return Array.Empty<string>();
            return ptr[1..].Split('/')
                .Select(seg => seg.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal))
                .ToArray();
        }

        static JToken ResolveToken(JToken root, string[] segments)
        {
            var cur = root;
            foreach (var seg in segments)
            {
                if (cur is JObject obj)
                    cur = AssetModel.GetIgnoreCase(obj, seg);
                else if (cur is JArray arr && int.TryParse(seg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) && idx >= 0 && idx < arr.Count)
                    cur = arr[idx];
                else
                    return null;
                if (cur == null) return null;
            }
            return cur;
        }

        static void SetAt(ref JToken root, string[] segments, JToken newValue, bool mustExist, bool appendArray)
        {
            if (segments.Length == 0)
            {
                root = newValue;
                return;
            }
            var parent = ResolveToken(root, segments[..^1])
                ?? throw new InvalidOperationException($"Parent path '/{string.Join('/', segments[..^1])}' does not exist.");
            var leaf = segments[^1];

            if (parent is JObject obj)
            {
                var ex = obj.Properties().FirstOrDefault(p => string.Equals(p.Name, leaf, StringComparison.OrdinalIgnoreCase));
                if (mustExist && ex == null)
                    throw new InvalidOperationException($"Property '{leaf}' does not exist.");
                if (ex != null) ex.Value = newValue;
                else obj[leaf] = newValue;
            }
            else if (parent is JArray arr)
            {
                if (appendArray && leaf == "-")
                {
                    arr.Add(newValue);
                    return;
                }
                if (!int.TryParse(leaf, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                    throw new InvalidOperationException($"Expected numeric array index, got '{leaf}'.");
                if (mustExist)
                {
                    if (idx < 0 || idx >= arr.Count)
                        throw new InvalidOperationException($"Array index [{idx}] is out of bounds (count {arr.Count}).");
                    arr[idx] = newValue;
                }
                else
                {
                    if (idx < 0 || idx > arr.Count)
                        throw new InvalidOperationException($"Array insert index [{idx}] is out of bounds (count {arr.Count}).");
                    if (idx == arr.Count) arr.Add(newValue);
                    else arr.Insert(idx, newValue);
                }
            }
            else
            {
                throw new InvalidOperationException($"Cannot traverse non-container parent at '/{string.Join('/', segments[..^1])}'.");
            }
        }

        static void RemoveAt(ref JToken root, string[] segments)
        {
            if (segments.Length == 0)
                throw new InvalidOperationException("Cannot remove root document.");
            var parent = ResolveToken(root, segments[..^1])
                ?? throw new InvalidOperationException($"Parent path '/{string.Join('/', segments[..^1])}' does not exist.");
            var leaf = segments[^1];

            if (parent is JObject obj)
            {
                var ex = obj.Properties().FirstOrDefault(p => string.Equals(p.Name, leaf, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"Property '{leaf}' does not exist.");
                ex.Remove();
            }
            else if (parent is JArray arr)
            {
                if (!int.TryParse(leaf, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) || idx < 0 || idx >= arr.Count)
                    throw new InvalidOperationException($"Array index [{idx}] is out of bounds.");
                arr.RemoveAt(idx);
            }
            else
            {
                throw new InvalidOperationException("Parent is not an object or array.");
            }
        }

        static string TryFormat(JToken tok) =>
            tok == null ? "<missing>" : tok.Type == JTokenType.String ? tok.ToString() : tok.ToString(Formatting.None);

        static string BuildUnifiedDiff(string beforeText, string afterText)
        {
            var a = (beforeText ?? "").Replace("\r\n", "\n").Split('\n');
            var b = (afterText ?? "").Replace("\r\n", "\n").Split('\n');
            if (a.SequenceEqual(b)) return "(no changes)";

            // Simple prefix/suffix trimming + bounded LCS on middle region.
            int p = 0;
            while (p < a.Length && p < b.Length && a[p] == b[p]) p++;
            int s = 0;
            while (s < a.Length - p && s < b.Length - p && a[a.Length - 1 - s] == b[b.Length - 1 - s]) s++;

            int aMidLen = a.Length - p - s;
            int bMidLen = b.Length - p - s;
            var outLines = new List<string>();
            int ctxStart = Math.Max(0, p - 2);
            for (int i = ctxStart; i < p; i++)
                outLines.Add("  " + a[i]);

            if (aMidLen * bMidLen <= 40000)
            {
                var dp = new int[aMidLen + 1, bMidLen + 1];
                for (int i = aMidLen - 1; i >= 0; i--)
                {
                    for (int j = bMidLen - 1; j >= 0; j--)
                        dp[i, j] = a[p + i] == b[p + j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
                int x = 0, y = 0;
                while (x < aMidLen && y < bMidLen && outLines.Count < MaxDiffLines)
                {
                    if (a[p + x] == b[p + y]) { outLines.Add("  " + a[p + x]); x++; y++; }
                    else if (dp[x + 1, y] >= dp[x, y + 1]) { outLines.Add("- " + a[p + x]); x++; }
                    else { outLines.Add("+ " + b[p + y]); y++; }
                }
                while (x < aMidLen && outLines.Count < MaxDiffLines) { outLines.Add("- " + a[p + x]); x++; }
                while (y < bMidLen && outLines.Count < MaxDiffLines) { outLines.Add("+ " + b[p + y]); y++; }
            }
            else
            {
                for (int i = 0; i < Math.Min(aMidLen, 30); i++) outLines.Add("- " + a[p + i]);
                for (int j = 0; j < Math.Min(bMidLen, 30); j++) outLines.Add("+ " + b[p + j]);
            }

            int ctxEnd = Math.Min(a.Length, a.Length - s + 2);
            for (int i = a.Length - s; i < ctxEnd && outLines.Count < MaxDiffLines; i++)
                outLines.Add("  " + a[i]);
            if (outLines.Count >= MaxDiffLines)
                outLines.Add("... (diff truncated)");

            return string.Join("\n", outLines);
        }
    }
}
