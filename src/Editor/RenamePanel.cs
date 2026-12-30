using System.Text.Json.Nodes;
using System.Windows;
using VsLive.Authoring;
using VsLive.Checks;

namespace VsLive.Editor
{
    /// <summary>What uses an asset of the active mod, and its rename, for the window, the buttons and the agents (RENAME-1).</summary>
    internal sealed class RenamePanel(MainWindow main)
    {
        const int Most = 300;

        IEnumerable<string> OtherMods => main.Files.openModDirs.Values;

        internal AssetUses Find(string path) => new UseFinder(main.paths.ModDir, Asked(path), main.paths.GameDir).Find(OtherMods);

        internal RenamePlan Plan(string path, string name) => AssetRename.Plan(main.paths.ModDir, Asked(path), name, main.paths.GameDir, main.paths.DataPath, OtherMods);

        /// <summary>What can be wrong with a mod's files or a name. The user is told, and nothing else happens.</summary>
        internal static bool Expected(Exception e) =>
            e is ArgumentException or InvalidOperationException or System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException;

        string Asked(string path) => !string.IsNullOrWhiteSpace(path) ? path : main.Inspector.currentAsset?.Path
            ?? throw new ArgumentException("Name an asset by its path, or inspect one first.");

        internal void Do(RenamePlan plan)
        {
            if (main.Inspector.HasUnsavedText) throw new InvalidOperationException("The Inspector has changes that are not saved. Save them or take them back first.");
            AssetRename.Apply(plan, main.Inspector.assetHistory, main.paths.DataPath);
            main.Inspector.InvalidateAssetCodeCache();
            main.Files.RefreshFileTreePreservingSelection();
            main.Problems.RefreshDoctorProblems();
            main.Browser.RefreshContentBrowser();
            main.Inspector.LoadAssetIntoInspector(plan.NewPath, focusTab: true);
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"{plan.Code} is now {plan.NewCode}", "Good", $"{plan.Changes.Count} places in {plan.Files.Count} files. Undo in the Inspector takes all of it back.");
            main.SetStatus($"{plan.Code} is now {plan.NewCode}", "Good");
        }

        internal void Open(string path)
        {
            try { new RenameDialog(main, path).ShowDialog(); }
            catch (Exception e) when (Expected(e)) { main.SetStatus(e.Message, "Bad"); }
        }

        object Use(AssetUse u) => new
        {
            mod = u.Elsewhere, path = u.Path, line = u.Line, text = u.Text, setting = u.Setting, certain = u.Certain, note = u.Why,
        };

        internal object Uses(string path)
        {
            var found = Find(path);
            return new
            {
                ok = true, path = found.Path, kind = found.Kind, code = found.Code, variants = found.Codes.Length > 1 ? found.Codes.Where(c => c != found.Code).Take(50).ToArray() : null,
                certain = found.Uses.Count(u => u.Certain), look = found.Uses.Count(u => !u.Certain),
                uses = found.Uses.Take(Most).Select(Use).ToArray(), more = Math.Max(0, found.Uses.Count - Most), unread = found.Unread,
            };
        }

        internal object Rename(JsonNode body)
        {
            var name = (body?["new_code"] as JsonValue)?.TryGetValue(out string s) == true ? s : throw new ArgumentException("new_code is required.");
            bool tryOut = body["dry_run"] is JsonValue v && (v.TryGetValue(out bool b) ? b : throw new ArgumentException("dry_run must be true or false."));
            var plan = Plan((body["path"] as JsonValue)?.TryGetValue(out string p) == true ? p : null, name);
            if (!tryOut) Do(plan);
            return new
            {
                ok = true, renamed = !tryOut, path = plan.Path, new_path = plan.NewPath, kind = plan.Kind, code = plan.Code, new_code = plan.NewCode,
                changed = plan.Changes.Count, files = plan.Files.Count,
                changes = plan.Changes.Take(Most).Select(c => new { path = c.Path, line = c.Line, setting = c.Setting, before = c.Before, after = c.After }).ToArray(),
                look_yourself = plan.Look.Take(Most).Select(Use).ToArray(),
                old_worlds = plan.RemapLines.Length == 0 ? null : new { file = plan.RemapFile, set = plan.RemapKey, lines = plan.RemapLines.Take(50).ToArray(), count = plan.RemapLines.Length },
                findings = tryOut ? null : ModDoctor.Check(main.paths.ModDir).Select(f => f.ToString()).ToArray(),
            };
        }
    }
}
