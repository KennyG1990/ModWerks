using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace VsLive.Editor
{
    /// <summary>The mod's C# code: new files, the project for the user's own code editor, and the debugger.</summary>
    internal sealed class CodePanel(MainWindow main)
    {
        internal sealed record LiveModCodeState(
            int? EnginePid,
            bool DebuggerAttached,
            bool HotReloadSupported,
            int Generation,
            int Build,
            string LastMode,
            string[] LastReasons,
            string DllPath,
            string PdbPath,
            bool PdbExists,
            string[] SymbolSearchPaths);

        internal async void AttachDebugger_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var note = await AttachFromWindowAsync();
                if (note != null) main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Attach debugger", "Dim", note);
            }
            catch (Exception ex)
            {
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Debugger attach failed", "Bad", ex.Message);
                main.SetStatus(ex.Message, "Bad");
            }
        }

        /// <summary>The button. Adding something to the person's code editor is asked first; an agent says so with add_debugger.</summary>
        async Task<string> AttachFromWindowAsync()
        {
            object done;
            try { done = await AttachDebuggerAsync(new JsonObject()); }
            catch (DebuggerUnknownException unknown)
            {
                if (main.paths.Headless || MessageBox.Show(main, unknown.Question + "\n\nAdd it now?", "Attach debugger", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return "The debugger was not added, so nothing was opened.";
                done = await AttachDebuggerAsync(new JsonObject { ["add_debugger"] = true });
            }
            return (string)System.Text.Json.JsonSerializer.SerializeToNode(done)?["note"];
        }

        sealed class DebuggerUnknownException(string question) : InvalidOperationException(question + " Call again with add_debugger=true to add it.")
        {
            public string Question => question;
        }

        /// <summary>The attach settings name the game's process, which is a new one after every Play. Only where they were made before.</summary>
        internal async Task RefreshAttachSettingsAsync()
        {
            try { if (ModWorkspaceGenerator.HasAttachSettings(main.paths.ModDir)) await SyncCodeWorkspaceCoreAsync(); }
            catch (Exception e) { main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "The debugger's settings were not updated", "Bad", e.Message); }
        }

        internal void RenderCodePanel(InspectedAsset inspected)
        {
            if (main.InspectorToolsPanel == null || main.InspectorTools == null || inspected == null || inspected.Kind != "code")
                return;

            main.InspectorToolsPanel.MaxHeight = 460;
            main.InspectorToolsPanel.Visibility = Visibility.Visible;

            var dimBrush = main.ThemeBrush("Dim");
            var textBrush = main.ThemeBrush("Text");
            var accentBrush = main.ThemeBrush("Accent");
            var cardBg = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C));
            var cardBorder = new SolidColorBrush(Color.FromRgb(0x38, 0x3C, 0x45));

            var ideName = ActiveIde().Name;
            var openBtn = Controls.MakeButton($"Open in {ideName}", "P08OpenInIdeButton", textBrush);
            openBtn.Click += (_, _) =>
            {
                try { ((EditorApi.IHost)main).OpenCode(new JsonObject { ["file"] = inspected.Path }); }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            var statusText = Controls.MakeLabel(
                main.GameApi.IsGameRunning()
                    ? "Click 'Refresh Live Status' to inspect Roslyn generation, fallback rebuilds, and Portable PDB path."
                    : "Start the game with Play to inspect live generation, fallback mode, and PDB symbols.",
                dimBrush, 11);
            AutomationProperties.SetAutomationId(statusText, "P08LiveStatusText");

            var syncBtn = Controls.MakeButton("Sync Workspace", "P08SyncWorkspaceButton", textBrush);
            syncBtn.Click += async (_, _) =>
            {
                try
                {
                    var synced = await SyncCodeWorkspaceCoreAsync();
                    statusText.Text = $"Synced {Path.GetFileName(synced.Csproj.Path)} & .vscode/launch.json (PID: {synced.EnginePid?.ToString() ?? "filled in at Play"}, {synced.Workspace.SearchPaths.Length} symbol dir(s)).";
                    statusText.Foreground = main.ThemeBrush("Good");
                    main.SetStatus("Synced VS Code workspace and .csproj", "Good");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            var attachBtn = Controls.MakeButton("Attach Debugger", "P08AttachDebuggerButton", textBrush, enabled: main.GameApi.IsGameRunning());
            attachBtn.Click += async (_, _) =>
            {
                try
                {
                    statusText.Text = await AttachFromWindowAsync() ?? "Debugger workspace synced.";
                    statusText.Foreground = main.ThemeBrush("Good");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            var refreshBtn = Controls.MakeButton("Refresh Live Status", "P08RefreshLiveCodeButton", textBrush, enabled: main.GameApi.IsGameRunning());
            refreshBtn.Click += async (_, _) =>
            {
                try
                {
                    var live = await FetchLiveCodeStateAsync();
                    var reasons = live.LastReasons.Length > 0 ? $" · reasons: {string.Join("; ", live.LastReasons)}" : "";
                    var pdbState = live.PdbExists ? Path.GetFileName(live.PdbPath) : "none";
                    statusText.Text = $"Live gen {live.Generation} · build r{live.Build} · mode={live.LastMode} · dbg={(live.DebuggerAttached ? "attached" : "detached")} · pdb={pdbState}{reasons}";
                    statusText.Foreground = string.Equals(live.LastMode, "failed", StringComparison.OrdinalIgnoreCase) ? main.ThemeBrush("Bad") : main.ThemeBrush("Good");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            main.InspectorTools.Children.Add(Controls.MakeHeaderBlock(
                $"C# Source · {inspected.Path}",
                accentBrush, openBtn, syncBtn, attachBtn, refreshBtn));

            var summary = CodeTemplateService.SummarizeCSharp(inspected.RawText);
            var declText = summary.DeclaredTypes.Length > 0 ? string.Join(", ", summary.DeclaredTypes) : "(none)";
            var sysText = summary.ModSystems.Length > 0 ? string.Join(", ", summary.ModSystems) : "none in file";
            var summaryPanel = new StackPanel();
            summaryPanel.Children.Add(Controls.MakeLabel($"Namespace: {(string.IsNullOrEmpty(summary.Namespace) ? "(global)" : summary.Namespace)}", dimBrush, 11));
            summaryPanel.Children.Add(Controls.MakeLabel($"Declared types: {declText}", textBrush, 11));
            summaryPanel.Children.Add(Controls.MakeLabel($"ModSystems: {sysText} · Harmony patches: {(summary.HasHarmonyPatches ? "yes" : "no")}", dimBrush, 11));
            main.InspectorTools.Children.Add(Controls.MakeCard(summaryPanel, cardBg, cardBorder));
            main.InspectorTools.Children.Add(Controls.MakeCard(statusText, cardBg, cardBorder));
        }

        public object GetCodeTemplates() => new
        {
            ok = true,
            count = CodeTemplateService.Templates.Count,
            templates = CodeTemplateService.Templates.Select(t => new
            {
                id = t.Id,
                label = t.Label,
                baseType = t.BaseType,
                summary = t.Summary,
                supportsAutoRegister = t.SupportsAutoRegister,
                registrationKind = t.RegistrationKind,
            }).ToArray()
        };

        internal async Task<(ModProjectGenerator.Result Csproj, WorkspaceSyncResult Workspace, int? EnginePid)> SyncCodeWorkspaceCoreAsync()
        {
            var live = await FetchLiveCodeStateAsync();
            var csproj = ModProjectGenerator.EnsureProjectFile(main.paths.ModDir, main.paths.GameDir, PeerModDllReferences());
            string[] symPaths = main.GameApi.IsGameRunning() && live.SymbolSearchPaths.Length > 0 ? live.SymbolSearchPaths : null;
            var ws = ModWorkspaceGenerator.EnsureWorkspaceFiles(main.paths.ModDir, main.paths.GameDir, main.paths.ApiPort, live.EnginePid, symPaths, ForkDebugger.Needs(ActiveIde()));
            if (csproj.Generated) main.Files.RefreshFileTreePreservingSelection();
            return (csproj, ws, live.EnginePid);
        }

        async Task<object> SyncCodeWorkspaceAsync()
        {
            var (res, ws, _) = await SyncCodeWorkspaceCoreAsync();
            return new
            {
                ok = res.Ok,
                generated = res.Generated,
                skipped = res.Skipped,
                path = res.Path,
                targetFramework = res.TargetFramework,
                referenceCount = res.ReferenceCount,
                launchConfigPath = ws.LaunchPath,
                tasksConfigPath = ws.TasksPath,
                settingsConfigPath = ws.SettingsPath,
                symbolSearchPaths = ws.SearchPaths,
            };
        }

        public async Task<object> CreateCodeFile(JsonNode body)
        {
            main.Inspector.RequireOpenMod();
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string template = obj["template"]?.GetValue<string>() ?? "modsystem";
            string className = obj["class_name"]?.GetValue<string>() ?? obj["className"]?.GetValue<string>();
            string regCode = obj["code"]?.GetValue<string>() ?? obj["registration_code"]?.GetValue<string>() ?? obj["registrationCode"]?.GetValue<string>();
            string ns = obj["namespace"]?.GetValue<string>();
            string folder = obj["folder"]?.GetValue<string>();
            bool autoReg = obj["auto_register"]?.GetValue<bool>() ?? obj["autoRegister"]?.GetValue<bool>() ?? true;
            bool overwrite = obj["overwrite"]?.GetValue<bool>() ?? false;
            bool select = obj["select_in_inspector"]?.GetValue<bool>() ?? obj["selectInInspector"]?.GetValue<bool>() ?? true;

            var created = CodeTemplateService.CreateCodeFile(main.paths.ModDir, template, className, regCode, ns, folder, autoReg, overwrite, main.paths.GameDir, PeerModDllReferences());
            await SyncCodeWorkspaceCoreAsync();

            main.Inspector.RefreshAfterEdit(created.RelPath, $"Created {created.TemplateId} C# class {created.ClassName}", created.RelPath);
            if (select) main.Inspector.LoadAssetIntoInspector(created.RelPath, focusTab: true);

            return new
            {
                ok = true,
                path = created.RelPath,
                fullPath = created.FullPath,
                template = created.TemplateId,
                className = created.ClassName,
                @namespace = created.Namespace,
                code = created.RegisteredCode,
                autoRegistered = created.AutoRegistered,
                modInfoUpdated = created.ModInfoUpdated,
                findings = created.Findings
            };
        }

        async Task<LiveModCodeState> FetchLiveCodeStateAsync()
        {
            int? fallbackPid = main.Game.session?.Process is { HasExited: false } p ? p.Id : null;
            if (!main.GameApi.IsGameRunning())
                return new LiveModCodeState(fallbackPid, false, true, 0, 0, "offline", System.Array.Empty<string>(), null, null, false, System.Array.Empty<string>());

            try
            {
                var node = await main.GameApi.CallGameApiAsync(HttpMethod.Get, "live");
                int? pid = node?["processId"]?.GetValue<int>() ?? fallbackPid;
                bool dbg = node?["debuggerAttached"]?.GetValue<bool>() ?? false;
                bool hr = node?["hotReloadSupported"]?.GetValue<bool>() ?? true;
                var symbolDirs = new List<string>();
                JsonObject matchedMod = null;

                if (node?["mods"] is JsonArray arr)
                {
                    var normModDir = !string.IsNullOrWhiteSpace(main.paths.ModDir) ? Path.GetFullPath(main.paths.ModDir) : null;
                    foreach (var item in arr.OfType<JsonObject>())
                    {
                        var pdb = (string)item["pdbPath"];
                        if (!string.IsNullOrWhiteSpace(pdb))
                        {
                            var dir = Path.GetDirectoryName(pdb);
                            if (!string.IsNullOrEmpty(dir)) symbolDirs.Add(dir);
                        }
                        var src = (string)item["src"];
                        if (matchedMod == null && normModDir != null && !string.IsNullOrWhiteSpace(src) &&
                            string.Equals(Path.GetFullPath(src).TrimEnd('\\', '/'), normModDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                            matchedMod = item;
                    }
                    matchedMod ??= arr.OfType<JsonObject>().FirstOrDefault(m => string.Equals((string)m["mod"], main.paths.ModName, StringComparison.OrdinalIgnoreCase));
                }

                int gen = matchedMod?["generation"]?.GetValue<int>() ?? 0;
                int buildNum = matchedMod?["build"]?.GetValue<int>() ?? 0;
                string mode = (string)matchedMod?["lastMode"] ?? "unknown";
                string[] reasons = (matchedMod?["lastReasons"] as JsonArray)?.Select(x => (string)x).Where(x => !string.IsNullOrEmpty(x)).ToArray() ?? System.Array.Empty<string>();
                string dllPath = (string)matchedMod?["dllPath"];
                string pdbPath = (string)matchedMod?["pdbPath"];
                bool pdbExists = matchedMod?["pdbExists"]?.GetValue<bool>() ?? (!string.IsNullOrEmpty(pdbPath) && File.Exists(pdbPath));

                return new LiveModCodeState(pid, dbg, hr, gen, buildNum, mode, reasons, dllPath, pdbPath, pdbExists, symbolDirs.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
            }
            catch
            {
                return new LiveModCodeState(fallbackPid, false, true, 0, 0, "unreachable", System.Array.Empty<string>(), null, null, false, System.Array.Empty<string>());
            }
        }

        public Task<object> GetDebugStatus() => GetDebugStatusAsync();

        async Task<object> GetDebugStatusAsync()
        {
            main.Inspector.RequireOpenMod();
            detectedIdes = IdeService.DetectInstalledIdes();
            var live = await FetchLiveCodeStateAsync();
            var csproj = ModProjectGenerator.EnsureProjectFile(main.paths.ModDir, main.paths.GameDir, PeerModDllReferences());
            var adapters = DebuggerService.DetectAdapters(detectedIdes);
            var vscodeDir = Path.Combine(main.paths.ModDir, ".vscode");
            var launchPath = Path.Combine(vscodeDir, "launch.json");
            var tasksPath = Path.Combine(vscodeDir, "tasks.json");
            var settingsPath = Path.Combine(vscodeDir, "settings.json");

            return new
            {
                ok = true,
                mod = main.paths.ModName,
                modDir = main.paths.ModDir,
                gameRunning = main.GameApi.IsGameRunning(),
                enginePid = live.EnginePid,
                debuggerAttached = live.DebuggerAttached,
                hotReloadSupported = live.HotReloadSupported,
                live = new
                {
                    generation = live.Generation,
                    build = live.Build,
                    lastMode = live.LastMode,
                    lastReasons = live.LastReasons,
                    dllPath = live.DllPath,
                    pdbPath = live.PdbPath,
                    pdbExists = live.PdbExists,
                },
                csprojPath = csproj.Path,
                csprojExists = !string.IsNullOrEmpty(csproj.Path) && File.Exists(csproj.Path),
                vscodeDir,
                launchConfigPath = launchPath,
                launchConfigExists = File.Exists(launchPath),
                tasksConfigPath = tasksPath,
                tasksConfigExists = File.Exists(tasksPath),
                settingsConfigPath = settingsPath,
                settingsConfigExists = File.Exists(settingsPath),
                symbolSearchPaths = live.SymbolSearchPaths,
                selectedIdeId = prefs?.SelectedIdeId,
                selectedIdeName = ActiveIde().Name,
                detectedAdapters = adapters.Select(a => new { name = a.Name, path = a.Path, ideFamily = a.IdeFamily }).ToArray(),
            };
        }

        public Task<object> AttachDebugger(JsonNode body) => AttachDebuggerAsync(body);

        async Task<object> AttachDebuggerAsync(JsonNode body)
        {
            main.Inspector.RequireOpenMod();
            bool dryRun = body?["dry_run"]?.GetValue<bool>() ?? body?["dryRun"]?.GetValue<bool>() ?? false;
            detectedIdes = IdeService.DetectInstalledIdes();
            var live = await FetchLiveCodeStateAsync();
            bool added = false;
            var ide = ActiveIde();
            if (!dryRun && live.EnginePid != null && ForkDebugger.Needs(ide) && ForkDebugger.Find(prefs, ide) is { } free && !ForkDebugger.Knows(ide, free))
            {
                if (body?["add_debugger"]?.GetValue<bool>() != true) throw new DebuggerUnknownException(ForkDebugger.Ask(ide));
                main.SetStatus($"Adding the debugger to {ide.Name}…", "Dim");
                await Task.Run(() => ForkDebugger.AddTo(ide, free, Path.Combine(Path.GetTempPath(), "vs-live-debugger")));
                added = true;
            }
            var result = DebuggerService.PrepareOrAttach(
                main.paths.ModDir, main.paths.GameDir, main.paths.ApiPort,
                live.EnginePid, live.SymbolSearchPaths, prefs, detectedIdes, dryRun, PeerModDllReferences(), added);
            if (!dryRun)
            {
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Opened debugger workspace in {ActiveIde().Name}", "Good", $"PID {live.EnginePid}");
                main.SetStatus($"Synced launch.json and opened {ActiveIde().Name} for debugger attach", "Good");
            }
            main.Files.RefreshFileTreePreservingSelection();
            return result;
        }

        internal IReadOnlyList<IdeInfo> detectedIdes = Array.Empty<IdeInfo>();
        internal EditorPreferences prefs = new();
        bool prefsAutoPicked;

        internal IdeInfo ActiveIde() =>
            detectedIdes.FirstOrDefault(i => string.Equals(i.Id, prefs?.SelectedIdeId, StringComparison.OrdinalIgnoreCase))
            ?? detectedIdes.LastOrDefault()
            ?? new IdeInfo("custom", "Custom", "", "custom", true, IdeService.DefaultCustomArgs);

        internal void InitializeIdeAndProblems()
        {
            detectedIdes = IdeService.DetectInstalledIdes();
            prefs = IdeService.LoadPreferences(detectedIdes, out prefsAutoPicked);
            ApplyIdeLabels();
            if (prefsAutoPicked)
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Selected code editor: {ActiveIde().Name}", "Dim", "Change anytime in ⚙ Preferences.");
            EnsureActiveCodeProject(silent: true);
            main.Problems.RefreshDoctorProblems();
        }

        void ApplyIdeLabels()
        {
            var ide = ActiveIde();
            if (main.OpenCodeText != null) main.OpenCodeText.Text = "Open mod in " + ide.Name;
            if (main.OpenCodeButton != null) main.OpenCodeButton.ToolTip = $"Open {main.paths.ModName} in {ide.Name}";
            if (main.InspectorCodeButton != null)
            {
                main.InspectorCodeButton.Content = ide.Name;
                main.InspectorCodeButton.ToolTip = $"Open selected file in {ide.Name}";
            }
        }

        IEnumerable<string> PeerModDllReferences()
        {
            foreach (var name in main.Files.openModDirs.Keys.Concat(main.Edits.activeMods).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(name) || string.Equals(name, main.paths.ModName, StringComparison.OrdinalIgnoreCase))
                    continue;
                var dll = Path.Combine(main.paths.RunDir, "modroots", name.ToLowerInvariant(), name.ToLowerInvariant(), name + ".dll");
                if (File.Exists(dll))
                    yield return dll;
            }
        }

        internal ModProjectGenerator.Result EnsureActiveCodeProject(bool silent = false)
        {
            if (prefs?.AutoGenerateProjectFile != true || string.IsNullOrWhiteSpace(main.paths.ModDir) || !Directory.Exists(main.paths.ModDir))
                return null;
            try
            {
                var res = ModProjectGenerator.EnsureProjectFile(main.paths.ModDir, main.paths.GameDir, PeerModDllReferences());
                if (res.Generated)
                    main.Files.RefreshFileTreePreservingSelection();
                return res;
            }
            catch (Exception ex)
            {
                if (!silent)
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Could not update .csproj", "Bad", ex.Message);
                return null;
            }
        }

        internal void Preferences_Click(object sender, RoutedEventArgs e)
        {
            detectedIdes = IdeService.DetectInstalledIdes();
            var dlg = new PreferencesDialog(prefs, detectedIdes, cand =>
            {
                try
                {
                    var spec = IdeService.ResolveLaunch(cand, detectedIdes, main.paths.ModDir, IdeService.FindMainModFile(main.paths.ModDir), 1, 1);
                    IdeService.Launch(spec);
                    return (true, null);
                }
                catch (Exception ex)
                {
                    return (false, ex.Message);
                }
            }) { Owner = main };

            if (dlg.ShowDialog() == true && dlg.ResultPreferences != null)
            {
                var updated = dlg.ResultPreferences.Clone();
                updated.McpPluginEnabled = prefs.McpPluginEnabled;
                updated.McpStartOnLaunch = prefs.McpStartOnLaunch;
                updated.McpPort = prefs.McpPort;
                updated.McpDefaultScopes = prefs.McpDefaultScopes;
                updated.McpTokenExpiryDays = prefs.McpTokenExpiryDays;
                IdeService.SavePreferences(updated, detectedIdes);
                prefs = updated;
                ApplyIdeLabels();
                EnsureActiveCodeProject(silent: false);
                main.Problems.RenderProblems();
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Saved code editor: {ActiveIde().Name}", "Good", null);
                main.SetStatus($"Code editor set to {ActiveIde().Name}", "Good");
            }
        }

        internal object OpenInCode(string file, int? line = null, int? column = null, bool dryRun = false, bool silentUiStatus = false, string modHint = null)
        {
            try
            {
                if (!dryRun && prefs?.AutoGenerateProjectFile == true)
                    EnsureActiveCodeProject(silent: true);
                var primaryDir = (!string.IsNullOrWhiteSpace(modHint) && main.Files.openModDirs.TryGetValue(modHint, out var hinted) && Directory.Exists(hinted))
                    ? hinted
                    : main.paths.ModDir;
                var spec = IdeService.ResolveLaunch(prefs, detectedIdes, primaryDir, file, line, column, main.Files.openModDirs.Values);
                if (!dryRun)
                    IdeService.Launch(spec);
                return new
                {
                    ok = true,
                    launched = !dryRun,
                    dryRun,
                    ide = spec.IdeId,
                    ideName = spec.IdeName,
                    executable = spec.Executable,
                    arguments = spec.Arguments,
                    displayCommand = spec.DisplayCommand,
                    folder = spec.Folder,
                    file = spec.FilePath,
                    line = spec.Line,
                    column = spec.Column,
                };
            }
            catch (Exception ex)
            {
                if (!silentUiStatus) main.SetStatus($"Could not open {ActiveIde().Name}: " + ex.Message, "Bad");
                throw;
            }
        }

        internal void SafeOpenInCodeFromUi(string file, int? line = null, int? column = null)
        {
            try { OpenInCode(file, line, column); }
            catch (Exception ex) { main.SetStatus($"Could not open {ActiveIde().Name}: " + ex.Message, "Bad"); }
        }

        // ---------------------------------------------------------------- handlers for code editors and for problems

        object PreferencesPayload(bool? autoPickedOverride = null) => new
        {
            ok = true,
            preferencesPath = IdeService.PreferencesPath(),
            selectedIdeId = prefs.SelectedIdeId,
            selectedIdeName = ActiveIde().Name,
            customProgram = prefs.CustomProgram ?? "",
            customArguments = prefs.CustomArguments ?? IdeService.DefaultCustomArgs,
            autoGenerateProjectFile = prefs.AutoGenerateProjectFile,
            modelCreatorPath = prefs.ModelCreatorPath ?? "",
            debuggerPath = prefs.DebuggerPath ?? "",
            modelCreatorArguments = string.IsNullOrWhiteSpace(prefs.ModelCreatorArguments) ? "\"{file}\"" : prefs.ModelCreatorArguments,
            detectedModelCreator = IdeService.DetectModelCreator(),
            autoPicked = autoPickedOverride ?? prefsAutoPicked,
            detectedIdes = detectedIdes.Select(i => new
            {
                id = i.Id,
                name = i.Name,
                executable = i.Executable,
                kind = i.Kind,
                installed = i.Installed,
                argumentsTemplate = i.ArgumentsTemplate,
            }).ToArray(),
        };

        public object GetPreferences()
        {
            detectedIdes = IdeService.DetectInstalledIdes();
            prefs = IdeService.LoadPreferences(detectedIdes, out prefsAutoPicked);
            ApplyIdeLabels();
            return PreferencesPayload();
        }

        public object UpdatePreferences(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            detectedIdes = IdeService.DetectInstalledIdes();
            var next = prefs.Clone();

            var reqIde = obj["selected_ide"]?.GetValue<string>() ?? obj["selectedIdeId"]?.GetValue<string>();
            if (reqIde != null) next.SelectedIdeId = reqIde.Trim();

            var reqProg = obj["custom_program"]?.GetValue<string>() ?? obj["customProgram"]?.GetValue<string>();
            if (reqProg != null) next.CustomProgram = reqProg.Trim();

            var reqArgs = obj["custom_arguments"]?.GetValue<string>() ?? obj["customArguments"]?.GetValue<string>();
            if (reqArgs != null) next.CustomArguments = string.IsNullOrWhiteSpace(reqArgs) ? IdeService.DefaultCustomArgs : reqArgs.Trim();

            if (obj["auto_generate_project_file"] is JsonValue ag1 && ag1.TryGetValue(out bool b1))
                next.AutoGenerateProjectFile = b1;
            else if (obj["autoGenerateProjectFile"] is JsonValue ag2 && ag2.TryGetValue(out bool b2))
                next.AutoGenerateProjectFile = b2;

            var reqVsmc = obj["model_creator_path"]?.GetValue<string>() ?? obj["modelCreatorPath"]?.GetValue<string>();
            if (reqVsmc != null) next.ModelCreatorPath = IdeService.TrimOuterQuotes(reqVsmc);
            var reqDebugger = obj["debugger_path"]?.GetValue<string>() ?? obj["debuggerPath"]?.GetValue<string>();
            if (reqDebugger != null) next.DebuggerPath = IdeService.TrimOuterQuotes(reqDebugger);

            var reqVsmcArgs = obj["model_creator_arguments"]?.GetValue<string>() ?? obj["modelCreatorArguments"]?.GetValue<string>();
            if (reqVsmcArgs != null) next.ModelCreatorArguments = string.IsNullOrWhiteSpace(reqVsmcArgs) ? "\"{file}\"" : reqVsmcArgs.Trim();

            var match = detectedIdes.FirstOrDefault(i => string.Equals(i.Id, next.SelectedIdeId, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Unknown IDE '{next.SelectedIdeId}'. Valid IDs: {string.Join(", ", detectedIdes.Select(i => i.Id))}.");
            if (match.Id != "custom" && !match.Installed)
                throw new ArgumentException($"{match.Name} was not detected on this computer.");

            IdeService.SavePreferences(next, detectedIdes);
            prefs = next;
            prefsAutoPicked = false;
            ApplyIdeLabels();
            EnsureActiveCodeProject(silent: false);
            main.Problems.RenderProblems();
            return PreferencesPayload(false);
        }

        public object OpenCode(JsonNode body)
        {
            var obj = body as JsonObject;
            var file = obj?["file"]?.GetValue<string>();
            int? line = obj?["line"] is JsonValue lv && lv.TryGetValue(out int li) ? li : null;
            int? column = obj?["column"] is JsonValue cv && cv.TryGetValue(out int ci) ? ci : null;
            bool dryRun = obj?["dry_run"] is JsonValue dv && dv.TryGetValue(out bool db) ? db
                : (obj?["dryRun"] is JsonValue dv2 && dv2.TryGetValue(out bool db2) && db2);
            return OpenInCode(file, line, column, dryRun, silentUiStatus: dryRun);
        }

        public Task<object> SyncCodeProject() => SyncCodeWorkspaceAsync();

        internal void OpenCode_Click(object sender, RoutedEventArgs e) => SafeOpenInCodeFromUi(null);
    }
}
