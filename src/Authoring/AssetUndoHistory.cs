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
    internal sealed class AssetUndoHistory
    {
        readonly object gate = new();
        readonly Dictionary<string, (Stack<byte[]> Undo, Stack<byte[]> Redo)> byFile = new(StringComparer.OrdinalIgnoreCase);

        (Stack<byte[]> Undo, Stack<byte[]> Redo) Entry(string fullPath)
        {
            var key = Path.GetFullPath(fullPath);
            if (!byFile.TryGetValue(key, out var stacks))
                byFile[key] = stacks = (new Stack<byte[]>(), new Stack<byte[]>());
            return stacks;
        }

        public void RecordEdit(string fullPath, byte[] beforeBytes, byte[] afterBytes)
        {
            if (beforeBytes.AsSpan().SequenceEqual(afterBytes)) return;
            lock (gate)
            {
                var (undo, redo) = Entry(fullPath);
                undo.Push(beforeBytes);
                redo.Clear();
            }
        }

        /// <summary>Takes back this very edit, and only while it is the last thing that happened to the file.</summary>
        public bool TryTakeBack(string fullPath, byte[] before, byte[] after)
        {
            lock (gate)
            {
                var undo = Entry(fullPath).Undo;
                return undo.Count > 0 && undo.Peek().AsSpan().SequenceEqual(before) && File.ReadAllBytes(fullPath).AsSpan().SequenceEqual(after) && TryUndo(fullPath, out _);
            }
        }

        // Changes of several files at once, such as a rename. One undo takes all of one back, whichever of its files it is asked for.
        sealed record Together(string What, List<(string File, byte[] Before, byte[] After)> Files, Dictionary<string, int> Depth, Action<bool> Tell);
        readonly Stack<Together> done = new(), undone = new();

        static bool Holds(string file, byte[] bytes) =>
            bytes == null ? !File.Exists(file) : File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes);

        static bool Same(string file, byte[] bytes)
        {
            bool same = false;
            Stubborn(file, () => same = Holds(file, bytes));
            return same;
        }

        /// <summary>Several files change together: all of them, or none. Null is a file that is not there.</summary>
        /// <param name="tell">Is told before the files change, so whoever sees them can look it up. True: it is taken back.</param>
        public void Change(string what, IReadOnlyList<(string File, byte[] Before, byte[] After)> files, Action<bool> tell = null)
        {
            lock (gate)
            {
                Write(files, tell, false);
                foreach (var f in files) Entry(f.File).Redo.Clear();
                done.Push(new(what, files.ToList(), files.ToDictionary(f => Path.GetFullPath(f.File), f => Entry(f.File).Undo.Count, StringComparer.OrdinalIgnoreCase), tell));
                undone.Clear();
            }
        }

        static void Write(IReadOnlyList<(string File, byte[] Before, byte[] After)> files, Action<bool> tell, bool back)
        {
            if (files.FirstOrDefault(f => !Same(f.File, f.Before)).File is { } other)
                throw new IOException($"{Path.GetFileName(other)} was changed meanwhile, so nothing was changed. Try again.");
            tell?.Invoke(back);
            int n = 0;
            try
            {
                for (; n < files.Count; n++)
                {
                    if (!Moves(files, n)) { Put(files[n].File, files[n].After); continue; }
                    // Under one name or the other at any moment: whoever looks in between sees one file, with what it will say.
                    Put(files[n + 1].File, files[n].After);
                    Directory.CreateDirectory(Path.GetDirectoryName(files[n].File));
                    Stubborn(files[n].File, () => File.Move(files[n + 1].File, files[n].File));
                    n++;
                }
            }
            catch (Exception e)
            {
                var left = new List<string>();
                for (n = Math.Min(n + 1, files.Count - 1); n >= 0; n--)
                    try { Put(files[n].File, files[n].Before); }
                    catch (Exception and) when (and is IOException or UnauthorizedAccessException) { left.Add(Path.GetFileName(files[n].File)); }
                if (left.Count > 0) throw new IOException($"{e.Message} These could not be put back either, and have the new text: {string.Join(", ", left)}.", e);
                tell?.Invoke(!back);
                throw;
            }
        }

        static void Put(string file, byte[] bytes)
        {
            if (Same(file, bytes)) return;
            if (bytes == null) Stubborn(file, () => File.Delete(file));
            else WriteAtomic(file, bytes);
        }

        /// <summary>One file that comes, and behind it the one that goes, are the same file under another name.</summary>
        static bool Moves(IReadOnlyList<(string File, byte[] Before, byte[] After)> files, int n) =>
            n >= 0 && n + 1 < files.Count && files[n].Before == null && files[n + 1].After == null && files[n].After != null && files[n + 1].Before != null;

        // Windows refuses to change a file while another program looks at it, such as a virus scanner. That is over in a moment.
        static void Stubborn(string file, Action change)
        {
            for (int left = 20; ; left--)
                try { change(); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (left == 0 || File.Exists(file) && new FileInfo(file).IsReadOnly)
                        throw new IOException($"{Path.GetFileName(file)} could not be saved, and is as it was: another program has it open, or it is read-only.", e);
                    Thread.Sleep(100);
                }
        }

        /// <summary>The change of several files that was the last one of this file, or null when that was an edit of its own.</summary>
        Together Latest(string fullPath, Stack<Together> of)
        {
            var file = Path.GetFullPath(fullPath);
            return of.FirstOrDefault(t => t.Depth.TryGetValue(file, out int depth) && depth == Entry(file).Undo.Count);
        }

        static void OnlyTheLast(Together wanted, Stack<Together> of, string first)
        {
            if (!ReferenceEquals(wanted, of.Peek())) throw new InvalidOperationException($"This file was last changed by another rename ({wanted.What}). {first} the later one first: {of.Peek().What}.");
        }

        /// <summary>Where a file is now, if the last change of several files, or taking it back, gave it another name.</summary>
        public string Follow(string fullPath)
        {
            if (File.Exists(fullPath)) return fullPath;
            lock (gate)
                foreach (var last in new[] { done, undone }.Select(s => s.TryPeek(out var top) ? top : null).Where(t => t != null))
                {
                    int mine = last.Files.FindIndex(f => Path.GetFullPath(f.File).Equals(Path.GetFullPath(fullPath), StringComparison.OrdinalIgnoreCase));
                    int other = Moves(last.Files, mine) ? mine + 1 : Moves(last.Files, mine - 1) ? mine - 1 : -1;
                    if (other >= 0 && File.Exists(last.Files[other].File)) return last.Files[other].File;
                }
            return fullPath;
        }

        /// <summary>Takes back the last change of several files. Answers what it was, or null when there is none.</summary>
        public string UndoTogether()
        {
            lock (gate)
            {
                if (!done.TryPeek(out var last)) return null;
                Write(last.Files.Select(f => (f.File, f.After, f.Before)).Reverse().ToList(), last.Tell, true);
                undone.Push(done.Pop());
                return last.What;
            }
        }

        public string RedoTogether()
        {
            lock (gate)
            {
                if (!undone.TryPeek(out var last)) return null;
                Write(last.Files, last.Tell, false);
                done.Push(undone.Pop());
                return last.What;
            }
        }

        public bool TryUndo(string fullPath, out string restoredText)
        {
            restoredText = null;
            lock (gate)
            {
                if (Latest(fullPath, done) is { } group)
                {
                    OnlyTheLast(group, done, "Undo");
                    UndoTogether();
                    restoredText = File.Exists(fullPath) ? Encoding.UTF8.GetString(File.ReadAllBytes(fullPath)) : null;
                    return true;
                }
                var (undo, redo) = Entry(fullPath);
                if (undo.Count == 0 || !File.Exists(fullPath)) return false;
                var current = File.ReadAllBytes(fullPath);
                var prev = undo.Pop();
                redo.Push(current);
                WriteAtomic(fullPath, prev);
                restoredText = Encoding.UTF8.GetString(prev);
                return true;
            }
        }

        public bool TryRedo(string fullPath, out string restoredText)
        {
            restoredText = null;
            lock (gate)
            {
                if (Entry(fullPath).Redo.Count == 0 && Latest(fullPath, undone) is { } group)
                {
                    OnlyTheLast(group, undone, "Redo");
                    RedoTogether();
                    restoredText = File.Exists(fullPath) ? Encoding.UTF8.GetString(File.ReadAllBytes(fullPath)) : null;
                    return true;
                }
                var (undo, redo) = Entry(fullPath);
                if (redo.Count == 0 || !File.Exists(fullPath)) return false;
                var current = File.ReadAllBytes(fullPath);
                var next = redo.Pop();
                undo.Push(current);
                WriteAtomic(fullPath, next);
                restoredText = Encoding.UTF8.GetString(next);
                return true;
            }
        }

        public (int Undo, int Redo) Counts(string fullPath)
        {
            lock (gate)
            {
                var (undo, redo) = Entry(fullPath);
                return (undo.Count + (Latest(fullPath, done) != null ? 1 : 0), redo.Count + (Latest(fullPath, undone) != null ? 1 : 0));
            }
        }

        /// <summary>
        /// The file is deleted. A new one of that name does not get the old one's texts back, and what changed it together
        /// with others is taken back for the others.
        /// </summary>
        public void Forget(string fullPath)
        {
            lock (gate)
            {
                byFile.Remove(Path.GetFullPath(fullPath));
                foreach (var all in new[] { done, undone })
                {
                    // From the one that is next in turn to the one that is last: it had another name in those.
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(fullPath) };
                    foreach (var t in all)
                    {
                        int n = t.Files.FindIndex(f => names.Contains(Path.GetFullPath(f.File)));
                        if (n < 0) continue;
                        if (Moves(t.Files, n - 1)) n--;
                        var its = t.Files.GetRange(n, Moves(t.Files, n) ? 2 : 1).Select(f => Path.GetFullPath(f.File)).ToList();
                        its.ForEach(f => t.Depth.Remove(f));
                        names.UnionWith(its);
                        t.Files.RemoveRange(n, its.Count);
                    }
                    var left = all.Where(t => t.Files.Count > 0).Reverse().ToList();
                    all.Clear();
                    left.ForEach(all.Push);
                }
            }
        }

        public void Clear()
        {
            lock (gate)
            {
                byFile.Clear();
                done.Clear();
                undone.Clear();
            }
        }

        public static void WriteAtomic(string fullPath, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
            var tmp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                Stubborn(fullPath, () => File.Move(tmp, fullPath, overwrite: true));
            }
            finally { File.Delete(tmp); }   // nothing is there when it was moved
        }
    }
}
