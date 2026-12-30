using System.IO;

namespace VsLive.Editor
{
    /// <summary>Reads lines appended to a log file that another process is writing.</summary>
    sealed class LogTail
    {
        readonly string path;
        long position;
        DateTime created;
        string partial = "";

        /// <param name="skipExisting">Start at the current end of the file instead of its start.</param>
        public LogTail(string path, bool skipExisting)
        {
            this.path = path;
            if (skipExisting && File.Exists(path))
            {
                var info = new FileInfo(path);
                position = info.Length;
                created = info.CreationTimeUtc;
            }
        }

        public List<string> ReadNewLines()
        {
            var lines = new List<string>();
            if (!File.Exists(path)) return lines;
            try
            {
                var info = new FileInfo(path);
                // The game rotates its logs at startup: a new file, or a shorter one, starts over.
                if (info.CreationTimeUtc != created || info.Length < position) { position = 0; partial = ""; created = info.CreationTimeUtc; }
                if (info.Length == position) return lines;

                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                fs.Seek(position, SeekOrigin.Begin);
                using var reader = new StreamReader(fs);
                var text = partial + reader.ReadToEnd();
                position = fs.Position;
                var parts = text.Split('\n');
                partial = parts[^1];
                for (int i = 0; i < parts.Length - 1; i++) lines.Add(parts[i].TrimEnd('\r'));
            }
            catch (IOException) { }
            return lines;
        }
    }
}
