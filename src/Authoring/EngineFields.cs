using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SysJsonNode = System.Text.Json.Nodes.JsonNode;

namespace VsLive.Authoring
{
    /// <summary>
    /// Every field the installed game reads from a block, item or creature file. The game's own types say
    /// which fields there are, what each holds and what it is when left out, and the game's own help says what it does.
    /// Reads files only, so it works with no game running, and a new version of the game brings its new fields along.
    /// The forms put hand-written labels, groups and order on top (AssetModel.BuildFields).
    /// </summary>
    internal sealed class EngineFields
    {
        public const string Group = "More from the engine";

        public enum Holds { Text, Whole, Number, YesNo, Choice, Json }

        /// <param name="Without">What the game uses when the field is left out, in the game's words. May be empty.</param>
        /// <param name="Skip">Why a form leaves it out, or null.</param>
        /// <param name="OrText">Written as an object or, in short, as text: the game converts it itself.</param>
        public sealed record Field(string Name, Holds Holds, string[] Choices, string Type, bool IsObject, bool OrText, string Without, string Help, string Skip);

        static readonly Dictionary<string, string> Roots = new(StringComparer.Ordinal)
        {
            ["block"] = "Vintagestory.ServerMods.NoObf.BlockType",
            ["item"] = "Vintagestory.ServerMods.NoObf.ItemType",
            ["creature"] = "Vintagestory.ServerMods.NoObf.EntityType",
        };

        // The classes a file is turned into, which the game's help describes. The classes it is read with have no help.
        static readonly Dictionary<string, string[]> DescribedBy = new(StringComparer.Ordinal)
        {
            ["Vintagestory.ServerMods.NoObf.BlockType"] = new[] { "Vintagestory.API.Common.Block", "Vintagestory.API.Common.CollectibleObject", "Vintagestory.API.Common.RegistryObject" },
            ["Vintagestory.ServerMods.NoObf.ItemType"] = new[] { "Vintagestory.API.Common.Item", "Vintagestory.API.Common.CollectibleObject", "Vintagestory.API.Common.RegistryObject" },
            ["Vintagestory.ServerMods.NoObf.EntityType"] = new[] { "Vintagestory.API.Common.Entities.EntityProperties" },
            ["Vintagestory.ServerMods.NoObf.ClientEntityConfig"] = new[] { "Vintagestory.API.Common.Entities.EntityClientProperties", "Vintagestory.API.Common.Entities.EntitySidedProperties" },
            ["Vintagestory.ServerMods.NoObf.ServerEntityConfig"] = new[] { "Vintagestory.API.Common.Entities.EntityServerProperties", "Vintagestory.API.Common.Entities.EntitySidedProperties" },
        };

        static readonly object gate = new();
        static (string Key, EngineFields Fields) last;

        readonly Dictionary<string, Field[]> types = new(StringComparer.Ordinal);

        /// <summary>The fields of the game in this folder, or null when it is not there.</summary>
        public static EngineFields For(string gameDir)
        {
            if (string.IsNullOrWhiteSpace(gameDir)) return null;
            var files = new[] { "VintagestoryAPI.dll", "Mods/VSEssentials.dll", "Mods/VSSurvivalMod.dll" }.Select(f => Path.Combine(gameDir, f)).Where(File.Exists).ToArray();
            if (files.Length < 2) return null;
            var key = string.Join("|", files.Select(f => f + File.GetLastWriteTimeUtc(f).Ticks));
            lock (gate)
            {
                if (last.Key != key) last = (key, new EngineFields(files, Path.Combine(gameDir, "VintagestoryAPI.xml")));
                return last.Fields;
            }
        }

        /// <summary>The fields a file of this kind can have at its top, whether a form shows them or not.</summary>
        public Field[] Of(string kind) => Roots.TryGetValue(kind, out var type) && types.TryGetValue(type, out var fields) ? fields : Array.Empty<Field>();

        /// <summary>The fields of an object inside the file.</summary>
        public Field[] Inside(Field field) => field.IsObject && types.TryGetValue(field.Type, out var fields) ? fields : Array.Empty<Field>();

        // ---------------------------------------------------------------- on a form

        /// <summary>The hand-written fields, with the game's own help and choices where they have none, and after them
        /// everything else the game reads from this file.</summary>
        public List<AssetField> Complete(string kind, JObject file, List<AssetField> byHand)
        {
            var all = byHand.Select(f =>
            {
                if (Find(kind, f.Key) is not { } known) return f;
                if (f.Type == "choice" && known.Holds == Holds.Choice)
                    f = f with { Choices = Choices(known, f.Value) };
                return string.IsNullOrEmpty(f.Help) ? f with { Help = About(known) } : f;
            }).ToList();
            all.AddRange(Rest(kind, file, byHand.Select(f => f.Key)));
            return all;
        }

