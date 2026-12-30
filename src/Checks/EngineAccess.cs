using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace VsLive.Checks
{
    /// <summary>A part of the game that a feature needs is not in this version of the game.</summary>
    public sealed class EngineChanged : Exception
    {
        public EngineChanged(string message) : base(message) { }
    }

    /// <summary>
    /// The only way vs-live reaches private parts of the game (scripts/engine_members.py stops a build that goes around
    /// it). Everything asked for here is listed in EngineMembers.json with the feature that needs it. Start checks the
    /// whole list against the installed game, so an update of the game is reported once, by name, before anything breaks.
    /// </summary>
    public static class EngineAccess
    {
        static EngineMembers members;
        static HashSet<(string Type, string Member)> listed;
        static readonly ConcurrentDictionary<string, byte> unlisted = new(StringComparer.Ordinal);
        static readonly HashSet<string> game = new(StringComparer.Ordinal)
            { "VintagestoryAPI", "VintagestoryLib", "VSEssentials", "VSSurvivalMod", "VSCreativeMod", "Tavis.JsonPatch", "OpenTK.Windowing.Desktop" };

        /// <summary>What the check at start-up found. Null until Start has run.</summary>
        public static EngineMembers.Report Report { get; private set; }

        /// <summary>Lookups that worked but are not in the list, so no check covers them. Should stay empty.</summary>
        public static IEnumerable<string> Unlisted => unlisted.Keys.OrderBy(k => k, StringComparer.Ordinal);

        /// <summary>Checks the list this build was made with against the game in this folder. Reads files only.</summary>
        public static EngineMembers.Report Start(string gameDir)
        {
            members = EngineMembers.Built();
            listed = members.Features.SelectMany(f => f.Members.SelectMany(t => t.Value.Select(m => (t.Key, NameOf(m))))).ToHashSet();
            return Report = members.Check(gameDir);
        }

        /// <summary>Why no live edit is safe with this version of the game, or null.</summary>
        public static string CoreProblem => Report?.CoreMissing == true ? string.Join(" ", Report.Sentences().Take(CoreFeatures())) : null;

        static int CoreFeatures() => Report.Missing.Where(m => m.Core).Select(m => m.Feature).Distinct().Count();

        /// <summary>Whether this version of the game has everything a feature needs.</summary>
        public static bool Has(string feature) => Report?.Missing.Any(m => m.Feature == feature) != true;

        /// <summary>Refuses to begin something this version of the game cannot finish.</summary>
        public static void Require(string feature)
        {
            if (Has(feature)) return;
            throw new EngineChanged(Report.Sentences().First(s => s.StartsWith(feature + ":", StringComparison.Ordinal)));
        }

        public static FieldInfo Field(Type owner, string name) => Seen(owner, name, AccessTools.Field(owner, name));
        public static PropertyInfo Property(Type owner, string name) => Seen(owner, name, AccessTools.Property(owner, name));
        public static MethodInfo PropertyGetter(Type owner, string name) => Property(owner, name)?.GetGetMethod(true);
        public static MethodInfo PropertySetter(Type owner, string name) => Property(owner, name)?.GetSetMethod(true);
        public static MethodInfo Method(Type owner, string name, Type[] parameters = null) =>
            Seen(owner, name, AccessTools.Method(owner, name, parameters));
        public static ConstructorInfo Constructor(Type owner, Type[] parameters) =>
            Seen(owner, "new", AccessTools.Constructor(owner, parameters));

        /// <summary>A field, or a property when there is no such field, whatever the capitals.</summary>
        public static MemberInfo FieldOrProperty(Type owner, string name)
        {
            const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            return Seen(owner, name, (MemberInfo)owner.GetField(name, All) ?? owner.GetProperty(name, All)
                ?? (MemberInfo)owner.GetField(name, All | BindingFlags.IgnoreCase) ?? owner.GetProperty(name, All | BindingFlags.IgnoreCase));
        }

        /// <summary>Every method of this name the class itself declares.</summary>
        public static List<MethodInfo> Methods(Type owner, string name)
        {
            var found = AccessTools.GetDeclaredMethods(owner).Where(m => m.Name == name).ToList();
            Seen(owner, name, found.FirstOrDefault());
            return found;
        }

        /// <summary>A class of the game, by full name, from whichever loaded assembly has it.</summary>
        public static Type TypeByName(string name) => SeenType(name, AccessTools.TypeByName(name));

        /// <summary>A class in this assembly.</summary>
        public static Type TypeIn(Assembly assembly, string name) => SeenType(name, assembly?.GetType(name, throwOnError: false));

        /// <summary>A class in one of the game's own files, which are loaded if they are not yet.</summary>
        public static Type TypeInFile(string file, string name) => SeenType(name, Type.GetType($"{name}, {file}", throwOnError: false));

        static string NameOf(string member) => member.IndexOf('(') is var i && i < 0 ? member : member[..i];

        static IEnumerable<string> Line(Type type)
        {
            for (var t = type; t != null; t = t.BaseType)
                yield return (t.IsGenericType ? t.GetGenericTypeDefinition() : t).FullName;
        }

        static Type SeenType(string name, Type found)
        {
            if (found == null && Report?.Missing.FirstOrDefault(m => m.Member.Length == 0 && m.Type == name) is { } gap) throw Changed(gap);
            return found;
        }

        static T Seen<T>(Type owner, string name, T found) where T : MemberInfo
        {
            if (found == null)
            {
                if (Report is { Missing.Count: > 0 } && owner != null)
                {
                    var line = Line(owner).ToHashSet();
                    if (Report.Missing.FirstOrDefault(m => NameOf(m.Member) == name && line.Contains(m.Type)) is { } gap) throw Changed(gap);
                }
                return null;
            }
            if (listed != null && game.Contains(found.DeclaringType.Assembly.GetName().Name) && !Line(owner).Any(t => listed.Contains((t, name))))
                unlisted.TryAdd($"{(found.DeclaringType.IsGenericType ? found.DeclaringType.GetGenericTypeDefinition() : found.DeclaringType).FullName}.{name}", 0);
            return found;
        }

        static EngineChanged Changed(EngineMembers.Gap gap) =>
            new($"{gap.Feature}: Vintage Story {Report.GameVersion} no longer has {gap.Name}. " + (gap.Core ? "Live edits are off." : "This feature is off."));
    }
}
