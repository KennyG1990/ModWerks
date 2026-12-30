using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace VsLive.Checks
{
    /// <summary>
    /// The private parts of the game the live core needs, by feature (EngineMembers.json), and whether an installed
    /// game still has them. The game's files are read as data, so the same check runs at build time without the game
    /// and at start-up before any of it is used.
    /// </summary>
    public sealed class EngineMembers
    {
        /// <summary>One thing a feature needs and this game does not have. Member is empty when the whole class is gone.</summary>
        public sealed record Gap(string Feature, bool Core, string Type, string Member)
        {
            public string Name => Member.Length == 0 ? Type : $"{Type}.{Member.Replace("(*)", "()")}";
        }

        public sealed class Feature
        {
            public string Name { get; init; }
            /// <summary>Without a core feature no live edit is safe, so all of them stop.</summary>
            public bool Core { get; init; }
            public string[] Files { get; init; }
            public Dictionary<string, string[]> Members { get; init; }
        }

        /// <summary>The answer for one installed game.</summary>
        public sealed record Report(string GameVersion, int Checked, IReadOnlyList<Gap> Missing, double Milliseconds)
        {
            public bool CoreMissing => Missing.Any(m => m.Core);

            /// <summary>One sentence per feature that lost something.</summary>
            public IEnumerable<string> Sentences() => Missing.GroupBy(m => (m.Feature, m.Core)).OrderByDescending(g => g.Key.Core).Select(g =>
                $"{g.Key.Feature}: Vintage Story {GameVersion} no longer has {string.Join(", ", g.Select(m => m.Name))}. " +
                (g.Key.Core ? "Live edits are off." : "This feature is off."));
        }

        public IReadOnlyList<Feature> Features { get; }

        EngineMembers(IReadOnlyList<Feature> features) => Features = features;

        public static EngineMembers Read(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return new EngineMembers(doc.RootElement.EnumerateArray().Select(f => new Feature
            {
                Name = f.GetProperty("feature").GetString(),
                Core = f.GetProperty("core").GetBoolean(),
                Files = f.GetProperty("files").EnumerateArray().Select(x => x.GetString()).ToArray(),
                Members = f.GetProperty("members").EnumerateObject().ToDictionary(
                    m => m.Name, m => m.Value.EnumerateArray().Select(x => x.GetString()).ToArray()),
            }).ToList());
        }

        /// <summary>The list this assembly was built with.</summary>
        public static EngineMembers Built()
        {
            using var stream = typeof(EngineMembers).Assembly.GetManifestResourceStream("EngineMembers.json")
                ?? throw new InvalidOperationException("EngineMembers.json is not in this build.");
            using var reader = new StreamReader(stream);
            return Read(reader.ReadToEnd());
        }

        /// <summary>The game files that hold every class in the list, for a game installed in this folder.</summary>
        public static IEnumerable<string> GameFiles(string gameDir)
        {
            foreach (var name in new[] { "VintagestoryAPI.dll", "VintagestoryLib.dll" }) yield return Path.Combine(gameDir, name);
            foreach (var name in new[] { "VSEssentials.dll", "VSSurvivalMod.dll", "VSCreativeMod.dll" }) yield return Path.Combine(gameDir, "Mods", name);
            foreach (var name in new[] { "Tavis.JsonPatch.dll", "OpenTK.Windowing.Desktop.dll", "xplatforminterface.dll" }) yield return Path.Combine(gameDir, "Lib", name);
        }

        public Report Check(string gameDir) => Check(GameFiles(gameDir));

        public Report Check(IEnumerable<string> files)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var game = new Game(files);
            var missing = new List<Gap>();
            int count = 0;
            foreach (var f in Features)
                foreach (var (type, members) in f.Members)
                {
                    count += Math.Max(1, members.Length);
                    if (!game.Has(type)) missing.Add(new Gap(f.Name, f.Core, type, ""));
                    else missing.AddRange(members.Where(m => !game.Has(type, m)).Select(m => new Gap(f.Name, f.Core, type, m)));
                }
            return new Report(game.Version, count, missing, clock.Elapsed.TotalMilliseconds);
        }

        /// <summary>The classes and members in a set of game files.</summary>
        sealed class Game : IDisposable
        {
            readonly List<PEReader> open = new();
            readonly Dictionary<string, (MetadataReader Reader, TypeDefinition Type)> types = new(StringComparer.Ordinal);

            public string Version { get; } = "unknown";

            public Game(IEnumerable<string> files)
            {
                foreach (var file in files)
                {
                    if (!File.Exists(file)) continue;
                    var pe = new PEReader(File.OpenRead(file));
                    open.Add(pe);
                    var r = pe.GetMetadataReader();
                    foreach (var handle in r.TypeDefinitions)
                    {
                        var t = r.GetTypeDefinition(handle);
                        types.TryAdd(Name(r, t), (r, t));
                    }
                }
                if (types.TryGetValue("Vintagestory.API.Config.GameVersion", out var version))
                    foreach (var handle in version.Type.GetFields())
                    {
                        var f = version.Reader.GetFieldDefinition(handle);
                        if (version.Reader.GetString(f.Name) != "OverallVersion" || f.GetDefaultValue().IsNil) continue;
                        var blob = version.Reader.GetBlobReader(version.Reader.GetConstant(f.GetDefaultValue()).Value);
                        Version = blob.ReadUTF16(blob.Length);
                    }
            }

            public void Dispose() { foreach (var pe in open) pe.Dispose(); }

            public bool Has(string type) => types.ContainsKey(type);

            /// <summary>Whether the class, or one it is built on, has this field, property or method.</summary>
            public bool Has(string type, string member)
            {
                int paren = member.IndexOf('(');
                string name = paren < 0 ? member : member[..paren], parameters = paren < 0 ? null : member[(paren + 1)..^1];
                if (name == "new") name = ".ctor";
                for (var at = type; at != null && types.TryGetValue(at, out var t); at = name == ".ctor" ? null : BaseOf(t.Reader, t.Type))
                {
                    if (parameters == null)
                    {
                        if (t.Type.GetFields().Any(f => t.Reader.StringComparer.Equals(t.Reader.GetFieldDefinition(f).Name, name))) return true;
                        if (t.Type.GetProperties().Any(p => t.Reader.StringComparer.Equals(t.Reader.GetPropertyDefinition(p).Name, name))) return true;
                        continue;
                    }
                    foreach (var handle in t.Type.GetMethods())
                    {
                        var m = t.Reader.GetMethodDefinition(handle);
                        if (!t.Reader.StringComparer.Equals(m.Name, name)) continue;
                        if (parameters == "*" || parameters == string.Join(", ", m.DecodeSignature(Names.Instance, null).ParameterTypes)) return true;
                    }
                }
                return false;
            }

            static string Name(MetadataReader r, TypeDefinition t)
            {
                var name = r.GetString(t.Name);
                if (!t.GetDeclaringType().IsNil) return Name(r, r.GetTypeDefinition(t.GetDeclaringType())) + "+" + name;
                return t.Namespace.IsNil ? name : r.GetString(t.Namespace) + "." + name;
            }

            static string BaseOf(MetadataReader r, TypeDefinition t)
            {
                var handle = t.BaseType;
                if (handle.IsNil) return null;
                if (handle.Kind == HandleKind.TypeSpecification)
                {
                    // A closed generic: 0x15, then class or value type, then the definition's coded index.
                    var blob = r.GetBlobReader(r.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
                    if (blob.ReadCompressedInteger() != 0x15) return null;
                    blob.ReadCompressedInteger();
                    handle = blob.ReadTypeHandle();
                }
                if (handle.Kind == HandleKind.TypeDefinition) return Name(r, r.GetTypeDefinition((TypeDefinitionHandle)handle));
                var reference = r.GetTypeReference((TypeReferenceHandle)handle);
                return reference.Namespace.IsNil ? r.GetString(reference.Name) : r.GetString(reference.Namespace) + "." + r.GetString(reference.Name);
            }
        }

        /// <summary>Writes parameter types the way the list does: short C# names.</summary>
        sealed class Names : ISignatureTypeProvider<string, object>
        {
            public static readonly Names Instance = new();
            public string GetPrimitiveType(PrimitiveTypeCode t) => t switch
            {
                PrimitiveTypeCode.Boolean => "bool", PrimitiveTypeCode.Byte => "byte", PrimitiveTypeCode.SByte => "sbyte", PrimitiveTypeCode.Char => "char",
                PrimitiveTypeCode.Int16 => "short", PrimitiveTypeCode.UInt16 => "ushort", PrimitiveTypeCode.Int32 => "int", PrimitiveTypeCode.UInt32 => "uint",
                PrimitiveTypeCode.Int64 => "long", PrimitiveTypeCode.UInt64 => "ulong", PrimitiveTypeCode.Single => "float", PrimitiveTypeCode.Double => "double",
                PrimitiveTypeCode.String => "string", PrimitiveTypeCode.Object => "object", PrimitiveTypeCode.Void => "void", _ => t.ToString(),
            };
            static string Short(string name) => name.IndexOf('`') is var i && i < 0 ? name : name[..i];
            public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte kind) => Short(r.GetString(r.GetTypeDefinition(h).Name));
            public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte kind) => Short(r.GetString(r.GetTypeReference(h).Name));
            public string GetTypeFromSpecification(MetadataReader r, object c, TypeSpecificationHandle h, byte kind) => r.GetTypeSpecification(h).DecodeSignature(this, c);
            public string GetGenericInstantiation(string type, ImmutableArray<string> args) => $"{type}<{string.Join(", ", args)}>";
            public string GetSZArrayType(string t) => t + "[]";
            public string GetArrayType(string t, ArrayShape s) => $"{t}[{new string(',', s.Rank - 1)}]";
            public string GetByReferenceType(string t) => "ref " + t;
            public string GetPointerType(string t) => t + "*";
            public string GetPinnedType(string t) => t;
            public string GetModifiedType(string modifier, string t, bool required) => t;
            public string GetFunctionPointerType(MethodSignature<string> s) => "delegate*";
            public string GetGenericMethodParameter(object c, int i) => "!!" + i;
            public string GetGenericTypeParameter(object c, int i) => "!" + i;
        }
    }
}
