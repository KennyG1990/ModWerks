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
    internal static class CommentPreservingJson
    {
        internal static readonly JToken RemovePropertySentinel = JValue.CreateUndefined();

        internal static string StripUtf8Bom(string text) =>
            text != null && text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;

        public static string ApplyUpdates(string originalText, IEnumerable<KeyValuePair<string, JToken>> updates)
        {
            var current = StripUtf8Bom(originalText);
            foreach (var (dotPath, newValue) in updates)
            {
                if (newValue == null) continue;
                current = ApplySingle(current, dotPath.Split('.'), newValue);
            }
            JToken.Parse(current, AssetModel.RelaxedJson);
            return current;
        }

        public static string ApplyDirectKey(string originalText, string exactKey, JToken newValue)
        {
            if (newValue == null) return originalText;
            var current = ApplySingle(StripUtf8Bom(originalText), new[] { exactKey }, newValue);
            JToken.Parse(current, AssetModel.RelaxedJson);
            return current;
        }

        public static string AppendRootArrayElement(string originalText, JToken newElement)
        {
            var text = StripUtf8Bom(originalText);
            var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            int rootStart = SkipTrivia(text, 0, text.Length);
            if (rootStart >= text.Length || text[rootStart] != '[')
                throw new InvalidDataException("Expected JSON array root.");
            int rootEnd = FindClosingDelimiter(text, rootStart, '[', ']');
            var spans = ScanArrayElements(text, rootStart, rootEnd);
            var elemIndent = DetectArrayElementIndent(text, spans, "  ");
            var formatted = FormatValue(newElement, elemIndent.Length, newline);

            string result;
            if (spans.Count == 0)
            {
                int lineStart = text.LastIndexOf('\n', Math.Max(0, rootEnd - 1));
                bool hasNewline = text[(rootStart + 1)..rootEnd].Contains('\n', StringComparison.Ordinal);
                if (!hasNewline)
                {
                    result = text[..(rootStart + 1)] + newline + elemIndent + formatted + newline + text[rootEnd..];
                }
                else if (lineStart >= rootStart && text[(lineStart + 1)..rootEnd].All(c => c is ' ' or '\t'))
                {
                    result = text[..(lineStart + 1)] + elemIndent + formatted + newline + text[(lineStart + 1)..];
                }
                else
                {
                    result = text[..rootEnd] + newline + elemIndent + formatted + newline + text[rootEnd..];
                }
            }
            else
            {
                var last = spans[^1];
                int afterLast = SkipTrivia(text, last.End, rootEnd);
                bool hasComma = afterLast < rootEnd && text[afterLast] == ',';
                int insertPos = hasComma ? afterLast + 1 : last.End;
                string prefix = hasComma ? "" : ",";

                int lineEnd = text.IndexOfAny(new[] { '\r', '\n' }, insertPos);
                bool tailComment = lineEnd >= 0 && lineEnd < rootEnd && text[insertPos..lineEnd].Trim().StartsWith("//", StringComparison.Ordinal);
                if (tailComment)
                {
                    int commentLineEnd = text[lineEnd] == '\r' && lineEnd + 1 < text.Length && text[lineEnd + 1] == '\n'
                        ? lineEnd + 2
                        : lineEnd + 1;
                    result = text[..last.End] + prefix + text[last.End..commentLineEnd] + elemIndent + formatted + newline + text[commentLineEnd..];
                }
                else
                {
                    result = text[..insertPos] + prefix + newline + elemIndent + formatted + text[insertPos..];
                }
            }

            JToken.Parse(result, AssetModel.RelaxedJson);
            return result;
        }

        public static string RemoveRootArrayElement(string originalText, int index)
        {
            var text = StripUtf8Bom(originalText);
            int rootStart = SkipTrivia(text, 0, text.Length);
            if (rootStart >= text.Length || text[rootStart] != '[')
                throw new InvalidDataException("Expected JSON array root.");
            int rootEnd = FindClosingDelimiter(text, rootStart, '[', ']');
            var spans = ScanArrayElements(text, rootStart, rootEnd);
            if (index < 0 || index >= spans.Count)
                throw new InvalidDataException($"Array index [{index}] does not exist.");

            var elem = spans[index];
            int lineStart = elem.Start;
            while (lineStart > rootStart + 1 && text[lineStart - 1] is ' ' or '\t')
                lineStart--;
            int removeStart = (lineStart == 0 || text[lineStart - 1] == '\n') ? lineStart : elem.Start;

            int afterElem = SkipTrivia(text, elem.End, rootEnd);
            bool hasTrailingComma = afterElem < rootEnd && text[afterElem] == ',';

            string result;
            if (hasTrailingComma)
            {
                int cutEnd = ExtendToLineEnd(text, afterElem + 1, rootEnd);
                result = text[..removeStart] + text[cutEnd..];
            }
            else
            {
                int endCut = ExtendToLineEnd(text, elem.End, rootEnd);
                if (index > 0)
                {
                    int prevAfter = SkipTrivia(text, spans[index - 1].End, elem.Start);
                    if (prevAfter < elem.Start && text[prevAfter] == ',')
                    {
                        var withoutComma = text[..prevAfter] + text[(prevAfter + 1)..];
                        result = withoutComma[..(removeStart - 1)] + withoutComma[(endCut - 1)..];
                    }
                    else
                    {
                        result = text[..removeStart] + text[endCut..];
                    }
                }
                else
                {
                    result = text[..removeStart] + text[endCut..];
                }
            }

            JToken.Parse(result, AssetModel.RelaxedJson);
            return result;
        }

        static string DetectArrayElementIndent(string text, List<(int Start, int End)> spans, string fallback)
        {
            if (spans.Count > 0)
            {
                int elemStart = spans[0].Start;
                int lineStart = text.LastIndexOf('\n', Math.Max(0, elemStart - 1));
                lineStart = lineStart < 0 ? 0 : lineStart + 1;
                var ws = text[lineStart..elemStart];
                if (ws.Length > 0 && ws.All(c => c is ' ' or '\t'))
                    return ws;
            }
            return fallback;
        }

        static string ApplySingle(string text, string[] segments, JToken value)
        {
            text = StripUtf8Bom(text);
            var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            int rootStart = SkipTrivia(text, 0, text.Length);
            if (rootStart >= text.Length)
                throw new InvalidDataException("Empty JSON document.");

            if (text[rootStart] == '[')
            {
                if (!int.TryParse(segments[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int arrIdx))
                    throw new InvalidDataException($"Expected numeric array index for root JSON array, got '{segments[0]}'.");
                int rootEnd = FindClosingDelimiter(text, rootStart, '[', ']');
                if (segments.Length == 1)
                    return text[..rootStart] + RewriteElement(text[rootStart..(rootEnd + 1)], arrIdx, value, 2, newline, "") + text[(rootEnd + 1)..];
                var elemSpan = FindArrayElement(text, rootStart, rootEnd, arrIdx)
                    ?? throw new InvalidDataException($"Array index [{arrIdx}] does not exist.");
                if (text[elemSpan.Start] != '{')
                    throw new InvalidDataException($"Array element [{arrIdx}] is not a JSON object.");
                return ReplaceOrInsertInObject(text, elemSpan.Start, elemSpan.End - 1, segments[1..], value, 2, newline);
            }

            if (text[rootStart] != '{') throw new InvalidDataException("Expected JSON object root.");
            int objEnd = FindClosingDelimiter(text, rootStart, '{', '}');
            return ReplaceOrInsertInObject(text, rootStart, objEnd, segments, value, 0, newline);
        }

        static string ReplaceOrInsertInObject(string text, int objStart, int objEnd, string[] segments, JToken value, int indentCols, string newline)
        {
            var props = ScanObjectProperties(text, objStart, objEnd);
            var targetKey = segments[0];
            var match = props.FirstOrDefault(p => string.Equals(p.Key, targetKey, StringComparison.OrdinalIgnoreCase));

            if (segments.Length == 1)
            {
                if (value.Type == JTokenType.Undefined)
                    return match == null ? text : RemovePropertyFromObject(text, objStart, objEnd, props, match);
                if (match != null)
                {
                    int childIndent = Math.Max(0, indentCols + 2);
                    var replacement = Rewrite(text[match.ValStart..match.ValEnd], value, childIndent, newline);
                    return text[..match.ValStart] + replacement + text[match.ValEnd..];
                }
                return InsertPropertyBeforeClose(text, objStart, objEnd, props, targetKey, value, indentCols, newline);
            }

            if (match != null)
            {
                if (text[match.ValStart] == '{')
                {
                    int childEnd = FindClosingDelimiter(text, match.ValStart, '{', '}');
                    return ReplaceOrInsertInObject(text, match.ValStart, childEnd, segments[1..], value, indentCols + 2, newline);
                }
                if (text[match.ValStart] == '[')
                {
                    if (!int.TryParse(segments[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int arrIdx))
                        throw new InvalidDataException($"Expected numeric array index after '{targetKey}', got '{segments[1]}'.");
                    int arrEnd = FindClosingDelimiter(text, match.ValStart, '[', ']');
                    if (segments.Length == 2)
                        return text[..match.ValStart] + RewriteElement(text[match.ValStart..(arrEnd + 1)], arrIdx, value, indentCols + 4, newline, targetKey) + text[(arrEnd + 1)..];
                    var elemSpan = FindArrayElement(text, match.ValStart, arrEnd, arrIdx)
                        ?? throw new InvalidDataException($"Array index '{targetKey}[{arrIdx}]' does not exist.");
                    if (text[elemSpan.Start] != '{')
                        throw new InvalidDataException($"Array element '{targetKey}[{arrIdx}]' is not a JSON object.");
                    return ReplaceOrInsertInObject(text, elemSpan.Start, elemSpan.End - 1, segments[2..], value, indentCols + 4, newline);
                }
                throw new InvalidDataException($"Cannot traverse non-object property '{targetKey}'.");
            }

            if (value.Type == JTokenType.Undefined)
                return text;

            var nested = new JObject();
            var cursor = nested;
            for (int i = 1; i < segments.Length - 1; i++)
            {
                var next = new JObject();
                cursor[segments[i]] = next;
                cursor = next;
            }
            cursor[segments[^1]] = value.DeepClone();
            return InsertPropertyBeforeClose(text, objStart, objEnd, props, targetKey, nested, indentCols, newline);
        }

        /// <summary>One entry of a list: changed, added right after the last one, or taken out.</summary>
        static string RewriteElement(string list, int index, JToken value, int indentCols, string newline, string name)
        {
            var spans = ScanArrayElements(list, 0, list.Length - 1);
            bool taking = value.Type == JTokenType.Undefined;
            if (index == spans.Count && !taking)
            {
                if (list.Contains('\n') || HasComment(list)) return AppendRootArrayElement(list, value);
                var text = value.ToString(Formatting.None);   // a list on one line stays on one line
                return spans.Count == 0 ? "[" + text + "]" : list[..spans[^1].End] + ", " + text + list[spans[^1].End..];
            }
            if (index < 0 || index >= spans.Count)
                throw new InvalidDataException($"Array index '{name}[{index}]' does not exist. There are {spans.Count} entries" + (taking ? "." : $"; use {spans.Count} to add one."));
            if (taking) return RemoveRootArrayElement(list, index);
            return list[..spans[index].Start] + Rewrite(list[spans[index].Start..spans[index].End], value, indentCols, newline) + list[spans[index].End..];
        }

        /// <summary>
        /// What takes the place of a value. In an object or a list only the parts that differ are written, so the comments
        /// between them stay, and so does the way a number is written (1.50).
        /// </summary>
        static string Rewrite(string old, JToken value, int indentCols, string newline)
        {
            var was = JToken.Parse(old, AssetModel.RelaxedJson);
            if (JToken.DeepEquals(was, value)) return old;
            if (was is JObject && value is JObject now && now.Properties().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == now.Count)
            {
                List<PropSpan> props;
                while ((props = ScanObjectProperties(old, 0, old.Length - 1)).FirstOrDefault(p => now.Property(p.Key) == null) is { } gone)
                    old = RemovePropertyFromObject(old, 0, old.Length - 1, props, gone);
                foreach (var p in now.Properties())
                    old = ReplaceOrInsertInObject(old, 0, old.Length - 1, new[] { p.Name }, p.Value, indentCols, newline);
                return old;
            }
            if (was is JArray from && value is JArray to && HasComment(old))
            {
                for (int gone = from.Count - to.Count; gone > 0; gone--)
                {
                    int at = 0;
                    while (at < to.Count && JToken.DeepEquals(from[at], to[at])) at++;
                    old = RemoveRootArrayElement(old, at);
                    from.RemoveAt(at);
                }
                for (int i = from.Count - 1; i >= 0; i--)
                {
                    var (start, end) = ScanArrayElements(old, 0, old.Length - 1)[i];
                    old = old[..start] + Rewrite(old[start..end], to[i], indentCols + 2, newline) + old[end..];
                }
                for (int i = from.Count; i < to.Count; i++) old = AppendRootArrayElement(old, to[i]);
                return old;
            }
            return FormatValue(value, indentCols, newline);
        }

        static bool HasComment(string text)
        {
            for (int pos = 0; pos < text.Length; pos++)
                if (IsQuote(text[pos])) pos = SkipString(text, pos) - 1;
                else if (text[pos] == '/' && pos + 1 < text.Length && text[pos + 1] is '/' or '*') return true;
            return false;
        }

        static string RemovePropertyFromObject(string text, int objStart, int objEnd, List<PropSpan> props, PropSpan match)
        {
            int matchIndex = props.IndexOf(match);
            int lineStart = match.KeyStart;
            while (lineStart > objStart + 1 && text[lineStart - 1] is ' ' or '\t')
                lineStart--;
            int removeStart = (lineStart == 0 || text[lineStart - 1] == '\n') ? lineStart : match.KeyStart;

            int afterVal = SkipTrivia(text, match.ValEnd, objEnd);
            bool hasTrailingComma = afterVal < objEnd && text[afterVal] == ',';

            if (hasTrailingComma)
            {
                int cutEnd = ExtendToLineEnd(text, afterVal + 1, objEnd);
                return text[..removeStart] + text[cutEnd..];
            }

            int endCut = ExtendToLineEnd(text, match.ValEnd, objEnd);
            if (matchIndex > 0)
            {
                int prevAfter = SkipTrivia(text, props[matchIndex - 1].ValEnd, match.KeyStart);
                if (prevAfter < match.KeyStart && text[prevAfter] == ',')
                {
                    var withoutComma = text[..prevAfter] + text[(prevAfter + 1)..];
                    return withoutComma[..(removeStart - 1)] + withoutComma[(endCut - 1)..];
                }
            }
            return text[..removeStart] + text[endCut..];
        }

        static int ExtendToLineEnd(string s, int pos, int limit)
        {
            int cur = pos;
            while (cur < limit && s[cur] is ' ' or '\t') cur++;
            if (cur + 1 < limit && s[cur] == '\r' && s[cur + 1] == '\n') return cur + 2;
            if (cur < limit && s[cur] == '\n') return cur + 1;
            return pos;
        }

        static string InsertPropertyBeforeClose(
            string text,
            int objStart,
            int objEnd,
            List<PropSpan> props,
            string key,
            JToken value,
            int indentCols,
            string newline)
        {
            var indent = DetectPropertyIndent(text, objStart, props, indentCols + 2);
            var propLine = $"{indent}{JsonConvert.SerializeObject(key)}: {FormatValue(value, indent.Length, newline)}";

            if (props.Count == 0)
            {
                var before = text[..(objStart + 1)];
                var after = text[objEnd..];
                return before + newline + propLine + newline + new string(' ', Math.Max(0, indentCols)) + after;
            }

            var last = props[^1];
            int afterLast = SkipTrivia(text, last.ValEnd, objEnd);
            bool hasComma = afterLast < objEnd && text[afterLast] == ',';
            int insertPos = hasComma ? afterLast + 1 : last.ValEnd;
            string prefix = hasComma ? "" : ",";

            int lineEnd = text.IndexOfAny(new[] { '\r', '\n' }, insertPos);
            bool tailCommentOnLastLine = lineEnd >= 0 && lineEnd < objEnd && text[insertPos..lineEnd].Trim().StartsWith("//", StringComparison.Ordinal);
            if (tailCommentOnLastLine)
            {
                // Append comma at valEnd before the comment, then insert new property after that line.
                int commentLineEnd = text[lineEnd] == '\r' && lineEnd + 1 < text.Length && text[lineEnd + 1] == '\n'
                    ? lineEnd + 2
                    : lineEnd + 1;
                return text[..last.ValEnd] + prefix + text[last.ValEnd..commentLineEnd] + propLine + newline + text[commentLineEnd..];
            }
            return text[..insertPos] + prefix + newline + propLine + text[insertPos..];
        }

        static string DetectPropertyIndent(string text, int objStart, List<PropSpan> props, int fallbackSpaces)
        {
            if (props.Count > 0)
            {
                int keyStart = props[0].KeyStart;
                int lineStart = text.LastIndexOf('\n', Math.Max(0, keyStart - 1));
                lineStart = lineStart < 0 ? 0 : lineStart + 1;
                var ws = text[lineStart..keyStart];
                if (ws.Length > 0 && ws.All(c => c is ' ' or '\t'))
                    return ws;
            }
            return new string(' ', Math.Max(2, fallbackSpaces));
        }

        static string FormatValue(JToken value, int baseIndent, string newline)
        {
            if (value == null || value.Type == JTokenType.Null) return "null";
            if (value is JValue) return value.ToString(Formatting.None);
            if (value is JArray arr && arr.All(x => x is JValue))
                return "[" + string.Join(", ", arr.Select(x => x.ToString(Formatting.None))) + "]";

            var raw = value.ToString(Formatting.Indented).Replace("\r\n", "\n");
            var pad = new string(' ', baseIndent);
            var lines = raw.Split('\n');
            if (lines.Length == 1) return lines[0];
            var sb = new StringBuilder(lines[0]);
            for (int i = 1; i < lines.Length; i++)
                sb.Append(newline).Append(pad).Append(lines[i]);
            return sb.ToString();
        }

        sealed record PropSpan(string Key, int KeyStart, int ValStart, int ValEnd);

        static List<PropSpan> ScanObjectProperties(string text, int objStart, int objEnd)
        {
            var result = new List<PropSpan>();
            int pos = SkipTrivia(text, objStart + 1, objEnd);
            while (pos < objEnd)
            {
                if (text[pos] == '}') break;
                if (text[pos] == ',') { pos = SkipTrivia(text, pos + 1, objEnd); continue; }

                int keyStart = pos;
                string key;
                if (IsQuote(text[pos]))
                {
                    int keyEnd = SkipString(text, pos);
                    key = JsonConvert.DeserializeObject<string>(text[pos..keyEnd]);
                    pos = keyEnd;
                }
                else
                {
                    while (pos < objEnd && !char.IsWhiteSpace(text[pos]) && text[pos] != ':' && text[pos] != ',' && text[pos] != '}')
                        pos++;
                    key = text[keyStart..pos];
                }

                pos = SkipTrivia(text, pos, objEnd);
                if (pos >= objEnd || text[pos] != ':')
                    throw new InvalidDataException($"Malformed JSON property near '{key}'.");
                pos = SkipTrivia(text, pos + 1, objEnd);
                int valStart = pos;
                int valEnd = MeasureValueEnd(text, valStart, objEnd);
                result.Add(new PropSpan(key, keyStart, valStart, valEnd));
                pos = SkipTrivia(text, valEnd, objEnd);
                if (pos < objEnd && text[pos] == ',')
                    pos = SkipTrivia(text, pos + 1, objEnd);
            }
            return result;
        }

        static List<(int Start, int End)> ScanArrayElements(string text, int arrStart, int arrEnd)
        {
            var spans = new List<(int Start, int End)>();
            int pos = SkipTrivia(text, arrStart + 1, arrEnd);
            while (pos < arrEnd)
            {
                if (text[pos] == ']') break;
                int elemStart = pos;
                int elemEnd = MeasureValueEnd(text, elemStart, arrEnd);
                spans.Add((elemStart, elemEnd));
                pos = SkipTrivia(text, elemEnd, arrEnd);
                if (pos < arrEnd && text[pos] == ',')
                    pos = SkipTrivia(text, pos + 1, arrEnd);
            }
            return spans;
        }

        static (int Start, int End)? FindArrayElement(string text, int arrStart, int arrEnd, int index)
        {
            if (index < 0) return null;
            var spans = ScanArrayElements(text, arrStart, arrEnd);
            return index < spans.Count ? spans[index] : null;
        }

        static int MeasureValueEnd(string text, int valStart, int limit)
        {
            if (valStart >= limit) throw new InvalidDataException("Unexpected end of JSON value.");
            char ch = text[valStart];
            if (IsQuote(ch)) return SkipString(text, valStart);
            if (ch == '{') return FindClosingDelimiter(text, valStart, '{', '}') + 1;
            if (ch == '[') return FindClosingDelimiter(text, valStart, '[', ']') + 1;

            int pos = valStart;
            while (pos < limit)
            {
                char c = text[pos];
                if (c is ',' or '}' or ']' || char.IsWhiteSpace(c)) break;
                if (c == '/' && pos + 1 < limit && (text[pos + 1] == '/' || text[pos + 1] == '*')) break;
                pos++;
            }
            return pos;
        }

        static int FindClosingDelimiter(string text, int openPos, char openChar, char closeChar)
        {
            int depth = 0;
            int pos = openPos;
            while (pos < text.Length)
            {
                char c = text[pos];
                if (IsQuote(c)) { pos = SkipString(text, pos); continue; }
                if (c == '/' && pos + 1 < text.Length)
                {
                    if (text[pos + 1] == '/') { pos = SkipLineComment(text, pos); continue; }
                    if (text[pos + 1] == '*') { pos = SkipBlockComment(text, pos); continue; }
                }
                if (c == openChar) depth++;
                else if (c == closeChar)
                {
                    depth--;
                    if (depth == 0) return pos;
                }
                pos++;
            }
            throw new InvalidDataException($"Unclosed '{openChar}' in JSON.");
        }

        // The game takes both, and each may stand inside the other.
        static bool IsQuote(char c) => c is '"' or '\'';

        static int SkipString(string text, int quotePos)
        {
            int pos = quotePos + 1;
            while (pos < text.Length)
            {
                if (text[pos] == '\\') { pos += 2; continue; }
                if (text[pos] == text[quotePos]) return pos + 1;
                pos++;
            }
            throw new InvalidDataException("Unterminated string literal in JSON.");
        }

        static int SkipLineComment(string text, int slashPos)
        {
            int nl = text.IndexOf('\n', slashPos + 2);
            return nl < 0 ? text.Length : nl + 1;
        }

        static int SkipBlockComment(string text, int slashPos)
        {
            int end = text.IndexOf("*/", slashPos + 2, StringComparison.Ordinal);
            return end < 0 ? text.Length : end + 2;
        }

        static int SkipTrivia(string text, int pos, int limit)
        {
            while (pos < limit)
            {
                if (char.IsWhiteSpace(text[pos]) || text[pos] == '\uFEFF') { pos++; continue; }
                if (text[pos] == '/' && pos + 1 < limit)
                {
                    if (text[pos + 1] == '/') { pos = Math.Min(limit, SkipLineComment(text, pos)); continue; }
                    if (text[pos + 1] == '*') { pos = Math.Min(limit, SkipBlockComment(text, pos)); continue; }
                }
                break;
            }
            return pos;
        }

        public static string ReadLangEntry(string modDir, string modId, string locale, string key)
        {
            var path = Path.Combine(modDir, "assets", modId, "lang", locale + ".json");
            if (!File.Exists(path)) return "";
            var obj = JObject.Parse(File.ReadAllText(path, Encoding.UTF8), AssetModel.RelaxedJson);
            return (string)AssetModel.GetIgnoreCase(obj, key) ?? "";
        }

        public static void WriteLangEntry(string modDir, string modId, string locale, string key, string value, AssetUndoHistory history = null)
        {
            var path = Path.Combine(modDir, "assets", modId, "lang", locale + ".json");
            byte[] oldBytes = File.Exists(path) ? File.ReadAllBytes(path) : null;
            if (oldBytes == null && value == null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string nextText;
            if (oldBytes != null)
            {
                var oldText = StripUtf8Bom(Encoding.UTF8.GetString(oldBytes));
                nextText = value == null
                    ? ApplyDirectKey(oldText, key, RemovePropertySentinel)
                    : ApplyDirectKey(oldText, key, new JValue(value));
            }
            else
            {
                nextText = new JObject { [key] = value ?? "" }.ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n";
            }
            var nextBytes = new UTF8Encoding(false).GetBytes(nextText);
            if (oldBytes != null && oldBytes.AsSpan().SequenceEqual(nextBytes)) return;
            if (oldBytes != null) history?.RecordEdit(path, oldBytes, nextBytes);
            AssetUndoHistory.WriteAtomic(path, nextBytes);
        }
    }
}