        IEnumerable<AssetField> Rest(string kind, JObject file, IEnumerable<string> shown)
        {
            var have = shown.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var f in Walk("", Of(kind), have, 0))
                yield return Show(f.Key, f.Field, AssetModel.GetPath(file, f.Key));
            // Any field can have a value for each variant. Too many to offer, so only those the file has are shown.
            foreach (var p in file.Properties())
                if (p.Name.EndsWith("ByType", StringComparison.OrdinalIgnoreCase) && !have.Contains(p.Name))
                    yield return new AssetField(p.Name, Words(p.Name), "multiline", Text(p.Value), Group, null, "A value for each variant, as JSON.");
        }

        IEnumerable<(string Key, Field Field)> Walk(string prefix, Field[] fields, HashSet<string> have, int depth)
        {
            foreach (var f in fields)
            {
                var key = prefix + f.Name;
                if (f.Skip != null || have.Contains(key)) continue;
                // Part of this object has fields of its own on the form. The rest of it joins them.
                if (depth < 6 && Inside(f) is { Length: > 0 } inside && have.Any(k => k.StartsWith(key + ".", StringComparison.OrdinalIgnoreCase)))
                    foreach (var (deep, part) in Walk(key + ".", inside, have, depth + 1)) yield return (deep, In(f, part));
                else yield return (key, f);
            }
        }

        /// <summary>A part of an object. Without the whole object the game takes other values than those of an empty one.</summary>
        static Field In(Field whole, Field part) =>
            whole.Without.Length == 0 ? part : part with { Without = "", Help = Join(part.Help, $"Without {whole.Name}: {whole.Without}.") };

        static AssetField Show(string key, Field f, JToken value)
        {
            var label = string.Join(" · ", key.Split('.').Select(Words));
            var help = About(f);
            bool none = value == null || value.Type == JTokenType.Null;
            switch (f.Holds)
            {
                case Holds.YesNo:
                    var on = none ? "" : Text(value).ToLowerInvariant() switch { "1" => "true", "0" => "false", var other => other };
                    return new AssetField(key, label, "choice", on, Group, new[] { "", "true", "false" }, help);
                case Holds.Choice:
                    var now = none ? "" : Text(value);
                    return new AssetField(key, label, "choice", now, Group, Choices(f, now), help);
                case Holds.Json: return new AssetField(key, label, "multiline", none ? "" : Text(value), Group, null, help);
                case Holds.Text: return new AssetField(key, label, "string", none ? "" : Text(value), Group, null, help);
                default: return new AssetField(key, label, "number", none ? "" : Text(value), Group, null, help);
            }
        }

        /// <summary>Nothing, then what the game knows. The game takes any capitals, so the file's own spelling stays.</summary>
        static string[] Choices(Field f, string now) =>
            new[] { "" }.Concat(f.Choices.Select(c => c.Equals(now, StringComparison.OrdinalIgnoreCase) ? now : c)).Append(now ?? "").Distinct().ToArray();

        static string About(Field f)
        {
            var help = f.Help;
            if (f.Holds == Holds.Json) help = Join(help, "As JSON.");
            return f.Without.Length > 0 ? Join(help, $"Without it: {f.Without}.") : help;
        }

