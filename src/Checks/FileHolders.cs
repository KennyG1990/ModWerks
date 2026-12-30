using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace VsLive.Checks
{
    /// <summary>Copying a file that another program may have open, and saying which program that is.</summary>
    public static class FileHolders
    {
        /// <summary>
        /// Copies a file, or leaves the target alone when it is the same already. Waits for a program that has the target
        /// open, such as a virus scanner or an engine that is still closing, and names it when it never lets go.
        /// </summary>
        public static void CopyWhenFree(string from, string to, int seconds = 45)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (true)
            {
                if (Same(from, to)) return;
                try { File.Copy(from, to, overwrite: true); return; }
                catch (Exception e) when (Busy(e, to))   // anything else, such as a full disk, is said at once
                {
                    if (DateTime.UtcNow > until)
                    {
                        var held = Of(to).Count == 0 && Of(from).Count > 0 ? from : to;
                        var who = Of(held);
                        throw new IOException($"{Path.GetFileName(to)} could not be replaced, because {held} is in use by {(who.Count > 0 ? string.Join(" and ", who) : "another program")}. Close that, then press Play again.", e);
                    }
                    Thread.Sleep(300);
                }
            }
        }

        /// <summary>Writes a file, and waits for a program that has the old one open. It is named when it never lets go.</summary>
        public static void WriteWhenFree(string path, byte[] bytes, DateTime until)
        {
            var began = DateTime.UtcNow;
            while (true)
                try { File.WriteAllBytes(path, bytes); return; }
                catch (Exception e) when (Busy(e, path))
                {
                    // "Access denied" with nobody holding the file: this user may not write there, and waiting changes nothing.
                    if (e is UnauthorizedAccessException && DateTime.UtcNow > began.AddSeconds(2) && Of(path).Count == 0) throw;
                    if (DateTime.UtcNow > until)
                        throw new IOException($"{path} could not be written, because it is in use by {(Of(path) is { Count: > 0 } who ? string.Join(" and ", who) : "another program")}. Close that, then try again.", e);
                    Thread.Sleep(100);
                }
        }

        /// <summary>Deletes a file, also when something reads it for a moment: up to 5 seconds, or until a time.</summary>
        public static void DeleteWhenFree(string path, DateTime? until = null)
        {
            var end = until ?? DateTime.UtcNow.AddSeconds(5);
            while (File.Exists(path))
                try { File.Delete(path); return; }
                catch (Exception e) when (DateTime.UtcNow < end && Busy(e, path)) { Thread.Sleep(200); }
        }

        // Another program has the file open, has part of it locked, or runs it. A running program says "access denied".
        static bool Busy(Exception e, string path) =>
            (e.HResult & 0xFFFF) is 32 or 33 or 1224 || e is UnauthorizedAccessException && File.Exists(path) && !new FileInfo(path).IsReadOnly;

        /// <summary>Where a folder really is: behind every link on the way to it.</summary>
        public static string RealFolder(string folder)
        {
            folder = Path.GetFullPath(folder).TrimEnd('\\', '/');
            using var handle = CreateFile(folder, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);   // open an existing folder
            var name = new System.Text.StringBuilder(1024);
            return handle.IsInvalid || GetFinalPathNameByHandle(handle, name, name.Capacity, 0) is 0 or >= 1024 ? folder : name.ToString();
        }

        static bool Same(string a, string b)
        {
            try
            {
                if (!File.Exists(b) || new FileInfo(a).Length != new FileInfo(b).Length) return false;
                return Read(a).AsSpan().SequenceEqual(Read(b));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        /// <summary>Reads a file, also when another program has it open for writing.</summary>
        public static byte[] Read(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }

        /// <summary>The programs that have a file open, as Windows' own Restart Manager lists them: "name (id)".</summary>
        public static List<string> Of(string path)
        {
            var found = new List<string>();
            if (RmStartSession(out uint session, 0, new string('\0', 33)) != 0) return found;
            try
            {
                if (RmRegisterResources(session, 1, new[] { path }, 0, null, 0, null) != 0) return found;
                uint count = 0, reason = 0;
                RmGetList(session, out uint needed, ref count, null, ref reason);
                if (needed == 0) return found;
                var programs = new Program[count = needed];
                if (RmGetList(session, out _, ref count, programs, ref reason) == 0)
                    found.AddRange(programs.Take((int)count).Select(p => $"{p.Name} ({p.Id})"));
            }
            finally { RmEndSession(session); }
            return found;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint how, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern int GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, System.Text.StringBuilder name, int size, uint flags);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Program
        {
            public int Id;
            public System.Runtime.InteropServices.ComTypes.FILETIME Started;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service;
            public int Kind;
            public uint Status, Session;
            [MarshalAs(UnmanagedType.Bool)] public bool CanRestart;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmStartSession(out uint session, int flags, string key);
        [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint session);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmRegisterResources(uint session, uint files, string[] names, uint programs, Program[] these, uint services, string[] those);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] Program[] programs, ref uint reason);
    }
}
