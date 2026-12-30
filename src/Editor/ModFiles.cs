using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using VsLive.Checks;

namespace VsLive.Editor
{
    /// <summary>The open mod: opens one, makes a new one, and shows its files as a tree.</summary>
    internal sealed class ModFiles(MainWindow main)
    {
        bool suppressFileSelection;

        internal void RefreshFileTreePreservingSelection()
        {
            var prev = main.Inspector.currentAsset?.Path;
            suppressFileSelection = true;
            try
            {
                LoadFileTree();
            }
            finally
            {
                suppressFileSelection = false;
            }
            if (prev != null && Directory.Exists(main.paths.ModDir))
            {
                var full = Path.Combine(main.paths.ModDir, prev.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(full)) main.Inspector.ClearAssetInspector(clearHistory: false);   // deleted or renamed; what was done to the others can still be undone
            }
        }

        internal void FileTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (suppressFileSelection) return;
            if (main.FileTree.SelectedItem is TreeViewItem { Tag: string path } &&
                File.Exists(path) &&
                AssetModel.IsSupportedAssetPath(path))
            {
                try
                {
                    var rel = AssetModel.ForwardRel(main.paths.ModDir, path);
                    main.Inspector.LoadAssetIntoInspector(rel, focusTab: true);
                }
                catch (Exception ex)
                {
                    main.Inspector.ClearAssetInspector(clearHistory: false);
                    main.Inspector.ShowInspectorError(ex.Message);
                }
            }
        }

        internal void NewMod_Click(object sender, RoutedEventArgs e)
        {
            var defaultParent = QuickCreate.ParentForNewMod(main.paths.ModDir);
            var dlg = QuickCreateDialog.ForNewMod(defaultParent);
            dlg.Owner = main;
            if (dlg.ShowDialog() != true || dlg.CreatedMod == null) return;

            var created = dlg.CreatedMod;
            if (main.Code.prefs?.AutoGenerateProjectFile == true)
                ModProjectGenerator.EnsureProjectFile(created.ModDir, main.paths.GameDir);
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Created mod {created.Name}", "Good", $"{created.ModId} {created.Version} ({created.ModDir})");
            main.SetStatus($"Created mod {created.Name}", "Good");
            if (dlg.OpenCreatedMod)
                _ = OpenCreatedModSafeAsync(created.ModDir);
        }

        async Task OpenCreatedModSafeAsync(string modDir)
        {
            try
            {
                await OpenModAsync(modDir);
                if (!string.IsNullOrWhiteSpace(main.paths.ModDir)
                    && string.Equals(Path.GetFullPath(main.paths.ModDir), Path.GetFullPath(modDir), StringComparison.OrdinalIgnoreCase)
                    && File.Exists(Path.Combine(modDir, "modinfo.json")))
                    main.Inspector.LoadAssetIntoInspector("modinfo.json", focusTab: true);
            }
            catch (Exception ex)
            {
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Failed to open created mod", "Bad", ex.Message);
                main.SetStatus("Failed to open created mod", "Bad");
                main.Inspector.ShowInspectorError(ex.Message);
            }
        }

        // ---------------------------------------------------------------- EditorApi authoring handlers

