using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsLive.Checks
{
    public enum Severity { Error, Warning }

    /// <summary>One problem the doctor found in a mod, with what to do about it and the lesson that taught it.</summary>
    public sealed record Finding(string Rule, Severity Severity, string File, string Message, string Fix, int Lesson)
    {
        /// <summary>What is wrong and what to do, with the lesson if there is one.</summary>
        public string Advice => $"{Message} Fix: {Fix}{(Lesson == 0 ? "" : $" (lesson {Lesson})")}";
        public override string ToString() => $"{(Severity == Severity.Error ? "error" : "warning")} {Rule} {File}: {Advice}";
    }

    /// <summary>
    /// Checks a mod folder for mistakes that were already made once. Every rule here came from a real problem: the
    /// rule's Lesson is the GitHub issue that holds what happened and the evidence. When you solve a new problem,
    /// add a rule (or a crash signature in CrashLog) and its issue.
    /// The editor runs this before Play and refuses a mod with errors; agents run it as vs_check.
    /// </summary>
    public static class ModDoctor
    {
        // The numbers of the lessons these rules come from.
        public const int MeshBlockInChunk = 44, GltfBroken = 45, ItemObjNeedsBlock = 46, ObjFormat = 47,
            CreatureShapeJson = 48, MeshTextureKey = 49, ItemObjJsonStub = 50, InventoryObjAtlas = 132,
            CookingTransition = 362, WorldConfigIssue = 25, WorldgenIssue = 24, ModManifestIssue = 15;

        static readonly JsonLoadSettings Relaxed = new() { CommentHandling = CommentHandling.Ignore, DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Replace };

        public static List<Finding> Check(string modDir)
        {
            var found = new List<Finding>();
            void Add(string rule, Severity sev, string file, string msg, string fix, int lesson) =>
                found.Add(new Finding(rule, sev, Rel(modDir, file), msg, fix, lesson));

            var info = Path.Combine(modDir, "modinfo.json");
            if (!File.Exists(info)) { Add("VSL000", Severity.Error, info, "modinfo.json is missing.", "Add modinfo.json with type, modid, name and version.", 0); return found; }
            if (ManifestProblem(File.ReadAllBytes(info), modDir) is string manifestErr)
            {
                Add("VSL013", Severity.Error, info, manifestErr,
                    "Fix modinfo.json so modid, name, SemVer version, type, side, iconPath, and dependencies are valid.", ModManifestIssue);
                return found;
            }
            var code = CodeFiles(modDir).ToList();
            var kind = TypeOf(modDir);
            if (kind == null)
                Add("VSL014", Severity.Error, info, "it does not say what kind of mod this is, and the game loads none without that.",
                    "Set \"type\": \"code\" for a mod with C#, or \"type\": \"content\" for one without.", 0);
            else if (kind == "theme")
                Add("VSL014", Severity.Error, info, "it is a theme (type: theme), and the editor does not play those.",
                    "Set \"type\": \"content\" for a mod with blocks, items or recipes. Try a theme in the game itself.", 0);
            else if (kind == "content" && code.Count > 0)
                Add("VSL014", Severity.Error, code[0], $"modinfo.json says that the mod has no code (type: content), and this is C#{(code.Count == 2 ? ", as is another file" : code.Count > 2 ? $", as are {code.Count - 1} more files" : "")}. The game leaves it out.",
                    "Set \"type\": \"code\" in modinfo.json, or delete the C# files. Then Stop and Play.", 0);
            // A mod may bring its assembly along ready made.
            else if (kind == "code" && code.Count == 0 && Directory.GetFiles(modDir, "*.dll").Length == 0)
                Add("VSL014", Severity.Error, info, "it says that the mod has code (type: code), and there is no .cs file. The game does not load such a mod.",
                    "Set \"type\": \"content\" in modinfo.json, or add a mod system. Then Stop and Play.", 0);
            CheckCooking(modDir, found);
            CheckWorldConfig(modDir, found);
            CheckWorldgen(modDir, found);

            var assetsRoot = Path.Combine(modDir, "assets");
            var domainDirs = Directory.Exists(assetsRoot) ? Directory.GetDirectories(assetsRoot) : Array.Empty<string>();
            var blocks = new List<(string domain, string file, JObject json)>();
            var items = new List<(string domain, string file, JObject json)>();
            var entities = new List<(string domain, string file, JObject json)>();
            foreach (var domainDir in domainDirs)
            {
                var domain = Path.GetFileName(domainDir).ToLowerInvariant();
                blocks.AddRange(Load(Path.Combine(domainDir, "blocktypes")).Select(x => (domain, x.file, x.json)));
                items.AddRange(Load(Path.Combine(domainDir, "itemtypes")).Select(x => (domain, x.file, x.json)));
                entities.AddRange(Load(Path.Combine(domainDir, "entities")).Select(x => (domain, x.file, x.json)));
            }
            var meshClasses = MeshBlockClasses(modDir);

            // Every OBJ shape that some block names: the client loads OBJ files only for these.
            var blockObjs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (domain, file, json) in blocks)
                foreach (var shape in Shapes(json, includeInventory: true))
                    if (Format(shape) == "obj" && Base(shape, domain) is string b) blockObjs.Add(b);

            foreach (var (domain, file, json) in blocks)
            {
                // 1.22.7 resolves ShapeInventory through the JSON shape dictionary, even for an OBJ.
                // A same-named stub on disk does not populate that dictionary during a live join.
                if (Values(json, "shapeInventory").OfType<JObject>().Any(s => Format(s) == "obj"))
                    Add("VSL009", Severity.Error, file,
                        "An OBJ in shapeInventory can fail client texture loading after the server has registered the block.",
                        "Use a JSON inventory shape. For an OBJ item, use the mesh-safe modelhost in samples/Coverage.",
                        InventoryObjAtlas);
                var chunkMesh = Shapes(json, includeInventory: false).Where(s => Format(s) is "obj" or "gltfembedded").ToList();
                if (chunkMesh.Count > 0)
                {
                    var classes = Values(json, "class").Select(c => (string)c).Where(c => c != null).ToList();
                    if (classes.Count == 0 || classes.Any(c => !meshClasses.Contains(c)))
                        Add("VSL001", Severity.Error, file,
                            "This block's shape is a mesh. Placed in the world it crashes the 1.22 chunk renderer (UpdateSSBOMesh takes quads only).",
                            "Give it a block class that empties its chunk mesh (override OnJsonTesselation) and a block entity that draws the mesh, like samples/Coverage/MeshModelBlock.cs; or use a JSON shape.",
                            MeshBlockInChunk);
                    else if (!Values(json, "entityClass").Any())
                        Add("VSL001", Severity.Error, file,
                            "This mesh block empties its chunk mesh but has no entityClass, so nothing draws it in the world.",
                            "Add entityClass naming the block entity that draws the mesh (e.g. VslCoverage.MeshModel).",
                            MeshBlockInChunk);
                }
            }

            foreach (var (domain, file, json) in blocks.Concat(items))
                foreach (var shape in Shapes(json, includeInventory: true))
                {
                    var format = Format(shape);
                    if (format == "gltfembedded")
                        Add("VSL002", Severity.Error, file, "Shape format gltfembedded is broken in 1.22 (vanilla disables its own test block for it).",
                            "Export it as OBJ and bring it in with Import media… (vs_import_model); use format \"obj\".", GltfBroken);
                    if (format == "obj" && !HasTexture(json, "obj"))
                        Add("VSL006", Severity.Error, file, "This mesh shape has no texture named \"obj\", so it draws with the unknown texture.",
                            "Add textures: { obj: { base: \"<kind>/<name>\" } }.", MeshTextureKey);
                }

            foreach (var (domain, file, json) in items)
                foreach (var shape in Shapes(json, includeInventory: true).Where(s => Format(s) == "obj"))
                {
                    if (Base(shape, domain) is not string b) continue;
                    if (!blockObjs.Contains(b))
                        Add("VSL003", Severity.Error, file, $"Item shape {b} is an OBJ that no block names. The client loads OBJ files only for block shapes, so the item fails to draw.",
                            "Name the same shape in a block: add it to the mod's modelhost block (samples/Coverage/assets/vslcoverage/blocktypes/modelhost.json).", ItemObjNeedsBlock);
                    int colon = b.IndexOf(':');
                    if (colon > 0)
                    {
                        var shapeDomain = b[..colon];
                        var shapeDir = Path.Combine(assetsRoot, shapeDomain);
                        if (Directory.Exists(shapeDir))
                        {
                            var stub = Path.Combine(shapeDir, "shapes", b[(colon + 1)..].Replace('/', Path.DirectorySeparatorChar) + ".json");
                            if (!File.Exists(stub))
                                Add("VSL008", Severity.Warning, file, $"The game also looks for {b}.json for items and logs a startup warning when it is missing.",
                                    "Add a stub shape next to the OBJ: { \"textures\": {}, \"elements\": [] } (Import media… writes it).", ItemObjJsonStub);
                            else if (Parse(stub) is JObject stubJson && Field(stubJson, "textures") is not JObject)
                                Add("VSL008", Severity.Error, stub, "This item shape has no \"textures\". The tool rack reads the shape textures of every tool and rackable item while the world loads, and crashes on a missing one.",
                                    "Write the stub as { \"textures\": {}, \"elements\": [] }.", CrashLog.StubWithoutTextures);
                        }
                    }
                }

            foreach (var (domain, file, json) in entities)
            {
                var client = Field(json, "client") as JObject;
                if (client == null) continue;
                foreach (var shape in Shapes(client, includeInventory: false))
                    if (Format(shape) is string f && f != "vintagestory")
                        Add("VSL005", Severity.Error, file, $"Creature shapes load from the game's JSON format only; format \"{f}\" makes the creature invisible.",
                            "Build a JSON shape from boxes on bones, or let Import media make one from a rigged FBX model.", CreatureShapeJson);
            }

            foreach (var domainDir in domainDirs)
            {
                var shapesDir = Path.Combine(domainDir, "shapes");
                if (Directory.Exists(shapesDir))
                    foreach (var obj in Directory.GetFiles(shapesDir, "*.obj", SearchOption.AllDirectories))
                        if (ObjProblem(obj) is string problem)
                            Add("VSL004", Severity.Error, obj, "The game's OBJ reader cannot use this file: " + problem,
                                "Bring the model in with Import media, which writes triangles with one v/vt/vn per corner.", ObjFormat);
            }

            return found;
        }

        // CookingRecipe.ToBytes writes the transition even for a nonfood output.
        // A domain can differ from the mod ID. Inspect each recipe, including arrays.
        static void CheckCooking(string modDir, List<Finding> found)
        {
            var root = Path.Combine(modDir, "assets");
            if (!Directory.Exists(root)) return;
            foreach (var domain in Directory.EnumerateDirectories(root))
            foreach (var (file, recipe) in Load(Path.Combine(domain, "recipes", "cooking")))
            {
                if (bool.TryParse(Field(recipe, "enabled")?.ToString(), out var enabled) && !enabled) continue;
                var props = Field(recipe, "perishableProps") as JObject;
                var stack = props == null ? null : Field(props, "transitionedStack") as JObject;
                string missing = props == null ? "perishableProps"
                    : stack == null ? "transitionedStack"
                    : string.IsNullOrWhiteSpace(Field(stack, "code")?.ToString()) ? "transitionedStack.code"
                    : Field(props, "freshHours")?.Type == JTokenType.Null ? "freshHours"
                    : Field(props, "transitionHours")?.Type == JTokenType.Null ? "transitionHours"
                    : null;
                if (missing == null) continue;
                var code = Field(recipe, "code")?.ToString() ?? "(unnamed)";
                found.Add(new Finding("VSL010", Severity.Error, Rel(modDir, file),
                    $"Cooking recipe {code} lacks {missing}. The server can crash while sending recipes.",
                    "Supply perishableProps with a valid transitionedStack and code. For nonfood use type None and the output stack. Omit duration fields to use defaults instead of null.",
                    CookingTransition));
            }
        }

        /// <summary>What the game's ObjTesselator needs: triangles, v/vt/vn on every corner, one of each per corner in order.</summary>
        public static string ObjProblem(string path) => ObjProblem(File.ReadLines(path));

        public static string ObjProblem(byte[] bytes)
        {
            using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
            IEnumerable<string> Lines()
            {
                while (reader.ReadLine() is string line) yield return line;
            }
            return ObjProblem(Lines());
        }

        static string ObjProblem(IEnumerable<string> lines)
        {
            int v = 0, vt = 0, vn = 0, corners = 0, line = 0;
            float maxAbs = 0;
            foreach (var text in lines)
            {
                line++;
                if (text.Length == 0 || text[0] == '#') continue;
                var space = text.IndexOf(' ');
                if (space <= 0) return $"line {line} has no record name or values.";
                var head = text[..space];
                var parts = text[(space + 1)..].Split(' ');
                if (parts.Any(p => p.Length == 0)) return $"line {line} has more than one space between values.";
                switch (head)
                {
                    case "v": case "vt": case "vn":
                        int count = head == "vt" ? 2 : 3;
                        if (parts.Length < count) return $"line {line}: {head} needs {count} coordinates.";
                        for (int i = 0; i < count; i++)
                        {
                            if (!float.TryParse(parts[i], System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out var f) || !float.IsFinite(f))
                                return $"line {line}: {head} needs finite coordinates.";
                            if (head == "v") maxAbs = Math.Max(maxAbs, Math.Abs(f));
                        }
                        if (head == "v") v++;
                        else if (head == "vt") vt++;
                        else vn++;
                        break;
                    case "f":
                        if (parts.Length != 3) return $"line {line} has a face with {parts.Length} corners; the game takes triangles only.";
                        foreach (var c in parts)
                        {
                            var idx = c.Split('/');
                            if (idx.Length != 3 || idx.Any(i => i.Length == 0)) return $"line {line}: every corner needs v/vt/vn.";
                            corners++;
                            if (idx.Any(i => i != corners.ToString()))
                                return $"line {line}: corner {corners} uses {c}. The game indexes texture coordinates and normals by the position index, so corner n must be n/n/n.";
                        }
                        break;
                }
            }
            if (corners == 0) return "it has no faces.";
            if (v != corners || vt != corners || vn != corners) return $"it has {v} positions, {vt} texture coordinates and {vn} normals for {corners} corners; the game needs one of each per corner.";
            if (maxAbs > 1.5f) return $"positions reach {maxAbs:0.##} blocks from the centre; the game expects block units centred on the origin.";
            return null;
        }

        // ------------------------------------------------------------ helpers

        /// <summary>A mod of blocks, items, recipes and names alone, which the game plays without an assembly. Null when modinfo.json does not tell.</summary>
        public static bool? HasNoCode(string modDir) => TypeOf(modDir) is { } type ? type == "content" : null;

        /// <summary>What modinfo.json says the mod is: code, content or theme. Null when it does not say, or cannot be read.</summary>
        static string TypeOf(string modDir)
        {
            try { return ((string)Field((JObject)Parse(Path.Combine(modDir, "modinfo.json")), "type"))?.Trim().ToLowerInvariant(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidCastException or ArgumentException) { return null; }
        }

        static readonly string[] NotOfTheMod = { "bin", "obj", ".git", ".vs", ".vscode", ".idea" };

        static IEnumerable<string> CodeFiles(string modDir) => Directory.GetFiles(modDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(modDir, f).Split('/', '\\').Any(part => NotOfTheMod.Contains(part, StringComparer.OrdinalIgnoreCase)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

        /// <summary>Block classes registered in the mod's code whose type empties its chunk mesh.</summary>
        static HashSet<string> MeshBlockClasses(string modDir)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sources = Directory.GetFiles(modDir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                .Select(File.ReadAllText).ToList();
            var all = string.Join("\n", sources);
            var meshTypes = Regex.Matches(all, @"class\s+(\w+)\s*:\s*\w+[^{]*\{")
                .Select(m => (name: m.Groups[1].Value, body: BodyAt(all, m.Index + m.Length - 1)))
                .Where(t => t.body.Contains("OnJsonTesselation")).Select(t => t.name).ToHashSet();
            foreach (Match m in Regex.Matches(all, @"RegisterBlockClass\(\s*""([^""]+)""\s*,\s*typeof\((\w+)\)"))
                if (meshTypes.Contains(m.Groups[2].Value)) result.Add(m.Groups[1].Value);
            return result;
        }

        static string BodyAt(string text, int open)
        {
            int depth = 0;
            for (int i = open; i < text.Length; i++)
            {
                if (text[i] == '{') depth++;
                else if (text[i] == '}' && --depth == 0) return text[open..(i + 1)];
            }
            return text[open..];
        }

        static List<(string file, JObject json)> Load(string dir)
        {
            var list = new List<(string, JObject)>();
            if (!Directory.Exists(dir)) return list;
            foreach (var f in Directory.GetFiles(dir, "*.json", SearchOption.AllDirectories))
            {
                try
                {
                    var token = Parse(f);
                    if (token is JObject o) list.Add((f, o));
                    else if (token is JArray a) list.AddRange(a.OfType<JObject>().Select(o2 => (f, o2)));
                }
                catch (JsonException) { /* the game reports bad JSON itself */ }
            }
            return list;
        }

        static JToken Parse(string file)
        {
            using var reader = new JsonTextReader(new StringReader(File.ReadAllText(file)));
            return JToken.ReadFrom(reader, Relaxed);
        }

        static JToken Field(JObject o, string name) =>
            o.Properties().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;

        /// <summary>A property and its ByType variant: every value either can take.</summary>
        static IEnumerable<JToken> Values(JObject o, string name)
        {
            if (Field(o, name) is JToken t && t.Type != JTokenType.Null) yield return t;
            if (Field(o, name + "ByType") is JObject byType)
                foreach (var p in byType.Properties()) yield return p.Value;
        }

        static IEnumerable<JObject> Shapes(JObject o, bool includeInventory)
        {
            var names = includeInventory ? new[] { "shape", "shapeInventory" } : new[] { "shape" };
            foreach (var n in names)
                foreach (var v in Values(o, n).OfType<JObject>())
                {
                    yield return v;
                    if (Field(v, "alternates") is JArray alts) foreach (var a in alts.OfType<JObject>()) yield return a;
                }
        }

        static string Format(JObject shape) => ((string)Field(shape, "format"))?.ToLowerInvariant();

        static string Base(JObject shape, string modid)
        {
            var b = (string)Field(shape, "base");
            if (string.IsNullOrEmpty(b)) return null;
            return b.Contains(':') ? b.ToLowerInvariant() : (modid + ":" + b).ToLowerInvariant();
        }

        static bool HasTexture(JObject o, string key) =>
            Values(o, "textures").OfType<JObject>().Any(t => Field(t, key) != null);

        static void CheckWorldConfig(string modDir, List<Finding> found)
        {
            var path = Path.Combine(modDir, "worldconfig.json");
            if (!File.Exists(path)) return;
            if (WorldConfigProblem(File.ReadAllBytes(path), modDir) is string problem)
                found.Add(new Finding("VSL011", Severity.Error, "worldconfig.json", problem,
                    "Fix worldconfig.json syntax/attributes (include \"playStyles\": [] and \"worldConfigAttributes\": [...]) and provide assets/game/lang/<modid>/worldconfig-en.json.", WorldConfigIssue));
        }

        static readonly HashSet<string> WorldConfigTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "bool", "intinput", "doubleinput", "intrange", "doublerange", "string", "dropdown", "stringrange"
        };

        /// <summary>Validates root worldconfig.json bytes before staging, live apply, or packaging.</summary>
        public static string WorldConfigProblem(byte[] bytes, string modDir = null)
        {
            if (bytes == null || bytes.Length == 0)
                return "worldconfig.json is empty.";
            JToken rootToken;
            try
            {
                var text = new System.Text.UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
                using var reader = new JsonTextReader(new StringReader(text));
                rootToken = JToken.ReadFrom(reader, Relaxed);
            }
            catch (Exception e) when (e is JsonException or System.Text.DecoderFallbackException)
            {
                return $"worldconfig.json is not valid UTF-8/JSON: {e.Message}";
            }
            if (rootToken is not JObject root)
                return "worldconfig.json must be a JSON object.";

            if (Field(root, "playStyles") is not JArray psArr || psArr.Any(x => x is not JObject))
                return "worldconfig.json must declare a 'playStyles' array (use \"playStyles\": [] if the mod adds no play styles; Vintage Story 1.22.7 crashes in WorldAPI.CurrentPlayStyle and GuiScreenSingleplayer.getHoverText when playStyles is missing or null).";

            if (Field(root, "worldConfigAttributes") is not JArray attrs)
                return "worldconfig.json must declare a 'worldConfigAttributes' array.";

            var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < attrs.Count; i++)
            {
                if (attrs[i] is not JObject attr)
                    return $"worldConfigAttributes[{i}] must be a JSON object.";

                if (Field(attr, "code") is not JValue { Type: JTokenType.String } codeVal || string.IsNullOrWhiteSpace(codeVal.Value<string>()))
                    return $"worldConfigAttributes[{i}] is missing a non-empty 'code'.";
                string code = codeVal.Value<string>();
                if (!seenCodes.Add(code))
                    return $"worldConfigAttributes contains duplicate code '{code}'.";

                if (Field(attr, "dataType") is not JValue { Type: JTokenType.String } dtVal ||
                    string.IsNullOrWhiteSpace(dtVal.Value<string>()) ||
                    !WorldConfigTypes.Contains(dtVal.Value<string>()))
                    return $"worldConfigAttributes['{code}'] has missing or unsupported 'dataType'.";
                string dt = dtVal.Value<string>().ToLowerInvariant();

                bool onScreen = true;
                if (Field(attr, "onCustomizeScreen") is JToken onTok && onTok.Type != JTokenType.Null)
                {
                    if (onTok is not JValue { Type: JTokenType.Boolean } bTok)
                        return $"worldConfigAttributes['{code}'] 'onCustomizeScreen' must be a boolean.";
                    onScreen = bTok.Value<bool>();
                }
                if (onScreen && (Field(attr, "category") is not JValue { Type: JTokenType.String } catVal || string.IsNullOrWhiteSpace(catVal.Value<string>())))
                    return $"worldConfigAttributes['{code}'] with onCustomizeScreen=true requires a non-empty 'category'.";

                if (Field(attr, "default") is not JValue { Type: JTokenType.String } defVal || defVal.Value<string>() == null)
                    return $"worldConfigAttributes['{code}'] requires a string 'default'.";
                string defText = defVal.Value<string>();

                switch (dt)
                {
                    case "bool":
                        if (!bool.TryParse(defText, out _))
                            return $"worldConfigAttributes['{code}'] default '{defText}' is not a valid bool.";
                        break;
                    case "intinput":
                    case "intrange":
                        if (!int.TryParse(defText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
                            return $"worldConfigAttributes['{code}'] default '{defText}' is not a valid integer.";
                        if (dt == "intrange" && RangeProblem(attr, code) is string irErr) return irErr;
                        break;
                    case "doubleinput":
                    case "doublerange":
                        if (!double.TryParse(defText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dd) || !double.IsFinite(dd))
                            return $"worldConfigAttributes['{code}'] default '{defText}' is not a finite number.";
                        if (dt == "doublerange" && RangeProblem(attr, code) is string drErr) return drErr;
                        break;
                    case "dropdown":
                    case "stringrange":
                        if (Field(attr, "values") is not JArray vals || vals.Count == 0 || vals.Any(v => v is not JValue { Type: JTokenType.String } sv || sv.Value<string>() == null))
                            return $"worldConfigAttributes['{code}'] ({dt}) requires a non-empty string 'values' array.";
                        if (Field(attr, "names") is not JArray names || names.Count != vals.Count || names.Any(n => n is not JValue { Type: JTokenType.String } sn || sn.Value<string>() == null))
                            return $"worldConfigAttributes['{code}'] ({dt}) requires a string 'names' array with the same length as 'values'.";
                        if (!vals.Select(v => v.Value<string>()).Contains(defText, StringComparer.Ordinal))
                            return $"worldConfigAttributes['{code}'] default '{defText}' is not listed in 'values'.";
                        break;
                }
            }

            if (modDir != null)
            {
                var langDir = Path.Combine(modDir, "assets", "game", "lang");
                if (!Directory.Exists(langDir) ||
                    !Directory.EnumerateFiles(langDir, "worldconfig-*.json", SearchOption.AllDirectories).Any())
                    return "Mods with worldconfig.json must include at least one assets/game/lang/**/worldconfig-<lang>.json file (empty directories vanish in ZIP packages and cause PreLoadModWorldConfig errors).";
            }
            return null;
        }

        static string RangeProblem(JObject attr, string code)
        {
            static bool TryNum(JToken t, out double d)
            {
                d = 0;
                if (t is JValue v && v.Type is JTokenType.Integer or JTokenType.Float)
                {
                    d = Convert.ToDouble(v.Value, System.Globalization.CultureInfo.InvariantCulture);
                    return double.IsFinite(d);
                }
                return false;
            }
            if (!TryNum(Field(attr, "min"), out var min) || !TryNum(Field(attr, "max"), out var max) || !TryNum(Field(attr, "step"), out var step))
                return $"worldConfigAttributes['{code}'] requires finite numeric 'min', 'max' and 'step'.";
            if (step <= 0 || min > max)
                return $"worldConfigAttributes['{code}'] requires step > 0 and min <= max.";
            return null;
        }

        static void CheckWorldgen(string modDir, List<Finding> found)
        {
            var assetsRoot = Path.Combine(modDir, "assets");
            if (!Directory.Exists(assetsRoot)) return;
            foreach (var domainDir in Directory.EnumerateDirectories(assetsRoot))
            {
                var wgDir = Path.Combine(domainDir, "worldgen");
                if (!Directory.Exists(wgDir)) continue;

                var candidates = new List<string>();
                foreach (var rootWgName in new[] { "structures.json", "blocklayers.json", "rockstrata.json", "landforms.json" })
                {
                    var rootWgFile = Path.Combine(wgDir, rootWgName);
                    if (File.Exists(rootWgFile)) candidates.Add(rootWgFile);
                }
                foreach (var sub in new[] { "deposits", "blockpatches", "schematics" })
                {
                    var subDir = Path.Combine(wgDir, sub);
                    if (Directory.Exists(subDir))
                        candidates.AddRange(Directory.EnumerateFiles(subDir, "*.json", SearchOption.AllDirectories));
                }
                foreach (var file in candidates.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var rel = Rel(modDir, file);
                    if (WorldgenProblem(rel, File.ReadAllBytes(file), modDir) is string problem)
                        found.Add(new Finding("VSL012", Severity.Error, rel, problem,
                            "Fix worldgen JSON structure/fields (ensure structures.json includes rocktypeRemapGroups, schematicYOffsets, and structures; arrays for deposits/blockpatches; valid schematic dimensions/indices).",
                            WorldgenIssue));
                }
            }
        }

        /// <summary>Validates worldgen/*.json bytes before startup, live apply, or staging.</summary>
        public static string WorldgenProblem(string relativePath, byte[] bytes, string modDir = null)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return null;
            var norm = relativePath.Replace('\\', '/').TrimStart('/');
            string defaultDomain = null;
            string wgRel;
            if (norm.StartsWith("worldgen/", StringComparison.OrdinalIgnoreCase))
            {
                wgRel = norm;
            }
            else
            {
                var idx = norm.IndexOf("/worldgen/", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return null;
                wgRel = norm[(idx + 1)..];
                if (norm.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                {
                    var rest = norm["assets/".Length..];
                    var slash = rest.IndexOf('/');
                    if (slash > 0) defaultDomain = rest[..slash];
                }
            }

            bool isStructures = wgRel.Equals("worldgen/structures.json", StringComparison.OrdinalIgnoreCase);
            bool isDeposits = wgRel.StartsWith("worldgen/deposits/", StringComparison.OrdinalIgnoreCase) && wgRel.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            bool isPatches = wgRel.StartsWith("worldgen/blockpatches/", StringComparison.OrdinalIgnoreCase) && wgRel.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            bool isSchematic = wgRel.StartsWith("worldgen/schematics/", StringComparison.OrdinalIgnoreCase) && wgRel.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            bool isTerrain = wgRel.Equals("worldgen/blocklayers.json", StringComparison.OrdinalIgnoreCase)
                || wgRel.Equals("worldgen/rockstrata.json", StringComparison.OrdinalIgnoreCase)
                || wgRel.Equals("worldgen/landforms.json", StringComparison.OrdinalIgnoreCase);
            if (!isStructures && !isDeposits && !isPatches && !isSchematic && !isTerrain) return null;

            if (bytes == null || bytes.Length == 0)
                return $"{wgRel} is empty.";
            JToken token;
            try
            {
                var text = new System.Text.UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
                token = JToken.Parse(text, Relaxed);
            }
            catch (Exception e) when (e is JsonException or System.Text.DecoderFallbackException)
            {
                return $"{wgRel} is not valid UTF-8/JSON: {e.Message}";
            }

            static string NonEmptyStr(JObject o, string name) =>
                Field(o, name) is JValue { Type: JTokenType.String } sv && !string.IsNullOrWhiteSpace(sv.Value<string>())
                    ? sv.Value<string>()
                    : null;

            if (isStructures)
            {
                if (token is not JObject root)
                    return "worldgen/structures.json must be a JSON object.";
                if (Field(root, "rocktypeRemapGroups") is not JObject)
                    return "worldgen/structures.json must declare a 'rocktypeRemapGroups' object (use \"rocktypeRemapGroups\": {}; Vintage Story 1.22.7 crashes with NullReferenceException in GenStructures.LoadStructures when it is missing or null).";
                if (Field(root, "schematicYOffsets") is not JObject)
                    return "worldgen/structures.json must declare a 'schematicYOffsets' object (use \"schematicYOffsets\": {}; Vintage Story 1.22.7 crashes with NullReferenceException in GenStructures.LoadStructures when it is missing or null).";
                if (Field(root, "structures") is not JArray arr)
                    return "worldgen/structures.json must declare a 'structures' array (Vintage Story 1.22.7 crashes in GenStructures.LoadStructures when it is missing or null).";

                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is not JObject st)
                        return $"worldgen/structures.json structures[{i}] must be a JSON object.";
                    var code = NonEmptyStr(st, "code");
                    if (code == null)
                        return $"worldgen/structures.json structures[{i}] is missing a non-empty 'code'.";
                    if (Field(st, "schematics") is not JArray schems || schems.Count == 0 ||
                        schems.Any(s => s is not JValue { Type: JTokenType.String } sv || string.IsNullOrWhiteSpace(sv.Value<string>())))
                        return $"worldgen/structures.json structure '{code}' requires a non-empty string 'schematics' array.";
                    if (modDir != null)
                    {
                        foreach (var s in schems)
                        {
                            var raw = s.Value<string>().Trim();
                            if (raw.EndsWith('*')) continue;
                            var colon = raw.IndexOf(':');
                            var dom = colon > 0 ? raw[..colon] : (defaultDomain ?? "game");
                            var path = colon > 0 ? raw[(colon + 1)..] : raw;
                            path = path.Replace('\\', '/').TrimStart('/');
                            if (!path.StartsWith("worldgen/schematics/", StringComparison.OrdinalIgnoreCase))
                                path = "worldgen/schematics/" + path;
                            if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                                path += ".json";
                            var domDir = Path.Combine(modDir, "assets", dom);
                            bool isVanillaDomain = string.Equals(dom, "game", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(dom, "survival", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(dom, "creative", StringComparison.OrdinalIgnoreCase);
                            bool checkDomDisk = !isVanillaDomain &&
                                (string.Equals(dom, defaultDomain, StringComparison.OrdinalIgnoreCase) ||
                                 Directory.Exists(domDir));
                            if (checkDomDisk)
                            {
                                var fullSchem = Path.Combine(modDir, "assets", dom, path.Replace('/', Path.DirectorySeparatorChar));
                                if (!File.Exists(fullSchem))
                                    return $"worldgen/structures.json structure '{code}' references missing schematic '{raw}' (expected {Rel(modDir, fullSchem)}).";
                            }
                        }
                    }
                }
                return null;
            }

            if (isTerrain)
            {
                if (token is not JObject terrainObj)
                    return $"{wgRel} must be a JSON object.";
                if (wgRel.Equals("worldgen/blocklayers.json", StringComparison.OrdinalIgnoreCase) &&
                    Field(terrainObj, "blocklayers") is JToken blTok && blTok is not JArray)
                    return $"{wgRel} must declare a 'blocklayers' array.";
                if ((wgRel.Equals("worldgen/rockstrata.json", StringComparison.OrdinalIgnoreCase) ||
                     wgRel.Equals("worldgen/landforms.json", StringComparison.OrdinalIgnoreCase)) &&
                    Field(terrainObj, "variants") is JToken varTok && varTok is not JArray)
                    return $"{wgRel} must declare a 'variants' array.";
                return null;
            }

            if (isDeposits)
            {
                string CheckDeposit(JObject dep, string label)
                {
                    var code = NonEmptyStr(dep, "code");
                    if (code == null)
                        return $"{label} is missing a non-empty 'code'.";
                    var gen = NonEmptyStr(dep, "generator");
                    if (gen == null)
                        return $"{label} ('{code}') is missing a non-empty 'generator'.";
                    if (Field(dep, "attributes") is not JObject attrs)
                        return $"{label} ('{code}') is missing an 'attributes' object.";
                    if (gen.StartsWith("disc", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!gen.Equals("disc-alluvialdeposit", StringComparison.OrdinalIgnoreCase))
                        {
                            if (Field(attrs, "inblock") is not JObject inBlock || NonEmptyStr(inBlock, "code") == null)
                                return $"{label} ('{code}') disc generator requires attributes.inblock.code.";
                            if (Field(attrs, "placeblock") is not JObject placeBlock || NonEmptyStr(placeBlock, "code") == null)
                                return $"{label} ('{code}') disc generator requires attributes.placeblock.code.";
                        }
                        if (Field(attrs, "thickness") is not JObject)
                            return $"{label} ('{code}') disc generator requires attributes.thickness (missing thickness throws NullReferenceException in DiscDepositGenerator.GetAbsAvgQuantity).";
                        if (Field(attrs, "radius") is not JObject)
                            return $"{label} ('{code}') disc generator requires attributes.radius.";
                        if ((gen.Equals("disc-followsurface", StringComparison.OrdinalIgnoreCase) ||
                             gen.Equals("disc-anywhere", StringComparison.OrdinalIgnoreCase) ||
                             gen.Equals("disc-followsealevel", StringComparison.OrdinalIgnoreCase)) &&
                            Field(attrs, "yPosRel") is not JObject)
                            return $"{label} ('{code}') '{gen}' requires attributes.yPosRel.";
                        if (gen.Equals("disc-followsurfacebelow", StringComparison.OrdinalIgnoreCase) &&
                            Field(attrs, "depth") is not JObject)
                            return $"{label} ('{code}') '{gen}' requires attributes.depth.";
                    }
                    if (Field(dep, "childDeposits") is JToken childTok && childTok.Type != JTokenType.Null)
                    {
                        if (childTok is not JArray children)
                            return $"{label} ('{code}') has non-array 'childDeposits'.";
                        for (int j = 0; j < children.Count; j++)
                        {
                            if (children[j] is not JObject childObj)
                                return $"{label}.childDeposits[{j}] must be a JSON object.";
                            var childErr = CheckDeposit(childObj, $"{label}.childDeposits[{j}]");
                            if (childErr != null) return childErr;
                        }
                    }
                    return null;
                }

                if (token is not JArray arr || arr.Count == 0)
                    return $"{wgRel} must be a non-empty JSON array of deposit variants.";
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is not JObject dep)
                        return $"{wgRel}[{i}] must be a JSON object.";
                    var depErr = CheckDeposit(dep, $"{wgRel}[{i}]");
                    if (depErr != null) return depErr;
                }
                return null;
            }

            if (isPatches)
            {
                if (token is not JArray arr || arr.Count == 0)
                    return $"{wgRel} must be a non-empty JSON array of block patch objects.";
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is not JObject patch)
                        return $"{wgRel}[{i}] must be a JSON object.";
                    if (Field(patch, "blockCodes") is not JArray codes || codes.Count == 0 ||
                        codes.Any(c => c is not JValue { Type: JTokenType.String } sv || string.IsNullOrWhiteSpace(sv.Value<string>())))
                        return $"{wgRel}[{i}] requires a non-empty string 'blockCodes' array.";
                }
                return null;
            }

            if (token is not JObject schemObj)
                return $"{wgRel} must be a JSON object.";
            foreach (var dim in new[] { "SizeX", "SizeY", "SizeZ" })
            {
                if (Field(schemObj, dim) is not JValue { Type: JTokenType.Integer } dv || dv.Value<int>() <= 0)
                    return $"{wgRel} requires positive integer '{dim}'.";
            }
            if (Field(schemObj, "BlockCodes") is not JObject blockCodes)
                return $"{wgRel} requires a 'BlockCodes' object.";
            if (Field(schemObj, "Indices") is not JArray indices)
                return $"{wgRel} requires an 'Indices' array.";
            if (Field(schemObj, "BlockIds") is not JArray blockIds)
                return $"{wgRel} requires a 'BlockIds' array.";
            if (indices.Count != blockIds.Count)
                return $"{wgRel} has mismatched Indices ({indices.Count}) and BlockIds ({blockIds.Count}) counts.";
            foreach (var idTok in blockIds)
            {
                if (idTok is not JValue { Type: JTokenType.Integer } idVal)
                    return $"{wgRel} BlockIds entries must be integers.";
                int id = idVal.Value<int>();
                if (blockCodes.Property(id.ToString(CultureInfo.InvariantCulture)) == null)
                    return $"{wgRel} BlockIds references missing BlockCodes key {id}.";
            }
            return null;
        }

        static readonly Regex ModIdRegex = new(@"^[a-z][a-z0-9]*$", RegexOptions.CultureInvariant);

        static readonly Regex SemVerRegex = new(
            @"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$",
            RegexOptions.CultureInvariant);

        public static bool IsValidSemVer(string version)
        {
            if (string.IsNullOrWhiteSpace(version)) return false;
            var m = SemVerRegex.Match(version.Trim());
            if (!m.Success) return false;
            var pre = m.Groups[4];
            if (pre.Success)
            {
                foreach (var id in pre.Value.Split('.'))
                {
                    if (id.Length > 1 && id[0] == '0' && id.All(char.IsAsciiDigit))
                        return false;
                }
            }
            return true;
        }

        /// <summary>Validates root modinfo.json bytes before staging, packaging, or manifest authoring.</summary>
        public static string ManifestProblem(byte[] bytes, string modDir = null)
        {
            if (bytes == null || bytes.Length == 0)
                return "modinfo.json is empty.";
            JToken rootToken;
            try
            {
                var text = new System.Text.UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
                rootToken = JToken.Parse(text, Relaxed);
            }
            catch (Exception e) when (e is JsonException or System.Text.DecoderFallbackException)
            {
                return $"modinfo.json is not valid UTF-8/JSON: {e.Message}";
            }
            if (rootToken is not JObject root)
                return "modinfo.json must be a JSON object.";

            var modIdTok = Field(root, "modid");
            if (modIdTok is not JValue { Type: JTokenType.String } msv || string.IsNullOrWhiteSpace(msv.Value<string>()))
                return "modinfo.json must specify a non-empty string 'modid'.";
            var modid = msv.Value<string>().Trim();
            if (!ModIdRegex.IsMatch(modid))
                return $"Invalid mod ID '{modid}' in modinfo.json (must start with a lowercase letter and use only lowercase letters and digits).";

            var nameTok = Field(root, "name");
            if (nameTok is not JValue { Type: JTokenType.String } nsv || string.IsNullOrWhiteSpace(nsv.Value<string>()))
                return "modinfo.json must specify a non-empty 'name'.";

            var verTok = Field(root, "version");
            if (verTok is not JValue { Type: JTokenType.String } vsv || string.IsNullOrWhiteSpace(vsv.Value<string>()))
                return "modinfo.json must specify a valid SemVer 'version'.";
            var ver = vsv.Value<string>().Trim();
            if (!IsValidSemVer(ver))
                return $"Invalid version '{ver}' in modinfo.json (expected SemVer, e.g. 1.0.0).";

            if (Field(root, "networkVersion") is JToken nvTok && nvTok.Type != JTokenType.Null)
            {
                if (nvTok is not JValue { Type: JTokenType.String } nvSv)
                    return "modinfo.json 'networkVersion' must be a SemVer string.";
                var nv = nvSv.Value<string>()?.Trim() ?? "";
                if (nv.Length > 0 && !IsValidSemVer(nv))
                    return $"Invalid networkVersion '{nv}' in modinfo.json (expected SemVer).";
            }

            if (Field(root, "type") is JToken typeTok && typeTok.Type != JTokenType.Null)
            {
                var rawType = typeTok is JValue { Type: JTokenType.String } tsv ? tsv.Value<string>()?.Trim() : null;
                if (rawType == null ||
                    (!rawType.Equals("code", StringComparison.OrdinalIgnoreCase) &&
                     !rawType.Equals("content", StringComparison.OrdinalIgnoreCase) &&
                     !rawType.Equals("theme", StringComparison.OrdinalIgnoreCase)))
                {
                    return $"Invalid mod type '{rawType ?? typeTok.Type.ToString()}' in modinfo.json (expected 'code', 'content', or 'theme').";
                }
            }

            if (Field(root, "side") is JToken sideTok && sideTok.Type != JTokenType.Null)
            {
                var rawSide = sideTok is JValue { Type: JTokenType.String } ssv ? ssv.Value<string>()?.Trim() : null;
                if (rawSide == null ||
                    (!rawSide.Equals("Universal", StringComparison.OrdinalIgnoreCase) &&
                     !rawSide.Equals("Server", StringComparison.OrdinalIgnoreCase) &&
                     !rawSide.Equals("Client", StringComparison.OrdinalIgnoreCase)))
                {
                    return $"Invalid side '{rawSide ?? sideTok.Type.ToString()}' in modinfo.json (expected 'Universal', 'Server', or 'Client').";
                }
            }

            foreach (var listField in new[] { "authors", "contributors" })
            {
                if (Field(root, listField) is JToken listTok && listTok.Type != JTokenType.Null)
                {
                    if (listTok is not JArray listArr || listArr.Any(x => x is not JValue { Type: JTokenType.String }))
                        return $"modinfo.json '{listField}' must be an array of strings.";
                }
            }

            foreach (var boolField in new[] { "requiredOnClient", "requiredOnServer" })
            {
                if (Field(root, boolField) is JToken boolTok && boolTok.Type != JTokenType.Null && boolTok.Type != JTokenType.Boolean)
                    return $"modinfo.json '{boolField}' must be a boolean.";
            }

            if (Field(root, "dependencies") is JToken depsTok && depsTok.Type != JTokenType.Null)
            {
                if (depsTok is not JObject depsObj)
                    return "modinfo.json 'dependencies' must be an object mapping mod IDs to SemVer version strings.";
                foreach (var prop in depsObj.Properties())
                {
                    if (string.IsNullOrWhiteSpace(prop.Name) || !ModIdRegex.IsMatch(prop.Name))
                        return $"Invalid dependency modid '{prop.Name}' in modinfo.json.";
                    if (string.Equals(prop.Name, modid, StringComparison.OrdinalIgnoreCase))
                        return $"modinfo.json cannot depend on itself ('{prop.Name}').";
                    if (prop.Value is not JValue { Type: JTokenType.String } dsv)
                        return $"Dependency '{prop.Name}' in modinfo.json must use a string version (e.g. \"1.22.0\" or \"*\").";
                    var dv = (dsv.Value<string>() ?? "").Trim();
                    if (dv.Length > 0 && dv != "*" && !IsValidSemVer(dv))
                        return $"Invalid version '{dv}' for dependency '{prop.Name}' in modinfo.json.";
                }
            }

            if (Field(root, "iconPath") is JToken iconTok && iconTok.Type != JTokenType.Null)
            {
                if (iconTok is not JValue { Type: JTokenType.String } isv)
                    return "modinfo.json 'iconPath' must be a relative path string.";
                var rawIcon = (isv.Value<string>() ?? "").Trim();
                if (rawIcon.Length > 0)
                {
                    if (rawIcon.StartsWith(@"\\", StringComparison.Ordinal) || rawIcon.Contains(':') ||
                        Path.IsPathRooted(rawIcon) || rawIcon.StartsWith('/') || rawIcon.StartsWith('\\') ||
                        rawIcon.Split(new[] { '/', '\\' }, StringSplitOptions.None).Any(seg => seg == ".."))
                        return $"Unsafe out-of-root iconPath '{rawIcon}' in modinfo.json.";
                    if (modDir != null)
                    {
                        var rootFull = Path.GetFullPath(modDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                        string resolved;
                        try { resolved = Path.GetFullPath(Path.Combine(rootFull, rawIcon)); }
                        catch (Exception e) { return $"Invalid iconPath '{rawIcon}' in modinfo.json: {e.Message}"; }
                        if (!resolved.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                            return $"Unsafe out-of-root iconPath '{rawIcon}' in modinfo.json.";
                        if (!File.Exists(resolved))
                            return $"iconPath '{rawIcon}' in modinfo.json references missing file '{Rel(modDir, resolved)}'.";
                    }
                }
            }

            return null;
        }

        static string Rel(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
    }
}
