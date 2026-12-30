using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace VsLive.Checks
{
    /// <summary>
    /// The renames made with this editor in their order, with those that were taken back (RENAME-1). It lies with the worlds of
    /// the profile, one file for each mod and one line for each step. A world remembers the last step it has gone along with, and
    /// goes along with the rest when it is opened. The mod's own list for the game cannot tell: what was taken back is not in it.
    /// </summary>
    public static class RenameJournal
    {
        /// <summary>Kind: /bir, /iir or /eir, as in the mod's list. Set: its name in that list. Names: from and to, with the mod's id.</summary>
        public sealed record Step(string Id, string Kind, string Set, string[][] Names);

        /// <summary>What the names of a world have become. Led went along with a step. Pushed had a name that somebody else has now.</summary>
        public sealed record Walked<T>(Dictionary<T, string> Names, HashSet<T> Led, HashSet<T> Pushed);

        static readonly object gate = new();

        static string Folder(string dataPath) => Path.Combine(dataPath, "ModData", "vslive-renames");

        public static void Add(string dataPath, string modId, string kind, string set, IEnumerable<(string Old, string Now)> names, bool back)
        {
            var step = new Step(Guid.NewGuid().ToString("N"), kind, set, names.Select(n => back ? new[] { n.Now, n.Old } : new[] { n.Old, n.Now }).ToArray());
            lock (gate)
            {
                var file = Path.Combine(Folder(dataPath), Uri.EscapeDataString(modId) + ".jsonl");
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                using var stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                // A line that a crash cut off stays alone.
                bool cut = false;
                if (stream.Length > 0) { stream.Seek(-1, SeekOrigin.End); cut = stream.ReadByte() != '\n'; }
                stream.Seek(0, SeekOrigin.End);
                stream.Write(Encoding.UTF8.GetBytes((cut ? "\n" : "") + JsonSerializer.Serialize(step) + "\n"));
                stream.Flush(true);
            }
        }

        /// <summary>The steps of each mod.</summary>
        public static Dictionary<string, List<Step>> Read(string dataPath)
        {
            var all = new Dictionary<string, List<Step>>();
            if (!Directory.Exists(Folder(dataPath))) return all;
            foreach (var file in Directory.GetFiles(Folder(dataPath), "*.jsonl"))
            {
                using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                var steps = all[Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(file))] = new();
                foreach (var line in reader.ReadToEnd().Split('\n'))
                    try { if (line.Length > 0 && JsonSerializer.Deserialize<Step>(line) is { Id: not null, Names: not null } step) steps.Add(step); }
                    catch (JsonException) { }
            }
            return all;
        }

        /// <summary>
        /// The names a world holds, after these steps. The key is whatever holds a name, such as its number in the save. Two of them
        /// never get one name: where something deleted still has the new name, it gets the one that is free now.
        /// </summary>
        public static Walked<T> Walk<T>(IEnumerable<KeyValuePair<T, string>> held, IEnumerable<Step> steps)
        {
            var walked = new Walked<T>(new Dictionary<T, string>(held), new(), new());
            foreach (var step in steps)
            {
                var by = new Dictionary<string, T>();
                foreach (var (key, name) in walked.Names) by.TryAdd(name, key);
                var from = new Dictionary<string, string>();
                foreach (var n in step.Names) from.TryAdd(n[1], n[0]);
                var olds = step.Names.Select(n => n[0]).ToHashSet();
                foreach (var n in step.Names)
                {
                    if (n[0] == n[1] || !by.TryGetValue(n[0], out var key)) continue;
                    walked.Names[key] = n[1];
                    walked.Led.Add(key);
                    if (olds.Contains(n[1]) || !by.TryGetValue(n[1], out var other)) continue;
                    var free = n[0];
                    while (from.TryGetValue(free, out var before) && by.ContainsKey(before)) free = before;
                    walked.Names[other] = free;
                    walked.Pushed.Add(other);
                }
            }
            return walked;
        }

        /// <summary>The names a name went to or came from, the latest first.</summary>
        public static IEnumerable<string> Partners(IReadOnlyList<Step> steps, string name) =>
            steps.Reverse().SelectMany(s => s.Names).Where(n => n[0] == name || n[1] == name).Select(n => n[0] == name ? n[1] : n[0]);

        /// <summary>What whoever had this name last is called today. Null when nobody has left it.</summary>
        public static string Left(IReadOnlyList<Step> steps, string name)
        {
            string at = null;
            foreach (var step in steps)
                if (step.Names.FirstOrDefault(n => n[0] == (at ?? name)) is { } went) at = went[1];
                else if (step.Names.Any(n => n[1] == name)) at = null;   // somebody has it again
            return at == name ? null : at;
        }

        /// <summary>Where a name that nothing has went, over several steps if need be. For a world whose place in the steps is not known.</summary>
        public static string Became(IReadOnlyList<Step> steps, string name, Func<string, bool> fits)
        {
            var seen = new HashSet<string> { name };
            var next = new Queue<string>(seen);
            while (next.TryDequeue(out var at))
                foreach (var to in Partners(steps, at))
                {
                    if (!seen.Add(to)) continue;
                    if (fits(to)) return to;
                    next.Enqueue(to);
                }
            return null;
        }
    }
}
