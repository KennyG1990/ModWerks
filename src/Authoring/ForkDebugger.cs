using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsLive.Authoring
{
    /// <summary>
    /// Breakpoints in Windsurf, Cursor and Antigravity. They are made from VS Code, but Microsoft's debugger may be used
    /// only by Microsoft's own programs. netcoredbg is a free one that speaks the same language. Such a program learns of
    /// it from an extension, which is no more than a description of where it is; the editor makes and installs that.
    /// </summary>
    internal static class ForkDebugger
    {
        internal const string Type = "netcoredbg";
        internal const string Source = "https://github.com/Samsung/netcoredbg/releases";
        const string Publisher = "vs-live", Name = "netcoredbg-attach", Version = "1.0.0";

        // Its command line, beside its program.
        static readonly Dictionary<string, string[]> Forks = new(StringComparer.OrdinalIgnoreCase)
        {
            ["windsurf"] = new[] { "bin/windsurf.cmd" },
            ["cursor"] = new[] { "resources/app/bin/cursor.cmd", "bin/cursor.cmd" },
            ["antigravity"] = new[] { "bin/antigravity-ide.cmd", "bin/antigravity.cmd" },
        };

        internal static bool Needs(IdeInfo ide) => ide != null && Forks.ContainsKey(ide.Id);

        /// <summary>netcoredbg.exe: the one named in the preferences, on the PATH, or in a C# extension the program has. Null when there is none.</summary>
        internal static string Find(EditorPreferences prefs, IdeInfo ide)
        {
            var named = IdeService.TrimOuterQuotes(prefs?.DebuggerPath ?? "");
            if (named.Length > 0) return File.Exists(named) ? Path.GetFullPath(named) : null;
            if (IdeService.FindOnPath("netcoredbg.exe") is { } onPath) return onPath;
            var extensions = Extensions(ide);
            return !Directory.Exists(extensions) ? null : Directory.GetDirectories(extensions, "*csharp*")
                .SelectMany(d => Directory.EnumerateFiles(d, "netcoredbg.exe", SearchOption.AllDirectories)).FirstOrDefault();
        }

        /// <summary>Root directory containing resources/app/product.json and bin/ for a VS Code fork install or CLI wrapper.</summary>
        internal static string InstallRoot(IdeInfo ide)
        {
            if (string.IsNullOrWhiteSpace(ide?.Executable)) return null;
            var dir = Path.GetDirectoryName(Path.GetFullPath(ide.Executable));
            var cur = dir;
            for (int depth = 0; depth <= 3 && !string.IsNullOrEmpty(cur); depth++, cur = Path.GetDirectoryName(cur))
            {
                if (File.Exists(Path.Combine(cur, "resources", "app", "product.json")))
                    return cur;
            }
            if (!string.IsNullOrEmpty(dir) &&
                (ide.Executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || ide.Executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
            {
                if (dir.Replace('\\', '/').EndsWith("/resources/app/bin", StringComparison.OrdinalIgnoreCase))
                    return Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(dir))) ?? dir;
                if (string.Equals(Path.GetFileName(dir), "bin", StringComparison.OrdinalIgnoreCase))
                    return Path.GetDirectoryName(dir) ?? dir;
            }
            return dir;
        }

        /// <summary>Where a program keeps its extensions. It says so itself, in a file beside it: Antigravity's is not its name.</summary>
        internal static string Extensions(IdeInfo ide)
        {
            if (Environment.GetEnvironmentVariable("VSLIVE_IDE_HOME") is { } test) return Path.Combine(test, "extensions");
            string home = null;
            try
            {
                var root = InstallRoot(ide) ?? "";
                home = (string)JObject.Parse(File.ReadAllText(Path.Combine(root, "resources", "app", "product.json")))["dataFolderName"];
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), string.IsNullOrWhiteSpace(home) ? "." + ide.Id : home, "extensions");
        }

        internal static string Missing(IdeInfo ide, EditorPreferences prefs) => string.IsNullOrWhiteSpace(prefs?.DebuggerPath)
            ? $"{ide.Name} may not use Microsoft's debugger. Get netcoredbg, which is free, from {Source}, and name netcoredbg.exe under Preferences."
            : $"The debugger named under Preferences is not there: {prefs.DebuggerPath}";

        internal static string Ask(IdeInfo ide) =>
            $"{ide.Name} does not know the debugger yet. The editor can add a small extension to it that says where netcoredbg is. There is no code in it, and you can remove it in {ide.Name} like any other.";

        internal static bool Knows(IdeInfo ide, string debugger)
        {
            var extensions = Extensions(ide);
            return Directory.Exists(extensions) && Directory.GetDirectories(extensions, $"{Publisher}.{Name}-*").Any(d => Names(Path.Combine(d, "package.json"), debugger));
        }

        /// <summary>Tells the program about the debugger. A fresh start of it is needed for that to count. This takes some seconds.</summary>
        internal static void AddTo(IdeInfo ide, string debugger, string workFolder)
        {
            var test = Environment.GetEnvironmentVariable("VSLIVE_IDE_HOME");   // a test's own settings and extensions
            var root = InstallRoot(ide);
            var command = (root != null ? Forks[ide.Id].Select(c => Path.GetFullPath(Path.Combine(root, c))).FirstOrDefault(File.Exists) : null)
                ?? ((ide.Executable?.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) == true || ide.Executable?.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) == true) && File.Exists(ide.Executable)
                    ? Path.GetFullPath(ide.Executable) : null)
                ?? throw new InvalidOperationException($"{ide.Name} has no command line beside {ide.Executable}, so the debugger could not be added to it.");
            Directory.CreateDirectory(workFolder);
            Package(debugger, Path.Combine(workFolder, $"{Name}.vsix"));
            // The command line is a script, which would take apart a path with & or % in it. So the package goes by its bare name.
            var start = new ProcessStartInfo(command) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workFolder };
            foreach (var a in new[] { "--install-extension", $"{Name}.vsix", "--force" }) start.ArgumentList.Add(a);
            if (test != null)
                foreach (var a in new[] { "--extensions-dir", Extensions(ide), "--user-data-dir", Path.Combine(test, "user") }) start.ArgumentList.Add(a);
            using var process = Process.Start(start);
            var said = process.StandardOutput.ReadToEndAsync();
            var wrong = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(90_000)) { process.Kill(true); throw new InvalidOperationException($"{ide.Name} did not finish adding the debugger in 90 seconds."); }
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{ide.Name} could not add the debugger: {(wrong.Result + said.Result).Trim()}");
        }

        static bool Names(string packageJson, string debugger)
        {
            try { return string.Equals((string)JObject.Parse(File.ReadAllText(packageJson))["contributes"]?["debuggers"]?[0]?["program"], debugger, StringComparison.OrdinalIgnoreCase); }
            catch (Exception e) when (e is IOException or JsonException) { return false; }
        }

        /// <summary>The extension: a description and nothing else, so there is no code in it.</summary>
        internal static string Package(string debugger, string file)
        {
            var description = new JObject
            {
                ["name"] = Name, ["displayName"] = "ModWerks: debugger", ["publisher"] = Publisher, ["version"] = Version,
                ["description"] = "Lets breakpoints stop the game in ModWerks, with netcoredbg.",
                ["engines"] = new JObject { ["vscode"] = "^1.70.0" }, ["categories"] = new JArray("Debuggers"),
                ["contributes"] = new JObject
                {
                    ["breakpoints"] = new JArray(new JObject { ["language"] = "csharp" }),
                    ["debuggers"] = new JArray(new JObject
                    {
                        ["type"] = Type, ["label"] = "ModWerks (netcoredbg)", ["languages"] = new JArray("csharp"),
                        ["program"] = debugger, ["args"] = new JArray("--interpreter=vscode"),
                        ["configurationAttributes"] = new JObject { ["attach"] = new JObject { ["required"] = new JArray("processId"), ["properties"] = new JObject
                        {
                            ["processId"] = new JObject { ["type"] = new JArray("number", "string"), ["description"] = "The game's process. The editor fills it in." },
                            ["justMyCode"] = new JObject { ["type"] = "boolean", ["default"] = false },
                        } } },
                    }),
                },
            };
            const string manifest = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
                  <Metadata>
                    <Identity Language="en-US" Id="{Name}" Version="{Version}" Publisher="{Publisher}"/>
                    <DisplayName>ModWerks: debugger</DisplayName>
                    <Description>Lets breakpoints stop the game in ModWerks, with netcoredbg.</Description>
                  </Metadata>
                  <Installation><InstallationTarget Id="Microsoft.VisualStudio.Code"/></Installation>
                  <Dependencies/>
                  <Assets><Asset Type="Microsoft.VisualStudio.Code.Manifest" Path="extension/package.json" Addressable="true"/></Assets>
                </PackageManifest>
                """;
            const string types = """<?xml version="1.0" encoding="utf-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="json" ContentType="application/json"/><Default Extension="vsixmanifest" ContentType="text/xml"/></Types>""";
            File.Delete(file);
            using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
            foreach (var (path, text) in new[] { ("extension.vsixmanifest", manifest), ("[Content_Types].xml", types), ("extension/package.json", description.ToString()) })
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
            return file;
        }
    }
}
