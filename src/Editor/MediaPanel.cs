using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace VsLive.Editor
{
    /// <summary>Sounds, textures, shaders and particles: what uses them, and trying them in the game.</summary>
    internal sealed class MediaPanel(MainWindow main)
    {
        internal void RenderSoundMediaPanel(InspectedAsset inspected)
        {
            var dimBrush = main.ThemeBrush("Dim");
            var textBrush = main.ThemeBrush("Text");
            var accentBrush = main.ThemeBrush("Accent");
            var cardBg = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C));
            var cardBorder = new SolidColorBrush(Color.FromRgb(0x38, 0x3C, 0x45));
            string assetRef = inspected.Media?.AssetRef ?? "";
            int colonIdx = assetRef.IndexOf(':');
            string soundDomain = colonIdx > 0 ? assetRef[..colonIdx] : null;

            var cacheStatus = Controls.MakeLabel(
                main.GameApi.IsGameRunning() ? "Live OpenAL cache: click 'Check live cache' or 'Play in game' to verify decoded buffer." : "Start the game with Play to audition or inspect decoded OpenAL buffers.",
                dimBrush, 11, margin: new Thickness(0, 2, 0, 4));
            AutomationProperties.SetAutomationId(cacheStatus, "P07SoundCacheStatus");

            var volBox = Controls.MakeTextBox("P07SoundVolumeBox", "1.0", "Volume (0..2)", 52);
            var pitchBox = Controls.MakeTextBox("P07SoundPitchBox", "1.0", "Pitch (0.25..3.0)", 52);
            var rangeBox = Controls.MakeTextBox("P07SoundRangeBox", "32", "Range (blocks)", 52);

            var playBtn = Controls.MakeButton("Play in game", "P07PlaySoundButton", textBrush, enabled: main.GameApi.IsGameRunning());
            playBtn.Click += async (_, _) =>
            {
                try
                {
                    var body = new JsonObject { ["path"] = inspected.Path };
                    if (double.TryParse(volBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) body["volume"] = v;
                    if (double.TryParse(pitchBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double p)) body["pitch"] = p;
                    if (double.TryParse(rangeBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double r)) body["range"] = r;
                    var played = await PlaySoundAsync(body) as JsonNode;
                    cacheStatus.Text = $"Played {played?["sound"]} · {played?["channels"]}ch · {played?["rate"]}Hz · {played?["pcmBytes"]} B ({played?["durationSec"]}s)";
                    cacheStatus.Foreground = main.ThemeBrush("Good");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            var refreshBtn = Controls.MakeButton("Check live cache", "P07RefreshSoundCacheButton", textBrush, enabled: main.GameApi.IsGameRunning());
            refreshBtn.Click += async (_, _) =>
            {
                try
                {
                    var res = await ListSoundsAsync(soundDomain, Path.GetFileNameWithoutExtension(inspected.Path), 50) as JsonNode;
                    var arr = res?["sounds"] as JsonArray;
                    var fileStem = Path.GetFileNameWithoutExtension(inspected.Path);
                    var match = arr?.OfType<JsonObject>().FirstOrDefault(s =>
                        string.Equals((string)s["assetRef"], assetRef, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals((string)s["code"], assetRef, StringComparison.OrdinalIgnoreCase) ||
                        ((string)s["code"] ?? "").Contains(fileStem + ".ogg", StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                        cacheStatus.Text = $"OpenAL cache: {match["code"] ?? match["assetRef"]} · {match["channels"]}ch · {match["rate"]}Hz · {match["pcmBytes"]} B · {match["durationSec"]}s";
                    else
                        cacheStatus.Text = $"Not yet in live sound cache ({res?["count"] ?? 0} matching sounds). Run Compile first.";
                    cacheStatus.Foreground = match != null ? main.ThemeBrush("Good") : dimBrush;
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            var controls = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            controls.Children.Add(Controls.MakeLabeledField("Volume", volBox, dimBrush));
            controls.Children.Add(Controls.MakeLabeledField("Pitch", pitchBox, dimBrush));
            controls.Children.Add(Controls.MakeLabeledField("Range", rangeBox, dimBrush));

            var panel = new StackPanel();
            panel.Children.Add(Controls.MakeHeaderBlock($"Audio Clip · {assetRef}", accentBrush, playBtn, refreshBtn));
            panel.Children.Add(controls);
            panel.Children.Add(cacheStatus);
            main.InspectorTools.Children.Add(Controls.MakeCard(panel, cardBg, cardBorder));

            RenderUsedBySection(main.InspectorTools, assetRef, dimBrush, textBrush, accentBrush, cardBg, cardBorder);
        }

        internal void RenderTextureMediaPanel(InspectedAsset inspected)
        {
            var dimBrush = main.ThemeBrush("Dim");
            var textBrush = main.ThemeBrush("Text");
            var accentBrush = main.ThemeBrush("Accent");
            var cardBg = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C));
            var cardBorder = new SolidColorBrush(Color.FromRgb(0x38, 0x3C, 0x45));

            main.InspectorTools.Children.Add(Controls.MakeLabel(
                "Tip: Replace or resize this PNG on disk, then run Compile to reallocate atlases live without restarting.",
                dimBrush, 11, margin: new Thickness(0, 2, 0, 4)));
            RenderUsedBySection(main.InspectorTools, inspected.Media?.AssetRef, dimBrush, textBrush, accentBrush, cardBg, cardBorder);
        }

        internal void RenderShaderInspectorPanel(InspectedAsset inspected)
        {
            var dimBrush = main.ThemeBrush("Dim");
            var textBrush = main.ThemeBrush("Text");
            var accentBrush = main.ThemeBrush("Accent");
            var cardBg = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C));
            var cardBorder = new SolidColorBrush(Color.FromRgb(0x38, 0x3C, 0x45));

            var statusText = Controls.MakeLabel(
                main.GameApi.IsGameRunning() ? "Click 'Check Live Shaders' to inspect ShaderRegistry compilation state." : "Start the game with Play to inspect compiled ShaderRegistry passes.",
                dimBrush, 11, margin: new Thickness(0, 4, 0, 0));
            AutomationProperties.SetAutomationId(statusText, "P07ShaderStatusText");

            var checkBtn = Controls.MakeButton("Check Live Shaders", "P07CheckShadersButton", textBrush, enabled: main.GameApi.IsGameRunning());
            checkBtn.Click += async (_, _) =>
            {
                try
                {
                    var res = await ListShadersAsync(null, null) as JsonNode;
                    int total = res?["total"]?.GetValue<int>() ?? 0;
                    int failed = res?["failedCount"]?.GetValue<int>() ?? 0;
                    statusText.Text = $"ShaderRegistry: {total} active pass(es), {failed} failed.";
                    statusText.Foreground = failed == 0 && total > 0 ? main.ThemeBrush("Good") : main.ThemeBrush("Bad");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            var openBtn = Controls.MakeButton("Open in Code Editor", "P07OpenShaderCodeButton", textBrush, enabled: true);
            openBtn.Click += (_, _) =>
            {
                try { ((EditorApi.IHost)main).OpenCode(new JsonObject { ["file"] = inspected.Path }); }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            var panel = new StackPanel();
            panel.Children.Add(Controls.MakeHeaderBlock($"GLSL Shader · {inspected.Media?.AssetRef ?? inspected.Path}", accentBrush, checkBtn, openBtn));
            panel.Children.Add(statusText);
            main.InspectorTools.Children.Add(Controls.MakeCard(panel, cardBg, cardBorder));
        }

        internal void RenderParticleBurstBar(InspectedAsset inspected, bool expandByDefault)
        {
            var dimBrush = main.ThemeBrush("Dim");
            var textBrush = main.ThemeBrush("Text");
            var cardBg = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C));
            var cardBorder = new SolidColorBrush(Color.FromRgb(0x38, 0x3C, 0x45));

            var colorBox = Controls.MakeTextBox("P07ParticleColorBox", "#FF8822", "Hex #RRGGBB or #AARRGGBB", 74);
            var qtyBox = Controls.MakeTextBox("P07ParticleQtyBox", "20", "Quantity", 42);
            var sizeBox = Controls.MakeTextBox("P07ParticleSizeBox", "0.45", "Particle size", 44);
            var lifeBox = Controls.MakeTextBox("P07ParticleLifeBox", "1.2", "Life seconds", 44);
            var gravityBox = Controls.MakeTextBox("P07ParticleGravityBox", "0.1", "Gravity effect", 44);
            var glowBox = Controls.MakeTextBox("P07ParticleGlowBox", "160", "Glow (0..255)", 44);
            var modelCombo = new ComboBox
            {
                ItemsSource = new[] { "Cube", "Quad" },
                SelectedIndex = 0,
                Width = 68,
                Foreground = new SolidColorBrush(Color.FromRgb(0x17, 0x19, 0x1C)),
                Margin = new Thickness(0, 0, 6, 4)
            };
            AutomationProperties.SetAutomationId(modelCombo, "P07ParticleModelCombo");

            var statusText = Controls.MakeLabel("Ready to spawn particle burst ahead of player.", dimBrush, 11);
            AutomationProperties.SetAutomationId(statusText, "P07ParticleStatusText");

            var spawnBtn = Controls.MakeButton("Spawn burst", "P07SpawnParticlesButton", textBrush, enabled: main.GameApi.IsGameRunning(), margin: new Thickness(0, 12, 6, 2));
            spawnBtn.Click += async (_, _) =>
            {
                try
                {
                    var req = new JsonObject { ["color"] = colorBox.Text?.Trim() ?? "#FF8822", ["model"] = modelCombo.SelectedItem?.ToString() ?? "Cube" };
                    if (double.TryParse(qtyBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double q)) { req["minQuantity"] = q; req["maxQuantity"] = q; }
                    if (double.TryParse(sizeBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double sz)) { req["minSize"] = sz; req["maxSize"] = sz; }
                    if (double.TryParse(lifeBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double lf)) req["lifeLength"] = lf;
                    if (double.TryParse(gravityBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double gv)) req["gravityEffect"] = gv;
                    if (int.TryParse(glowBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gl)) req["glow"] = gl;
                    var res = await SpawnParticlesAsync(req) as JsonNode;
                    var pos = res?["pos"];
                    statusText.Text = $"Spawned {res?["model"]} burst ({res?["colorHex"]}) at ({pos?["x"]}, {pos?["y"]}, {pos?["z"]})";
                    statusText.Foreground = main.ThemeBrush("Good");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            var row = new WrapPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(Controls.MakeLabeledField("Color", colorBox, dimBrush));
            row.Children.Add(Controls.MakeLabeledField("Qty", qtyBox, dimBrush));
            row.Children.Add(Controls.MakeLabeledField("Size", sizeBox, dimBrush));
            row.Children.Add(Controls.MakeLabeledField("Life", lifeBox, dimBrush));
            row.Children.Add(Controls.MakeLabeledField("Grav", gravityBox, dimBrush));
            row.Children.Add(Controls.MakeLabeledField("Glow", glowBox, dimBrush));
            row.Children.Add(Controls.MakeLabeledField("Model", modelCombo, dimBrush));
            row.Children.Add(spawnBtn);

            var content = new StackPanel();
            content.Children.Add(row);
            content.Children.Add(statusText);

            var exp = new Expander
            {
                Header = "Particles · Live Burst Preview",
                Foreground = textBrush,
                IsExpanded = expandByDefault,
                Content = content
            };
            AutomationProperties.SetAutomationId(exp, "P07ParticlesExpander");
            main.InspectorTools.Children.Add(Controls.MakeCard(exp, cardBg, cardBorder));
        }

        internal void RenderUsedBySection(StackPanel host, string assetRef, Brush dimBrush, Brush textBrush, Brush accentBrush, Brush cardBg, Brush cardBorder)
        {
            if (string.IsNullOrWhiteSpace(assetRef) || string.IsNullOrEmpty(main.paths.ModDir)) return;
            var refs = MediaReferenceService.FindReferences(main.paths.ModDir, assetRef);
            var panel = new StackPanel();
            panel.Children.Add(Controls.MakeLabel($"Used by ({refs.Count} mod asset reference(s)):", accentBrush, 11, FontWeights.SemiBold, new Thickness(0, 0, 0, 3)));
            if (refs.Count == 0)
            {
                panel.Children.Add(Controls.MakeLabel("No mod blocks, items, creatures, patches, or shapes reference this asset yet.", dimBrush, 11));
            }
            else
            {
                var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
                foreach (var r in refs)
                {
                    var btn = Controls.MakeButton($"{r.Kind}: {r.Code}", null, textBrush, margin: new Thickness(0, 0, 4, 4));
                    btn.ToolTip = r.Path;
                    var capPath = r.Path;
                    btn.Click += (_, _) => main.Inspector.LoadAssetIntoInspector(capPath, focusTab: true);
                    wrap.Children.Add(btn);
                }
                panel.Children.Add(wrap);
            }
            host.Children.Add(Controls.MakeCard(panel, cardBg, cardBorder));
        }

        public Task<object> ListSounds(string domain, string filter, int limit) =>
            ListSoundsAsync(domain, filter, limit);

        async Task<object> ListSoundsAsync(string domain, string filter, int limit)
        {
            main.GameApi.RequireRunningGame("listing live sounds");
            var qs = new List<string>();
            if (!string.IsNullOrWhiteSpace(domain)) qs.Add("domain=" + Uri.EscapeDataString(domain));
            if (!string.IsNullOrWhiteSpace(filter)) qs.Add("filter=" + Uri.EscapeDataString(filter));
            if (limit > 0) qs.Add("limit=" + Math.Clamp(limit, 1, 500));
            return await main.GameApi.CallGameApiAsync(HttpMethod.Get, qs.Count > 0 ? "sounds?" + string.Join("&", qs) : "sounds");
        }

        public Task<object> PlaySound(JsonNode body) => PlaySoundAsync(body);

        internal async Task<object> PlaySoundAsync(JsonNode body)
        {
            main.GameApi.RequireRunningGame("playing a sound");
            var req = new JsonObject();
            var code = (body?["code"]?.GetValue<string>() ?? body?["sound"]?.GetValue<string>() ?? body?["location"]?.GetValue<string>())?.Trim();
            if (string.IsNullOrWhiteSpace(code))
            {
                var relPath = body?["path"]?.GetValue<string>() ?? (main.Inspector.currentAsset?.Kind == "sound" ? main.Inspector.currentAsset.Path : null);
                if (!string.IsNullOrWhiteSpace(relPath))
                {
                    main.Inspector.RequireOpenMod();
                    var inspected = AssetModel.InspectAsset(main.paths.ModDir, relPath, main.Inspector.assetHistory, main.Inspector.liveSchema, main.paths.GameDir);
                    if (inspected.Kind != "sound" || string.IsNullOrWhiteSpace(inspected.Media?.AssetRef))
                        throw new ArgumentException($"Asset '{relPath}' is not a sound asset.");
                    code = inspected.Media.AssetRef;
                }
            }
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("Specify a sound 'code' (e.g. mod:block/chime) or inspect a .ogg sound.");

            req["code"] = code;
            foreach (var k in new[] { "volume", "pitch", "range", "x", "y", "z" })
            {
                if (body?[k] != null) req[k] = body[k].DeepClone();
            }

            var res = await main.GameApi.CallGameApiAsync(HttpMethod.Post, "sound/play", req);
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Played sound {code}", "Good", $"PCM {res?["pcmBytes"] ?? 0} B");
            main.SetStatus($"Played {code}", "Good");
            return res;
        }

        public Task<object> SpawnParticles(JsonNode body) => SpawnParticlesAsync(body);

        async Task<object> SpawnParticlesAsync(JsonNode body)
        {
            main.GameApi.RequireRunningGame("spawning particles");
            var payload = body != null ? JsonNode.Parse(body.ToJsonString()) : new JsonObject();
            var res = await main.GameApi.CallGameApiAsync(HttpMethod.Post, "particles/spawn", payload);
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Spawned particle burst", "Good", $"{res?["model"]} {res?["colorHex"]}");
            main.SetStatus("Spawned particle burst", "Good");
            return res;
        }

        public Task<object> ListShaders(string domain, string filter) => ListShadersAsync(domain, filter);

        async Task<object> ListShadersAsync(string domain, string filter)
        {
            main.GameApi.RequireRunningGame("inspecting live shaders");
            var qs = new List<string>();
            if (!string.IsNullOrWhiteSpace(domain)) qs.Add("domain=" + Uri.EscapeDataString(domain));
            if (!string.IsNullOrWhiteSpace(filter)) qs.Add("filter=" + Uri.EscapeDataString(filter));
            return await main.GameApi.CallGameApiAsync(HttpMethod.Get, qs.Count > 0 ? "shaders?" + string.Join("&", qs) : "shaders");
        }
    }
}