        public async Task<object> CreateMod(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string folder = obj["folder"]?.GetValue<string>();
            string modId = obj["mod_id"]?.GetValue<string>() ?? obj["modId"]?.GetValue<string>();
            string name = obj["name"]?.GetValue<string>();
            string version = obj["version"]?.GetValue<string>() ?? "0.0.1";
            string type = obj["type"]?.GetValue<string>() ?? "code";
            string side = obj["side"]?.GetValue<string>() ?? "Universal";
            string desc = obj["description"]?.GetValue<string>() ?? "";
            string parentDir = obj["parent_dir"]?.GetValue<string>() ?? obj["parentDir"]?.GetValue<string>();
            parentDir = string.IsNullOrWhiteSpace(parentDir) ? QuickCreate.ParentForNewMod(main.paths.ModDir)
                : Path.IsPathFullyQualified(parentDir) ? Path.GetFullPath(parentDir)
                : Path.GetFullPath(Path.Combine(QuickCreate.ParentForNewMod(main.paths.ModDir), parentDir));
            bool openAfter = obj["open"]?.GetValue<bool>() ?? true;

            var created = QuickCreate.CreateMod(parentDir, folder, modId, name, version, type, side, desc);
            if (main.Code.prefs?.AutoGenerateProjectFile == true)
                ModProjectGenerator.EnsureProjectFile(created.ModDir, main.paths.GameDir);
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Created mod {created.Name}", "Good", $"{created.ModId} {created.Version}");
            object openResult = null;
            if (openAfter)
            {
                openResult = await OpenModAsync(created.ModDir);
                if (!string.IsNullOrWhiteSpace(main.paths.ModDir)
                    && string.Equals(Path.GetFullPath(main.paths.ModDir), Path.GetFullPath(created.ModDir), StringComparison.OrdinalIgnoreCase))
                    main.Inspector.LoadAssetIntoInspector("modinfo.json", focusTab: true);
            }
            return new
            {
                ok = true,
                mod = created.ModDir,
                modId = created.ModId,
                name = created.Name,
                version = created.Version,
                type = created.Type,
                side = created.Side,
                open = openResult
            };
        }

        void OnActiveModChanged(bool clearCompile = true)
        {
            if (clearCompile) main.Problems.compileProblems.Clear();
            main.Code.EnsureActiveCodeProject(silent: true);
            main.Problems.RefreshDoctorProblems();
            main.Release.RefreshShipTab();
        }
        internal readonly Dictionary<string, string> openModDirs = new(StringComparer.OrdinalIgnoreCase);

        public Task<object> OpenMod(string folder) => OpenModAsync(folder);

        // ---------------------------------------------------------------- open a mod

