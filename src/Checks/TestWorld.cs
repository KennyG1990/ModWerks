using System;
using System.IO;
using System.Text.RegularExpressions;

namespace VsLive.Checks
{
    // The harness supplies an exact disposable world name. Never accept a save path from the caller.
    public static class TestWorld
    {
        public static string Token => Environment.GetEnvironmentVariable("VSLIVE_TEST_WORLD");

        public static string Folder(string runDir, string world, string modDir)
        {
            var token = Token;
            if (token == null) return null;
            if (world != token || !Regex.IsMatch(token, @"\Avs-live-test-[0-9a-f]{10}\z"))
                throw new InvalidDataException("Test session is restricted to its generated world.");
            var editor = new DirectoryInfo(runDir);
            var mod = new DirectoryInfo(modDir);
            if (editor.Name != "editor" || editor.Parent?.Name != "run" || mod.Parent?.Name != token)
                throw new InvalidDataException("Expected a disposable mod copy in this test world.");
            var root = editor.Parent.FullName;
            static void Check(string path)
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Test files cannot use redirected paths.");
            }
            for (var dir = mod; ; dir = dir.Parent)
            {
                if (dir == null) throw new InvalidDataException("Test mod is outside the run directory.");
                Check(dir.FullName);
                if (StringComparer.OrdinalIgnoreCase.Equals(dir.FullName, root)) break;
            }
            Check(editor.FullName);
            var path = editor.FullName;
            foreach (var part in new[] { "test-saves", token })
            {
                path = Path.Combine(path, part);
                Directory.CreateDirectory(path);
                Check(path);
            }
            foreach (var file in Directory.EnumerateFileSystemEntries(path)) Check(file);
            return path;
        }
    }
}
