using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsLive.Authoring
{
    internal sealed record DebuggerAdapterInfo(string Name, string Path, string IdeFamily);

    internal static class DebuggerService
    {
        public static List<DebuggerAdapterInfo> DetectAdapters(IEnumerable<IdeInfo> detectedIdes = null)
        {
            var found = new List<DebuggerAdapterInfo>();
            var installedIdes = (detectedIdes ?? IdeService.DetectInstalledIdes()).ToList();
            var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var extRoots = new List<(string Family, string Root)>
            {
                ("vscode", Path.Combine(userHome, ".vscode", "extensions")),
                ("cursor", Path.Combine(userHome, ".cursor", "extensions")),
                ("windsurf", Path.Combine(userHome, ".windsurf", "extensions")),
                ("antigravity", Path.Combine(userHome, ".antigravity-ide", "extensions")),
                ("antigravity", Path.Combine(userHome, ".antigravity", "extensions")),
            };
            foreach (var ide in installedIdes)
            {
                if (!ide.Installed || !ForkDebugger.Needs(ide) || string.IsNullOrWhiteSpace(ide.Executable)) continue;
                var forkRoot = ForkDebugger.Extensions(ide);
                if (!string.IsNullOrWhiteSpace(forkRoot) && !extRoots.Any(r => string.Equals(r.Root, forkRoot, StringComparison.OrdinalIgnoreCase)))
                    extRoots.Add((ide.Id, forkRoot));
            }

            foreach (var (family, root) in extRoots)
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (var extDir in Directory.GetDirectories(root, "ms-dotnettools.csharp-*")
                        .Concat(Directory.GetDirectories(root, "*csharp*"))
                        .Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var dbgDir = Path.Combine(extDir, ".debugger");
                        var vsdbg = Directory.Exists(dbgDir)
                            ? Directory.GetFiles(dbgDir, "vsdbg.exe", SearchOption.AllDirectories).FirstOrDefault()
                            : Directory.GetFiles(extDir, "vsdbg.exe", SearchOption.AllDirectories).FirstOrDefault();
                        if (!string.IsNullOrEmpty(vsdbg))
                        {
                            found.Add(new DebuggerAdapterInfo("vsdbg", vsdbg, family));
                            break;
                        }
                    }
                    foreach (var extDir in Directory.GetDirectories(root, "*csharp*"))
                    {
                        var netcore = Directory.GetFiles(extDir, "netcoredbg.exe", SearchOption.AllDirectories).FirstOrDefault();
                        if (!string.IsNullOrEmpty(netcore))
                        {
                            found.Add(new DebuggerAdapterInfo("netcoredbg", netcore, family));
                            break;
                        }
                    }
                }
                catch { }
            }

            if (IdeService.FindOnPath("netcoredbg.exe") is { } pathNetcore)
                found.Add(new DebuggerAdapterInfo("netcoredbg", pathNetcore, "path"));

            var winSys = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var vsJit = Path.Combine(winSys, "vsjitdebugger.exe");
            if (File.Exists(vsJit))
                found.Add(new DebuggerAdapterInfo("vsjitdebugger", vsJit, "visualstudio"));

            foreach (var ide in installedIdes)
            {
                if (!ide.Installed || string.IsNullOrWhiteSpace(ide.Executable)) continue;
                if (string.Equals(ide.Id, "visualstudio", StringComparison.OrdinalIgnoreCase))
                    found.Add(new DebuggerAdapterInfo("devenv", ide.Executable, "visualstudio"));
                else if (string.Equals(ide.Id, "rider", StringComparison.OrdinalIgnoreCase))
                    found.Add(new DebuggerAdapterInfo("rider64", ide.Executable, "rider"));
            }

            return found
                .GroupBy(a => a.Path, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }

        public static object PrepareOrAttach(
            string modDir,
            string gameDir,
            int apiPort,
            int? enginePid,
            IEnumerable<string> symbolSearchPaths,
            EditorPreferences prefs,
            IEnumerable<IdeInfo> detectedIdes,
            bool dryRun,
            IEnumerable<string> extraReferences = null,
            bool added = false)
        {
            if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
                throw new InvalidOperationException("Open a mod before attaching a debugger.");

            var csprojRes = ModProjectGenerator.EnsureProjectFile(modDir, gameDir, extraReferences);
            var ides = detectedIdes?.ToList() ?? IdeService.DetectInstalledIdes();
            var adapters = DetectAdapters(ides);
            var ide = ides.FirstOrDefault(i => string.Equals(i.Id, prefs?.SelectedIdeId, StringComparison.OrdinalIgnoreCase))
                      ?? ides.FirstOrDefault(i => i.Installed);

            bool fork = ForkDebugger.Needs(ide);
            var free = fork ? ForkDebugger.Find(prefs, ide) : null;
            if (free != null && adapters.All(a => !a.Path.Equals(free, StringComparison.OrdinalIgnoreCase)))
                adapters.Add(new DebuggerAdapterInfo("netcoredbg", free, ide.Id));
            var wsRes = ModWorkspaceGenerator.EnsureWorkspaceFiles(modDir, gameDir, apiPort, enginePid, symbolSearchPaths, fork);

            string launchCmd = null;
            string note;
            bool launched = false;
            if (!dryRun && wsRes.Problems.FirstOrDefault(p => p.Contains("launch.json")) is { } unreadable)
                throw new InvalidOperationException(unreadable + " Correct it, then attach again.");

            var vsjit = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "vsjitdebugger.exe");
            if (string.Equals(ide?.Id, "visualstudio", StringComparison.OrdinalIgnoreCase) && File.Exists(vsjit))
            {
                launchCmd = enginePid.HasValue ? $"vsjitdebugger.exe -p {enginePid.Value}" : "vsjitdebugger.exe";
                if (!dryRun)
                {
                    if (!enginePid.HasValue)
                        throw new InvalidOperationException("Start the game with Play before attaching a debugger.");
                    using var jitProc = Process.Start(new ProcessStartInfo(vsjit, $"-p {enginePid.Value}") { UseShellExecute = false });
                    launched = true;
                    note = $"Launched Visual Studio JIT debugger attach prompt for engine PID {enginePid.Value}.";
                    return BuildAttachPayload(true, dryRun, launched, enginePid, ide, adapters, csprojRes, wsRes, launchCmd, note);
                }
            }
            else
            {
                IdeLaunchSpec spec = null;
                try
                {
                    spec = IdeService.ResolveLaunch(prefs ?? new EditorPreferences(), ides, modDir, ".vscode/launch.json", 1, 1);
                    launchCmd = spec.DisplayCommand;
                }
                catch when (dryRun)
                {
                    launchCmd = ide?.Executable ?? "";
                }

                if (!dryRun)
                {
                    if (!enginePid.HasValue)
                        throw new InvalidOperationException("Start the game with Play before attaching a debugger.");
                    if (fork && free == null) throw new InvalidOperationException(ForkDebugger.Missing(ide, prefs));
                    IdeService.Launch(spec ?? IdeService.ResolveLaunch(prefs ?? new EditorPreferences(), ides, modDir, ".vscode/launch.json", 1, 1));
                    launched = true;
                }
            }

            note = enginePid.HasValue
                ? $"Synced .vscode/launch.json with live engine PID {enginePid.Value} and {wsRes.SearchPaths.Length} symbol path(s). Press F5 ('Attach to ModWerks') in {ide?.Name ?? "your IDE"} to break on C# mod code."
                : fork ? "The game is not running yet. Press Play, then F5: the editor fills in the game's process when the world is open."
                : "Game is not running yet; launch.json fell back to process picker (${command:pickProcess}). Start Play before pressing F5.";

            if (fork && free == null) note = ForkDebugger.Missing(ide, prefs);
            else if (added) note += $" {ide.Name} knows the debugger from now on. If it was open already, close it and attach once more.";
            note += string.Concat(wsRes.Problems.Select(p => " " + p));
            return BuildAttachPayload(true, dryRun, launched, enginePid, ide, adapters, csprojRes, wsRes, launchCmd, note);
        }

        static object BuildAttachPayload(
            bool ok,
            bool dryRun,
            bool launched,
            int? enginePid,
            IdeInfo ide,
            List<DebuggerAdapterInfo> adapters,
            ModProjectGenerator.Result csprojRes,
            WorkspaceSyncResult wsRes,
            string launchCmd,
            string note) => new
        {
            ok,
            dryRun,
            launched,
            enginePid,
            selectedIdeId = ide?.Id,
            selectedIdeName = ide?.Name,
            command = launchCmd,
            csprojPath = csprojRes.Path,
            launchConfigPath = wsRes.LaunchPath,
            tasksConfigPath = wsRes.TasksPath,
            settingsConfigPath = wsRes.SettingsPath,
            symbolSearchPaths = wsRes.SearchPaths,
            detectedAdapters = adapters.Select(a => new { name = a.Name, path = a.Path, ideFamily = a.IdeFamily }).ToArray(),
            note,
        };
    }
}