        internal void OpenMod_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Open a mod: pick the folder that holds its modinfo.json",
                InitialDirectory = Path.GetDirectoryName(main.paths.ModDir),
            };
            if (dialog.ShowDialog(main) == true) _ = OpenModAsync(dialog.FolderName);
        }

        /// <summary>
        /// Opens the selected source alongside the mods already in the current world.
        /// </summary>
        async Task<object> OpenModAsync(string folder)
        {
            if (main.Edits.recoveryBlocked != null) return new { opened = false, reason = main.Edits.recoveryBlocked };
            if (!main.PlayButton.IsEnabled && main.Game.session == null) return new { opened = false, reason = "Play is starting" };
            if (string.IsNullOrWhiteSpace(folder)) return new { opened = false, reason = "no folder given" };
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (File.Exists(folder) && Path.GetFileName(folder).Equals("modinfo.json", StringComparison.OrdinalIgnoreCase)) folder = Path.GetDirectoryName(folder);
            if (!File.Exists(Path.Combine(folder, "modinfo.json")))
            {
                main.SetStatus("Not a mod folder (no modinfo.json): " + folder, "Bad");
                return new { opened = false, reason = "no modinfo.json in " + folder };
            }
            if (main.Game.session != null && !main.Game.session.HasExited) return await OpenInRunningEngine(folder);
            main.Game.ClearEntryError();
            openModDirs.Clear();
            openModDirs[Path.GetFileName(folder)] = folder;
            main.paths.ModDir = folder;
            main.paths.ModName = Path.GetFileName(folder);
            main.ModTitle.Text = "MOD · " + main.paths.ModName.ToUpperInvariant();
            main.WorldBox.Text = ModWorlds.For(main.paths.ModName);
            LoadFileTree();
            main.Inspector.ClearAssetInspector();
            OnActiveModChanged();
            main.SetStatus($"Opened {main.paths.ModName}. Press Play.", "Dim");
            return new { opened = true, mod = folder, note = "press Play" };
        }

        // The engine stays up: in a world, the live core compiles the mod and it joins that world, which records it
        //; with no world open, the engine enters the mod's own world. The viewport keeps its window.
        async Task<object> OpenInRunningEngine(string folder)
        {
            var name = Path.GetFileName(folder);
            var found = VsLive.Checks.ModDoctor.Check(folder);
            foreach (var f in found)
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Check {f.Rule}: {f.File}", f.Severity == VsLive.Checks.Severity.Error ? "Bad" : "Dim", f.Advice);
            var errors = found.Where(f => f.Severity == VsLive.Checks.Severity.Error).Select(f => f.ToString()).ToList();
            if (errors.Count > 0)
            {
                main.SetStatus($"{name} has {errors.Count} problem(s) the game would trip on; see the Live edits panel. The open mod stays open.", "Bad");
                return new { opened = false, refused = errors };
            }
            var body = new System.Net.Http.StringContent(System.Text.Json.JsonSerializer.Serialize(new { mod = folder }), System.Text.Encoding.UTF8, "application/json");
            string reply;
            try
            {
                var response = await GameClient.patient.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/mod/open", body);
                reply = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                {
                    try { reply = (string)System.Text.Json.Nodes.JsonNode.Parse(reply)?["error"] ?? reply; }
                    catch (System.Text.Json.JsonException) { }
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Could not open {name}", "Bad", reply);
                    main.SetStatus("Mod refused. See Live edits.", "Bad");
                    return new { opened = false, reason = reply };
                }
            }
            catch (Exception ex)
            {
                main.SetStatus($"The engine did not answer: {ex.Message}", "Bad");
                return new { opened = false, reason = ex.Message };
            }
            var engine = System.Text.Json.JsonDocument.Parse(reply).RootElement;
            var world = engine.TryGetProperty("world", out var w) ? w.GetString() : ModWorlds.For(name);
            bool joined = engine.TryGetProperty("joined", out var j) && j.GetBoolean();
            main.paths.ModDir = folder;
            main.paths.ModName = name;
            openModDirs[name] = folder;
            main.Problems.lastCheck = found;
            main.ModTitle.Text = "MOD · " + name.ToUpperInvariant();
            main.WorldBox.Text = world;
            LoadFileTree();
            main.Inspector.ClearAssetInspector();
            OnActiveModChanged();
            if (joined)
            {
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Opened {name} into {world}", "Good", "The mods already in this world stay open and live. Nothing was relaunched and the world was not left.");
                main.SetStatus($"{name} is in {world}", "Good");
                main.Edits.nextCompilePoll = 0;
                _ = main.Edits.PollCompile();
            }
            else
            {
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Opened {name}", "Good", $"In the running engine, world {world}. Nothing was relaunched.");
                main.SetStatus($"Opening {name} in the running engine (world {world})…", "Dim");
            }
            return new { opened = true, mod = folder, world, joined, engineRelaunched = false, engine };
        }

        // ---------------------------------------------------------------- mod files

        internal void RefreshFiles_Click(object sender, RoutedEventArgs e) => LoadFileTree();

        internal void LoadFileTree()
        {
            main.FileTree.Items.Clear();
            if (!Directory.Exists(main.paths.ModDir))
            {
                main.FileTree.Items.Add(new TreeViewItem { Header = "Mod folder not found" });
                main.Browser.RefreshContentBrowser();
                return;
            }
            foreach (var item in FolderItems(main.paths.ModDir)) main.FileTree.Items.Add(item);
            main.Browser.RefreshContentBrowser();
        }

        static IEnumerable<TreeViewItem> FolderItems(string dir)
        {
            foreach (var sub in Directory.GetDirectories(dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(sub);
                if (name is "bin" or "obj" || name.StartsWith('.')) continue;
                var node = new TreeViewItem { Header = "▸ " + name, IsExpanded = true, Tag = sub };
                foreach (var child in FolderItems(sub)) node.Items.Add(child);
                yield return node;
            }
            foreach (var file in Directory.GetFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                yield return new TreeViewItem { Header = Path.GetFileName(file), Tag = file };
        }

        internal void FileTree_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (main.FileTree.SelectedItem is TreeViewItem { Tag: string path } && File.Exists(path)) main.Code.SafeOpenInCodeFromUi(path);
        }
    }
}
