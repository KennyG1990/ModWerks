using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using VsLive.Checks;

namespace VsLive.Authoring
{
    internal sealed record RenameChange(string Path, int Line, string Setting, string Before, string After);

    /// <summary>What a rename does, before it does it.</summary>
    internal sealed class RenamePlan
    {
        internal string Path, NewPath, Kind, Code, NewCode;
        internal List<RenameChange> Changes = new();
        internal List<AssetUse> Look = new();
        internal string RemapFile, RemapKey;
        internal string[] RemapLines = Array.Empty<string>();
        /// <summary>Each name the world knows, with the mod's id, and what it becomes.</summary>
        internal (string Old, string Now)[] Names = Array.Empty<(string, string)>();
        /// <summary>Each file with what it holds before and after. Null: it is not there.</summary>
        internal List<(string File, byte[] Before, byte[] After)> Files = new();
    }

    /// <summary>
    /// A block, item, creature, shape, texture or sound under a new name, in every file that names it (RENAME-1). All files change
    /// or none, and one undo takes everything back. What may be a use and may be just a word is told and left alone.
    /// </summary>
    internal static class AssetRename
    {
        static readonly Regex MediaPath = new(@"^[a-z0-9_-]+(/[a-z0-9_-]+)*$", RegexOptions.CultureInvariant);

