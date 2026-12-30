using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace VsLive.Authoring
{
    internal sealed record IdeInfo(
        string Id,
        string Name,
        string Executable,
        string Kind,
        bool Installed,
        string ArgumentsTemplate);

    internal sealed class EditorPreferences
    {
        public string SelectedIdeId { get; set; } = "vscode";
        public string CustomProgram { get; set; } = "";
        public string CustomArguments { get; set; } = "\"{folder}\" \"{file}\" {line} {column}";
        public bool AutoGenerateProjectFile { get; set; } = true;
        public string ModelCreatorPath { get; set; } = "";
        public string DebuggerPath { get; set; } = "";   // netcoredbg.exe, for the programs made from VS Code
        public string ModelCreatorArguments { get; set; } = "\"{file}\"";
        public bool McpPluginEnabled { get; set; } = true;
        public bool McpStartOnLaunch { get; set; } = true;
        public int McpPort { get; set; } = 0; // 0 = auto (apiPort + 2, e.g. 47802)
        public string McpDefaultScopes { get; set; } = "watch play edit control";
        public int McpTokenExpiryDays { get; set; } = 30;

        public int EffectiveMcpPort(int apiPort)
        {
            if (int.TryParse(Environment.GetEnvironmentVariable("VSLIVE_MCP_PORT"), out int envPort) && envPort is > 0 and <= 65535)
                return envPort;
            return McpPort is > 0 and <= 65535 ? McpPort : apiPort + 2;
        }

        public EditorPreferences Clone() => new()
        {
            SelectedIdeId = SelectedIdeId,
            CustomProgram = CustomProgram,
            CustomArguments = CustomArguments,
            AutoGenerateProjectFile = AutoGenerateProjectFile,
            ModelCreatorPath = ModelCreatorPath,
            DebuggerPath = DebuggerPath,
            ModelCreatorArguments = ModelCreatorArguments,
            McpPluginEnabled = McpPluginEnabled,
            McpStartOnLaunch = McpStartOnLaunch,
            McpPort = McpPort,
            McpDefaultScopes = McpDefaultScopes,
            McpTokenExpiryDays = McpTokenExpiryDays,
        };
    }

    internal sealed record IdeLaunchSpec(
        string IdeId,
        string IdeName,
        string Executable,
        string[] Arguments,
        string DisplayCommand,
        string Folder,
        string FilePath,
        int Line,
        int Column);

    internal static class IdeService
    {
        internal const string DefaultCustomArgs = "\"{folder}\" \"{file}\" {line} {column}";

        static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        internal static string PreferencesPath()
        {
            var env = Environment.GetEnvironmentVariable("VSLIVE_PREFS_PATH");
            if (!string.IsNullOrWhiteSpace(env))
                return Path.GetFullPath(env);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "VintageStoryEditor", "preferences.json");
        }

        internal static IReadOnlyList<IdeInfo> DetectInstalledIdes()
        {
            var list = new List<IdeInfo>();
            var localPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            string vsCode = FirstExisting(
                Path.Combine(localPrograms, "Microsoft VS Code", "Code.exe"),
                Path.Combine(programFiles, "Microsoft VS Code", "Code.exe"),
                FindAppPath("Code.exe"),
                FindVsCodeForkBinary("code", "Code.exe"));
            list.Add(new IdeInfo("vscode", "VS Code", vsCode ?? "", "vscode", !string.IsNullOrEmpty(vsCode), "\"{folder}\" -g \"{file}:{line}:{column}\""));

            string agy = FirstExisting(
                Path.Combine(localPrograms, "Antigravity IDE", "Antigravity IDE.exe"),
                Path.Combine(programFiles, "Antigravity IDE", "Antigravity IDE.exe"),
                FindAppPath("Antigravity IDE.exe"),
                FindVsCodeForkBinary("antigravity-ide", "Antigravity IDE.exe"),
                Path.Combine(localPrograms, "antigravity", "Antigravity.exe"),
                Path.Combine(programFiles, "antigravity", "Antigravity.exe"),
                FindAppPath("Antigravity.exe"),
                FindVsCodeForkBinary("antigravity", "Antigravity.exe"),
                FindOnPath("agy"));
            list.Add(new IdeInfo("antigravity", "Antigravity", agy ?? "", "vscode", !string.IsNullOrEmpty(agy), "\"{folder}\" -g \"{file}:{line}:{column}\""));

            string cursor = FirstExisting(
                Path.Combine(localPrograms, "cursor", "Cursor.exe"),
                Path.Combine(programFiles, "Cursor", "Cursor.exe"),
                FindAppPath("Cursor.exe"),
                FindVsCodeForkBinary("cursor", "Cursor.exe"));
            list.Add(new IdeInfo("cursor", "Cursor", cursor ?? "", "vscode", !string.IsNullOrEmpty(cursor), "\"{folder}\" -g \"{file}:{line}:{column}\""));

            string windsurf = FirstExisting(
                Path.Combine(localPrograms, "Windsurf", "Windsurf.exe"),
                Path.Combine(programFiles, "Windsurf", "Windsurf.exe"),
                FindAppPath("Windsurf.exe"),
                FindVsCodeForkBinary("windsurf", "Windsurf.exe"));
            list.Add(new IdeInfo("windsurf", "Windsurf", windsurf ?? "", "vscode", !string.IsNullOrEmpty(windsurf), "\"{folder}\" -g \"{file}:{line}:{column}\""));

            string vsDevenv = FirstExisting(
                FindVisualStudioViaVsWhere(programFilesX86),
                FindAppPath("devenv.exe"),
                FindOnPath("devenv.exe"));
            list.Add(new IdeInfo("visualstudio", "Visual Studio", vsDevenv ?? "", "visualstudio", !string.IsNullOrEmpty(vsDevenv), "/edit \"{file}\""));

            string rider = FirstExisting(
                Path.Combine(localPrograms, "Rider", "bin", "rider64.exe"),
                FindToolboxRider(),
                FindAppPath("rider64.exe"),
                FindOnPath("rider64.exe"),
                FindOnPath("rider64"),
                FindOnPath("rider"));
            list.Add(new IdeInfo("rider", "Rider", rider ?? "", "rider", !string.IsNullOrEmpty(rider), "--line {line} \"{file}\""));

            string zed = FirstExisting(
                Path.Combine(localPrograms, "Zed", "Zed.exe"),
                FindOnPath("zed.exe"),
                FindOnPath("zed"));
            list.Add(new IdeInfo("zed", "Zed", zed ?? "", "zed", !string.IsNullOrEmpty(zed), "\"{file}:{line}:{column}\""));

            list.Add(new IdeInfo("custom", "Custom", "", "custom", true, DefaultCustomArgs));
            return list;
        }

        internal static EditorPreferences LoadPreferences(IReadOnlyList<IdeInfo> ides, out bool autoPicked)
        {
            autoPicked = false;
            var prefs = new EditorPreferences();
            var path = PreferencesPath();
            if (File.Exists(path))
            {
                try
                {
                    var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
                    if (node != null)
                    {
                        prefs.SelectedIdeId = (string)node["selectedIdeId"] ?? (string)node["selected_ide"] ?? "";
                        prefs.CustomProgram = (string)node["customProgram"] ?? (string)node["custom_program"] ?? "";
                        prefs.CustomArguments = (string)node["customArguments"] ?? (string)node["custom_arguments"] ?? DefaultCustomArgs;
                        if (node["autoGenerateProjectFile"] is JsonValue av && av.TryGetValue(out bool autoGen))
                            prefs.AutoGenerateProjectFile = autoGen;
                        else if (node["auto_generate_project_file"] is JsonValue av2 && av2.TryGetValue(out bool autoGen2))
                            prefs.AutoGenerateProjectFile = autoGen2;
                        prefs.ModelCreatorPath = TrimOuterQuotes((string)node["modelCreatorPath"] ?? (string)node["model_creator_path"] ?? "");
                        prefs.DebuggerPath = TrimOuterQuotes((string)node["debuggerPath"] ?? "");
                        prefs.ModelCreatorArguments = (string)node["modelCreatorArguments"] ?? (string)node["model_creator_arguments"] ?? "\"{file}\"";
                        if (node["mcpPluginEnabled"] is JsonValue me && me.TryGetValue(out bool meVal))
                            prefs.McpPluginEnabled = meVal;
                        if (node["mcpStartOnLaunch"] is JsonValue msl && msl.TryGetValue(out bool mslVal))
                            prefs.McpStartOnLaunch = mslVal;
                        if (node["mcpPort"] is JsonValue mp && mp.TryGetValue(out int mpVal) && mpVal is >= 0 and <= 65535)
                            prefs.McpPort = mpVal;
                        if (node["mcpDefaultScopes"] is JsonValue mds && mds.TryGetValue(out string mdsVal))
                            prefs.McpDefaultScopes = mdsVal ?? "watch play edit control";
                        if (node["mcpTokenExpiryDays"] is JsonValue mtd && mtd.TryGetValue(out int mtdVal) && mtdVal is >= 1 and <= 3650)
                            prefs.McpTokenExpiryDays = mtdVal;
                    }
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(prefs.CustomArguments))
                prefs.CustomArguments = DefaultCustomArgs;
            if (string.IsNullOrWhiteSpace(prefs.ModelCreatorArguments))
                prefs.ModelCreatorArguments = "\"{file}\"";
            prefs.ModelCreatorPath = TrimOuterQuotes(prefs.ModelCreatorPath ?? "");

            bool known = ides.Any(i => string.Equals(i.Id, prefs.SelectedIdeId, StringComparison.OrdinalIgnoreCase));
            if (!known || (prefs.SelectedIdeId != "custom" && !ides.Any(i => i.Id == prefs.SelectedIdeId && i.Installed)))
            {
                var best = ides.FirstOrDefault(i => i.Id != "custom" && i.Installed) ?? ides.Last();
                prefs.SelectedIdeId = best.Id;
                autoPicked = true;
            }
            else
            {
                prefs.SelectedIdeId = ides.First(i => string.Equals(i.Id, prefs.SelectedIdeId, StringComparison.OrdinalIgnoreCase)).Id;
            }
            return prefs;
        }

        internal static void SavePreferences(EditorPreferences prefs, IReadOnlyList<IdeInfo> ides)
        {
            if (prefs == null) throw new ArgumentNullException(nameof(prefs));
            var match = ides.FirstOrDefault(i => string.Equals(i.Id, prefs.SelectedIdeId, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Unknown IDE id '{prefs.SelectedIdeId}'. Valid options: {string.Join(", ", ides.Select(i => i.Id))}.");
            prefs.SelectedIdeId = match.Id;
            if (prefs.SelectedIdeId == "custom" && string.IsNullOrWhiteSpace(prefs.CustomProgram))
                throw new ArgumentException("Custom code editor requires a non-empty custom program path.");
            if (string.IsNullOrWhiteSpace(prefs.CustomArguments))
                prefs.CustomArguments = DefaultCustomArgs;
            if (string.IsNullOrWhiteSpace(prefs.ModelCreatorArguments))
                prefs.ModelCreatorArguments = "\"{file}\"";
            prefs.ModelCreatorPath = TrimOuterQuotes(prefs.ModelCreatorPath ?? "");
            prefs.McpPort = Math.Clamp(prefs.McpPort, 0, 65535);
            prefs.McpTokenExpiryDays = Math.Clamp(prefs.McpTokenExpiryDays, 1, 3650);
            if (string.IsNullOrWhiteSpace(prefs.McpDefaultScopes))
                prefs.McpDefaultScopes = "watch play edit control";

            var path = PreferencesPath();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var payload = new JsonObject
            {
                ["selectedIdeId"] = prefs.SelectedIdeId,
                ["customProgram"] = prefs.CustomProgram ?? "",
                ["customArguments"] = prefs.CustomArguments ?? DefaultCustomArgs,
                ["autoGenerateProjectFile"] = prefs.AutoGenerateProjectFile,
                ["modelCreatorPath"] = prefs.ModelCreatorPath ?? "",
                ["debuggerPath"] = TrimOuterQuotes(prefs.DebuggerPath ?? ""),
                ["modelCreatorArguments"] = string.IsNullOrWhiteSpace(prefs.ModelCreatorArguments) ? "\"{file}\"" : prefs.ModelCreatorArguments,
                ["mcpPluginEnabled"] = prefs.McpPluginEnabled,
                ["mcpStartOnLaunch"] = prefs.McpStartOnLaunch,
                ["mcpPort"] = prefs.McpPort,
                ["mcpDefaultScopes"] = prefs.McpDefaultScopes,
                ["mcpTokenExpiryDays"] = prefs.McpTokenExpiryDays,
            };
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, payload.ToJsonString(JsonOptions) + Environment.NewLine, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }

        internal static string FindMainModFile(string modDir)
        {
            if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir)) return null;
            var modName = Path.GetFileName(modDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            foreach (var candidateName in new[] { modName + "ModSystem.cs", modName + "System.cs" })
            {
                var candidate = Path.Combine(modDir, candidateName);
                if (File.Exists(candidate)) return candidate;
            }

            var csFiles = Directory.GetFiles(modDir, "*.cs", SearchOption.AllDirectories)
                .Where(p => !IsIgnoredBuildSegment(modDir, p))
                .OrderBy(p => p.Length)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (csFiles.Count > 0) return csFiles[0];

            var info = Path.Combine(modDir, "modinfo.json");
            return File.Exists(info) ? info : null;
        }

        internal static IdeLaunchSpec ResolveLaunch(
            EditorPreferences prefs,
            IReadOnlyList<IdeInfo> ides,
            string modDir,
            string filePath = null,
            int? line = null,
            int? column = null,
            IEnumerable<string> additionalModDirs = null)
        {
            if (string.IsNullOrWhiteSpace(modDir))
                throw new ArgumentException("No active mod folder is open.");
            var primaryFolder = Path.GetFullPath(modDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(primaryFolder))
                throw new DirectoryNotFoundException($"Mod folder does not exist: {primaryFolder}");

            var allowedRoots = new List<string> { primaryFolder };
            if (additionalModDirs != null)
            {
                foreach (var extra in additionalModDirs)
                {
                    if (string.IsNullOrWhiteSpace(extra)) continue;
                    var norm = Path.GetFullPath(extra).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (Directory.Exists(norm) && !allowedRoots.Contains(norm, StringComparer.OrdinalIgnoreCase))
                        allowedRoots.Add(norm);
                }
            }

            var folder = primaryFolder;
            string resolvedFile = null;
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                var candidate = Path.IsPathRooted(filePath)
                    ? Path.GetFullPath(filePath)
                    : Path.GetFullPath(Path.Combine(primaryFolder, filePath));
                string matchedRoot = allowedRoots.FirstOrDefault(root =>
                    candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
                if (matchedRoot == null)
                    throw new ArgumentException($"File path '{filePath}' escapes the active mod folder.");
                if (!File.Exists(candidate))
                    throw new FileNotFoundException($"File not found in active mod: {filePath}", candidate);
                folder = matchedRoot;
                resolvedFile = candidate;
            }

            int safeLine = Math.Max(1, line ?? 1);
            int safeCol = Math.Max(1, column ?? 1);
            var active = ides.FirstOrDefault(i => string.Equals(i.Id, prefs.SelectedIdeId, StringComparison.OrdinalIgnoreCase))
                ?? ides.Last();

            string exe;
            string[] args;
            if (active.Id == "custom")
            {
                if (string.IsNullOrWhiteSpace(prefs.CustomProgram))
                    throw new ArgumentException("Custom code editor program is not configured. Open Preferences to set it.");
                exe = prefs.CustomProgram.Trim().Trim('"');
                var modName = Path.GetFileName(folder);
                var csproj = Path.Combine(folder, modName + ".csproj");
                var targetFile = resolvedFile ?? FindMainModFile(folder) ?? folder;
                args = ExpandCustomArguments(prefs.CustomArguments, folder, targetFile, safeLine, safeCol, File.Exists(csproj) ? csproj : folder);
            }
            else
            {
                if (!active.Installed || string.IsNullOrWhiteSpace(active.Executable))
                    throw new InvalidOperationException($"{active.Name} was not found on this computer. Choose an installed IDE or Custom in Editor Preferences.");
                exe = active.Executable;
                args = active.Kind switch
                {
                    "vscode" => resolvedFile == null
                        ? new[] { folder }
                        : new[] { folder, "-g", $"{resolvedFile}:{safeLine}:{safeCol}" },
                    "rider" => resolvedFile == null
                        ? new[] { folder }
                        : new[] { "--line", safeLine.ToString(), resolvedFile },
                    "visualstudio" => resolvedFile == null
                        ? new[] { Directory.GetFiles(folder, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault() ?? folder }
                        : new[] { "/edit", resolvedFile },
                    "zed" => resolvedFile == null
                        ? new[] { folder }
                        : new[] { $"{resolvedFile}:{safeLine}:{safeCol}" },
                    _ => resolvedFile == null ? new[] { folder } : new[] { folder, resolvedFile }
                };
            }

            var display = FormatCommand(exe, args);
            return new IdeLaunchSpec(active.Id, active.Name, exe, args, display, folder, resolvedFile, safeLine, safeCol);
        }

        internal static void Launch(IdeLaunchSpec spec)
        {
            if (spec == null) throw new ArgumentNullException(nameof(spec));
            var exe = spec.Executable;
            if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                var cmd = FormatCmdCommand(exe, spec.Arguments);
                using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /s /c \"{cmd}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WorkingDirectory = spec.Folder,
                });
                return;
            }
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = spec.Folder,
            };
            foreach (var a in spec.Arguments)
                psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
        }

        internal static string TrimOuterQuotes(string value)
        {
            var s = (value ?? "").Trim();
            while (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
                s = s[1..^1].Trim();
            return s;
        }

        internal sealed record ModelCreatorLaunchSpec(
            string Executable,
            string ConfiguredPath,
            string[] Arguments,
            string DisplayCommand,
            string Folder,
            string FilePath);

        internal static string DetectModelCreator()
        {
            var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var progFiles86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var found = FirstExisting(
                Path.Combine(localApp, "Programs", "VSModelCreator", "vsmc.exe"),
                Path.Combine(localApp, "Programs", "VSModelCreator", "VSModelCreator.exe"),
                Path.Combine(progFiles, "VSModelCreator", "vsmc.exe"),
                Path.Combine(progFiles, "VSModelCreator", "VSModelCreator.exe"),
                Path.Combine(progFiles86, "VSModelCreator", "vsmc.exe"),
                Path.Combine(appData, "Vintagestory", "vsmc.exe"),
                Path.Combine(appData, "Vintagestory", "vsmc.jar"),
                FindAppPath("vsmc.exe"),
                FindOnPath("vsmc.exe"),
                FindOnPath("vsmc.jar"));
            return found ?? "";
        }

        internal static ModelCreatorLaunchSpec ResolveModelCreatorLaunch(EditorPreferences prefs, string modDir, string relShapePath)
        {
            if (string.IsNullOrWhiteSpace(modDir))
                throw new ArgumentException("Open a mod before launching VS Model Creator.");
            if (string.IsNullOrWhiteSpace(relShapePath))
                throw new ArgumentException("Specify a shape path or inspect a shape first.");

            var modRoot = Path.GetFullPath(modDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var shapeFull = AssetModel.SafeResolveInside(modRoot, relShapePath);
            if (!File.Exists(shapeFull))
                throw new FileNotFoundException($"Shape file not found: {relShapePath}", shapeFull);
            var normRel = AssetModel.ForwardRel(modRoot, shapeFull);
            if (!string.Equals(AssetModel.ClassifyAsset(normRel), "shape", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Asset '{normRel}' is not a 3D shape asset.");

            var configured = TrimOuterQuotes(prefs?.ModelCreatorPath);
            var candidate = !string.IsNullOrWhiteSpace(configured) ? configured : DetectModelCreator();
            if (string.IsNullOrWhiteSpace(candidate))
                throw new InvalidOperationException("VS Model Creator path is not configured and vsmc.exe/vsmc.jar was not auto-detected. Set it in Preferences.");
            if (!File.Exists(candidate))
                throw new FileNotFoundException($"VS Model Creator executable not found: {candidate}", candidate);

            var template = string.IsNullOrWhiteSpace(prefs?.ModelCreatorArguments) ? "\"{file}\"" : prefs.ModelCreatorArguments;
            var templateArgs = ExpandCustomArguments(template, modRoot, shapeFull, 1, 1, modRoot);

            string launchExe;
            string[] launchArgs;
            if (candidate.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            {
                var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME")?.Trim();
                launchExe = FirstExisting(
                    FindOnPath("javaw.exe"),
                    FindOnPath("java.exe"),
                    !string.IsNullOrEmpty(javaHome) ? Path.Combine(javaHome, "bin", "javaw.exe") : null,
                    !string.IsNullOrEmpty(javaHome) ? Path.Combine(javaHome, "bin", "java.exe") : null);
                if (string.IsNullOrEmpty(launchExe))
                    throw new InvalidOperationException("Java runtime (javaw.exe or java.exe) was not found on PATH or JAVA_HOME; required to launch a .jar Model Creator.");
                launchArgs = new[] { "-jar", candidate }.Concat(templateArgs).ToArray();
            }
            else
            {
                launchExe = candidate;
                launchArgs = templateArgs;
            }

            var display = FormatCommand(launchExe, launchArgs);
            return new ModelCreatorLaunchSpec(launchExe, candidate, launchArgs, display, Path.GetDirectoryName(shapeFull) ?? modRoot, shapeFull);
        }

        internal static void LaunchModelCreator(ModelCreatorLaunchSpec spec)
        {
            if (spec == null) throw new ArgumentNullException(nameof(spec));
            Launch(new IdeLaunchSpec("vsmc", "VS Model Creator", spec.Executable, spec.Arguments, spec.DisplayCommand, spec.Folder, spec.FilePath, 1, 1));
        }

        static string[] ExpandCustomArguments(string template, string folder, string file, int line, int column, string project)
        {
            var raw = string.IsNullOrWhiteSpace(template) ? DefaultCustomArgs : template;
            var tokens = TokenizeArguments(raw);
            return tokens.Select(t => t
                .Replace("{folder}", folder, StringComparison.OrdinalIgnoreCase)
                .Replace("{file}", file, StringComparison.OrdinalIgnoreCase)
                .Replace("{line}", line.ToString(), StringComparison.OrdinalIgnoreCase)
                .Replace("{column}", column.ToString(), StringComparison.OrdinalIgnoreCase)
                .Replace("{project}", project, StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        static List<string> TokenizeArguments(string input)
        {
            var tokens = new List<string>();
            var cur = new StringBuilder();
            bool inQuotes = false;
            bool hadToken = false;
            foreach (char c in input)
            {
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    hadToken = true;
                }
                else if (char.IsWhiteSpace(c) && !inQuotes)
                {
                    if (hadToken || cur.Length > 0)
                    {
                        tokens.Add(cur.ToString());
                        cur.Clear();
                        hadToken = false;
                    }
                }
                else
                {
                    cur.Append(c);
                    hadToken = true;
                }
            }
            if (hadToken || cur.Length > 0) tokens.Add(cur.ToString());
            return tokens;
        }

        static string FormatCommand(string exe, string[] args) =>
            string.Join(" ", Enumerable.Repeat(QuoteArg(exe), 1).Concat(args.Select(QuoteArg)));

        static string QuoteArg(string a)
        {
            a ??= "";
            return a.Length == 0 || a.Any(ch => char.IsWhiteSpace(ch) || ch == '"')
                ? "\"" + a.Replace("\"", "\\\"") + "\""
                : a;
        }

        static string FormatCmdCommand(string exe, string[] args) =>
            string.Join(" ", Enumerable.Repeat(QuoteCmdArg(exe), 1).Concat(args.Select(QuoteCmdArg)));

        static string QuoteCmdArg(string a)
        {
            if (a != null && (a.IndexOfAny(new[] { '\r', '\n', '%', '"' }) >= 0))
                throw new ArgumentException("Batch code editor arguments cannot contain quotes, newlines, or '%' variables.");
            return string.IsNullOrEmpty(a) || a.Any(ch => char.IsWhiteSpace(ch) || ch is '&' or '|' or '<' or '>' or '^' or '(' or ')')
                ? "\"" + a + "\""
                : a;
        }

        static bool IsIgnoredBuildSegment(string rootDir, string fullPath)
        {
            var rel = Path.GetRelativePath(rootDir, fullPath).Replace('\\', '/');
            return rel.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Any(seg => seg.Equals("bin", StringComparison.OrdinalIgnoreCase)
                         || seg.Equals("obj", StringComparison.OrdinalIgnoreCase)
                         || seg.Equals(".git", StringComparison.OrdinalIgnoreCase)
                         || seg.Equals(".vs", StringComparison.OrdinalIgnoreCase)
                         || seg.Equals(".vscode", StringComparison.OrdinalIgnoreCase)
                         || seg.Equals(".idea", StringComparison.OrdinalIgnoreCase));
        }

        static string FirstExisting(params string[] paths) =>
            paths.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));

        internal static string FindVsCodeForkBinary(string cmdName, string exeName)
        {
            var onPath = FindOnPath(cmdName + ".cmd") ?? FindOnPath(cmdName);
            if (string.IsNullOrEmpty(onPath)) return null;
            return ResolveForkExecutableFromCli(onPath, exeName) ?? onPath;
        }

        internal static string ResolveForkExecutableFromCli(string cliPath, string exeName)
        {
            if (string.IsNullOrWhiteSpace(cliPath) || string.IsNullOrWhiteSpace(exeName))
                return null;
            var dir = Path.GetDirectoryName(Path.GetFullPath(cliPath));
            for (int depth = 1; depth <= 3 && !string.IsNullOrEmpty(dir); depth++)
            {
                dir = Path.GetDirectoryName(dir);
                if (string.IsNullOrEmpty(dir)) break;
                var candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        internal static string FindOnPath(string command)
        {
            var pathVar = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrWhiteSpace(pathVar)) return null;
            var exts = command.Contains('.')
                ? new[] { "" }
                : new[] { ".exe", ".cmd", ".bat", "" };
            foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var cleanDir = dir.Trim().Trim('"');
                if (string.IsNullOrEmpty(cleanDir) || !Directory.Exists(cleanDir)) continue;
                foreach (var ext in exts)
                {
                    var candidate = Path.Combine(cleanDir, command + ext);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            return null;
        }

        static string FindAppPath(string exeName)
        {
            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                try
                {
                    using var key = root.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
                    var raw = key?.GetValue(null) as string;
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    var clean = raw.Trim().Trim('"');
                    if (File.Exists(clean)) return clean;
                }
                catch { }
            }
            return null;
        }

        static string FindVisualStudioViaVsWhere(string programFilesX86)
        {
            if (string.IsNullOrWhiteSpace(programFilesX86)) return null;
            var vswhere = Path.Combine(programFilesX86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
            if (!File.Exists(vswhere)) return null;
            try
            {
                using var proc = Process.Start(new ProcessStartInfo(vswhere, "-latest -products * -property productPath")
                {
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                });
                if (proc == null) return null;
                var line = proc.StandardOutput.ReadToEnd()
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault();
                proc.WaitForExit(3000);
                if (!string.IsNullOrWhiteSpace(line) && File.Exists(line.Trim()))
                    return line.Trim();
            }
            catch { }
            return null;
        }

        static string FindToolboxRider()
        {
            var toolboxRider = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "JetBrains", "Toolbox", "apps", "Rider");
            if (!Directory.Exists(toolboxRider)) return null;
            try
            {
                return Directory.EnumerateFiles(toolboxRider, "rider64.exe", SearchOption.AllDirectories)
                    .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
            }
            catch { return null; }
        }
    }

    internal static class ModProjectGenerator
    {
        internal const string Marker = "<!-- Generated by Vintage Story Editor (IDE-1) -->";

        internal sealed record Result(bool Ok, bool Generated, string Skipped, string Path, string TargetFramework, int ReferenceCount);

        internal static Result EnsureProjectFile(string modDir, string gameDir, IEnumerable<string> extraReferences = null)
        {
            if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
                return new Result(false, false, "mod directory not found", null, null, 0);

            var modRoot = Path.GetFullPath(modDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var modName = Path.GetFileName(modRoot);
            var csprojPath = Path.Combine(modRoot, modName + ".csproj");

            bool hasCs = Directory.EnumerateFiles(modRoot, "*.cs", SearchOption.AllDirectories)
                .Any(p => !IsIgnoredDir(modRoot, p));
            bool isCodeMod = IsCodeModType(Path.Combine(modRoot, "modinfo.json"));
            if (!hasCs && !isCodeMod)
                return new Result(true, false, "content-only mod without C# sources", csprojPath, null, 0);

            if (File.Exists(csprojPath))
            {
                var existing = File.ReadAllText(csprojPath, Encoding.UTF8);
                if (!existing.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith(Marker, StringComparison.Ordinal))
                    return new Result(true, false, "existing custom .csproj preserved", csprojPath, null, 0);
            }

            if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
                return new Result(false, false, "game directory not found", csprojPath, null, 0);

            string tfm = ReadTargetFramework(gameDir);
            var refs = CollectManagedReferences(gameDir, extraReferences);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(modRoot.ToLowerInvariant())))[..8].ToLowerInvariant();
            var ideBuildRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VintageStoryEditor",
                "ide-build",
                $"{modName}-{hash}") + Path.DirectorySeparatorChar;

            var sb = new StringBuilder();
            sb.AppendLine(Marker);
            sb.AppendLine("<Project>");
            sb.AppendLine("  <PropertyGroup>");
            sb.AppendLine($"    <IdeBuildRoot>{EscapeXml(ideBuildRoot)}</IdeBuildRoot>");
            sb.AppendLine("    <BaseIntermediateOutputPath>$(IdeBuildRoot)obj\\</BaseIntermediateOutputPath>");
            sb.AppendLine("    <MSBuildProjectExtensionsPath>$(BaseIntermediateOutputPath)</MSBuildProjectExtensionsPath>");
            sb.AppendLine("    <BaseOutputPath>$(IdeBuildRoot)bin\\</BaseOutputPath>");
            sb.AppendLine("  </PropertyGroup>");
            sb.AppendLine("  <Import Project=\"Sdk.props\" Sdk=\"Microsoft.NET.Sdk\" />");
            sb.AppendLine("  <PropertyGroup>");
            sb.AppendLine($"    <TargetFramework>{EscapeXml(tfm)}</TargetFramework>");
            sb.AppendLine("    <DebugType>portable</DebugType>");
            sb.AppendLine("    <DebugSymbols>true</DebugSymbols>");
            sb.AppendLine("    <LangVersion>latest</LangVersion>");
            sb.AppendLine("    <ImplicitUsings>disable</ImplicitUsings>");
            sb.AppendLine("    <Nullable>disable</Nullable>");
            sb.AppendLine("    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>");
            sb.AppendLine($"    <AssemblyName>{EscapeXml(modName)}</AssemblyName>");
            sb.AppendLine("    <EnableDefaultCompileItems>true</EnableDefaultCompileItems>");
            sb.AppendLine("    <DefaultItemExcludes>$(DefaultItemExcludes);bin\\**;obj\\**;assets\\**;.git\\**;.vs\\**;.vscode\\**;.idea\\**</DefaultItemExcludes>");
            sb.AppendLine("    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>");
            sb.AppendLine("    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>");
            sb.AppendLine("    <IsPackable>false</IsPackable>");
            sb.AppendLine("  </PropertyGroup>");
            sb.AppendLine("  <ItemGroup>");
            foreach (var dll in refs)
            {
                var include = Path.GetFileNameWithoutExtension(dll);
                sb.AppendLine($"    <Reference Include=\"{EscapeXml(include)}\">");
                sb.AppendLine($"      <HintPath>{EscapeXml(dll)}</HintPath>");
                sb.AppendLine("      <Private>false</Private>");
                sb.AppendLine("    </Reference>");
            }
            sb.AppendLine("  </ItemGroup>");
            sb.AppendLine("  <Import Project=\"Sdk.targets\" Sdk=\"Microsoft.NET.Sdk\" />");
            sb.AppendLine("</Project>");

            var content = sb.ToString();
            if (File.Exists(csprojPath) && string.Equals(File.ReadAllText(csprojPath, Encoding.UTF8), content, StringComparison.Ordinal))
                return new Result(true, false, null, csprojPath, tfm, refs.Count);

            var tmp = csprojPath + ".tmp";
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, csprojPath, overwrite: true);
            return new Result(true, true, null, csprojPath, tfm, refs.Count);
        }

        static bool IsCodeModType(string modInfoPath)
        {
            if (!File.Exists(modInfoPath)) return false;
            try
            {
                var docOpts = new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                };
                var json = JsonNode.Parse(File.ReadAllText(modInfoPath, Encoding.UTF8), documentOptions: docOpts) as JsonObject;
                if (json == null) return false;
                foreach (var kv in json)
                    if (string.Equals(kv.Key, "type", StringComparison.OrdinalIgnoreCase))
                        return string.Equals(kv.Value?.GetValue<string>(), "code", StringComparison.OrdinalIgnoreCase);
            }
            catch { }
            return false;
        }

        static string ReadTargetFramework(string gameDir)
        {
            var rtPath = Path.Combine(gameDir, "Vintagestory.runtimeconfig.json");
            if (File.Exists(rtPath))
            {
                try
                {
                    var node = JsonNode.Parse(File.ReadAllText(rtPath, Encoding.UTF8));
                    var tfm = node?["runtimeOptions"]?["tfm"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(tfm)) return tfm.Trim();
                }
                catch { }
            }
            return "net10.0";
        }

        static List<string> CollectManagedReferences(string gameDir, IEnumerable<string> extraReferences = null)
        {
            var candidates = new List<string>
            {
                Path.Combine(gameDir, "VintagestoryAPI.dll"),
                Path.Combine(gameDir, "VintagestoryLib.dll"),
                Path.Combine(gameDir, "Mods", "VSEssentials.dll"),
                Path.Combine(gameDir, "Mods", "VSSurvivalMod.dll"),
                Path.Combine(gameDir, "Mods", "VSCreativeMod.dll"),
            };
            var libDir = Path.Combine(gameDir, "Lib");
            if (Directory.Exists(libDir))
                candidates.AddRange(Directory.GetFiles(libDir, "*.dll").OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
            if (extraReferences != null)
                candidates.AddRange(extraReferences.Where(p => !string.IsNullOrWhiteSpace(p)).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var refs = new List<string>();
            foreach (var p in candidates)
            {
                if (!File.Exists(p) || !seen.Add(Path.GetFileNameWithoutExtension(p)) || !IsManagedAssembly(p))
                    continue;
                refs.Add(Path.GetFullPath(p));
            }
            return refs;
        }

        static bool IsManagedAssembly(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                using var pe = new PEReader(fs);
                return pe.HasMetadata;
            }
            catch { return false; }
        }

        static bool IsIgnoredDir(string rootDir, string fullPath)
        {
            var rel = Path.GetRelativePath(rootDir, fullPath).Replace('\\', '/');
            return rel.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Any(seg => seg.Equals("bin", StringComparison.OrdinalIgnoreCase)
                         || seg.Equals("obj", StringComparison.OrdinalIgnoreCase)
                         || seg.Equals(".git", StringComparison.OrdinalIgnoreCase)
                         || seg.Equals(".vs", StringComparison.OrdinalIgnoreCase)
                         || seg.Equals(".vscode", StringComparison.OrdinalIgnoreCase)
                         || seg.Equals(".idea", StringComparison.OrdinalIgnoreCase));
        }

        static string EscapeXml(string s) => SecurityElement.Escape(s) ?? "";
    }
}
