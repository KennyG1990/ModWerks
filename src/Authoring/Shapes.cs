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
    internal sealed record ShapeElementSummary(
        string Path,
        int Depth,
        string Name,
        double[] From,
        double[] To,
        double[] RotationOrigin,
        double RotationX,
        double RotationY,
        double RotationZ,
        string PrimaryTexture,
        string[] EnabledFaces,
        int ChildCount);

    internal sealed record ShapeAnimationSummary(
        string Name,
        string Code,
        int QuantityFrames,
        string OnActivityStopped,
        string OnAnimationEnd);

    internal sealed record ShapeTreeState(
        string Path,
        string AssetRef,
        int TextureWidth,
        int TextureHeight,
        Dictionary<string, string> Textures,
        ShapeElementSummary[] Elements,
        ShapeAnimationSummary[] Animations);

    /// <summary>
    /// Inspects and mutates Vintage Story JSON shape element trees (`elements`/`children`, geometry,
    /// rotations, and textures) while preserving comments, formatting, and untouched keys.
    /// </summary>
    internal static class ShapeTreeService
    {
        static readonly string[] FaceNames = { "north", "east", "south", "west", "up", "down" };

        public static ShapeTreeState Load(string modDir, string relPath)
        {
            var info = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");
            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Shape file not found: {relPath}", fullPath);

            var normRel = AssetModel.ForwardRel(modDir, fullPath);
            if (!string.Equals(AssetModel.ClassifyAsset(normRel), "shape", StringComparison.OrdinalIgnoreCase) ||
                !normRel.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Asset '{normRel}' is not a Vintage Story JSON shape.");

            var rawText = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(fullPath, Encoding.UTF8));
            var root = JToken.Parse(rawText, AssetModel.RelaxedJson) as JObject
                ?? throw new InvalidDataException($"Shape '{normRel}' must be a JSON object.");

            int texW = TryInt(AssetModel.GetIgnoreCase(root, "textureWidth")) ?? 16;
            int texH = TryInt(AssetModel.GetIgnoreCase(root, "textureHeight")) ?? 16;

            var textures = new Dictionary<string, string>(StringComparer.Ordinal);
            if (AssetModel.GetIgnoreCase(root, "textures") is JObject texObj)
            {
                foreach (var p in texObj.Properties())
                    if (p.Value != null && p.Value.Type != JTokenType.Null)
                        textures[p.Name] = p.Value.ToString();
            }

            var flat = new List<ShapeElementSummary>();
            if (AssetModel.GetIgnoreCase(root, "elements") is JArray elemsArr)
                CollectElements(elemsArr, prefix: "", depth: 0, flat);

            var anims = new List<ShapeAnimationSummary>();
            if (AssetModel.GetIgnoreCase(root, "animations") is JArray animsArr)
            {
                foreach (var a in animsArr.OfType<JObject>())
                {
                    var name = ((string)AssetModel.GetIgnoreCase(a, "name") ?? "").Trim();
                    var code = ((string)AssetModel.GetIgnoreCase(a, "code") ?? name).Trim();
                    int qf = TryInt(AssetModel.GetIgnoreCase(a, "quantityframes")) ?? 0;
                    var onStop = ((string)AssetModel.GetIgnoreCase(a, "onActivityStopped") ?? "").Trim();
                    var onEnd = ((string)AssetModel.GetIgnoreCase(a, "onAnimationEnd") ?? "").Trim();
                    anims.Add(new ShapeAnimationSummary(name, code, qf, onStop, onEnd));
                }
            }

            return new ShapeTreeState(
                normRel,
                AssetModel.ComputeAssetRef(normRel, info.ModId, "shapes"),
                texW,
                texH,
                textures,
                flat.ToArray(),
                anims.ToArray());
        }

        public static ShapeTreeState Mutate(
            string modDir,
            string relPath,
            string action,
            string elementPath,
            string name,
            JObject props,
            AssetUndoHistory history)
        {
            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Shape file not found: {relPath}", fullPath);

            var normRel = AssetModel.ForwardRel(modDir, fullPath);
            if (!string.Equals(AssetModel.ClassifyAsset(normRel), "shape", StringComparison.OrdinalIgnoreCase) ||
                !normRel.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Asset '{normRel}' is not a Vintage Story JSON shape.");

            var oldBytes = File.ReadAllBytes(fullPath);
            var oldText = CommentPreservingJson.StripUtf8Bom(Encoding.UTF8.GetString(oldBytes));
            var root = JToken.Parse(oldText, AssetModel.RelaxedJson) as JObject
                ?? throw new InvalidDataException($"Shape '{normRel}' must be a JSON object.");

            var normAction = (action ?? "").Trim().ToLowerInvariant();
            string nextText;

            switch (normAction)
            {
                case "add_element":
                {
                    var elemName = !string.IsNullOrWhiteSpace(name)
                        ? name.Trim()
                        : ((string)AssetModel.GetIgnoreCase(props, "name"))?.Trim();
                    if (string.IsNullOrWhiteSpace(elemName))
                        elemName = $"Element{((AssetModel.GetIgnoreCase(root, "elements") as JArray)?.Count ?? 0) + 1}";

                    var primaryTex = DetectPrimaryTextureKey(root);
                    var created = BuildCuboidElement(elemName, props, primaryTex);

                    if (string.IsNullOrWhiteSpace(elementPath))
                    {
                        var existingRootElems = AssetModel.GetIgnoreCase(root, "elements") as JArray;
                        var nextArr = existingRootElems != null ? (JArray)existingRootElems.DeepClone() : new JArray();
                        nextArr.Add(created);
                        nextText = CommentPreservingJson.ApplyUpdates(oldText, new[]
                        {
                            new KeyValuePair<string, JToken>("elements", nextArr)
                        });
                    }
                    else
                    {
                        var (parentObj, jsonElemPath) = ResolveElement(root, elementPath);
                        var existingChildren = AssetModel.GetIgnoreCase(parentObj, "children") as JArray;
                        var nextChildren = existingChildren != null ? (JArray)existingChildren.DeepClone() : new JArray();
                        nextChildren.Add(created);
                        nextText = CommentPreservingJson.ApplyUpdates(oldText, new[]
                        {
                            new KeyValuePair<string, JToken>($"{jsonElemPath}.children", nextChildren)
                        });
                    }
                    break;
                }
                case "update_element":
                {
                    if (string.IsNullOrWhiteSpace(elementPath))
                        throw new ArgumentException("element_path is required for action 'update_element'.");
                    var (elemObj, jsonElemPath) = ResolveElement(root, elementPath);
                    var updates = CollectElementFieldUpdates(elemObj, jsonElemPath, name, props);
                    if (updates.Count == 0)
                        return Load(modDir, normRel);
                    nextText = CommentPreservingJson.ApplyUpdates(oldText, updates);
                    break;
                }
                case "remove_element":
                {
                    if (string.IsNullOrWhiteSpace(elementPath))
                        throw new ArgumentException("element_path is required for action 'remove_element'.");
                    var indices = ParseElementPathIndices(elementPath);
                    if (indices.Length == 1)
                    {
                        var rootElems = AssetModel.GetIgnoreCase(root, "elements") as JArray
                            ?? throw new InvalidDataException("Shape has no 'elements' array.");
                        int idx = indices[0];
                        if (idx < 0 || idx >= rootElems.Count)
                            throw new ArgumentException($"Shape element '{elementPath}' does not exist.");
                        if (rootElems.Count <= 1)
                            throw new ArgumentException("Cannot remove the only root element of a shape.");
                        var nextArr = (JArray)rootElems.DeepClone();
                        nextArr.RemoveAt(idx);
                        nextText = CommentPreservingJson.ApplyUpdates(oldText, new[]
                        {
                            new KeyValuePair<string, JToken>("elements", nextArr)
                        });
                    }
                    else
                    {
                        var parentPath = string.Join('.', indices[..^1]);
                        var (parentObj, jsonParentPath) = ResolveElement(root, parentPath);
                        var children = AssetModel.GetIgnoreCase(parentObj, "children") as JArray
                            ?? throw new ArgumentException($"Element '{parentPath}' has no children.");
                        int idx = indices[^1];
                        if (idx < 0 || idx >= children.Count)
                            throw new ArgumentException($"Shape element '{elementPath}' does not exist.");
                        var nextChildren = (JArray)children.DeepClone();
                        nextChildren.RemoveAt(idx);
                        var replacement = nextChildren.Count > 0
                            ? (JToken)nextChildren
                            : CommentPreservingJson.RemovePropertySentinel;
                        nextText = CommentPreservingJson.ApplyUpdates(oldText, new[]
                        {
                            new KeyValuePair<string, JToken>($"{jsonParentPath}.children", replacement)
                        });
                    }
                    break;
                }
                case "set_texture":
                {
                    var key = (!string.IsNullOrWhiteSpace(name) ? name : (string)AssetModel.GetIgnoreCase(props, "key"))?.Trim().TrimStart('#');
                    if (string.IsNullOrWhiteSpace(key))
                        throw new ArgumentException("Texture key 'name' (e.g. 'all' or 'accent') is required for 'set_texture'.");
                    if (key.Contains('.'))
                        throw new ArgumentException("Texture alias key cannot contain '.'.");
                    var texVal = ((string)AssetModel.GetIgnoreCase(props, "value") ?? (string)AssetModel.GetIgnoreCase(props, "texture"))?.Trim();
                    var token = string.IsNullOrEmpty(texVal)
                        ? CommentPreservingJson.RemovePropertySentinel
                        : new JValue(texVal);
                    nextText = CommentPreservingJson.ApplyUpdates(oldText, new[]
                    {
                        new KeyValuePair<string, JToken>($"textures.{key}", token)
                    });
                    break;
                }
                default:
                    throw new ArgumentException($"Unsupported shape action '{action}'. Use inspect, add_element, update_element, remove_element, or set_texture.");
            }

            JToken.Parse(nextText, AssetModel.RelaxedJson);
            var nextBytes = new UTF8Encoding(false).GetBytes(nextText);
            if (!oldBytes.AsSpan().SequenceEqual(nextBytes))
            {
                AssetUndoHistory.WriteAtomic(fullPath, nextBytes);
                history?.RecordEdit(fullPath, oldBytes, nextBytes);
            }
            return Load(modDir, normRel);
        }

        public static JObject BuildDefaultShapeObject(string cuboidName, string textureAssetRef, double[] fromVec, double[] toVec, int texWidth = 16, int texHeight = 16)
        {
            var from = fromVec is { Length: 3 } ? fromVec : new[] { 0.0, 0.0, 0.0 };
            var to = toVec is { Length: 3 } ? toVec : new[] { 16.0, 16.0, 16.0 };
            var props = new JObject
            {
                ["from"] = new JArray(from[0], from[1], from[2]),
                ["to"] = new JArray(to[0], to[1], to[2]),
                ["rotationOrigin"] = new JArray(8.0, 0.0, 8.0)
            };
            return new JObject
            {
                ["textureWidth"] = texWidth,
                ["textureHeight"] = texHeight,
                ["textures"] = new JObject
                {
                    ["all"] = string.IsNullOrWhiteSpace(textureAssetRef) ? "game:block/stone/brick/granite1" : textureAssetRef.Trim()
                },
                ["elements"] = new JArray(BuildCuboidElement(cuboidName, props, "all"))
            };
        }

        public static string FormatVec3(double[] vec) =>
            vec is { Length: 3 }
                ? $"{vec[0].ToString("0.###", CultureInfo.InvariantCulture)}, {vec[1].ToString("0.###", CultureInfo.InvariantCulture)}, {vec[2].ToString("0.###", CultureInfo.InvariantCulture)}"
                : "";

        public static double[] ParseVec3(JToken tok, string fieldName)
        {
            if (tok == null || tok.Type == JTokenType.Null)
                throw new ArgumentException($"{fieldName} requires 3 finite numbers [x, y, z].");
            if (tok is JArray arr)
            {
                if (arr.Count != 3)
                    throw new ArgumentException($"{fieldName} requires 3 numbers [x, y, z], got {arr.Count}.");
                var res = new double[3];
                for (int i = 0; i < 3; i++)
                {
                    var d = TryDbl(arr[i])
                        ?? throw new ArgumentException($"{fieldName}[{i}] must be a finite number.");
                    res[i] = d;
                }
                return res;
            }
            return ParseVec3String(tok.ToString(), fieldName);
        }

        public static double[] ParseVec3String(string raw, string fieldName)
        {
            var trimmed = (raw ?? "").Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                trimmed = trimmed[1..^1];
            var parts = trimmed.Split(new[] { ',', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3)
                throw new ArgumentException($"{fieldName} expects 3 numbers (e.g. '2, 0, 2').");
            var res = new double[3];
            for (int i = 0; i < 3; i++)
            {
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
                    throw new ArgumentException($"{fieldName} component '{parts[i]}' must be finite.");
                res[i] = v;
            }
            return res;
        }

        static string DetectPrimaryTextureKey(JObject root)
        {
            if (AssetModel.GetIgnoreCase(root, "textures") is JObject tex && tex.Properties().FirstOrDefault() is { } first)
                return first.Name;
            return "all";
        }

        static JObject BuildCuboidElement(string name, JObject props, string primaryTexKey)
        {
            var from = props != null && AssetModel.GetIgnoreCase(props, "from") is { } fTok
                ? ParseVec3(fTok, "from")
                : new[] { 2.0, 0.0, 2.0 };
            var to = props != null && AssetModel.GetIgnoreCase(props, "to") is { } tTok
                ? ParseVec3(tTok, "to")
                : new[] { 14.0, 12.0, 14.0 };
            var origin = props != null && AssetModel.GetIgnoreCase(props, "rotationOrigin") is { } oTok
                ? ParseVec3(oTok, "rotationOrigin")
                : new[] { 8.0, 0.0, 8.0 };

            var texRef = (string)AssetModel.GetIgnoreCase(props, "texture");
            if (string.IsNullOrWhiteSpace(texRef))
                texRef = "#" + primaryTexKey;
            else if (!texRef.StartsWith('#'))
                texRef = "#" + texRef.Trim();

            var faces = new JObject();
            foreach (var dir in FaceNames)
            {
                faces[dir] = new JObject
                {
                    ["texture"] = texRef,
                    ["autoUv"] = true
                };
            }

            var elem = new JObject
            {
                ["name"] = name,
                ["from"] = new JArray(from[0], from[1], from[2]),
                ["to"] = new JArray(to[0], to[1], to[2]),
                ["rotationOrigin"] = new JArray(origin[0], origin[1], origin[2]),
            };

            foreach (var axis in new[] { "rotationX", "rotationY", "rotationZ" })
            {
                if (props != null && AssetModel.GetIgnoreCase(props, axis) is { } rTok && TryDbl(rTok) is { } rv && Math.Abs(rv) > 1e-6)
                    elem[axis] = rv;
            }
            elem["faces"] = faces;
            return elem;
        }

        static List<KeyValuePair<string, JToken>> CollectElementFieldUpdates(JObject elemObj, string jsonElemPath, string name, JObject props)
        {
            var updates = new List<KeyValuePair<string, JToken>>();
            var effName = !string.IsNullOrWhiteSpace(name) ? name.Trim() : ((string)AssetModel.GetIgnoreCase(props, "name"))?.Trim();
            if (!string.IsNullOrWhiteSpace(effName))
                updates.Add(new KeyValuePair<string, JToken>($"{jsonElemPath}.name", new JValue(effName)));

            if (props != null)
            {
                foreach (var vecKey in new[] { "from", "to", "rotationOrigin" })
                {
                    if (AssetModel.GetIgnoreCase(props, vecKey) is { } tok)
                    {
                        var v = ParseVec3(tok, vecKey);
                        updates.Add(new KeyValuePair<string, JToken>($"{jsonElemPath}.{vecKey}", new JArray(v[0], v[1], v[2])));
                    }
                }
                foreach (var rotKey in new[] { "rotationX", "rotationY", "rotationZ" })
                {
                    if (AssetModel.GetIgnoreCase(props, rotKey) is { } rTok)
                    {
                        if (rTok.Type == JTokenType.Null)
                            updates.Add(new KeyValuePair<string, JToken>($"{jsonElemPath}.{rotKey}", CommentPreservingJson.RemovePropertySentinel));
                        else
                        {
                            double rv = TryDbl(rTok) ?? throw new ArgumentException($"{rotKey} must be a finite number.");
                            updates.Add(new KeyValuePair<string, JToken>($"{jsonElemPath}.{rotKey}", new JValue(rv)));
                        }
                    }
                }
                if (AssetModel.GetIgnoreCase(props, "texture") is { } texTok && !string.IsNullOrWhiteSpace(texTok.ToString()))
                {
                    var normTex = texTok.ToString().Trim();
                    if (!normTex.StartsWith('#')) normTex = "#" + normTex;
                    if (AssetModel.GetIgnoreCase(elemObj, "faces") is JObject facesObj && facesObj.Properties().Any())
                    {
                        foreach (var fp in facesObj.Properties())
                        {
                            if (fp.Value is JObject)
                                updates.Add(new KeyValuePair<string, JToken>($"{jsonElemPath}.faces.{fp.Name}.texture", new JValue(normTex)));
                        }
                    }
                    else
                    {
                        var createdFaces = new JObject();
                        foreach (var dir in FaceNames)
                            createdFaces[dir] = new JObject { ["texture"] = normTex, ["autoUv"] = true };
                        updates.Add(new KeyValuePair<string, JToken>($"{jsonElemPath}.faces", createdFaces));
                    }
                }
            }
            return updates;
        }

        static int[] ParseElementPathIndices(string elementPath)
        {
            var raw = (elementPath ?? "").Trim();
            if (raw.StartsWith("elements.", StringComparison.OrdinalIgnoreCase))
                raw = raw["elements.".Length..];
            var segs = raw.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 0)
                throw new ArgumentException("Shape element path is empty.");
            var indices = new int[segs.Length];
            for (int i = 0; i < segs.Length; i++)
            {
                if (!int.TryParse(segs[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) || v < 0)
                    throw new ArgumentException($"Invalid shape element path segment '{segs[i]}' in '{elementPath}'. Use dot-separated indices like '0' or '0.1'.");
                indices[i] = v;
            }
            return indices;
        }

        static (JObject Element, string JsonPath) ResolveElement(JObject root, string elementPath)
        {
            var indices = ParseElementPathIndices(elementPath);
            var arr = AssetModel.GetIgnoreCase(root, "elements") as JArray
                ?? throw new InvalidDataException("Shape does not define an 'elements' array.");

            JObject current = null;
            var jsonParts = new List<string> { "elements" };
            for (int d = 0; d < indices.Length; d++)
            {
                int idx = indices[d];
                if (arr == null || idx < 0 || idx >= arr.Count)
                    throw new ArgumentException($"Shape element '{elementPath}' was not found.");
                current = arr[idx] as JObject
                    ?? throw new InvalidDataException($"Shape element [{idx}] in '{elementPath}' is not a JSON object.");
                jsonParts.Add(idx.ToString(CultureInfo.InvariantCulture));
                if (d + 1 < indices.Length)
                {
                    arr = AssetModel.GetIgnoreCase(current, "children") as JArray;
                    jsonParts.Add("children");
                }
            }
            return (current, string.Join('.', jsonParts));
        }

        static void CollectElements(JArray arr, string prefix, int depth, List<ShapeElementSummary> dst)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JObject obj) continue;
                string path = string.IsNullOrEmpty(prefix)
                    ? i.ToString(CultureInfo.InvariantCulture)
                    : $"{prefix}.{i.ToString(CultureInfo.InvariantCulture)}";

                var elemName = ((string)AssetModel.GetIgnoreCase(obj, "name") ?? $"element_{i}").Trim();
                var from = ReadVec3(AssetModel.GetIgnoreCase(obj, "from")) ?? new[] { 0.0, 0.0, 0.0 };
                var to = ReadVec3(AssetModel.GetIgnoreCase(obj, "to")) ?? new[] { 0.0, 0.0, 0.0 };
                var origin = ReadVec3(AssetModel.GetIgnoreCase(obj, "rotationOrigin")) ?? new[] { 0.0, 0.0, 0.0 };
                double rx = TryDbl(AssetModel.GetIgnoreCase(obj, "rotationX")) ?? 0;
                double ry = TryDbl(AssetModel.GetIgnoreCase(obj, "rotationY")) ?? 0;
                double rz = TryDbl(AssetModel.GetIgnoreCase(obj, "rotationZ")) ?? 0;

                var enabledFaces = new List<string>();
                string primaryTex = null;
                if (AssetModel.GetIgnoreCase(obj, "faces") is JObject faces)
                {
                    foreach (var fp in faces.Properties())
                    {
                        if (fp.Value is not JObject fo) continue;
                        var en = AssetModel.GetIgnoreCase(fo, "enabled");
                        if (en != null && en.Type == JTokenType.Boolean && !en.Value<bool>()) continue;
                        enabledFaces.Add(fp.Name);
                        primaryTex ??= ((string)AssetModel.GetIgnoreCase(fo, "texture"))?.Trim();
                    }
                }

                var children = AssetModel.GetIgnoreCase(obj, "children") as JArray;
                dst.Add(new ShapeElementSummary(
                    path,
                    depth,
                    elemName,
                    from,
                    to,
                    origin,
                    rx,
                    ry,
                    rz,
                    primaryTex ?? "",
                    enabledFaces.ToArray(),
                    children?.Count ?? 0));

                if (children != null && children.Count > 0)
                    CollectElements(children, path, depth + 1, dst);
            }
        }

        static double[] ReadVec3(JToken tok)
        {
            if (tok is not JArray arr || arr.Count < 3) return null;
            var x = TryDbl(arr[0]);
            var y = TryDbl(arr[1]);
            var z = TryDbl(arr[2]);
            return x.HasValue && y.HasValue && z.HasValue ? new[] { x.Value, y.Value, z.Value } : null;
        }

        static int? TryInt(JToken tok) => TryDbl(tok) is { } d ? (int)Math.Round(d) : null;

        static double? TryDbl(JToken tok)
        {
            if (tok == null || tok.Type == JTokenType.Null) return null;
            if (tok is JValue jv && double.TryParse(Convert.ToString(jv.Value, CultureInfo.InvariantCulture),
                NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d))
                return d;
            return null;
        }
    }
}
