using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace VsLive.Checks
{
    /// <summary>
    /// The copy of a world's save that is made just before a mod joins it, and putting that copy back.
    /// The copy lies next to the save, so putting it back is one step on one disk. While it is called "before", the
    /// join it belongs to is running or has failed, and the world goes back to it. In every other case it is called
    /// "kept" and nothing uses it any more. Opening a world never deletes a save or a finished copy: when in doubt, the
    /// world stays as it is and the copy is kept.
    /// </summary>
    public sealed class WorldCheckpoint
    {
        public const string FolderName = "vs-live checkpoints";

        /// <summary>How much later than the last sign of life from the game a save may be written and still belong to the join.</summary>
        static readonly TimeSpan Slack = TimeSpan.FromMinutes(1);
        static readonly TimeSpan Pulse = TimeSpan.FromSeconds(5);
        static readonly string[] Parts = { "-journal", "-wal", "-shm" };

        public enum Outcome
        {
            /// <summary>There is no copy: the last join finished.</summary>
            None,
            /// <summary>A join never finished. The world is as it was before it.</summary>
            PutBack,
            /// <summary>The save was written after the join failed, or another one was put in its place. It is left alone.</summary>
            PlayedSince,
            /// <summary>The save and the copy hold different mods, so the join finished. The save is left alone.</summary>
            Finished,
            /// <summary>The copy cannot be read, so the save is left as the mod left it.</summary>
            CopyUnreadable,
            /// <summary>The world was deleted. The copy is left alone.</summary>
            NoWorld,
        }

        readonly string folder, name;
        string stamp;
        Timer pulse;

        public string Save { get; }

        /// <summary>The copy the world goes back to, or null.</summary>
        public string Copy { get; private set; }

        /// <summary>Where the save the copy replaces goes. One join has one name for it, so a swap that was cut short can be finished.</summary>
        public string Changed => Named("changed", StampOf(Copy));

        /// <summary>The copy, once it is not used any more.</summary>
        public string Kept { get; private set; }

        public WorldCheckpoint(string save)
        {
            Save = Path.GetFullPath(save);
            folder = Path.Combine(Path.GetDirectoryName(Save), FolderName);
            name = Path.GetFileNameWithoutExtension(Save);
            Copy = Files("before").OrderByDescending(StampOf).FirstOrDefault();
        }

        // ---------------------------------------------------------------- names

        const string StampFormat = "yyyyMMdd-HHmmss-fff";

        string Named(string what, string stamp) => Path.Combine(folder, $"{name}.{what}-{stamp}.vcdbs");
        static string StampOf(string file) => file == null ? null : Regex.Match(file, @"-(\d{8}-\d{6}-\d{3})\.vcdbs").Groups[1].Value;

        /// <summary>The worlds of this kind. With <paramref name="sides"/>, also what SQLite keeps beside them.</summary>
        IEnumerable<string> Files(string what, bool sides = false)
        {
            var ours = new Regex($@"^{Regex.Escape(name)}\.(?:{what})-\d{{8}}-\d{{6}}-\d{{3}}\.vcdbs{(sides ? "(?:-journal|-wal|-shm)?" : "")}$", RegexOptions.IgnoreCase);
            return Directory.Exists(folder) ? Directory.GetFiles(folder).Where(f => ours.IsMatch(Path.GetFileName(f))).ToList() : new List<string>();
        }

        /// <summary>The changes SQLite has written beside a world and not yet into it. Reading a world leaves empty files there.</summary>
        static IEnumerable<string> Unwritten(string file) => Parts.Where(p => p != "-shm" && new FileInfo(file + p) is { Exists: true, Length: > 0 });

        /// <summary>Removes what reading a world left beside it. Changes that belong to the world stay.</summary>
        static void Tidy(string file)
        {
            if (Unwritten(file).Any()) return;
            foreach (var part in Parts)
                try { File.Delete(file + part); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // ---------------------------------------------------------------- the join

        /// <summary>
        /// Before the world is saved and copied: makes sure that will work. The game stops itself when the disk gets low,
        /// so the copy must leave room.
        /// </summary>
        public void Prepare(long keepFree)
        {
            Directory.CreateDirectory(folder);
            foreach (var part in Files("copying", sides: true)) Remove(part, TimeSpan.Zero);
            SetAside();
            stamp = DateTime.UtcNow.ToString(StampFormat);
            long need = new FileInfo(Save).Length, free = new DriveInfo(folder).AvailableFreeSpace, kept = Files("changed|kept", sides: true).Sum(f => new FileInfo(f).Length);
            // The save itself can grow while it is written.
            if (free < need + need / 10 + keepFree)
                throw new IOException($"The disk has {free >> 20} MB free and this needs {need + need / 10 + keepFree >> 20} MB." +
                    (kept >> 20 > 0 ? $" {kept >> 20} MB of it are worlds kept from failed joins, in {folder}." : ""));
        }

        /// <summary>
        /// Makes the copy. It gets its name only when it is whole, so a game that dies while it writes one leaves nothing
        /// that counts.
        /// </summary>
        public void Make(Action<string> write)
        {
            var part = Named("copying", stamp);
            try
            {
                write(part);
                if (Unwritten(part).Any()) throw new IOException("The copy is not whole: some changes are not in it yet.");
                Tidy(part);
                Touch(part);
                File.Move(part, Named("before", stamp));
                Copy = Named("before", stamp);
            }
            catch
            {
                try { Remove(part, TimeSpan.Zero); } catch (Exception) { }
                throw;
            }
        }

        /// <summary>
        /// Notes every few seconds that the world is still in this game's hands, for as long as it is. The game can write
        /// the save long after a join failed, or die without a word, and neither may count as playing the world later.
        /// </summary>
        public void Watch(Func<bool> open)
        {
            var copy = Copy;
            Touch(copy);
            pulse?.Dispose();
            Timer mine = null;
            mine = pulse = new Timer(_ =>
            {
                bool still;
                try { still = open(); } catch (Exception) { still = true; }
                Touch(copy);
                if (!still) mine?.Dispose();
            }, null, Pulse, Pulse);
        }

        static void Touch(string copy)
        {
            try { File.SetLastWriteTimeUtc(copy, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        void StopWatching()
        {
            if (pulse == null) return;
            using var over = new ManualResetEvent(false);
            if (pulse.Dispose(over)) over.WaitOne(1000);
            pulse = null;
        }

        /// <summary>The join finished, so nothing kept from this one or from earlier ones is needed.</summary>
        public void Finish()
        {
            StopWatching();
            // First, so that a copy another program holds on to can never be put back.
            try { if (Copy != null) File.SetLastWriteTimeUtc(Copy, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
            SetAside();
            foreach (var file in Files("before|changed|kept|copying", sides: true)) Remove(file, TimeSpan.FromSeconds(5));
        }

        /// <summary>The join was undone in the world, so its copy is not needed. What earlier ones left is kept.</summary>
        public void Discard()
        {
            StopWatching();
            if (Copy == null) return;
            Tidy(Copy);
            Remove(Copy, TimeSpan.FromSeconds(5));
            Copy = null;
        }

        void SetAside()
        {
            foreach (var file in Files("before"))
            {
                Kept = Named("kept", StampOf(file));
                Tidy(file);
                for (var until = DateTime.UtcNow.AddSeconds(5); ; Thread.Sleep(100))
                {
                    try
                    {
                        // The copy first. If this stops halfway, no copy is left that could be put back without its changes.
                        if (File.Exists(file)) File.Move(file, Kept, overwrite: true);
                        foreach (var part in Parts.Where(p => File.Exists(file + p))) File.Move(file + part, Kept + part, overwrite: true);
                        break;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (DateTime.UtcNow >= until) throw; }
                }
            }
            Copy = null;
        }

        // ---------------------------------------------------------------- the way back

        /// <summary>
        /// Swaps the copy in for the save, which nothing may have open. Windows does this in one step, so there is never
        /// a moment without a world. If it cannot, both files stay as they are and it is tried again at the next open.
        /// Returns where the save it replaced is.
        /// </summary>
        public string PutBack(TimeSpan patience)
        {
            if (Copy == null || !File.Exists(Copy)) throw new FileNotFoundException("The copy made before the join is gone.", Copy);
            if (Unwritten(Copy).Any()) throw new IOException("Another program changed the copy made before the join.");
            StopWatching();
            Tidy(Copy);
            Tidy(Save);
            var changed = Changed;
            var until = DateTime.UtcNow + patience;
            while (true)
            {
                var moved = new List<string>();
                try
                {
                    // A half-written change left by a crash belongs to the save being replaced. SQLite would play it
                    // into whatever has the save's name.
                    foreach (var part in Parts.Where(p => File.Exists(Save + p)))
                    {
                        File.Move(Save + part, changed + part, overwrite: true);
                        moved.Add(part);
                    }
                    if (File.Exists(Save)) File.Replace(Copy, Save, changed, ignoreMetadataErrors: true);
                    else File.Move(Copy, Save);
                    Copy = null;
                    return changed;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    foreach (var part in moved)
                        try { File.Move(changed + part, Save + part); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    if (DateTime.UtcNow >= until) throw;
                    Thread.Sleep(100);
                }
            }
        }

        /// <summary>
        /// Called before a world is opened. If a mod failed while joining it and the game could not put the copy back
        /// then, it does so now. Returns what it found and where the other file is.
        /// </summary>
        /// <param name="mods">Reads the list of mods a save holds, which a join adds to only when it has finished.</param>
        public (Outcome Found, string Other) PutBackUnfinished(System.Func<string, byte[]> mods, TimeSpan patience)
        {
            foreach (var half in Files("copying", sides: true))
                try { File.Delete(half); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (Copy == null) return (Outcome.None, null);
            if (!File.Exists(Save))
                // Windows can stop halfway through the swap, with the save already moved aside.
                return File.Exists(Changed) ? (Outcome.PutBack, PutBack(patience)) : (Outcome.NoWorld, Copy);

            (Outcome, string) Leave(Outcome why) { SetAside(); return (why, Kept); }

            // Before the save is read, because reading it leaves files beside it.
            var written = Unwritten(Save).Select(p => Save + p).Append(Save).Max(File.GetLastWriteTimeUtc);

            if (Unwritten(Copy).Any() || Read(mods, Copy, patience) is not { } before) return Leave(Outcome.CopyUnreadable);
            var now = Read(mods, Save, patience);
            if (now != null && !now.AsSpan().SequenceEqual(before)) return Leave(Outcome.Finished);
            // The join began by saving the world. A save older than that is another one, put here by hand.
            var began = DateTime.ParseExact(StampOf(Copy), StampFormat, null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
            if (written < began - TimeSpan.FromSeconds(5) || written > File.GetLastWriteTimeUtc(Copy) + Slack) return Leave(Outcome.PlayedSince);
            return (Outcome.PutBack, PutBack(patience));
        }

        /// <summary>The list of mods in a save, or null if it is damaged. Throws when another program is using it.</summary>
        static byte[] Read(System.Func<string, byte[]> mods, string file, TimeSpan patience)
        {
            for (var until = DateTime.UtcNow + patience; ; Thread.Sleep(100))
            {
                try { return mods(file); } catch (Exception) { }
                try
                {
                    using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                    // It was free, so perhaps only just now.
                    try { return mods(file); } catch (Exception) { return null; }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (DateTime.UtcNow >= until) throw; }
            }
        }

        static void Remove(string file, TimeSpan patience)
        {
            for (var until = DateTime.UtcNow + patience; ; Thread.Sleep(100))
            {
                try { File.Delete(file); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (DateTime.UtcNow >= until) throw; }
            }
        }
    }
}
