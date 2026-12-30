using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace VsLive.Editor
{
    /// <summary>Packaging and publishing the mod.</summary>
    internal sealed class ReleasePanel(MainWindow main)
    {
        internal sealed record ShipPackageListItem(string Label, string Archive, string FileName);

        bool verifyingPackage;
        bool publishingRelease;
        object lastPreflight;
        object lastVerifyPackage;
        object lastReleaseBundle;

        internal void UpdateShipTabButtons()
        {
            bool hasMod = !string.IsNullOrWhiteSpace(main.paths.ModDir) && File.Exists(Path.Combine(main.paths.ModDir, "modinfo.json"));
            bool busy = packagingMod || verifyingPackage || publishingRelease || main.Edits.checkingMods || main.Game.stopping;
            bool hasSession = main.Game.session != null && !main.Game.session.HasExited && main.Edits.recoveryBlocked == null;

            foreach (var btn in new[]
            {
                main.ShipBumpPatchButton, main.ShipBumpMinorButton, main.ShipBumpMajorButton,
                main.ShipOpenManifestButton, main.ShipPreflightButton, main.ShipRefreshPackagesButton
            })
            {
                if (btn != null) btn.IsEnabled = hasMod && !busy;
            }

            if (main.ShipPackageButton != null)
                main.ShipPackageButton.IsEnabled = hasSession && main.Edits.activeMods.Length > 0 && !busy && main.Edits.compileState != "unavailable";
            if (main.ShipCompatButton != null)
                main.ShipCompatButton.IsEnabled = hasSession && main.Edits.activeMods.Length > 1 && !busy;

            bool hasSelectedPkg = main.ShipPackagesList?.SelectedItem is ShipPackageListItem ||
                                  (hasMod && ReleaseService.ListPackages(main.paths.Root, TryGetCurrentModId()).Count > 0);
            if (main.ShipVerifyStockButton != null)
                main.ShipVerifyStockButton.IsEnabled = hasSelectedPkg && !verifyingPackage && !main.Game.stopping;
            if (main.ShipBundleButton != null)
                main.ShipBundleButton.IsEnabled = hasSelectedPkg && !verifyingPackage && !publishingRelease;
            if (main.ShipGithubDryRunButton != null)
                main.ShipGithubDryRunButton.IsEnabled = hasSelectedPkg && !verifyingPackage && !publishingRelease;
            if (main.ShipModdbPrepButton != null)
                main.ShipModdbPrepButton.IsEnabled = hasSelectedPkg && !verifyingPackage && !publishingRelease;
        }

        string TryGetCurrentModId()
        {
            try { return AssetModel.ReadProjectInfo(main.paths.ModDir)?.ModId; }
            catch { return null; }
        }

        internal object ShipState()
        {
            string modId = TryGetCurrentModId();
            var pkgs = ReleaseService.ListPackages(main.paths.Root, modId);
            return new
            {
                verifying = verifyingPackage,
                publishing = publishingRelease,
                packageCount = pkgs.Count,
                latestArchive = pkgs.FirstOrDefault()?.Archive,
                lastPreflight,
                lastVerifyPackage,
                lastReleaseBundle,
            };
        }

        internal void RefreshShipTab()
        {
            if (main.ShipModSummaryText != null)
            {
                try
                {
                    var m = ReleaseService.ReadManifest(main.paths.ModDir, main.paths.GameDir, main.Files.openModDirs);
                    var iconNote = m.HasIcon ? $"{m.IconWidth}x{m.IconHeight} icon" : "no icon";
                    main.ShipModSummaryText.Text =
                        $"{m.Name} ({m.ModId} {m.Version}) · {m.Type}/{m.Side} · Game {m.GameVersion} · {m.Dependencies.Count} dep(s) · {iconNote} · Next ZIP: {m.ArchiveFileName}";
                    main.ShipModSummaryText.Foreground = main.ThemeBrush(m.Valid ? "Text" : "Bad");
                }
                catch (Exception ex)
                {
                    main.ShipModSummaryText.Text = "Manifest error: " + ex.Message;
                    main.ShipModSummaryText.Foreground = main.ThemeBrush("Bad");
                }
            }
            RefreshShipPackagesUi();
            UpdateShipTabButtons();
        }

        void RefreshShipPackagesUi()
        {
            if (main.ShipPackagesList == null) return;
            string modId = TryGetCurrentModId();
            var pkgs = ReleaseService.ListPackages(main.paths.Root, modId);
            if (pkgs.Count == 0 && !string.IsNullOrWhiteSpace(modId))
                pkgs = ReleaseService.ListPackages(main.paths.Root, null);

            var prevArchive = (main.ShipPackagesList.SelectedItem as ShipPackageListItem)?.Archive;
            var items = pkgs.Select(p =>
            {
                string verifyBadge = p.Verified
                    ? (p.VerifyPassed == true ? "Stock:PASS" : "Stock:FAIL")
                    : "Unverified";
                string bundleBadge = p.HasReleaseBundle ? " · Bundle" : "";
                return new ShipPackageListItem(
                    $"{p.FileName} · {p.Size / 1024.0:0.0} KB · {verifyBadge}{bundleBadge}",
                    p.Archive,
                    p.FileName);
            }).ToList();

            main.ShipPackagesList.ItemsSource = items;
            var selected = !string.IsNullOrEmpty(prevArchive)
                ? items.FirstOrDefault(i => string.Equals(i.Archive, prevArchive, StringComparison.OrdinalIgnoreCase))
                : items.FirstOrDefault();
            if (selected != null) main.ShipPackagesList.SelectedItem = selected;
            UpdateShipTabButtons();
        }

        string SelectedShipArchivePath() =>
            (main.ShipPackagesList?.SelectedItem as ShipPackageListItem)?.Archive;

        internal void RenderManifestPanel(InspectedAsset inspected)
        {
            if (main.InspectorToolsPanel == null || main.InspectorTools == null || inspected == null) return;
            if (inspected.Kind != "modinfo") return;

            main.InspectorToolsPanel.MaxHeight = 460;
            main.InspectorToolsPanel.Visibility = Visibility.Visible;

            var dimBrush = main.ThemeBrush("Dim");
            var textBrush = main.ThemeBrush("Text");
            var accentBrush = main.ThemeBrush("Accent");
            var goodBrush = main.ThemeBrush("Good");
            var badBrush = main.ThemeBrush("Bad");
            var cardBg = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C));
            var cardBorder = new SolidColorBrush(Color.FromRgb(0x38, 0x3C, 0x45));

            ManifestState manifest;
            try
            {
                manifest = ReleaseService.ReadManifest(main.paths.ModDir, main.paths.GameDir, main.Files.openModDirs);
            }
            catch (Exception ex)
            {
                main.InspectorTools.Children.Add(Controls.MakeLabel("modinfo.json read error: " + ex.Message, badBrush, 11));
                return;
            }

            void ApplyQuickManifest(JsonObject reqObj, string title)
            {
                try
                {
                    var (updated, _) = ReleaseService.EditManifest(main.paths.ModDir, reqObj, main.Inspector.assetHistory, main.paths.GameDir, main.Files.openModDirs);
                    RefreshShipTab();
                    main.Inspector.RefreshAfterEdit("modinfo.json", $"{title} -> {updated.Version}", updated.ArchiveFileName);
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            }

            var patchBtn = Controls.MakeButton("Patch +1", "P10InspectorPatchBtn", textBrush);
            patchBtn.Click += (_, _) => ApplyQuickManifest(new JsonObject { ["bump"] = "patch" }, "Bumped patch version");

            var minorBtn = Controls.MakeButton("Minor +1", "P10InspectorMinorBtn", textBrush);
            minorBtn.Click += (_, _) => ApplyQuickManifest(new JsonObject { ["bump"] = "minor" }, "Bumped minor version");

            var majorBtn = Controls.MakeButton("Major +1", "P10InspectorMajorBtn", textBrush);
            majorBtn.Click += (_, _) => ApplyQuickManifest(new JsonObject { ["bump"] = "major" }, "Bumped major version");

            var preflightBtn = Controls.MakeButton("Pre-Flight", "P10InspectorPreflightBtn", textBrush);
            preflightBtn.Click += async (_, _) =>
            {
                try
                {
                    await ExecutePreflightToUiAsync();
                    if (main.ShipTab != null) main.ShipTab.IsSelected = true;
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            main.InspectorTools.Children.Add(Controls.MakeHeaderBlock(
                $"Release Manifest · {manifest.ModId} {manifest.Version} ({manifest.ArchiveFileName})",
                accentBrush, patchBtn, minorBtn, majorBtn, preflightBtn));

            var iconText = manifest.HasIcon
                ? $"Icon: modicon.png ({manifest.IconWidth}×{manifest.IconHeight} px, {manifest.IconBytes} B) · Detected game: {manifest.GameVersion}"
                : $"Icon: no modicon.png · Detected game: {manifest.GameVersion}";
            var summaryCard = new StackPanel();
            summaryCard.Children.Add(Controls.MakeLabel(iconText, manifest.IconStatus == "invalid" ? badBrush : dimBrush, 11));
            if (manifest.Errors.Length > 0)
                summaryCard.Children.Add(Controls.MakeLabel(string.Join("\n", manifest.Errors), badBrush, 11, margin: new Thickness(0, 4, 0, 0)));
            main.InspectorTools.Children.Add(Controls.MakeCard(summaryCard, cardBg, cardBorder));

            if (manifest.DependencyChecks.Length > 0)
            {
                var depsPanel = new StackPanel();
                depsPanel.Children.Add(Controls.MakeLabel($"Dependencies ({manifest.DependencyChecks.Length})", accentBrush, 11, FontWeights.SemiBold, new Thickness(0, 0, 0, 4)));
                foreach (var dc in manifest.DependencyChecks)
                {
                    var row = new DockPanel { Margin = new Thickness(0, 1, 0, 2) };
                    var remBtn = Controls.MakeButton("×", $"P10DepRemove_{dc.ModId}", textBrush, margin: new Thickness(6, 0, 0, 0));
                    DockPanel.SetDock(remBtn, Dock.Right);
                    string idCopy = dc.ModId;
                    remBtn.Click += (_, _) => ApplyQuickManifest(
                        new JsonObject { ["action"] = "remove_dependency", ["dependency_modid"] = idCopy },
                        $"Removed dependency {idCopy}");
                    row.Children.Add(remBtn);

                    var statusBrush = dc.Status == "ok" ? goodBrush : badBrush;
                    row.Children.Add(Controls.MakeLabel(
                        $"{dc.ModId}: {(string.IsNullOrEmpty(dc.RequiredVersion) ? "*" : dc.RequiredVersion)}  [{dc.Status.ToUpperInvariant()} — {dc.Detail}]",
                        statusBrush, 11));
                    depsPanel.Children.Add(row);
                }
                main.InspectorTools.Children.Add(Controls.MakeCard(depsPanel, cardBg, cardBorder));
            }

            var depIdBox = Controls.MakeTextBox("P10DepIdBox", "game", "Dependency modid (e.g. game, survival, mylib)", 100);
            var depVerBox = Controls.MakeTextBox("P10DepVerBox", manifest.GameVersion, "Required SemVer or *", 85);
            var depAddBtn = Controls.MakeButton("Set Dep", "P10DepAddBtn", textBrush, margin: new Thickness(0, 12, 0, 2));
            depAddBtn.Click += (_, _) =>
            {
                ApplyQuickManifest(new JsonObject
                {
                    ["action"] = "set_dependency",
                    ["dependency_modid"] = depIdBox.Text?.Trim(),
                    ["dependency_version"] = depVerBox.Text?.Trim()
                }, $"Set dependency {depIdBox.Text?.Trim()}");
            };

            var addRow = new WrapPanel { Orientation = Orientation.Horizontal };
            addRow.Children.Add(Controls.MakeLabeledField("Dependency ID", depIdBox, dimBrush));
            addRow.Children.Add(Controls.MakeLabeledField("Version", depVerBox, dimBrush));
            addRow.Children.Add(depAddBtn);
            main.InspectorTools.Children.Add(Controls.MakeCard(addRow, cardBg, cardBorder));
        }

        async Task<(string[] Code, string[] Content)> FetchPendingEditsForCurrentModAsync()
        {
            if (!main.GameApi.IsGameRunning())
                return (Array.Empty<string>(), Array.Empty<string>());
            try
            {
                var live = await main.GameApi.CallGameApiAsync(HttpMethod.Get, "live");
                if (live?["mods"] is JsonArray arr)
                {
                    var match = arr.OfType<JsonObject>().FirstOrDefault(m =>
                        string.Equals((string)m["mod"], main.paths.ModName, StringComparison.OrdinalIgnoreCase));
                    if (match?["pending"] is JsonObject p)
                    {
                        var code = (p["code"] as JsonArray)?.Select(x => (string)x).Where(s => !string.IsNullOrEmpty(s)).ToArray() ?? Array.Empty<string>();
                        var content = (p["content"] as JsonArray)?.Select(x => (string)x).Where(s => !string.IsNullOrEmpty(s)).ToArray() ?? Array.Empty<string>();
                        return (code, content);
                    }
                }
            }
            catch { }
            return (Array.Empty<string>(), Array.Empty<string>());
        }

        async Task<object> ExecutePreflightToUiAsync(string requestedMod = null)
        {
            main.Inspector.RequireOpenMod();
            string targetDir = main.paths.ModDir;
            string targetName = main.paths.ModName;
            if (!string.IsNullOrWhiteSpace(requestedMod))
            {
                if (main.Files.openModDirs.TryGetValue(requestedMod.Trim(), out var mapped) && Directory.Exists(mapped))
                {
                    targetDir = mapped;
                    targetName = requestedMod.Trim();
                }
                else if (Directory.Exists(requestedMod.Trim()) && File.Exists(Path.Combine(requestedMod.Trim(), "modinfo.json")))
                {
                    targetDir = Path.GetFullPath(requestedMod.Trim());
                    targetName = Path.GetFileName(targetDir);
                }
                else
                {
                    throw new DirectoryNotFoundException($"Mod '{requestedMod}' is not open or cannot be resolved.");
                }
            }

            var (pendCode, pendContent) = await FetchPendingEditsForCurrentModAsync();
            var res = ReleaseService.RunPreflight(targetDir, targetName, main.paths.GameDir, main.Files.openModDirs, pendCode, pendContent);
            lastPreflight = res;

            var node = System.Text.Json.JsonSerializer.SerializeToNode(res) as JsonObject;
            bool ready = node?["ready"]?.GetValue<bool>() ?? false;
            var checks = (node?["checks"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
            var lines = checks.Select(c =>
            {
                var st = ((string)c["status"] ?? "").ToUpperInvariant();
                var lbl = (string)c["label"] ?? "";
                var det = (string)c["detail"] ?? "";
                return $"[{st}] {lbl}: {det}";
            });
            if (main.ShipChecksSummaryText != null)
            {
                main.ShipChecksSummaryText.Text = string.Join("\n", lines);
                main.ShipChecksSummaryText.Foreground = main.ThemeBrush(ready ? "Good" : "Bad");
            }
            RefreshShipTab();
            return res;
        }

        internal async void ShipBump_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.Tag is not string bumpMode) return;
            try
            {
                ((EditorApi.IHost)main).EditManifest(new JsonObject { ["bump"] = bumpMode, ["select_in_inspector"] = false });
                await ExecutePreflightToUiAsync();
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal void ShipOpenManifest_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                main.Inspector.LoadAssetIntoInspector("modinfo.json", focusTab: true);
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal async void ShipPreflight_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await ExecutePreflightToUiAsync();
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Pre-flight checked · {main.paths.ModName}", "Good", null);
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal async void ShipPackage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await PackageModAsync(main.paths.ModName);
                RefreshShipTab();
                if (main.ShipOutputText != null)
                {
                    var node = System.Text.Json.JsonSerializer.SerializeToNode(lastPackage) as JsonObject;
                    if (node?["ok"]?.GetValue<bool>() == true)
                    {
                        main.ShipOutputText.Text = $"Packaged {node["fileName"]} ({node["size"]} B)\nSHA-256: {node["sha256"]}";
                        main.ShipOutputText.Foreground = main.ThemeBrush("Good");
                    }
                    else
                    {
                        main.ShipOutputText.Text = $"Package failed: {node?["error"]}";
                        main.ShipOutputText.Foreground = main.ThemeBrush("Bad");
                    }
                }
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal async void ShipVerifyStock_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var archive = SelectedShipArchivePath();
                var res = await ((EditorApi.IHost)main).VerifyPackage(new JsonObject { ["archive"] = archive });
                var node = System.Text.Json.JsonSerializer.SerializeToNode(res) as JsonObject;
                bool passed = node?["passed"]?.GetValue<bool>() == true;
                if (main.ShipOutputText != null)
                {
                    main.ShipOutputText.Text = passed
                        ? $"Stock Server PASSED: {node["fileName"]} · exit 0 · errors={node["errorCount"]} warnings={node["warningCount"]}"
                        : $"Stock Server FAILED: {node?["errors"]?[0]}";
                    main.ShipOutputText.Foreground = main.ThemeBrush(passed ? "Good" : "Bad");
                }
            }
            catch (Exception ex)
            {
                if (main.ShipOutputText != null)
                {
                    main.ShipOutputText.Text = "Verify error: " + ex.Message;
                    main.ShipOutputText.Foreground = main.ThemeBrush("Bad");
                }
                main.SetStatus(ex.Message, "Bad");
            }
        }

        internal async void ShipCompat_Click(object sender, RoutedEventArgs e) => await main.Edits.CheckMods();

        internal void ShipRefreshPackages_Click(object sender, RoutedEventArgs e) => RefreshShipTab();

        internal void ShipPackagesList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateShipTabButtons();

        internal void ShipBundle_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var res = ((EditorApi.IHost)main).BuildReleaseBundle(new JsonObject { ["archive"] = SelectedShipArchivePath() });
                var node = System.Text.Json.JsonSerializer.SerializeToNode(res) as JsonObject;
                if (main.ShipOutputText != null)
                {
                    main.ShipOutputText.Text = $"Release bundle ready: {node?["releaseDir"]}\nTag {node?["tag"]} · ModDB ready={node?["moddbReady"]}";
                    main.ShipOutputText.Foreground = main.ThemeBrush("Good");
                }
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal async void ShipGithubDryRun_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var res = await ((EditorApi.IHost)main).PublishRelease(new JsonObject
                {
                    ["target"] = "github",
                    ["dry_run"] = true,
                    ["archive"] = SelectedShipArchivePath()
                });
                var node = System.Text.Json.JsonSerializer.SerializeToNode(res) as JsonObject;
                if (main.ShipOutputText != null)
                {
                    main.ShipOutputText.Text = $"GitHub dry-run (ready={node?["ready"]}):\n{node?["commandPreview"]}";
                    main.ShipOutputText.Foreground = main.ThemeBrush(node?["ready"]?.GetValue<bool>() == true ? "Good" : "Text");
                }
            }
            catch (Exception ex)
            {
                if (main.ShipOutputText != null)
                {
                    main.ShipOutputText.Text = "GitHub dry-run error: " + ex.Message;
                    main.ShipOutputText.Foreground = main.ThemeBrush("Bad");
                }
                main.SetStatus(ex.Message, "Bad");
            }
        }

        internal async void ShipModdbPrep_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var res = await ((EditorApi.IHost)main).PublishRelease(new JsonObject
                {
                    ["target"] = "moddb",
                    ["dry_run"] = true,
                    ["archive"] = SelectedShipArchivePath()
                });
                var node = System.Text.Json.JsonSerializer.SerializeToNode(res) as JsonObject;
                if (main.ShipOutputText != null)
                {
                    main.ShipOutputText.Text = $"ModDB ready={node?["ready"]} · Portal: {node?["portalUrl"]}\nManifest: {node?["manifestPath"]}";
                    main.ShipOutputText.Foreground = main.ThemeBrush(node?["ready"]?.GetValue<bool>() == true ? "Good" : "Bad");
                }
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        // ------------------------------------------------------------ EditorApi.IHost handlers

        public object GetManifest()
        {
            main.Inspector.RequireOpenMod();
            var manifest = ReleaseService.ReadManifest(main.paths.ModDir, main.paths.GameDir, main.Files.openModDirs);
            return new { ok = true, path = "modinfo.json", manifest };
        }

        public object EditManifest(JsonNode body)
        {
            main.Inspector.RequireOpenMod();
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            bool select = obj["select_in_inspector"]?.GetValue<bool>() ?? obj["selectInInspector"]?.GetValue<bool>() ?? true;
            var (updated, changed) = ReleaseService.EditManifest(main.paths.ModDir, obj, main.Inspector.assetHistory, main.paths.GameDir, main.Files.openModDirs);
            main.Inspector.InvalidateAssetCodeCache();
            main.Files.RefreshFileTreePreservingSelection();
            main.Problems.RefreshDoctorProblems();
            main.Browser.RefreshContentBrowser();
            RefreshShipTab();
            if (select || string.Equals(main.Inspector.currentAsset?.Path, "modinfo.json", StringComparison.OrdinalIgnoreCase))
                main.Inspector.LoadAssetIntoInspector("modinfo.json", focusTab: select);
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Updated manifest · {updated.ModId} {updated.Version}", "Good",
                changed.Length > 0 ? "Fields: " + string.Join(", ", changed) : "No change");
            main.SetStatus($"Manifest updated · {updated.Version}", "Good");
            var (undoCount, redoCount) = main.Inspector.assetHistory.Counts(Path.Combine(main.paths.ModDir, "modinfo.json"));
            return new
            {
                ok = true,
                path = "modinfo.json",
                changed,
                manifest = updated,
                undoCount,
                redoCount
            };
        }

        public Task<object> ShipPreflight(JsonNode body)
        {
            var requestedMod = (body as JsonObject)?["mod"]?.GetValue<string>();
            return ExecutePreflightToUiAsync(requestedMod);
        }

        public object ListPackages(string modId)
        {
            var pkgs = ReleaseService.ListPackages(main.paths.Root, modId);
            return new
            {
                ok = true,
                packagesDir = ReleaseService.PackagesRoot(main.paths.Root),
                count = pkgs.Count,
                packages = pkgs
            };
        }

        public async Task<object> VerifyPackage(JsonNode body)
        {
            if (verifyingPackage)
                throw new InvalidOperationException("A stock server package verification is already running.");
            var obj = body as JsonObject;
            var archive = obj?["archive"]?.GetValue<string>();
            int timeoutSeconds = obj?["timeout_seconds"]?.GetValue<int?>() ?? obj?["timeoutSeconds"]?.GetValue<int?>() ?? 120;
            bool strictWarnings = obj?["strict_warnings"]?.GetValue<bool?>() ?? obj?["strictWarnings"]?.GetValue<bool?>() ?? false;
            var peerArchives = (obj?["peer_archives"] as JsonArray ?? obj?["peerArchives"] as JsonArray)?
                .Select(x => x?.ToString())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToArray();

            verifyingPackage = true;
            UpdateShipTabButtons();
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Verifying packaged ZIP on stock server", "Dim", archive ?? "(latest)");
            try
            {
                var res = await ReleaseService.VerifyPackageAsync(
                    main.paths.Root,
                    main.paths.GameDir,
                    archive,
                    TryGetCurrentModId(),
                    timeoutSeconds,
                    strictWarnings,
                    peerArchives);
                lastVerifyPackage = res;
                var node = System.Text.Json.JsonSerializer.SerializeToNode(res) as JsonObject;
                bool passed = node?["passed"]?.GetValue<bool>() == true;
                main.AddEntry(
                    DateTime.Now.ToString("HH:mm:ss"),
                    $"Stock verify {(passed ? "passed" : "failed")} · {node?["fileName"]}",
                    passed ? "Good" : "Bad",
                    passed ? $"exit 0 · errors={node?["errorCount"]} · warnings={node?["warningCount"]}" : node?["errors"]?[0]?.ToString());
                main.SetStatus(passed ? $"Stock verify passed · {node?["fileName"]}" : "Stock verify failed", passed ? "Good" : "Bad");
                RefreshShipTab();
                return res;
            }
            finally
            {
                verifyingPackage = false;
                UpdateShipTabButtons();
            }
        }

        public object BuildReleaseBundle(JsonNode body)
        {
            var res = ReleaseService.BuildReleaseBundle(main.paths.Root, main.paths.GameDir, body as JsonObject, TryGetCurrentModId(), main.paths.ModDir);
            lastReleaseBundle = res;
            RefreshShipTab();
            var node = System.Text.Json.JsonSerializer.SerializeToNode(res) as JsonObject;
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Prepared release bundle · {node?["tag"]}", "Good", (string)node?["releaseDir"]);
            main.SetStatus($"Release bundle prepared · {node?["tag"]}", "Good");
            return res;
        }

        public async Task<object> PublishRelease(JsonNode body)
        {
            if (publishingRelease)
                throw new InvalidOperationException("A release publish operation is already running.");
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            publishingRelease = true;
            UpdateShipTabButtons();
            try
            {
                var res = await ReleaseService.PublishReleaseAsync(main.paths.Root, main.paths.GameDir, obj, TryGetCurrentModId(), main.paths.ModDir);
                RefreshShipTab();
                var node = System.Text.Json.JsonSerializer.SerializeToNode(res) as JsonObject;
                var target = (string)node?["target"] ?? "release";
                bool dry = node?["dryRun"]?.GetValue<bool>() ?? true;
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"),
                    dry ? $"Release {target} dry-run · {node?["modId"]} {node?["version"]}" : $"Published {target} release · {node?["tag"]}",
                    node?["ok"]?.GetValue<bool>() == true ? "Good" : "Bad",
                    (string)(node?["url"] ?? node?["commandPreview"] ?? node?["manifestPath"]));
                return res;
            }
            finally
            {
                publishingRelease = false;
                UpdateShipTabButtons();
            }
        }
        internal bool packagingMod;
        internal object lastPackage;

        internal void UpdatePackageButton()
        {
            if (main.PackageButton == null || main.PackageText == null) return;
            main.PackageButton.IsEnabled = main.Game.session != null && !main.Game.session.HasExited && main.Edits.activeMods.Length > 0 &&
                main.Edits.recoveryBlocked == null && !packagingMod && !main.Game.stopping && main.Edits.compileState != "unavailable";
            main.PackageText.Text = packagingMod ? "Packaging…" : "Package saved mod";
        }

        internal void Package_Click(object sender, RoutedEventArgs e)
        {
            if (main.Game.session == null || main.Game.session.HasExited || packagingMod || main.Edits.recoveryBlocked != null || main.Edits.activeMods.Length == 0)
                return;

            var menu = new ContextMenu
            {
                PlacementTarget = main.PackageButton,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            };
            foreach (var mod in main.Edits.activeMods)
            {
                var chosen = mod;
                bool isFocused = string.Equals(chosen, main.paths.ModName, StringComparison.OrdinalIgnoreCase);
                var item = new MenuItem { Header = isFocused ? $"{chosen} (focused)" : chosen };
                AutomationProperties.SetName(item, $"Package {chosen}");
                item.Click += async (_, _) =>
                {
                    menu.IsOpen = false;
                    await PackageModAsync(chosen);
                };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        internal async Task<object> PackageModAsync(string mod)
        {
            if (string.IsNullOrWhiteSpace(mod))
                return new { ok = false, mod, error = "Choose an open mod name to package." };
            if (main.Game.session == null || main.Game.session.HasExited)
                return new { ok = false, mod, error = "Open a test world in the editor before packaging a mod." };
            if (main.Edits.recoveryBlocked != null)
                return new { ok = false, mod, error = main.Edits.recoveryBlocked };
            if (packagingMod)
                return new { ok = false, mod, error = "A package export is already running. Retry after it finishes." };

            var game = main.Game.session;
            packagingMod = true;
            UpdatePackageButton();
            string Stamp() => DateTime.Now.ToString("HH:mm:ss");
            main.AddEntry(Stamp(), $"Packaging {mod}", "Dim", "Building local ZIP from saved files…");

            try
            {
                using var response = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/package", LiveEdits.JsonBody(new { mod }));
                var reply = await response.Content.ReadAsStringAsync();
                if (!ReferenceEquals(game, main.Game.session))
                    return new { ok = false, mod, error = "The game session changed during packaging." };

                JsonObject node = null;
                try { node = JsonNode.Parse(reply) as JsonObject; }
                catch (System.Text.Json.JsonException) { }

                if (!response.IsSuccessStatusCode)
                {
                    var error = node?["error"]?.GetValue<string>() ?? reply;
                    var entry = main.AddEntry(Stamp(), $"Package failed · {mod}", "Bad", error);
                    entry.AddDetail("No final archive was created. Prior archives were left intact.");
                    return lastPackage = new
                    {
                        ok = false,
                        mod,
                        error,
                        focusedMod = main.paths.ModName,
                        at = Stamp(),
                    };
                }

                var actualMod = node?["mod"]?.GetValue<string>() ?? mod;
                var modId = node?["modId"]?.GetValue<string>() ?? "";
                var name = node?["name"]?.GetValue<string>() ?? "";
                var version = node?["version"]?.GetValue<string>() ?? "";
                var type = node?["type"]?.GetValue<string>() ?? "";
                var side = node?["side"]?.GetValue<string>() ?? "";
                var archive = node?["archive"]?.GetValue<string>() ?? "";
                var fileName = node?["fileName"]?.GetValue<string>() ?? "";
                var size = node?["size"]?.GetValue<long>() ?? 0;
                var sha256 = node?["sha256"]?.GetValue<string>() ?? "";
                var hasIcon = node?["hasIcon"]?.GetValue<bool>() ?? false;

                var depsDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (node?["dependencies"] is JsonObject depsObj)
                {
                    foreach (var kv in depsObj)
                        depsDict[kv.Key] = kv.Value?.GetValue<string>() ?? "";
                }
                var depsText = depsDict.Count > 0
                    ? string.Join(", ", depsDict.Select(kv => string.IsNullOrEmpty(kv.Value) ? kv.Key : $"{kv.Key} {kv.Value}"))
                    : "none";

                var entries = node?["entries"] is JsonArray arr
                    ? arr.Select(e => e?.GetValue<string>()).Where(s => s != null).ToArray()
                    : Array.Empty<string>();

                var good = main.AddEntry(Stamp(), $"Packaged {actualMod} · {modId} {version}", "Good", null);
                good.AddDetail($"Saved version: {version} ({type}, {side})");
                good.AddDetail($"Dependencies: {depsText}");
                good.AddDetail($"Archive: {archive}");
                good.AddDetail($"Size: {size} bytes");
                good.AddDetail($"SHA-256: {sha256}");

                var result = new
                {
                    ok = true,
                    mod = actualMod,
                    modId,
                    name,
                    version,
                    type,
                    side,
                    dependencies = depsDict,
                    archive,
                    fileName,
                    size,
                    sha256,
                    hasIcon,
                    focusedMod = main.paths.ModName,
                    entries,
                    at = Stamp(),
                };
                lastPackage = result;
                RefreshShipTab();
                return result;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                if (ReferenceEquals(game, main.Game.session))
                    main.AddEntry(Stamp(), $"Package failed · {mod}", "Bad", ex.Message);
                return lastPackage = new
                {
                    ok = false,
                    mod,
                    error = ex.Message,
                    focusedMod = main.paths.ModName,
                    at = Stamp(),
                };
            }
            finally
            {
                packagingMod = false;
                UpdatePackageButton();
                UpdateShipTabButtons();
            }
        }
    }
}
