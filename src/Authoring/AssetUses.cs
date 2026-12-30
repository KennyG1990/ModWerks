using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace VsLive.Authoring
{
    /// <summary>One place where an asset is named. Certain: nothing else can be meant. New is what stands there after a rename.</summary>
    internal sealed record AssetUse(string Path, string Kind, int Line, string Text, string Setting, bool Certain, string Why)
    {
        /// <summary>The folder of another open mod. Null: the mod that has the asset.</summary>
        internal string Elsewhere;
        internal int Start, Length;
        internal string New;
    }

    internal sealed record AssetUses(string Path, string Kind, string Code, string[] Codes, List<AssetUse> Uses, List<string> Unread);

    /// <summary>
    /// What names a block, item, creature, shape, texture or sound of a mod (RENAME-1): in its JSON, its texts and its C#.
    /// The game knows no list of that: a name is a text, and what it means depends on the setting it stands in, on the folder
    /// of the file and on the other types of the mod.
    /// </summary>
    internal sealed class UseFinder
    {
        internal const string Name = @"(?:[a-z0-9_*./-]|\{[^{}""'\r\n]*\})+";
        static readonly HashSet<string> OfItsOwn = new(StringComparer.OrdinalIgnoreCase) { "allowedVariants", "skipVariants", "creativeinventory", "onVariant" };
        // A "code" inside one of these names a part of the type and no type.
        static readonly HashSet<string> Parts = new(StringComparer.OrdinalIgnoreCase)
            { "variantgroups", "behaviors", "entityBehaviors", "aitasks", "animations", "attachmentpoints", "elements", "traits", "characterclasses", "tradeProps" };
        static readonly HashSet<string> NoCodes = new(StringComparer.OrdinalIgnoreCase)
            { "class", "entityClass", "name", "type", "renderer", "comment", "animation", "material", "blockmaterial", "tool", "storageType", "modid", "key", "title", "description" };

        internal readonly string ModDir, ModId, Path, Kind, Base, Folder;
        internal readonly HashSet<string> Codes;
        readonly string category, newBase;
        readonly List<(string Kind, string Path, string Base, HashSet<string> Codes)> types = new();
        readonly HashSet<string> media;
        readonly Regex named, inTexts;
        readonly HashSet<string> classes = new();

        bool IsType => category == null;

        internal UseFinder(string modDir, string relPath, string gameDir, string newName = null)
        {
            var info = AssetModel.ReadProjectInfo(modDir) ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");
            (ModDir, ModId) = (modDir, info.ModId);
            var full = AssetModel.SafeResolveInside(modDir, relPath);
            if (!File.Exists(full)) throw new FileNotFoundException($"Asset not found: {relPath}", full);
            Path = AssetModel.ForwardRel(modDir, full);
            Kind = AssetModel.ClassifyAsset(Path);
            category = Kind switch { "texture" => "textures", "shape" => "shapes", "sound" => "sounds", _ => null };
            if (category == null && Kind is not ("block" or "item" or "creature"))
                throw new ArgumentException($"A {Kind} file has no name that others use. This works for blocks, items, creatures, shapes, textures and sounds.");
            var parts = Path.Split('/');
            if (parts.Length < 4 || parts[0] != "assets" || parts[1] != ModId || category != null && parts[2] != category)
                throw new ArgumentException($"{Path} is not in assets/{ModId}/, so other files name it by another mod's id.");

            var listed = AssetModel.ListModAssets(modDir);
            media = listed.Where(a => a.Kind is "texture" or "shape" or "sound").Select(a => WithoutEnding(a.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var a in listed.Where(a => a.Kind is "block" or "item" or "creature" && a.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var type in TypesIn(a.Path))
                {
                    var name = Bare((string)AssetModel.GetIgnoreCase(type, "code"));
                    if (name == null) continue;
                    var codes = VariantModel.ExpandVariants(type, ModId, modDir, gameDir, 100_000).SampleCodes.Select(Bare).Where(c => c != null).ToHashSet();
                    codes.Add(name);
                    types.Add((a.Kind, a.Path, name, codes));
                    foreach (var setting in new[] { "class", "entityClass" })
                        if (AssetModel.GetIgnoreCase(type, setting) is JValue { Type: JTokenType.String } named) classes.Add((string)named);
                }
            }
            if (IsType)
            {
                var mine = types.Where(t => t.Path == Path).ToList();
                if (mine.Count != 1) throw new InvalidDataException(mine.Count == 0 ? $"{Path} has no code." : $"{Path} describes several types. Rename them in the file.");
                (Base, Codes) = (mine[0].Base, mine[0].Codes);
                Folder = "";
            }
            else
            {
                Base = WithoutEnding(string.Join('/', parts.Skip(3)));
                Codes = new() { Base };
                Folder = category + "/";
            }
            newBase = newName;
            inTexts = new Regex(Kind == "creature" ? "^(?:(?:[a-z]+-)*creature-|deathmsg-|entity-)" : $"^{Kind}(?:desc|help|extra)?-(?!(?:dead-)?creature-)", RegexOptions.CultureInvariant);
            named = new Regex($@"(?<![a-z0-9_]){Regex.Escape(ModId)}:(?<name>{Name})", RegexOptions.CultureInvariant);
        }

        IEnumerable<JObject> TypesIn(string rel)
        {
            JToken root;
            try { root = JToken.Parse(CommentPreservingJson.StripUtf8Bom(File.ReadAllText(System.IO.Path.Combine(ModDir, rel), Encoding.UTF8)), AssetModel.RelaxedJson); }
            catch { return Array.Empty<JObject>(); }   // the search says that it could not be read
            return root is JArray many ? many.OfType<JObject>() : root is JObject one ? new[] { one } : Array.Empty<JObject>();
        }

        static string WithoutEnding(string path) => path[..^System.IO.Path.GetExtension(path).Length];
        string Bare(string code) => string.IsNullOrWhiteSpace(code) ? null : code.Trim() is var c && c.StartsWith(ModId + ":", StringComparison.Ordinal) ? c[(ModId.Length + 1)..] : c.Contains(':') ? null : c;
        internal string Renamed(string code) => newBase + code[Base.Length..];
        internal IEnumerable<(string Kind, string Path, string Base, HashSet<string> Codes)> Others => types.Where(t => t.Path != Path);
        internal bool HasMedia(string pathWithoutEnding) => media.Contains(pathWithoutEnding);

        internal AssetUses Find(IEnumerable<string> otherMods = null)
        {
            var uses = new List<AssetUse>();
            var unread = new List<string>();
            Look(ModDir, null, uses, unread);
            foreach (var other in (otherMods ?? Array.Empty<string>()).Where(o => !System.IO.Path.GetFullPath(o).Equals(System.IO.Path.GetFullPath(ModDir), StringComparison.OrdinalIgnoreCase)))
                Look(other, other, uses, new());   // what cannot be read there does not stop a rename here
            return new AssetUses(Path, Kind, $"{ModId}:{Base}", Codes.Order(StringComparer.Ordinal).Select(c => $"{ModId}:{c}").ToArray(),
                uses.OrderBy(u => u.Elsewhere ?? "").ThenBy(u => u.Path, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Start).ToList(), unread);
        }

        void Look(string dir, string elsewhere, List<AssetUse> uses, List<string> unread)
        {
            foreach (var asset in AssetModel.ListModAssets(dir))
            {
                bool json = asset.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase), code = asset.Kind == "code";
                if (!json && !code || json && !asset.Path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var text = Encoding.UTF8.GetString(File.ReadAllBytes(System.IO.Path.Combine(dir, asset.Path)));   // with the mark at its beginning, so that places count as in the file
                    var found = new Search(this, asset, text, elsewhere);
                    if (code) found.InCode(); else found.InJson();
                    uses.AddRange(found.Uses);
                }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { unread.Add($"{asset.Path}: {e.Message}"); }
            }
        }

        // ------------------------------------------------------------------ what a name means

        /// <summary>None: something else. Fits: a pattern that takes this one in and needs no change. Sure and Look are uses.</summary>
        enum Meaning { None, Fits, Sure, Look }

        static Regex Pattern(string name) =>
            new("^" + Regex.Escape(Regex.Replace(name, @"\{[^{}]*\}", "*")).Replace("\\*", ".*") + "$", RegexOptions.CultureInvariant);

        /// <param name="own">It is matched with the variants of this type only, whatever other types are called.</param>
        (Meaning, string Why) Judge(string name, string kind = null, bool anyEnding = false, bool own = false)
        {
            if (name.EndsWith('-')) name += "*";   // the beginning of a code, to which C# adds the variant
            bool wide = name.Contains('*') || name.Contains('{');
            var pattern = wide ? Pattern(name) : null;
            bool Takes(HashSet<string> codes) => wide ? codes.Any(c => pattern.IsMatch(c)) : codes.Contains(name);
            // A block and an item may have the same code. A creature is never meant where they are.
            bool Alike(string k) => kind != null ? k == kind : Kind == "creature" || k != "creature";
            var others = Others.Where(t => !own && Alike(t.Kind));
            string start = wide ? name[..name.IndexOfAny(['*', '{'])] : name;
            bool ours = start == Base || start.StartsWith(Base + "-", StringComparison.Ordinal);
            if (!Takes(Codes))
            {
                if (!ours || others.Any(t => Takes(t.Codes) || start.StartsWith(t.Base + "-", StringComparison.Ordinal) && t.Base.Length > Base.Length)) return (Meaning.None, null);
                return anyEnding ? (Meaning.Sure, null) : (Meaning.Look, "no variant of it has this name");
            }
            if (ours)
                return others.FirstOrDefault(t => Takes(t.Codes)) is { Path: not null } other
                    ? (Meaning.Look, wide ? $"it takes in {other.Base} too" : $"the {other.Kind} {other.Base} has the same code")
                    : (Meaning.Sure, null);
            return newBase == null || Codes.Where(c => pattern.IsMatch(c)).All(c => pattern.IsMatch(Renamed(c))) ? (Meaning.Fits, null) : (Meaning.Look, "it no longer fits the new name");
        }

        (Meaning, string Why) JudgeMedia(string name, string at, bool known)
        {
            if (at != null && at != category) return (Meaning.None, null);
            if (name.Contains('*') || name.Contains('{'))
            {
                var pattern = Pattern(name);
                if (!pattern.IsMatch(Base)) return (Meaning.None, null);
                // "block/{color}" is filled in with a type's variants. They stay as they are, so the file they lead to must too.
                if (name.Contains('{') && newBase != null) return (Meaning.Look, "a variant may lead to this file, and variants keep their names");
                return newBase == null || pattern.IsMatch(newBase) ? (Meaning.Fits, null) : (Meaning.Look, "it names a group of files, and the new name is not in it");
            }
            if (name != Base) return (Meaning.None, null);
            if (at != null) return (Meaning.Sure, null);
            var also = new[] { "textures", "shapes", "sounds" }.FirstOrDefault(c => c != category && HasMedia($"assets/{ModId}/{c}/{name}"));
            return also != null ? (Meaning.Look, $"there is a file of that name in {also}/ too") : known ? (Meaning.Sure, null) : (Meaning.Look, "it may be a path or just a word");
        }

        // ------------------------------------------------------------------ one file

        sealed class Search(UseFinder of, AssetListEntry asset, string text, string elsewhere)
        {
            internal readonly List<AssetUse> Uses = new();
            readonly bool isOwn = elsewhere == null && asset.Path == of.Path;
            // A bare name belongs to the folder's mod, and in a patch to the mod of the file that is patched.
            readonly bool bareIsOurs = asset.Path.StartsWith($"assets/{of.ModId}/", StringComparison.OrdinalIgnoreCase) && asset.Kind != "patch";
            List<int> lines;

            void Add(int start, int length, string now, string setting, (Meaning Is, string Why) said)
            {
                if (said.Is == Meaning.None || Uses.Any(u => u.Start == start)) return;
                lines ??= Regex.Matches(text, "\n").Select(m => m.Index).ToList();
                int line = lines.BinarySearch(start) is var at && at < 0 ? ~at : at;
                int from = line == 0 ? 0 : lines[line - 1] + 1, to = line < lines.Count ? lines[line] : text.Length;
                Uses.Add(new AssetUse(asset.Path, asset.Kind, line + 1, text[from..to].Trim().TrimStart('\uFEFF') is var l && l.Length > 200 ? l[..200] + "…" : l, setting,
                    said.Is is Meaning.Sure or Meaning.Fits, said.Is == Meaning.Fits ? "it still fits" : said.Why)
                {
                    Start = start, Length = length, New = said.Is == Meaning.Sure && of.newBase != null && elsewhere == null ? now : null, Elsewhere = elsewhere,
                });
            }

            /// <summary>Every "mymod:name" in a piece of text, also inside a longer one such as a link to a page of the handbook.</summary>
            void Full(int from, int to, string setting, string[] keys, string kind, string lookBecause = null)
            {
                foreach (Match m in of.named.Matches(text[from..to]))
                {
                    var name = m.Groups["name"];
                    int start = from + name.Index;
                    var said = name.Value.TrimEnd('.');
                    // The file of a type, as a patch names it.
                    var file = WithoutEnding(of.Path)[$"assets/{of.ModId}/".Length..];
                    if (said == file || said == file + ".json")
                    {
                        Add(start, file.Length, of.newBase == null ? null : of.NewFile()[$"assets/{of.ModId}/".Length..^System.IO.Path.GetExtension(of.Path).Length], setting, lookBecause == null ? (Meaning.Sure, null) : (Meaning.Look, lookBecause));
                        continue;
                    }
                    (Meaning Is, string Why) means;
                    int skip = 0;
                    if (of.IsType)
                    {
                        if (said.Contains('/')) continue;
                        var before = text[from..(from + m.Index)];
                        var hint = before.EndsWith("block-", StringComparison.Ordinal) ? "block" : before.EndsWith("item-", StringComparison.Ordinal) ? "item" : kind;
                        if (hint != null && hint != of.Kind) continue;
                        means = of.Judge(said, hint);
                        // The line of a language file, as C# or a page of the handbook asks for it: "mymod:block-lamp-red".
                        if (means.Is == Meaning.None && of.inTexts.Match(said) is { Success: true } opening && of.Judge(said[opening.Length..], of.Kind, anyEnding: true) is { Item1: not Meaning.None } line)
                            (skip, said, means) = (opening.Length, said[opening.Length..], line);
                    }
                    else
                    {
                        var at = new[] { "textures", "shapes", "sounds" }.FirstOrDefault(c => said.StartsWith(c + "/", StringComparison.Ordinal));
                        if (at != null) skip = at.Length + 1;
                        said = said[skip..];
                        if (System.IO.Path.GetExtension(said) is ".png" or ".json" or ".ogg" or ".obj" or ".gltf" or ".glb") said = WithoutEnding(said);
                        means = of.JudgeMedia(said, at ?? Category(keys), known: true);
                    }
                    if (lookBecause != null && means.Is == Meaning.Sure) means = (Meaning.Look, lookBecause);
                    Add(start + skip, said.Length, of.IsType ? of.Changed(said) : of.newBase, setting, means);
                }
            }

            static string Category(string[] keys)
            {
                for (int i = (keys?.Length ?? 0) - 1; i >= 0; i--)
                {
                    if (keys[i].Contains("texture", StringComparison.OrdinalIgnoreCase)) return "textures";
                    if (keys[i].Contains("shape", StringComparison.OrdinalIgnoreCase)) return "shapes";
                    if (keys[i].Contains("sound", StringComparison.OrdinalIgnoreCase) || keys[i].Contains("music", StringComparison.OrdinalIgnoreCase)) return "sounds";
                }
                return null;
            }

            // ---- JSON

            internal void InJson() => Visit(JsonText.Parse(text), new(), null, 0);

            void Visit(JsonText.Node node, List<string> keys, JsonText.Node inside, int depth)
            {
                switch (node.Is)
                {
                    case 'o':
                        foreach (var (key, value) in node.Members)
                        {
                            Key(key, keys);
                            keys.Add(text[key.From..key.To]);
                            Visit(value, keys, node, depth + 1);
                            keys.RemoveAt(keys.Count - 1);
                        }
                        break;
                    case 'a':
                        foreach (var one in node.Entries) Visit(one, keys, inside, depth);
                        break;
                    case 's':
                        Value(node, keys.ToArray(), inside, depth);
                        break;
                }
            }

            void Key(JsonText.Node key, List<string> keys)
            {
                string setting = string.Join('.', keys.Append("(its name)"));
                if (asset.Kind == "lang") { Text(key); return; }
                bool byType = keys.Count > 0 && keys[^1].EndsWith("ByType", StringComparison.OrdinalIgnoreCase);
                if (byType)
                {
                    // Such a name is matched with the codes of the type it stands in.
                    if (isOwn && of.IsType && text[key.From] == '@') Expressed(key, setting);
                    else if (isOwn && of.IsType) Add(key.From, key.To - key.From, of.Changed(text[key.From..key.To]), setting, of.Judge(text[key.From..key.To], own: true));
                    return;
                }
                Full(key.From, key.To, setting, keys.ToArray(), null);
                var name = text[key.From..key.To];
                if (of.IsType && bareIsOurs && !isOwn && of.Codes.Contains(name)) Add(key.From, name.Length, null, setting, (Meaning.Look, "it may be this code or just a word"));
            }

            /// <summary>A line of a language file: block-lamp-red, itemdesc-lamp-*, item-creature-wolf-male.</summary>
            void Text(JsonText.Node key)
            {
                if (!of.IsType) return;
                var name = text[key.From..key.To];
                int from = key.From;
                if (name.IndexOf(':') is > 0 and var colon)
                {
                    if (name[..colon] != of.ModId) return;
                    (from, name) = (from + colon + 1, name[(colon + 1)..]);
                }
                else if (!bareIsOurs) return;
                var start = of.inTexts.Match(name);
                if (!start.Success) return;
                var code = name[start.Length..];
                Add(from + start.Length, code.Length, of.Changed(code), "(text)", of.Judge(code, of.Kind, anyEnding: true));
            }

            void Value(JsonText.Node node, string[] keys, JsonText.Node inside, int depth)
            {
                string last = keys.Length > 0 ? keys[^1] : "", setting = string.Join('.', keys);
                string kind = null;
                if (of.IsType)
                {
                    // { type: "item", code: "lamp" } is never the block.
                    var type = inside?.Members.FirstOrDefault(m => text[m.Key.From..m.Key.To].Equals("type", StringComparison.OrdinalIgnoreCase)).Value;
                    var says = type?.Is == 's' ? text[type.From..type.To].ToLowerInvariant() : null;
                    kind = says is "block" or "item" ? says : says == "entity" || last.Contains("entit", StringComparison.OrdinalIgnoreCase) ? "creature" : null;
                    if (last.Equals("entityClass", StringComparison.OrdinalIgnoreCase) || last.Equals("class", StringComparison.OrdinalIgnoreCase))
                    {
                        // A class has a name of its own. Worlds store it with every block entity, so it stays.
                        if (text[node.From..node.To] == $"{of.ModId}:{of.Base}") Add(node.From, node.To - node.From, null, setting, (Meaning.Look, "it is the name of a class"));
                        return;
                    }
                    if (kind != null && kind != of.Kind) return;
                }
                if (keys.Length == 1 && depth == 1 && last.Equals("code", StringComparison.OrdinalIgnoreCase)) return;   // the name of this type, recipe or deposit itself
                if (Formerly.IsMatch(asset.Path))
                {
                    // "/bir remapq mymod:new mymod:old force": only the first name is one of today.
                    if (Regex.Match(text[node.From..node.To], @"^\s*/(?<what>[bie])ir\s+\S+\s+(?<now>\S+)") is { Success: true } line)
                        Full(node.From + line.Groups["now"].Index, node.From + line.Groups["now"].Index + line.Groups["now"].Length, setting, keys, line.Groups["what"].Value switch { "b" => "block", "i" => "item", _ => "creature" });
                    return;
                }
                // A behaviour and a task have names that C# registers, like a class. What stands in their properties are codes again.
                int up = keys.Length - 2;
                if (up > 0 && keys[up - 1].EndsWith("ByType", StringComparison.OrdinalIgnoreCase)) up--;
                bool named = up >= 0 && last.ToLowerInvariant() is "name" or "code" && (keys[up].Contains("behaviors", StringComparison.OrdinalIgnoreCase) || keys[up].StartsWith("aitasks", StringComparison.OrdinalIgnoreCase));
                Full(node.From, node.To, setting, keys, kind, named ? "it is the name of a behaviour or a task" : null);
                if (!bareIsOurs || asset.Kind == "lang") return;

                var name = text[node.From..node.To];
                if (!of.IsType)
                {
                    if (Category(keys) is not { } at || at != of.category) return;
                    // Several pictures over one another: "block/stone++0~block/moss", and "@90" turns one.
                    foreach (Match m in Regex.Matches(name, $@"(?<![a-z0-9_:/.*{{}}-]){Name}", RegexOptions.CultureInvariant))
                    {
                        int skip = m.Value.StartsWith(of.Folder, StringComparison.Ordinal) ? of.Folder.Length : 0;
                        var said = m.Value[skip..];
                        if (System.IO.Path.GetExtension(said) is ".png" or ".json" or ".ogg") said = WithoutEnding(said);
                        Add(node.From + m.Index + skip, said.Length, of.newBase, setting, of.JudgeMedia(said, at, known: true));
                    }
                    return;
                }
                if (name.StartsWith('@'))
                {
                    if (isOwn || CodeSetting(last)) Expressed(node, setting);
                    return;
                }
                if (Category(keys) != null || !Regex.IsMatch(name, $"^{Name}$", RegexOptions.CultureInvariant)) return;
                if (keys.Any(k => OfItsOwn.Contains(k) || k.StartsWith("creativeinventory", StringComparison.OrdinalIgnoreCase) && !k.Contains("stacks", StringComparison.OrdinalIgnoreCase)))
                {
                    if (isOwn) Add(node.From, name.Length, of.Changed(name), setting, of.Judge(name, own: true));
                    return;
                }
                if (isOwn && keys[0].StartsWith("variantgroups", StringComparison.OrdinalIgnoreCase)) return;   // the names of its variants, not of itself
                if (NoCodes.Contains(last) || last.Equals("code", StringComparison.OrdinalIgnoreCase) && keys.Any(Parts.Contains)) return;
                bool grouped = keys.Any(k => k.Equals("groupBy", StringComparison.OrdinalIgnoreCase));   // the handbook looks for it among everything there is
                var means = of.Judge(name, kind);
                if (CodeSetting(last) || grouped)
                {
                    if (of.Kind == "creature" && kind == null && means.Item1 == Meaning.Sure && last.Equals("code", StringComparison.OrdinalIgnoreCase)) means = (Meaning.Look, "it does not say whether a creature is meant");
                    Add(node.From, name.Length, of.Changed(name), setting, means);
                }
                else if (of.Codes.Contains(name)) Add(node.From, name.Length, null, setting, (Meaning.Look, "it may be this code or just a word"));
            }

            /// <summary>"@lamp-(red|blue)": what it takes in is known, how it would have to read is not.</summary>
            void Expressed(JsonText.Node node, string setting)
            {
                if (Expression(text[node.From..node.To]) is not { } fits || !of.Codes.Any(fits.IsMatch)) return;
                Add(node.From, node.To - node.From, null, setting, of.newBase == null || of.Codes.Where(c => fits.IsMatch(c)).All(c => fits.IsMatch(of.Renamed(c))) ? (Meaning.Fits, null) : (Meaning.Look, "the expression no longer fits the new name"));
            }

            static readonly Regex Formerly = new("/config/remap(s|entities)\\.json$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            static bool CodeSetting(string key) => key.Contains("code", StringComparison.OrdinalIgnoreCase);

            static Regex Expression(string name)
            {
                try { return new Regex("^(?:" + name[1..] + ")$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)); }
                catch (ArgumentException) { return null; }
            }

            // ---- C#

            static readonly Regex Registered = new("""\bRegister\w*\s*(?:<[^<>()]*>)?\s*\(\s*[$@]*"+$""", RegexOptions.CultureInvariant);

            internal void InCode()
            {
                foreach (var (from, to, comment) in CodeText.Strings(text))
                {
                    bool aClass = !comment && (of.classes.Contains(text[from..to]) || Registered.IsMatch(text[Math.Max(0, from - 200)..from]));
                    Full(from, to, comment ? "comment" : "C#", null, null, comment ? "it is in a comment" : aClass ? "it is the name of a class, which the type's file asks for" : null);
                    if (comment) continue;
                    var word = text[from..to];
                    var said = word;
                    int skip = 0;
                    if (!of.IsType)
                    {
                        if (said.StartsWith(of.Folder, StringComparison.Ordinal)) said = said[(skip = of.Folder.Length)..];
                        if (System.IO.Path.GetExtension(said) is ".png" or ".json" or ".ogg") said = WithoutEnding(said);
                        if (said == of.Base && (skip > 0 || said.Contains('/'))) Add(from + skip, said.Length, null, "C#", (Meaning.Look, "C# may mean this file or another one"));
                    }
                    else if (said == of.Base || of.Codes.Contains(said) || said == of.Base + "-") Add(from, said.Length, null, "C#", (Meaning.Look, "C# may mean this code or just the word"));
                }
            }
        }

        string Changed(string name) => newBase != null && (name == Base || name.StartsWith(Base + "-", StringComparison.Ordinal) || name.StartsWith(Base + "*", StringComparison.Ordinal) || name.StartsWith(Base + "{", StringComparison.Ordinal)) ? Renamed(name) : null;

        /// <summary>Where the file is after the rename. A type's file follows only when it carried the code as its name.</summary>
        internal string NewFile()
        {
            string folder = Path[..(Path.LastIndexOf('/') + 1)], ending = System.IO.Path.GetExtension(Path);
            if (!IsType) return $"assets/{ModId}/{category}/{newBase}{ending}";
            return System.IO.Path.GetFileNameWithoutExtension(Path) == Base ? folder + newBase + ending : Path;
        }
    }

    /// <summary>Where the texts and names of a JSON file are, as the game reads it: with comments, single quotes and names without quotes.</summary>
    internal static class JsonText
    {
        /// <summary>o: object, a: array, s: text or name (From and To are inside its quotes), v: anything else.</summary>
        internal sealed class Node
        {
            internal char Is;
            internal int From, To;
            internal readonly List<(Node Key, Node Value)> Members = new();
            internal readonly List<Node> Entries = new();
        }

        internal static Node Parse(string text)
        {
            int at = 0;
            var root = Read(text, ref at, 0);
            Skip(text, ref at);
            return at == text.Length ? root : throw Wrong(text, at);
        }

        static InvalidDataException Wrong(string text, int at) =>
            new($"it is not valid JSON near line {text.AsSpan(0, Math.Min(at, text.Length)).Count('\n') + 1}");

        static void Skip(string text, ref int at)
        {
            while (at < text.Length)
            {
                if (char.IsWhiteSpace(text[at]) || text[at] == '\uFEFF') at++;
                else if (text[at] == '/' && at + 1 < text.Length && text[at + 1] == '/') at = text.IndexOf('\n', at) is >= 0 and var end ? end + 1 : text.Length;
                else if (text[at] == '/' && at + 1 < text.Length && text[at + 1] == '*') at = text.IndexOf("*/", at + 2, StringComparison.Ordinal) is >= 0 and var end ? end + 2 : throw Wrong(text, at);
                else return;
            }
        }

        static Node Quoted(string text, ref int at)
        {
            char quote = text[at++];
            int from = at;
            while (at < text.Length && text[at] != quote) at += text[at] == '\\' ? 2 : 1;
            if (at >= text.Length) throw Wrong(text, from);
            return new Node { Is = 's', From = from, To = at++ };
        }

        static Node Read(string text, ref int at, int depth)
        {
            Skip(text, ref at);
            if (at >= text.Length || depth > 200) throw Wrong(text, at);
            if (text[at] is '"' or '\'') return Quoted(text, ref at);
            if (text[at] is '{' or '[')
            {
                bool many = text[at] == '[';
                char close = many ? ']' : '}';
                var node = new Node { Is = many ? 'a' : 'o', From = at++ };
                while (true)
                {
                    Skip(text, ref at);
                    if (at >= text.Length) throw Wrong(text, node.From);
                    if (text[at] == close) { node.To = ++at; return node; }
                    if (text[at] == ',') { at++; continue; }
                    if (many) { node.Entries.Add(Read(text, ref at, depth + 1)); continue; }
                    Node key;
                    if (text[at] is '"' or '\'') key = Quoted(text, ref at);
                    else
                    {
                        int from = at;
                        while (at < text.Length && text[at] != ':' && !char.IsWhiteSpace(text[at]) && text[at] is not ('{' or '}' or '[' or ']' or ',')) at++;
                        if (at == from) throw Wrong(text, at);
                        key = new Node { Is = 's', From = from, To = at };
                    }
                    Skip(text, ref at);
                    if (at >= text.Length || text[at] != ':') throw Wrong(text, at);
                    at++;
                    node.Members.Add((key, Read(text, ref at, depth + 1)));
                }
            }
            int start = at;
            while (at < text.Length && !char.IsWhiteSpace(text[at]) && text[at] is not (',' or '}' or ']' or ':' or '{' or '[' or '/')) at++;
            return at > start ? new Node { Is = 'v', From = start, To = at } : throw Wrong(text, at);
        }
    }

    /// <summary>The texts and comments of a C# file. Enough to find names, not to understand the program.</summary>
    internal static class CodeText
    {
        internal static IEnumerable<(int From, int To, bool Comment)> Strings(string text)
        {
            int at = 0;
            while (at < text.Length)
            {
                char c = text[at], next = at + 1 < text.Length ? text[at + 1] : '\0';
                if (c == '/' && next is '/' or '*' && c == '/')
                {
                    int end = next == '/' ? text.IndexOf('\n', at) : text.IndexOf("*/", at + 2, StringComparison.Ordinal);
                    if (end < 0) end = text.Length;
                    yield return (at + 2, Math.Max(at + 2, end), true);
                    at = end + 1;
                }
                else if (c == '\'')
                {
                    at += next == '\\' ? 3 : 2;   // the sign itself, then on to its closing quote
                    while (at < text.Length && text[at] is not ('\'' or '\n')) at++;
                    at++;
                }
                else if (c == '"')
                {
                    int quotes = 0;
                    while (at + quotes < text.Length && text[at + quotes] == '"') quotes++;
                    if (quotes >= 3)
                    {
                        int from = at + quotes, end = text.IndexOf(new string('"', quotes), from, StringComparison.Ordinal);
                        if (end < 0) yield break;
                        yield return (from, end, false);
                        at = end + quotes;
                        continue;
                    }
                    bool verbatim = at > 0 && (text[at - 1] == '@' || at > 1 && text[at - 1] == '$' && text[at - 2] == '@');
                    int start = ++at;
                    while (at < text.Length)
                    {
                        if (!verbatim && text[at] == '\\') { at += 2; continue; }
                        if (text[at] == '"') { if (verbatim && at + 1 < text.Length && text[at + 1] == '"') { at += 2; continue; } break; }
                        if (!verbatim && text[at] == '\n') break;
                        at++;
                    }
                    yield return (start, Math.Min(at, text.Length), false);
                    at++;
                }
                else at++;
            }
        }
    }
}
