using System.Globalization;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace VsLive.Editor
{
    /// <summary>The world: time, weather, settings and world generation, live and in the mod's files.</summary>
    internal sealed class WorldPanel(MainWindow main)
    {
        bool worldTimePaused;
        internal Button regenButton, scanButton;
        readonly Dictionary<string, string> worldSettingCurrentValues = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> worldSettingDescriptions = new(StringComparer.OrdinalIgnoreCase);

        internal void UpdateWorldTabButtons()
        {
            bool live = main.GameApi.IsGameRunning();
            foreach (var btn in new[]
            {
                main.WorldEnvRefreshButton, main.WorldTimeDawnButton, main.WorldTimeNoonButton, main.WorldTimeDuskButton,
                main.WorldTimeNightButton, main.WorldTimePauseButton, main.WorldSeasonSpringButton, main.WorldSeasonSummerButton,
                main.WorldSeasonFallButton, main.WorldSeasonWinterButton, main.WorldSeasonAutoButton,
                main.WorldWeatherApplyButton, main.WorldStopRainButton, main.WorldGenRefreshButton,
                main.WorldRegenButton, main.WorldScanButton, main.WorldSettingApplyButton
            })
            {
                if (btn != null) btn.IsEnabled = live;
            }
            if (main.WorldWeatherCombo != null) main.WorldWeatherCombo.IsEnabled = live;
            if (main.WorldSettingsCombo != null) main.WorldSettingsCombo.IsEnabled = live;
            if (main.WorldRegenRadiusBox != null) main.WorldRegenRadiusBox.IsEnabled = live;
            if (main.WorldSettingValueBox != null) main.WorldSettingValueBox.IsEnabled = live;
            if (regenButton != null) regenButton.IsEnabled = live;
            if (scanButton != null) scanButton.IsEnabled = live;
            if (!live)
            {
                worldTimePaused = false;
                if (main.WorldTimePauseButton != null) main.WorldTimePauseButton.Content = "Pause";
                if (main.WorldEnvSummaryText != null) main.WorldEnvSummaryText.Text = "Start Play to inspect and control time, season, and weather.";
                if (main.WorldGenSummaryText != null) main.WorldGenSummaryText.Text = "Start Play to inspect active worldgen layers and regenerate chunks.";
                if (main.WorldSettingValueBox != null) main.WorldSettingValueBox.Text = "";
                if (main.WorldSettingsSummaryText != null) main.WorldSettingsSummaryText.Text = "";
            }
        }

        internal async Task RefreshWorldTabAsync()
        {
            UpdateWorldTabButtons();
            if (!main.GameApi.IsGameRunning()) return;
            try
            {
                var env = await main.GameApi.CallGameApiAsync(HttpMethod.Get, "world/environment");
                ApplyEnvironmentSnapshotToUi(env);
            }
            catch { }

            try
            {
                var gen = await main.GameApi.CallGameApiAsync(HttpMethod.Get, "world/gen");
                ApplyWorldGenSnapshotToUi(gen);
            }
            catch { }

            try
            {
                var settings = await main.GameApi.CallGameApiAsync(HttpMethod.Get, "world/settings");
                ApplyWorldSettingsSnapshotToUi(settings);
            }
            catch { }
        }

        void ApplyEnvironmentSnapshotToUi(JsonNode env)
        {
            if (env == null || main.WorldEnvSummaryText == null) return;
            var time = env["time"];
            var season = env["season"];
            var climate = env["climate"];
            var weather = env["weather"];

            bool paused = time?["isPaused"]?.GetValue<bool>() ?? false;
            worldTimePaused = paused;
            if (main.WorldTimePauseButton != null) main.WorldTimePauseButton.Content = paused ? "Resume" : "Pause";

            string pretty = (string)time?["prettyDate"] ?? $"Hour {time?["hourOfDay"]?.ToJsonString() ?? "?"}";
            string curSeason = (string)season?["current"] ?? "?";
            string ovr = season?["seasonOverride"] == null ? "auto" : "override";
            string temp = climate?["temperature"]?.ToJsonString() ?? "?";
            string pattern = (string)weather?["activePattern"] ?? "none";
            string wind = (string)weather?["activeWindPattern"] ?? "none";
            string precip = weather?["precipitationLevel"]?.ToJsonString() ?? "0";
            main.WorldEnvSummaryText.Text =
                $"{pretty} · {(paused ? "Paused" : "Running")} · Season: {curSeason} ({ovr}) · {temp}°C · Weather: {pattern} · Wind: {wind} · Precip: {precip}";
            main.WorldEnvSummaryText.Foreground = main.ThemeBrush("Text");

            if (main.WorldWeatherCombo != null && weather?["availableWeatherPatterns"] is JsonArray patterns)
            {
                string prev = main.WorldWeatherCombo.SelectedItem as string;
                var items = patterns.Select(p => (string)p).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
                main.WorldWeatherCombo.ItemsSource = items;
                string pick = !string.IsNullOrEmpty(prev) && items.Contains(prev, StringComparer.OrdinalIgnoreCase)
                    ? prev
                    : (!string.IsNullOrEmpty(pattern) && items.Contains(pattern, StringComparer.OrdinalIgnoreCase) ? pattern : items.FirstOrDefault());
                if (pick != null) main.WorldWeatherCombo.SelectedItem = pick;
            }
        }

        void ApplyWorldGenSnapshotToUi(JsonNode gen)
        {
            if (gen == null || main.WorldGenSummaryText == null) return;
            var counts = gen["counts"];
            var loaded = gen["loaded"];
            var pChunk = gen["playerChunk"];
            string wType = (string)gen["worldType"] ?? "?";
            string playStyle = (string)gen["playStyle"] ?? "?";
            string seed = gen["seed"]?.ToJsonString() ?? "?";
            string dep = counts?["deposits"]?.ToJsonString() ?? "0";
            string bp = counts?["blockPatches"]?.ToJsonString() ?? "0";
            string st = counts?["structures"]?.ToJsonString() ?? "0";
            string lf = counts?["landforms"]?.ToJsonString() ?? "0";
            string rs = counts?["rockStrata"]?.ToJsonString() ?? "0";
            string bl = counts?["blockLayers"]?.ToJsonString() ?? "0";
            string chunks = loaded?["chunks"]?.ToJsonString() ?? "0";
            string cxStr = pChunk != null ? $"@ ({pChunk["cx"]}, {pChunk["cz"]})" : "";
            main.WorldGenSummaryText.Text =
                $"{wType} ({playStyle}) · seed {seed} {cxStr} · loaded {chunks} chunks · deposits {dep}, patches {bp}, structures {st}, landforms {lf}, strata {rs}, layers {bl}";
            main.WorldGenSummaryText.Foreground = main.ThemeBrush("Text");
        }

        void ApplyWorldSettingsSnapshotToUi(JsonNode settings)
        {
            if (settings == null || main.WorldSettingsCombo == null) return;
            worldSettingCurrentValues.Clear();
            worldSettingDescriptions.Clear();
            var codes = new List<string>();
            if (settings["attributes"] is JsonArray arr)
            {
                foreach (var a in arr.OfType<JsonObject>())
                {
                    string code = (string)a["code"];
                    if (string.IsNullOrWhiteSpace(code)) continue;
                    string cur = a["currentValue"]?.ToJsonString()?.Trim('"') ?? (string)a["defaultValue"] ?? "";
                    string label = (string)a["label"] ?? code;
                    string modId = (string)a["modId"] ?? "";
                    string vals = a["values"] is JsonArray va ? $" [{string.Join(", ", va.Select(v => v?.ToString()))}]" : "";
                    worldSettingCurrentValues[code] = cur;
                    worldSettingDescriptions[code] = $"{modId}:{code} ({label}) = {cur}{vals}";
                    codes.Add(code);
                }
            }

            string prev = main.WorldSettingsCombo.SelectedItem as string;
            main.WorldSettingsCombo.ItemsSource = codes;
            string pick = !string.IsNullOrEmpty(prev) && codes.Contains(prev, StringComparer.OrdinalIgnoreCase)
                ? prev
                : codes.FirstOrDefault();
            if (pick != null)
            {
                main.WorldSettingsCombo.SelectedItem = pick;
                SyncSelectedWorldSettingUi(pick);
            }
            else if (main.WorldSettingsSummaryText != null)
            {
                main.WorldSettingsSummaryText.Text = "No world config attributes found.";
            }
        }

        void SyncSelectedWorldSettingUi(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return;
            if (main.WorldSettingValueBox != null && worldSettingCurrentValues.TryGetValue(code, out var val))
                main.WorldSettingValueBox.Text = val;
            if (main.WorldSettingsSummaryText != null && worldSettingDescriptions.TryGetValue(code, out var desc))
            {
                main.WorldSettingsSummaryText.Text = desc;
                main.WorldSettingsSummaryText.Foreground = main.ThemeBrush("Text");
            }
        }

        internal async void WorldTimePreset_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.Tag is not string preset) return;
            try
            {
                var res = await main.GameApi.CallGameApiAsync(HttpMethod.Post, "world/environment", new JsonObject { ["timePreset"] = preset });
                ApplyEnvironmentSnapshotToUi(res);
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Set world time: {preset}", "Good", null);
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal async void WorldTimePause_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var res = await main.GameApi.CallGameApiAsync(HttpMethod.Post, "world/environment", new JsonObject { ["paused"] = !worldTimePaused });
                ApplyEnvironmentSnapshotToUi(res);
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), worldTimePaused ? "World time paused" : "World time resumed", "Good", null);
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal async void WorldSeason_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.Tag is not string season) return;
            try
            {
                var res = await main.GameApi.CallGameApiAsync(HttpMethod.Post, "world/environment", new JsonObject { ["season"] = season });
                ApplyEnvironmentSnapshotToUi(res);
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Set world season: {season}", "Good", null);
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal async void WorldWeatherApply_Click(object sender, RoutedEventArgs e)
        {
            if (main.WorldWeatherCombo?.SelectedItem is not string pattern || string.IsNullOrWhiteSpace(pattern)) return;
            try
            {
                var res = await main.GameApi.CallGameApiAsync(HttpMethod.Post, "world/environment", new JsonObject { ["weatherPattern"] = pattern });
                ApplyEnvironmentSnapshotToUi(res);
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Set weather pattern: {pattern}", "Good", null);
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal async void WorldStopRain_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var res = await main.GameApi.CallGameApiAsync(HttpMethod.Post, "world/environment", new JsonObject { ["stopRain"] = true });
                ApplyEnvironmentSnapshotToUi(res);
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Cleared precipitation", "Good", null);
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal async void WorldEnvRefresh_Click(object sender, RoutedEventArgs e) => await RefreshWorldTabAsync();
        internal async void WorldGenRefresh_Click(object sender, RoutedEventArgs e) => await RefreshWorldTabAsync();

        int ParseWorldRegenRadius(int fallback) =>
            int.TryParse(main.WorldRegenRadiusBox?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r)
                ? Math.Clamp(r, 0, 4)
                : fallback;

        internal async void WorldRegen_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var res = await ((EditorApi.IHost)main).WorldRegen(new JsonObject { ["radius"] = ParseWorldRegenRadius(1), ["wait"] = true }) as JsonNode;
                if (res != null && main.WorldGenSummaryText != null)
                {
                    main.WorldGenSummaryText.Text = $"Regenerated {res["loaded"]}/{res["columns"]} chunk columns around ({res["center"]?["cx"]}, {res["center"]?["cz"]}) · timedOut={res["timedOut"]}.";
                    main.WorldGenSummaryText.Foreground = main.ThemeBrush("Good");
                }
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal async void WorldScan_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var res = await ((EditorApi.IHost)main).WorldScan(new JsonObject { ["radius"] = ParseWorldRegenRadius(2) }, null, null, null, null, null) as JsonNode;
                if (res != null && main.WorldGenSummaryText != null)
                {
                    main.WorldGenSummaryText.Text = $"Scanned {res["loaded"]}/{res["expected"]} columns around ({res["center"]?["cx"]}, {res["center"]?["cz"]}) · {res["structureCount"]} structure(s) in bounds.";
                    main.WorldGenSummaryText.Foreground = main.ThemeBrush("Text");
                }
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal void WorldSettingsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (main.WorldSettingsCombo?.SelectedItem is string code)
                SyncSelectedWorldSettingUi(code);
        }

        internal async void WorldSettingApply_Click(object sender, RoutedEventArgs e)
        {
            if (main.WorldSettingsCombo?.SelectedItem is not string code || string.IsNullOrWhiteSpace(code)) return;
            try
            {
                string rawVal = main.WorldSettingValueBox?.Text ?? "";
                JsonNode valNode = JsonValue.Create(rawVal);
                if (bool.TryParse(rawVal, out bool bVal)) valNode = JsonValue.Create(bVal);
                else if (int.TryParse(rawVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iVal)) valNode = JsonValue.Create(iVal);
                else if (double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double dVal) && double.IsFinite(dVal)) valNode = JsonValue.Create(dVal);
                await ((EditorApi.IHost)main).WorldSettingsSet(new JsonObject { ["code"] = code, ["value"] = valNode });
            }
            catch (Exception ex) { main.SetStatus(ex.Message, "Bad"); }
        }

        internal void RenderWorldgenInspectorPanel(InspectedAsset inspected)
        {
            main.InspectorToolsPanel.MaxHeight = 460;
            main.InspectorToolsPanel.Visibility = Visibility.Visible;

            var dimBrush = main.ThemeBrush("Dim");
            var textBrush = main.ThemeBrush("Text");
            var accentBrush = main.ThemeBrush("Accent");
            var cardBg = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C));
            var cardBorder = new SolidColorBrush(Color.FromRgb(0x38, 0x3C, 0x45));

            var statusText = Controls.MakeLabel(
                main.GameApi.IsGameRunning()
                    ? "Compile edits first, then regenerate nearby chunks or inspect active worldgen layers."
                    : "Start the game with Play (standard playstyle) to regenerate chunks and inspect generated features.",
                dimBrush, 11);
            AutomationProperties.SetAutomationId(statusText, "P09WorldgenStatusText");

            var regenBtn = Controls.MakeButton("Regen Chunks (r=1)", "P09InspectorRegenButton", textBrush, enabled: main.GameApi.IsGameRunning());
            regenButton = regenBtn;
            regenBtn.Click += async (_, _) =>
            {
                try
                {
                    var res = await ((EditorApi.IHost)main).WorldRegen(new JsonObject { ["radius"] = 1, ["wait"] = true }) as JsonNode;
                    statusText.Text = $"Regenerated {res?["loaded"]}/{res?["columns"]} chunk columns around ({res?["center"]?["cx"]}, {res?["center"]?["cz"]}).";
                    statusText.Foreground = main.ThemeBrush("Good");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            var scanBtn = Controls.MakeButton("Scan Chunks", "P09InspectorScanButton", textBrush, enabled: main.GameApi.IsGameRunning());
            scanButton = scanBtn;
            scanBtn.Click += async (_, _) =>
            {
                try
                {
                    var res = await ((EditorApi.IHost)main).WorldScan(new JsonObject { ["radius"] = 2 }, null, null, null, null, null) as JsonNode;
                    statusText.Text = $"Scanned {res?["loaded"]}/{res?["expected"]} columns · {res?["structureCount"]} structure(s).";
                    statusText.Foreground = main.ThemeBrush("Good");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            var openWorldBtn = Controls.MakeButton("World Tab", "P09InspectorOpenWorldTabButton", textBrush);
            openWorldBtn.Click += (_, _) =>
            {
                if (main.WorldTab != null) main.WorldTab.IsSelected = true;
            };

            main.InspectorTools.Children.Add(Controls.MakeHeaderBlock($"Worldgen Tools · {inspected.Path}", accentBrush, regenBtn, scanBtn, openWorldBtn));
            main.InspectorTools.Children.Add(Controls.MakeCard(statusText, cardBg, cardBorder));
        }

        internal void RenderWorldConfigInspectorPanel(InspectedAsset inspected)
        {
            main.InspectorToolsPanel.MaxHeight = 460;
            main.InspectorToolsPanel.Visibility = Visibility.Visible;

            var dimBrush = main.ThemeBrush("Dim");
            var textBrush = main.ThemeBrush("Text");
            var accentBrush = main.ThemeBrush("Accent");
            var cardBg = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C));
            var cardBorder = new SolidColorBrush(Color.FromRgb(0x38, 0x3C, 0x45));

            WorldConfigState state;
            try { state = WorldConfigService.Load(main.paths.ModDir); }
            catch (Exception ex)
            {
                main.InspectorTools.Children.Add(Controls.MakeLabel("worldconfig.json error: " + ex.Message, main.ThemeBrush("Bad"), 11));
                return;
            }

            var worldTabBtn = Controls.MakeButton("Live Settings Tab", "P09WcOpenWorldTabButton", textBrush);
            worldTabBtn.Click += (_, _) => { if (main.WorldTab != null) main.WorldTab.IsSelected = true; };

            main.InspectorTools.Children.Add(Controls.MakeHeaderBlock(
                $"World Settings (worldconfig.json) · {state.Attributes.Length} attribute(s)",
                accentBrush, worldTabBtn));

            foreach (var attr in state.Attributes)
            {
                var row = new DockPanel();
                var removeBtn = Controls.MakeButton("Remove", $"P09WcRemove_{attr.Code}", textBrush, margin: new Thickness(6, 0, 0, 0));
                DockPanel.SetDock(removeBtn, Dock.Right);
                string codeCopy = attr.Code;
                removeBtn.Click += (_, _) =>
                {
                    try
                    {
                        WorldConfigService.RemoveAttribute(main.paths.ModDir, codeCopy, main.Inspector.assetHistory);
                        main.Inspector.RefreshAfterEdit("worldconfig.json", $"Removed worldconfig '{codeCopy}'", "worldconfig.json");
                    }
                    catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
                };
                row.Children.Add(removeBtn);

                var info = new StackPanel();
                info.Children.Add(Controls.MakeLabel($"{attr.Code} ({attr.DataType}) · default={attr.DefaultValue}", textBrush, 11, FontWeights.SemiBold));
                var valsText = attr.Values.Length > 0 ? $" · values=[{string.Join(", ", attr.Values)}]" : "";
                info.Children.Add(Controls.MakeLabel($"Label (EN): {(string.IsNullOrEmpty(attr.LabelEn) ? attr.Code : attr.LabelEn)} · cat={attr.Category}{valsText}", dimBrush, 10));
                row.Children.Add(info);
                main.InspectorTools.Children.Add(Controls.MakeCard(row, cardBg, cardBorder));
            }

            var codeBox = Controls.MakeTextBox("P09WcCodeBox", "", "Attribute code (camelCase)", 105);
            var typeCombo = new ComboBox
            {
                ItemsSource = new[] { "dropdown", "stringrange", "bool", "intinput", "intrange", "doubleinput", "doublerange", "string" },
                SelectedIndex = 0,
                Width = 98,
                Foreground = new SolidColorBrush(Color.FromRgb(0x17, 0x19, 0x1C)),
                Margin = new Thickness(0, 0, 6, 4)
            };
            AutomationProperties.SetAutomationId(typeCombo, "P09WcTypeCombo");
            var defBox = Controls.MakeTextBox("P09WcDefaultBox", "standard", "Default value", 76);
            var valuesBox = Controls.MakeTextBox("P09WcValuesBox", "standard, rich, abundant", "Comma-separated options for dropdown/stringrange", 175);
            var minBox = Controls.MakeTextBox("P09WcMinBox", "0", "Min value (numeric/range)", 44);
            var maxBox = Controls.MakeTextBox("P09WcMaxBox", "10", "Max value (numeric/range)", 44);
            var stepBox = Controls.MakeTextBox("P09WcStepBox", "1", "Step (range)", 44);
            var labelBox = Controls.MakeTextBox("P09WcLabelBox", "", "Display label (EN)", 135);

            var upsertBtn = Controls.MakeButton("Add / Update", "P09WcUpsertButton", textBrush, margin: new Thickness(0, 12, 0, 2));
            upsertBtn.Click += (_, _) =>
            {
                try
                {
                    var dt = typeCombo.SelectedItem?.ToString() ?? "dropdown";
                    var spec = new JsonObject
                    {
                        ["code"] = codeBox.Text?.Trim(),
                        ["dataType"] = dt,
                        ["default"] = defBox.Text?.Trim(),
                    };
                    if (!string.IsNullOrWhiteSpace(valuesBox.Text)) spec["values"] = valuesBox.Text;
                    if (dt is "intinput" or "intrange" or "doubleinput" or "doublerange")
                    {
                        if (double.TryParse(minBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double mn)) spec["min"] = mn;
                        if (double.TryParse(maxBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double mx)) spec["max"] = mx;
                        if (double.TryParse(stepBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double st)) spec["step"] = st;
                    }
                    if (!string.IsNullOrWhiteSpace(labelBox.Text)) spec["label"] = labelBox.Text.Trim();
                    var (_, _, wcCode, _) = WorldConfigService.UpsertAttribute(main.paths.ModDir, spec, main.Inspector.assetHistory);
                    main.Inspector.RefreshAfterEdit("worldconfig.json", $"Updated worldconfig '{wcCode}'", "worldconfig.json");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            var form = new WrapPanel { Orientation = Orientation.Horizontal };
            form.Children.Add(Controls.MakeLabeledField("Code", codeBox, dimBrush));
            form.Children.Add(Controls.MakeLabeledField("Type", typeCombo, dimBrush));
            form.Children.Add(Controls.MakeLabeledField("Default", defBox, dimBrush));
            form.Children.Add(Controls.MakeLabeledField("Values (dropdown/stringrange)", valuesBox, dimBrush));
            form.Children.Add(Controls.MakeLabeledField("Min", minBox, dimBrush));
            form.Children.Add(Controls.MakeLabeledField("Max", maxBox, dimBrush));
            form.Children.Add(Controls.MakeLabeledField("Step", stepBox, dimBrush));
            form.Children.Add(Controls.MakeLabeledField("Label (EN)", labelBox, dimBrush));
            form.Children.Add(upsertBtn);

            var addStack = new StackPanel();
            addStack.Children.Add(Controls.MakeLabel("Add / Update Attribute", accentBrush, 11, FontWeights.SemiBold, new Thickness(0, 0, 0, 4)));
            addStack.Children.Add(form);
            main.InspectorTools.Children.Add(Controls.MakeCard(addStack, cardBg, cardBorder));
        }

        public object GetWorldConfig()
        {
            main.Inspector.RequireOpenMod();
            var state = WorldConfigService.Load(main.paths.ModDir);
            return new
            {
                ok = true,
                mod = main.paths.ModDir,
                exists = state.Exists,
                path = state.Path,
                playStyleCount = state.PlayStyleCount,
                attributeCount = state.Attributes.Length,
                attributes = state.Attributes,
                findings = state.Findings
            };
        }

        public object EditWorldConfig(JsonNode body)
        {
            main.Inspector.RequireOpenMod();
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string action = (obj["action"]?.GetValue<string>() ?? "upsert").Trim().ToLowerInvariant();
            bool select = obj["select_in_inspector"]?.GetValue<bool>() ?? obj["selectInInspector"]?.GetValue<bool>() ?? true;

            if (action == "get")
                return ((EditorApi.IHost)main).GetWorldConfig();

            if (action == "remove")
            {
                string code = obj["code"]?.GetValue<string>() ?? throw new ArgumentException("code is required for remove.");
                var state = WorldConfigService.RemoveAttribute(main.paths.ModDir, code, main.Inspector.assetHistory);
                main.Inspector.RefreshAfterEdit("worldconfig.json", $"Removed worldconfig '{code.Trim()}'", "worldconfig.json");
                if (select) main.Inspector.LoadAssetIntoInspector("worldconfig.json", focusTab: true);
                return new
                {
                    ok = true,
                    action = "remove",
                    code = code.Trim(),
                    attributeCount = state.Attributes.Length,
                    attributes = state.Attributes,
                    findings = state.Findings
                };
            }

            if (action is not ("upsert" or "add" or "edit"))
                throw new ArgumentException($"Unsupported worldconfig action '{action}'. Use get, upsert, add, edit, or remove.");

            var attrSpec = obj["attribute"] as JsonObject ?? obj["spec"] as JsonObject ?? obj;
            var (relPath, fullPath, wcCode, updatedState) = WorldConfigService.UpsertAttribute(main.paths.ModDir, attrSpec, main.Inspector.assetHistory);
            main.Inspector.RefreshAfterEdit(relPath, $"Updated worldconfig '{wcCode}'", relPath);
            if (select) main.Inspector.LoadAssetIntoInspector(relPath, focusTab: true);
            return new
            {
                ok = true,
                action,
                path = relPath,
                fullPath,
                code = wcCode,
                attributeCount = updatedState.Attributes.Length,
                attributes = updatedState.Attributes,
                findings = updatedState.Findings
            };
        }

        public async Task<object> WorldGenInfo(string domain, string filter)
        {
            main.GameApi.RequireRunningGame("inspecting worldgen");
            var qs = new List<string>();
            if (!string.IsNullOrWhiteSpace(domain)) qs.Add("domain=" + Uri.EscapeDataString(domain));
            if (!string.IsNullOrWhiteSpace(filter)) qs.Add("filter=" + Uri.EscapeDataString(filter));
            var res = await main.GameApi.CallGameApiAsync(HttpMethod.Get, qs.Count > 0 ? "world/gen?" + string.Join("&", qs) : "world/gen");
            ApplyWorldGenSnapshotToUi(res);
            return res;
        }

        public async Task<object> WorldRegen(JsonNode body)
        {
            main.GameApi.RequireRunningGame("regenerating chunks");
            var payload = body != null ? JsonNode.Parse(body.ToJsonString()) : new JsonObject();
            var res = await main.GameApi.CallGameApiAsync(HttpMethod.Post, "world/regen", payload);
            string msg = $"Regen {res?["loaded"]}/{res?["columns"]} cols @ ({res?["center"]?["cx"]}, {res?["center"]?["cz"]})";
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "World chunks regenerated", "Good", msg);
            main.SetStatus(msg, "Good");
            return res;
        }

        public async Task<object> WorldScan(JsonNode body, string cx, string cz, string radius, string codes, string structureFilter)
        {
            main.GameApi.RequireRunningGame("scanning chunks");
            if (body != null)
            {
                var payload = JsonNode.Parse(body.ToJsonString());
                return await main.GameApi.CallGameApiAsync(HttpMethod.Post, "world/scan", payload);
            }
            var qs = new List<string>();
            if (!string.IsNullOrWhiteSpace(cx)) qs.Add("cx=" + Uri.EscapeDataString(cx));
            if (!string.IsNullOrWhiteSpace(cz)) qs.Add("cz=" + Uri.EscapeDataString(cz));
            if (!string.IsNullOrWhiteSpace(radius)) qs.Add("radius=" + Uri.EscapeDataString(radius));
            if (!string.IsNullOrWhiteSpace(codes)) qs.Add("codes=" + Uri.EscapeDataString(codes));
            if (!string.IsNullOrWhiteSpace(structureFilter)) qs.Add("structure_filter=" + Uri.EscapeDataString(structureFilter));
            return await main.GameApi.CallGameApiAsync(HttpMethod.Get, qs.Count > 0 ? "world/scan?" + string.Join("&", qs) : "world/scan");
        }

        public async Task<object> WorldSettingsGet(string mod, string filter)
        {
            main.GameApi.RequireRunningGame("reading world settings");
            var qs = new List<string>();
            if (!string.IsNullOrWhiteSpace(mod)) qs.Add("mod=" + Uri.EscapeDataString(mod));
            if (!string.IsNullOrWhiteSpace(filter)) qs.Add("filter=" + Uri.EscapeDataString(filter));
            var res = await main.GameApi.CallGameApiAsync(HttpMethod.Get, qs.Count > 0 ? "world/settings?" + string.Join("&", qs) : "world/settings");
            ApplyWorldSettingsSnapshotToUi(res);
            return res;
        }

        public async Task<object> WorldSettingsSet(JsonNode body)
        {
            main.GameApi.RequireRunningGame("updating world settings");
            var payload = body != null ? JsonNode.Parse(body.ToJsonString()) : throw new ArgumentException("JSON body required.");
            var res = await main.GameApi.CallGameApiAsync(HttpMethod.Post, "world/settings", payload);
            if (res?["settings"] is JsonNode snap)
                ApplyWorldSettingsSnapshotToUi(snap);
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Updated live world settings", "Good", res?["updated"]?.ToJsonString());
            main.SetStatus("Updated live world settings", "Good");
            return res;
        }

        public async Task<object> WorldEnvironmentGet()
        {
            main.GameApi.RequireRunningGame("reading world environment");
            var res = await main.GameApi.CallGameApiAsync(HttpMethod.Get, "world/environment");
            ApplyEnvironmentSnapshotToUi(res);
            return res;
        }

        public async Task<object> WorldEnvironmentSet(JsonNode body)
        {
            main.GameApi.RequireRunningGame("updating world environment");
            var payload = body != null ? JsonNode.Parse(body.ToJsonString()) : throw new ArgumentException("JSON body required.");
            var res = await main.GameApi.CallGameApiAsync(HttpMethod.Post, "world/environment", payload);
            ApplyEnvironmentSnapshotToUi(res);
            return res;
        }
    }
}