        internal static RenamePlan Plan(string modDir, string relPath, string newName, string gameDir, string dataPath, IEnumerable<string> otherMods = null)
        {
            newName = (newName ?? "").Trim();
            var old = new UseFinder(modDir, relPath, gameDir);
            bool type = old.Folder == "";
            if (newName.StartsWith(old.ModId + ":", StringComparison.Ordinal)) newName = newName[(old.ModId.Length + 1)..];
            if (type) AssetModel.ValidateCode(newName);
            else
            {
                if (newName.StartsWith(old.Folder, StringComparison.Ordinal)) newName = newName[old.Folder.Length..];
                if (!newName.Contains('/') && old.Base.LastIndexOf('/') is >= 0 and var at) newName = old.Base[..(at + 1)] + newName;   // the same folder
                if (!MediaPath.IsMatch(newName)) throw new ArgumentException($"'{newName}' cannot be a path in {old.Folder}: use lowercase letters, digits, - and _, and / between folders.");
            }
            if (newName == old.Base) throw new ArgumentException($"It is called {newName} already.");

            var find = new UseFinder(modDir, relPath, gameDir, newName);
            var now = find.Codes.ToDictionary(c => c, find.Renamed);
            if (type && find.Others.FirstOrDefault(o => (o.Kind == "creature") == (find.Kind == "creature") && (o.Base == newName || o.Codes.Overlaps(now.Values))) is { Path: not null } taken)
                throw new InvalidOperationException($"{find.ModId}:{newName} is taken by {taken.Path}.");
            // Where it was called so before, the way back is free. A name that worlds lead to another type is not.
            if (type && Former(modDir, find.ModId, find.Kind).Where(f => now.ContainsValue(f.Old) && !find.Codes.Contains(f.Now)).Select(f => f.Now).FirstOrDefault() is { } leads)
                throw new InvalidOperationException(OnceNamed(find.ModId, newName, leads, find.Kind));
            if (type) CheckJournal(dataPath, find.ModId, find.Kind, now.Values, find.Codes);
            var plan = new RenamePlan { Path = find.Path, NewPath = find.NewFile(), Kind = find.Kind, Code = $"{find.ModId}:{find.Base}", NewCode = $"{find.ModId}:{newName}" };
            string Full(string rel) => System.IO.Path.Combine(modDir, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
            if (plan.NewPath != plan.Path && File.Exists(Full(plan.NewPath))) throw new InvalidOperationException($"{plan.NewPath} is there already.");

            var uses = find.Find(otherMods);
            if (uses.Unread.Count > 0) throw new InvalidDataException($"Not every file could be read, so something may be missed. Correct this first: {string.Join("; ", uses.Unread)}");
            plan.Look = uses.Uses.Where(u => !u.Certain || u.Elsewhere != null && u.Why == null).ToList();
            var files = new Dictionary<string, (byte[] Before, string Text, List<(int At, int Length, string New)> Edits)>(StringComparer.OrdinalIgnoreCase);
            (byte[] Before, string Text, List<(int At, int Length, string New)> Edits) Open(string rel)
            {
                if (files.TryGetValue(rel, out var open)) return open;
                var bytes = File.ReadAllBytes(Full(rel));
                var text = Encoding.UTF8.GetString(bytes);
                if (!Encoding.UTF8.GetBytes(text).AsSpan().SequenceEqual(bytes)) throw new InvalidDataException($"{rel} is not saved as UTF-8, so it cannot be changed safely.");
                return files[rel] = (bytes, text, new());
            }
            void Edit(string rel, int at, int length, string next, int line, string setting)
            {
                var (_, text, edits) = Open(rel);
                var before = text.Substring(at, length);
                if (before == next) return;
                edits.Add((at, length, next));
                plan.Changes.Add(new RenameChange(rel, line, setting, before, next));
            }

            if (type)
            {
                // Its own code. The positions count in the file as it is, with a mark at its beginning if it has one.
                var (_, text, _) = Open(find.Path);
                var root = JsonText.Parse(text);
                if (root.Is == 'a') root = root.Entries.First(e => e.Is == 'o' && e.Members.Count > 0);
                var code = root.Members.First(m => text[m.Key.From..m.Key.To].Equals("code", StringComparison.OrdinalIgnoreCase)).Value;
                int skip = text[code.From..code.To].LastIndexOf(':') + 1;
                Edit(find.Path, code.From + skip, code.To - code.From - skip, newName, text.AsSpan(0, code.From).Count('\n') + 1, "code");
            }
            foreach (var use in uses.Uses.Where(u => u.New != null)) Edit(use.Path, use.Start, use.Length, use.New, use.Line, use.Setting);

            // The worlds of those who have the mod: the game leads each stored name to the new one when it opens them.
            if (type)
            {
                bool creature = find.Kind == "creature";
                string command = Command(find.Kind);
                plan.RemapFile = ListOf(find.ModId, find.Kind);
                plan.Names = VariantCodes(find).Select(c => ($"{find.ModId}:{c}", $"{find.ModId}:{now[c]}")).ToArray();
                plan.RemapLines = plan.Names.Select(n => $"{command} remapq {n.Now} {n.Old} force").ToArray();
                bool there = File.Exists(Full(plan.RemapFile));
                var (_, text, edits) = there ? Open(plan.RemapFile) : files[plan.RemapFile] = (null, creature ? "[\n]\n" : "{\n}\n", new());
                var root = JsonText.Parse(text);
                if (root.Is != (creature ? 'a' : 'o')) throw new InvalidDataException($"{plan.RemapFile} is not in the form the game reads.");
                string body;
                if (creature) body = string.Join(",\n", plan.RemapLines.Select(l => $"\t\"{l}\""));
                else
                {
                    // Every world remembers the sets it has done by their name, so each rename needs a name of its own. The game wants the colon.
                    var version = AssetModel.ReadProjectInfo(modDir)?.Version is { Length: > 0 } v ? v : "1.0.0";
                    var names = root.Members.Select(m => text[m.Key.From..m.Key.To]).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    string wanted = $"{find.ModId}:v{version}-{find.Base}-{newName}";
                    plan.RemapKey = wanted;
                    for (int n = 2; names.Contains(plan.RemapKey); n++) plan.RemapKey = $"{wanted}-{n}";
                    body = $"\t\"{plan.RemapKey}\": [\n{string.Join(",\n", plan.RemapLines.Select(l => $"\t\t\"{l}\""))}\n\t]";
                }
                // Behind the last entry, before what may still stand there, such as a comment.
                int last = creature ? root.Entries.LastOrDefault()?.To + 1 ?? 0 : root.Members.LastOrDefault().Value?.To ?? 0;
                if (last == 0) edits.Add((root.From + 1, 0, "\n" + body));
                else edits.Add((last, 0, ",\n" + body));
                if (text.Contains("\r\n")) edits[^1] = (edits[^1].At, 0, edits[^1].New.Replace("\n", "\r\n"));
            }

            // The list of old names first and the old file last: whoever watches the folder sees the new name with where it comes from.
            var order = files.Keys.OrderBy(f => f == plan.RemapFile ? 0 : f == find.Path ? 2 : 1).ToList();
            foreach (var rel in order)
            {
                var (before, text, edits) = files[rel];
                if (edits.Count == 0) continue;
                var next = new StringBuilder(text);
                foreach (var (at, length, to) in edits.OrderByDescending(e => e.At)) next.Remove(at, length).Insert(at, to);
                var after = new UTF8Encoding(false).GetBytes(next.ToString());
                if (rel != find.Path || plan.NewPath == plan.Path) { plan.Files.Add((Full(rel), before, after)); continue; }
                plan.Files.Add((Full(plan.NewPath), null, after));
                plan.Files.Add((Full(rel), before, null));
            }
            if (plan.NewPath != plan.Path && plan.Files.All(f => f.File != Full(plan.NewPath)))
            {
                var bytes = File.ReadAllBytes(Full(plan.Path));
                plan.Files.Add((Full(plan.NewPath), null, bytes));
                plan.Files.Add((Full(plan.Path), bytes, null));
            }
            return plan;
        }

        static string Command(string kind) => kind switch { "creature" => "/eir", "block" => "/bir", _ => "/iir" };
        static string ListOf(string modId, string kind) => $"assets/{modId}/config/{(kind == "creature" ? "remapentities" : "remaps")}.json";

        /// <summary>What the mod tells the game of names that types of this kind had, without the mod's id.</summary>
        static List<(string Now, string Old)> Former(string modDir, string modId, string kind)
        {
            var found = new List<(string, string)>();
            var file = System.IO.Path.Combine(modDir, ListOf(modId, kind));
            if (!File.Exists(file)) return found;
            void Read(string text, JsonText.Node node)
            {
                foreach (var one in node.Entries) Read(text, one);
                foreach (var (_, value) in node.Members) Read(text, value);
                if (node.Is == 's' && Regex.Match(text[node.From..node.To], $@"^\s*{Command(kind)}\s+\S+\s+{Regex.Escape(modId)}:(?<now>\S+)\s+{Regex.Escape(modId)}:(?<old>\S+)") is { Success: true } m)
                    found.Add((m.Groups["now"].Value, m.Groups["old"].Value));
            }
            var whole = File.ReadAllText(file, Encoding.UTF8);
            Read(whole, JsonText.Parse(whole));
            return found;
        }

        static string OnceNamed(string modId, string name, string now, string kind) =>
            $"{modId}:{name} was the name of {modId}:{now} before, and worlds lead it there. Take another name, or take its line out of {ListOf(modId, kind)} if nobody has a world with it.";

        /// <summary>
        /// Creatures are saved by name in land of any age. One that had a name, also for a while only, may still be saved with it, and
        /// would come back as whoever has that name today.
        /// </summary>
        static void CheckJournal(string dataPath, string modId, string kind, IEnumerable<string> names, IReadOnlySet<string> own)
        {
            if (kind != "creature" || dataPath == null || !RenameJournal.Read(dataPath).TryGetValue(modId, out var steps)) return;
            steps = steps.Where(s => s.Kind == Command(kind)).ToList();
            foreach (var name in names)
                if (RenameJournal.Left(steps, $"{modId}:{name}") is { } now && !own.Contains(now[(modId.Length + 1)..]))
                    throw new InvalidOperationException($"{modId}:{name} was the name of {now} for a while, and your worlds may still hold some that are saved with it. Take another name.");
        }

        /// <summary>A new creature must not have a name that the game turns into another one whenever land loads.</summary>
        internal static void CheckNew(string modDir, string modId, string kind, string code, string dataPath)
        {
            if (kind != "creature") return;
            if (dataPath != null && RenameJournal.Read(dataPath).TryGetValue(modId, out var steps))
                CheckJournal(dataPath, modId, kind, steps.SelectMany(s => s.Names).SelectMany(n => n).Select(n => n[(modId.Length + 1)..])
                    .Where(n => n == code || n.StartsWith(code + "-", StringComparison.Ordinal)).Distinct().ToList(), new HashSet<string>());
            List<(string Now, string Old)> former;
            try { former = Former(modDir, modId, kind); }
            catch (InvalidDataException) { return; }   // the game cannot read it either, and the mod's check says so
            if (former.FirstOrDefault(f => (f.Old == code || f.Old.StartsWith(code + "-", StringComparison.Ordinal)) && f.Now != f.Old) is { Now: { } leads })
                throw new InvalidOperationException(OnceNamed(modId, code, leads, kind));
        }

        /// <summary>The codes the world really holds: the bare name of a type with variants is none.</summary>
        static IEnumerable<string> VariantCodes(UseFinder find) =>
            find.Codes.Where(c => c != find.Base || find.Codes.Count == 1).Order(StringComparer.Ordinal);

        /// <summary>All files or none. Somebody who saved one of them meanwhile keeps what they saved. The worlds in dataPath go along.</summary>
        internal static void Apply(RenamePlan plan, AssetUndoHistory history, string dataPath)
        {
            Action<bool> tell = plan.Names.Length == 0 ? null
                : back => RenameJournal.Add(dataPath, plan.Code[..plan.Code.IndexOf(':')], Command(plan.Kind), plan.RemapKey, plan.Names, back);
            history.Change($"{plan.Code} is now {plan.NewCode}", plan.Files, tell);
        }
    }
}
