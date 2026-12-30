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

        public bool TryUndo(string fullPath, out string restoredText)
        {
            restoredText = null;
            lock (gate)
            {
                var (undo, redo) = Entry(fullPath);
                if (undo.Count == 0) return false;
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
                var (undo, redo) = Entry(fullPath);
                if (redo.Count == 0) return false;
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
                return (undo.Count, redo.Count);
            }
        }

        public void Clear()
        {
            lock (gate) byFile.Clear();
        }

        public static void WriteAtomic(string fullPath, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
            var tmp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                // Windows refuses to replace a file while another program looks at it, such as a virus scanner. That is over in a moment.
                for (int left = 20; ; left--)
                    try { File.Move(tmp, fullPath, overwrite: true); return; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        if (left == 0 || File.Exists(fullPath) && new FileInfo(fullPath).IsReadOnly)
                            throw new IOException($"{Path.GetFileName(fullPath)} could not be saved, and is as it was: another program has it open, or it is read-only.", e);
                        Thread.Sleep(100);
                    }
            }
            finally { File.Delete(tmp); }   // nothing is there when it was moved
        }
    }
}
