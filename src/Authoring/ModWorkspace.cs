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
    internal sealed record WorkspaceSyncResult(
        string LaunchPath,
        string TasksPath,
        string SettingsPath,
        string[] SearchPaths,
        string[] Problems);

    internal static class ModWorkspaceGenerator
    {
        internal const string ManagedAttach = "Attach to ModWerks";
        const string ManagedTaskPrefix = "ModWerks:";
        // The program's name until 29 December 2026. What it wrote into a mod's folder then is taken over, not doubled.
        const string FormerName = "Vintage Story Editor";

        public static WorkspaceSyncResult EnsureWorkspaceFiles(
            string modDir,
            string gameDir,
            int apiPort,
            int? enginePid,
            IEnumerable<string> symbolSearchPaths,
            bool freeDebugger = false)
        {
            if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
                throw new InvalidOperationException("Open a valid mod folder before syncing VS Code workspace files.");

            var modRoot = Path.GetFullPath(modDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var modName = Path.GetFileName(modRoot);
            var vscodeDir = Path.Combine(modRoot, ".vscode");
            Directory.CreateDirectory(vscodeDir);

            var existingSearchPaths = symbolSearchPaths == null
                ? Array.Empty<string>()
                : symbolSearchPaths
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(Path.GetFullPath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

            var problems = new List<string>();
            var (launchPath, resolvedSearchPaths) = SyncLaunchJson(vscodeDir, enginePid, symbolSearchPaths == null ? null : existingSearchPaths, freeDebugger, problems);
            var tasksPath = SyncTasksJson(vscodeDir, modName, problems);
            var settingsPath = SyncSettingsJson(vscodeDir, problems);

            return new WorkspaceSyncResult(launchPath, tasksPath, settingsPath, resolvedSearchPaths, problems.ToArray());
        }

        internal static bool HasAttachSettings(string modDir)
        {
            var path = Path.Combine(modDir, ".vscode", "launch.json");
            if (!File.Exists(path)) return false;
            var text = File.ReadAllText(path);
            return text.Contains($"\"{ManagedAttach}\"", StringComparison.Ordinal) || text.Contains($"\"Attach to {FormerName}\"", StringComparison.Ordinal);
        }

        /// <summary>
        /// Changes a settings file of the user's. Only what the editor owns in it is written: comments and all the rest stay.
        /// A file that cannot be read, such as one with a comma missing, is left alone and named.
        /// </summary>
        static void Edit(string path, List<string> problems, Func<JObject, string, string> change)
        {
            var text = File.Exists(path) ? CommentPreservingJson.StripUtf8Bom(File.ReadAllText(path, Encoding.UTF8)) : "";
            var before = text;
            if (string.IsNullOrWhiteSpace(text)) text = "{\n}\n";
            try
            {
                var root = JToken.Parse(text, AssetModel.RelaxedJson) as JObject ?? throw new JsonException("It holds no settings.");
                text = change(root, text);
            }
            catch (Exception e) when (e is JsonException or InvalidDataException)
            {
                problems.Add($".vscode/{Path.GetFileName(path)} was left as it is, because it cannot be read: {e.Message}");
                return;
            }
            if (text != before) AssetUndoHistory.WriteAtomic(path, new UTF8Encoding(false).GetBytes(text));
        }

        static bool IsNamed(JToken entry, string key, string name) => entry is JObject o && (string)o[key] is { } its
            && (its == name || its == name.Replace("ModWerks", FormerName, StringComparison.Ordinal));

        /// <summary>Puts one entry of the editor's into a list, in the place of the one with the same name.</summary>
        static string Put(string text, string list, string name, JObject entry)
        {
            var entries = (JToken.Parse(text, AssetModel.RelaxedJson)[list]);
            if (entries is not (null or JArray)) throw new JsonException($"'{list}' is not a list.");
            if (entries is not JArray { Count: > 0 } there) return CommentPreservingJson.ApplyDirectKey(text, list, new JArray(entry));
            int at = there.ToList().FindIndex(e => IsNamed(e, name, (string)entry[name]));
            return CommentPreservingJson.ApplyUpdates(text, new[] { new KeyValuePair<string, JToken>($"{list}.{(at < 0 ? there.Count : at)}", entry) });
        }

        static (string Path, string[] SearchPaths) SyncLaunchJson(string vscodeDir, int? enginePid, string[] searchPaths, bool freeDebugger, List<string> problems)
        {
            var path = Path.Combine(vscodeDir, "launch.json");
            var effectivePaths = searchPaths ?? Array.Empty<string>();
            Edit(path, problems, (root, text) =>
            {
                if (root["version"] == null) text = CommentPreservingJson.ApplyDirectKey(text, "version", "0.2.0");
                var ours = (root["configurations"] as JArray)?.OfType<JObject>().FirstOrDefault(c => IsNamed(c, "name", ManagedAttach));
                if (searchPaths == null)
                    effectivePaths = (ours?["symbolOptions"]?["searchPaths"] as JArray)?.Select(t => (string)t).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray() ?? effectivePaths;

                // Windsurf, Cursor and Antigravity: netcoredbg reads the symbols beside the mod's own build, and knows none of the rest.
                var attach = new JObject { ["name"] = ManagedAttach, ["type"] = freeDebugger ? ForkDebugger.Type : "coreclr", ["request"] = "attach" };
                attach["processId"] = freeDebugger ? enginePid ?? 0 : enginePid.HasValue ? enginePid.Value.ToString() : "${command:pickProcess}";
                attach["justMyCode"] = false;
                if (!freeDebugger) attach["requireExactSource"] = false;
                attach["symbolOptions"] = new JObject { ["searchPaths"] = new JArray(effectivePaths.Cast<object>().ToArray()) };
                if (!freeDebugger)
                {
                    attach["symbolOptions"]!["searchMicrosoftSymbolServer"] = false;
                    attach["sourceFileMap"] = new JObject();
                }
                return Put(text, "configurations", "name", attach);
            });
            return (path, effectivePaths);
        }

        static string SyncTasksJson(string vscodeDir, string modName, List<string> problems)
        {
            var path = Path.Combine(vscodeDir, "tasks.json");
            Edit(path, problems, (root, text) =>
            {
                if (root["version"] == null) text = CommentPreservingJson.ApplyDirectKey(text, "version", "2.0.0");
                text = Put(text, "tasks", "label", new JObject
                {
                    ["label"] = $"{ManagedTaskPrefix} Build IntelliSense Project",
                    ["type"] = "shell",
                    ["command"] = "dotnet",
                    ["args"] = new JArray("build", $"${{workspaceFolder}}/{modName}.csproj"),
                    ["group"] = "build",
                    ["problemMatcher"] = "$msCompile"
                });
                // "Live Compile" is no longer written: the editor answers only programs that know its secret, and saving a
                // file, or Compile in the editor, does the same.
                return text;
            });
            return path;
        }

        static string SyncSettingsJson(string vscodeDir, List<string> problems)
        {
            var path = Path.Combine(vscodeDir, "settings.json");
            Edit(path, problems, (root, text) =>
            {
                // This names a solution. A project in it makes the C# extension give up on the folder, without completion and
                // without a message. The editor wrote one here until 25 December 2026. With nothing here, the project is found.
                // A project is never right there, so one named before the mod's folder was renamed goes too. A solution stays.
                if (root["dotnet.defaultSolution"] is JValue { Value: string named } && named.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    text = CommentPreservingJson.ApplyDirectKey(text, "dotnet.defaultSolution", CommentPreservingJson.RemovePropertySentinel);
                foreach (var key in new[] { "files.exclude", "search.exclude" })
                {
                    var hidden = root[key] as JObject ?? new JObject();
                    hidden["**/bin"] = true;
                    hidden["**/obj"] = true;
                    text = CommentPreservingJson.ApplyDirectKey(text, key, hidden);
                }
                return text;
            });
            return path;
        }
    }
}