        static string Text(JToken value)
        {
            if (value is JValue v) return Convert.ToString(v.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
            var line = value.ToString(Formatting.None);
            return line.Length <= 90 ? line : value.ToString(Formatting.Indented);
        }

        static string Join(string a, string b) => string.IsNullOrEmpty(a) ? b : a.TrimEnd() + (a.TrimEnd().EndsWith('.') ? " " : ". ") + b;

        /// <summary>walkspeedMultiplier → Walkspeed Multiplier</summary>
        static string Words(string name)
        {
            var words = Regex.Replace(name, "(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ");
            return char.ToUpperInvariant(words[0]) + words[1..];
        }

        // ---------------------------------------------------------------- from a form

        /// <summary>The field a key on a form stands for, or null when the game has no such field.</summary>
        public Field Find(string kind, string key)
        {
            var fields = Of(kind);
            Field found = null, around = null;
            foreach (var part in key.Split('.'))
            {
                found = fields.FirstOrDefault(f => f.Name.Equals(part, StringComparison.OrdinalIgnoreCase));
                if (found == null) break;
                fields = Inside(found);
                if (around != null) found = In(around, found);
                around = found;
            }
            return found ?? (key.EndsWith("ByType", StringComparison.OrdinalIgnoreCase) ? new Field(key, Holds.Json, null, "", false, false, "", "", null) : null);
        }

        /// <summary>What to write for what was typed. Nothing typed removes the field, so the game's own value counts again.</summary>
        public static JToken Read(string key, Field field, JToken existing, SysJsonNode typed)
        {
            Exception Wrong(string expects) => new ArgumentException($"Field '{key}' expects {expects}, got '{typed}'.");
            if (typed == null) return CommentPreservingJson.RemovePropertySentinel;
            var text = typed is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out string s) ? s.Trim() : typed.ToJsonString();
            if (text.Length == 0) return CommentPreservingJson.RemovePropertySentinel;
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            switch (field.Holds)
            {
                case Holds.YesNo:
                    return bool.TryParse(text, out var yes) ? new JValue(yes) : throw Wrong("true or false");
                case Holds.Whole:
                    return long.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, culture, out var whole) ? new JValue(whole) : throw Wrong("a whole number");
                case Holds.Number:
                    if (long.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, culture, out var n)) return new JValue(n);
                    return double.TryParse(text, System.Globalization.NumberStyles.Float, culture, out var d) && double.IsFinite(d) ? new JValue(d) : throw Wrong("a number");
                case Holds.Choice:
                    return new JValue(field.Choices.FirstOrDefault(c => c.Equals(text, StringComparison.OrdinalIgnoreCase)) ?? throw Wrong("one of " + string.Join(", ", field.Choices)));
                case Holds.Json:
                    // Some, such as a sound, can be written in short as a name.
                    if ((existing?.Type == JTokenType.String || field.OrText) && text[0] is not ('{' or '[' or '"')) return new JValue(text);
                    try { return JToken.Parse(text, AssetModel.RelaxedJson); }
                    catch (JsonException) { throw Wrong("JSON"); }
                default: return new JValue(text);
            }
        }

        // ---------------------------------------------------------------- from the game's files

        EngineFields(string[] files, string help)
        {
            using var game = new Game(files);
            var described = Help(help);
            var waiting = new Queue<string>(Roots.Values);
            while (waiting.TryDequeue(out var type))
            {
                if (types.ContainsKey(type)) continue;
                types[type] = game.Fields(type).Select(f =>
                {
                    var why = new[] { type }.Concat(DescribedBy.GetValueOrDefault(type) ?? Array.Empty<string>())
                        .Select(t => described.GetValueOrDefault((t + "." + f.Name).ToLowerInvariant())).FirstOrDefault(t => t != null);
                    return f with { Help = why };
                }).ToArray();
                foreach (var f in types[type]) if (f.IsObject) waiting.Enqueue(f.Type);
            }
        }

        static Dictionary<string, string> Help(string file)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!File.Exists(file)) return result;
            foreach (var member in XDocument.Load(file).Descendants("member"))
            {
                var name = (string)member.Attribute("name");
                if (name == null || name[0] is not ('F' or 'P') || member.Element("summary") is not { } summary) continue;
                foreach (var see in summary.Descendants("see").ToList()) see.ReplaceWith((((string)see.Attribute("cref") ?? "").Split('.').Last()));
                foreach (var aside in summary.Elements().Where(e => e.Name.LocalName.StartsWith("json", StringComparison.Ordinal)).ToList()) aside.Remove();
                var text = Regex.Replace(summary.Value, @"\s+", " ").Replace("<!--", "").Trim();
                if (text.Length > 220) text = text[..text.LastIndexOf(' ', 215)] + " …";
                if (text.Length > 0) result.TryAdd(name[2..].ToLowerInvariant(), text);
            }
            return result;
        }

        /// <summary>A type as the game's files name it.</summary>
        sealed record Named(string Name, bool List = false, Named[] Of = null);

        sealed class Game : ISignatureTypeProvider<Named, object>, ICustomAttributeTypeProvider<Named>, IDisposable
        {
            readonly List<PEReader> open = new();
            readonly Dictionary<string, (MetadataReader Reader, TypeDefinition Type)> types = new(StringComparer.Ordinal);

            public Game(string[] files)
            {
                foreach (var file in files)
                {
                    var pe = new PEReader(File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                    open.Add(pe);
                    var r = pe.GetMetadataReader();
                    foreach (var h in r.TypeDefinitions) types.TryAdd(NameOf(r, h), (r, r.GetTypeDefinition(h)));
                }
            }

            public void Dispose() { foreach (var pe in open) pe.Dispose(); }

            static string NameOf(MetadataReader r, TypeDefinitionHandle h)
            {
                var t = r.GetTypeDefinition(h);
                return t.GetDeclaringType().IsNil ? Full(r, t.Namespace, t.Name) : NameOf(r, t.GetDeclaringType()) + "+" + r.GetString(t.Name);
            }

            static string NameOf(MetadataReader r, TypeReferenceHandle h)
            {
                var t = r.GetTypeReference(h);
                return t.ResolutionScope.Kind == HandleKind.TypeReference ? NameOf(r, (TypeReferenceHandle)t.ResolutionScope) + "+" + r.GetString(t.Name) : Full(r, t.Namespace, t.Name);
            }

            static string Full(MetadataReader r, StringHandle ns, StringHandle name) => ns.IsNil ? r.GetString(name) : r.GetString(ns) + "." + r.GetString(name);

            string NameOf(MetadataReader r, EntityHandle h) => h.IsNil ? null : h.Kind switch
            {
                HandleKind.TypeDefinition => NameOf(r, (TypeDefinitionHandle)h),
                HandleKind.TypeReference => NameOf(r, (TypeReferenceHandle)h),
                _ => r.GetTypeSpecification((TypeSpecificationHandle)h).DecodeSignature(this, null).Name,
            };

            /// <summary>The members of a class that the game fills from JSON, those of its base classes first.</summary>
            public List<Field> Fields(string type)
            {
                var line = new List<string>();
                for (var at = type; at != null && types.TryGetValue(at, out var t); at = NameOf(t.Reader, t.Type.BaseType)) line.Insert(0, at);
                var found = new List<Field>();
                var unlisted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in line)
                {
                    var (r, t) = types[name];
                    var notes = Notes(r, t.GetCustomAttributes());
                    // OptIn: only what is marked. Otherwise everything public.
                    bool onlyMarked = notes.TryGetValue("JsonObjectAttribute", out var how) && how.FixedArguments.Any(a => a.Value is int and 1);
                    foreach (var h in t.GetFields())
                    {
                        var f = r.GetFieldDefinition(h);
                        if ((f.Attributes & (FieldAttributes.Static | FieldAttributes.InitOnly | FieldAttributes.Literal)) != 0) continue;
                        Add(r, r.GetString(f.Name), f.DecodeSignature(this, null), Notes(r, f.GetCustomAttributes()), (f.Attributes & FieldAttributes.FieldAccessMask) == FieldAttributes.Public);
                    }
                    foreach (var h in t.GetProperties())
                    {
                        var p = r.GetPropertyDefinition(h);
                        var set = p.GetAccessors().Setter;
                        var signature = p.DecodeSignature(this, null);
                        if (signature.ParameterTypes.Length > 0 || !signature.Header.IsInstance) continue;
                        Add(r, r.GetString(p.Name), signature.ReturnType, Notes(r, p.GetCustomAttributes()),
                            !set.IsNil && (r.GetMethodDefinition(set).Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public);
                    }

                    void Add(MetadataReader reader, string member, Named holds, Dictionary<string, CustomAttributeValue<Named>> marks, bool open)
                    {
                        bool json = marks.TryGetValue("JsonPropertyAttribute", out var property), noted = marks.TryGetValue("DocumentAsJsonAttribute", out var note);
                        if (marks.ContainsKey("JsonIgnoreAttribute") || !(json || noted || open && !onlyMarked)) return;
                        var called = json ? property.FixedArguments.Select(a => a.Value as string).Concat(property.NamedArguments.Where(a => a.Name == "PropertyName").Select(a => a.Value as string)).FirstOrDefault(a => a != null) : null;
                        called ??= member;
                        called = char.ToLowerInvariant(called[0]) + called[1..];
                        var said = noted ? note.FixedArguments.Select(a => a.Value as string).ToArray() : Array.Empty<string>();
                        var skip = said.FirstOrDefault() is "Obsolete" or "Unused" ? $"the game marks it {said[0].ToLowerInvariant()}"
                            : marks.TryGetValue("ObsoleteAttribute", out var old) ? "the game marks it obsolete: " + (old.FixedArguments.FirstOrDefault().Value as string ?? "no longer used") : null;
                        var (kind, choices, inside) = What(holds, marks.ContainsKey("JsonConverterAttribute"));
                        found.RemoveAll(f => f.Name.Equals(called, StringComparison.OrdinalIgnoreCase));
                        if (json || noted) unlisted.Remove(called); else unlisted.Add(called);
                        found.Add(new Field(called, kind, choices, inside ?? holds.Name, inside != null, kind == Holds.Json && marks.ContainsKey("JsonConverterAttribute") && !holds.List && holds.Of == null, said.Length > 1 ? said[1]?.Trim().TrimEnd('.') ?? "" : "", null, skip));
                    }
                }
                // Where the game's notes list the fields of a class, what they leave out is worked out while it runs.
                return found.Count == unlisted.Count ? found
                    : found.Select(f => f.Skip == null && unlisted.Contains(f.Name) ? f with { Skip = "the game works it out itself" } : f).ToList();
            }

            (Holds, string[], string) What(Named t, bool converted)
            {
                if (t.Name == "System.Nullable`1") t = t.Of[0];
                if (converted || t.List || t.Of != null) return (Holds.Json, null, null);
                switch (t.Name)
                {
                    case "bool": return (Holds.YesNo, null, null);
                    case "byte" or "sbyte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong": return (Holds.Whole, null, null);
                    case "float" or "double" or "System.Decimal": return (Holds.Number, null, null);
                    case "string" or "Vintagestory.API.Common.AssetLocation": return (Holds.Text, null, null);
                }
                if (!types.TryGetValue(t.Name, out var type)) return (Holds.Json, null, null);
                if (NameOf(type.Reader, type.Type.BaseType) == "System.Enum")
                    return (Holds.Choice, type.Type.GetFields().Select(type.Reader.GetFieldDefinition).Where(f => (f.Attributes & FieldAttributes.Literal) != 0)
                        .Select(f => type.Reader.GetString(f.Name)).ToArray(), null);
                return (Holds.Json, null, Notes(type.Reader, type.Type.GetCustomAttributes()).ContainsKey("JsonConverterAttribute") ? null : t.Name);
            }

            Dictionary<string, CustomAttributeValue<Named>> Notes(MetadataReader r, CustomAttributeHandleCollection all)
            {
                var result = new Dictionary<string, CustomAttributeValue<Named>>(StringComparer.Ordinal);
                foreach (var h in all)
                {
                    var a = r.GetCustomAttribute(h);
                    var owner = a.Constructor.Kind == HandleKind.MethodDefinition
                        ? r.GetMethodDefinition((MethodDefinitionHandle)a.Constructor).GetDeclaringType() : r.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent;
                    var name = NameOf(r, owner)?.Split('.').Last();
                    if (name is "JsonPropertyAttribute" or "DocumentAsJsonAttribute" or "JsonIgnoreAttribute" or "JsonObjectAttribute" or "JsonConverterAttribute" or "ObsoleteAttribute")
                        result[name] = a.DecodeValue(this);
                }
                return result;
            }

            public Named GetPrimitiveType(PrimitiveTypeCode t) => new(t switch
            {
                PrimitiveTypeCode.Boolean => "bool", PrimitiveTypeCode.Byte => "byte", PrimitiveTypeCode.SByte => "sbyte", PrimitiveTypeCode.Int16 => "short",
                PrimitiveTypeCode.UInt16 => "ushort", PrimitiveTypeCode.Int32 => "int", PrimitiveTypeCode.UInt32 => "uint", PrimitiveTypeCode.Int64 => "long",
                PrimitiveTypeCode.UInt64 => "ulong", PrimitiveTypeCode.Single => "float", PrimitiveTypeCode.Double => "double", PrimitiveTypeCode.String => "string", _ => t.ToString(),
            });
            public Named GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte kind) => new(NameOf(r, h));
            public Named GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte kind) => new(NameOf(r, h));
            public Named GetTypeFromSpecification(MetadataReader r, object c, TypeSpecificationHandle h, byte kind) => r.GetTypeSpecification(h).DecodeSignature(this, c);
            public Named GetGenericInstantiation(Named type, ImmutableArray<Named> args) => type with { Of = args.ToArray() };
            public Named GetSZArrayType(Named t) => new(t.Name, List: true);
            public Named GetArrayType(Named t, ArrayShape s) => new(t.Name, List: true);
            public Named GetByReferenceType(Named t) => t;
            public Named GetPointerType(Named t) => t;
            public Named GetPinnedType(Named t) => t;
            public Named GetModifiedType(Named modifier, Named t, bool required) => t;
            public Named GetFunctionPointerType(MethodSignature<Named> s) => new("function");
            public Named GetGenericMethodParameter(object c, int i) => new("!!" + i);
            public Named GetGenericTypeParameter(object c, int i) => new("!" + i);
            public Named GetSystemType() => new("System.Type");
            public bool IsSystemType(Named t) => t.Name == "System.Type";
            public Named GetTypeFromSerializedName(string name) => new(name);
            public PrimitiveTypeCode GetUnderlyingEnumType(Named t) => PrimitiveTypeCode.Int32;
        }
    }
}
