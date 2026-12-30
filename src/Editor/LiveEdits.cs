using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VsLive.Editor
{
    /// <summary>Code and assets reaching the running game: compile, what was applied, and what could not be.</summary>
    internal sealed class LiveEdits(MainWindow main)
    {
        internal static readonly Regex diagnosticLocation = new(@"^(?<file>.+\.cs)\((?<line>\d+),(?<column>\d+)\):",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        internal string compileState = "unavailable";
        const string EditFailedStatus = "Running · last edit not applied";
        const string EditMixedStatus = "Running · some edits failed";
        const string EditPartialStatus = "Running · partial update";
        const string EditUnsupportedStatus = "Running · unsupported edits";
        bool HasEditWarning => main.StatusText.Text is EditFailedStatus or EditMixedStatus or EditPartialStatus or EditUnsupportedStatus;
        bool CanShowEditStatus => main.StopButton.IsEnabled && !main.Game.stopping && recoveryBlocked == null &&
            main.StatusText.Text is not ("Running · live edits off" or "Stop unconfirmed · see Live edits");
        internal int editRevision;
        internal string recoveryBlocked;
        object reportedFeaturesOff;  // the game whose missing features are already in the list
        internal bool applyOnSave = true;
        bool pollingCompile, requestingCompile, settingCompileMode;
        internal long nextCompilePoll;
        int modeRevision;
        internal string[] activeMods = Array.Empty<string>();
        internal bool checkingMods;
        string CompileUrl => $"http://127.0.0.1:{main.paths.ApiPort}/compile";
        // A test run gives its own file, so that what you chose is neither used nor changed.
        string SettingsPath => Environment.GetEnvironmentVariable("VSLIVE_SETTINGS") is { Length: > 0 } own ? own : Path.Combine(main.paths.RunDir, "settings.json");

        internal void LoadCompileSettings()
        {
            try
            {
                if (File.Exists(SettingsPath))
                    applyOnSave = JsonNode.Parse(File.ReadAllText(SettingsPath))?["applyOnSave"]?.GetValue<bool>() ?? true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                main.SetStatus("Could not read editor settings: " + e.Message, "Bad");
            }
            main.ApplyOnSaveBox.IsChecked = applyOnSave;
        }

        void RememberCompileMode(bool enabled)
        {
            main.ApplyOnSaveBox.IsChecked = enabled;
            if (enabled == applyOnSave) return;
            applyOnSave = enabled;
            // An isolated test inherits the preference, but owns only its in-memory copy.
            // Both the toolbar and the live API pass through here.
            if (Checks.TestWorld.Token != null) return;
            try
            {
                Directory.CreateDirectory(main.paths.RunDir);
                var settings = File.Exists(SettingsPath) ? JsonNode.Parse(File.ReadAllText(SettingsPath)) as JsonObject : null;
                settings ??= new JsonObject();
                settings["applyOnSave"] = enabled;
                var temporary = SettingsPath + ".tmp";
                File.WriteAllText(temporary, settings.ToJsonString());
                File.Move(temporary, SettingsPath, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Could not save Apply on save", "Bad", e.Message);
            }
        }

        internal async void ApplyOnSave_Click(object sender, RoutedEventArgs e)
        {
            bool enabled = main.ApplyOnSaveBox.IsChecked == true;
            modeRevision++;
            if (main.Game.session == null)
            {
                RememberCompileMode(enabled);
                return;
            }

            settingCompileMode = true;
            main.ApplyOnSaveBox.IsEnabled = false;
            try
            {
                using var response = await GameClient.http.PostAsync(CompileUrl + "/mode", JsonBody(new { applyOnSave = enabled }));
                response.EnsureSuccessStatusCode();
                RememberCompileMode(enabled);
            }
            catch (Exception ex)
            {
                main.ApplyOnSaveBox.IsChecked = applyOnSave;
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Could not change Apply on save", "Bad", ex.Message);
            }
            finally
            {
                settingCompileMode = false;
                main.ApplyOnSaveBox.IsEnabled = recoveryBlocked == null;
            }
        }

        internal async Task PollCompile()
        {
            if (pollingCompile || Environment.TickCount64 < nextCompilePoll) return;
            pollingCompile = true;
            var game = main.Game.session;
            int revision = modeRevision;
            int editsAtRequest = editRevision;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var state = await GameClient.http.GetFromJsonAsync<JsonObject>(CompileUrl, timeout.Token);
                if (!ReferenceEquals(game, main.Game.session) || state == null) return;
                if (state["featuresOff"] is JsonArray { Count: > 0 } off && reportedFeaturesOff != game)
                {
                    reportedFeaturesOff = game;
                    foreach (var feature in off)
                        main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "The game changed", "Bad", feature.GetValue<string>());
                }
                if (state["recoveryBlocked"] is JsonValue reason)
                {
                    if (recoveryBlocked == null)
                    {
                        recoveryBlocked = reason.GetValue<string>();
                        main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Live edits blocked", "Bad", recoveryBlocked);
                        main.OpenModButton.IsEnabled = main.ApplyOnSaveBox.IsEnabled = false;
                    }
                    SetCompileState("blocked");
                    main.Release.UpdatePackageButton();
                    if (main.StopButton.IsEnabled) main.SetStatus("Live edits blocked", "Bad");
                    return;
                }
                if (recoveryBlocked != null)
                {
                    // The world is back as it was before the mod that failed.
                    recoveryBlocked = null;
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Live edits work again", "Good", null);
                    main.OpenModButton.IsEnabled = main.ApplyOnSaveBox.IsEnabled = true;
                    main.SetStatus("Live edits work again", "Good");
                    main.Release.UpdatePackageButton();
                }
                if (!settingCompileMode && revision == modeRevision)
                    RememberCompileMode(state["applyOnSave"].GetValue<bool>());
                // A log report can arrive while this request is in flight.
                // Never repaint newer results from an earlier aggregate snapshot.
                if (editsAtRequest != editRevision) return;
                var mods = state["mods"].AsArray().Where(m => m["inWorld"].GetValue<bool>()).ToList();
                activeMods = mods.Select(m => (string)m["mod"]).ToArray();
                if (activeMods.Any(m => !main.Files.openModDirs.ContainsKey(m)))
                {
                    try
                    {
                        var live = await GameClient.http.GetFromJsonAsync<JsonObject>($"http://127.0.0.1:{main.paths.ApiPort}/live", timeout.Token);
                        if (live?["mods"] is JsonArray liveMods)
                        {
                            foreach (var lm in liveMods)
                            {
                                var mName = lm?["mod"]?.GetValue<string>();
                                var mSrc = lm?["src"]?.GetValue<string>();
                                if (!string.IsNullOrWhiteSpace(mName) && !string.IsNullOrWhiteSpace(mSrc) && Directory.Exists(mSrc))
                                    main.Files.openModDirs[mName] = Path.GetFullPath(mSrc);
                            }
                        }
                    }
                    catch { }
                }
                if (state["inWorld"].GetValue<bool>() && main.StatusText.Text == "Loading the world…")
                    main.SetStatus("Running", "Good");
                int pending = mods.Sum(m => Math.Max(m["pending"]["code"].AsArray().Count,
                    m["pending"]["rebuild"].GetValue<bool>() ? 1 : 0) + m["pending"]["content"].AsArray().Count);
                if (requestingCompile || state["compiling"].GetValue<bool>()) SetCompileState("compiling");
                else if (!state["inWorld"].GetValue<bool>()) SetCompileState("unavailable");
                else if (CompileProblem(mods.Select(m => (string)m["result"])) is { } problem)
                    ShowCompileProblem(problem, mods.Any(m => (string)m["result"] == "applied"));
                else if (pending > 0) SetCompileState("pending", pending);
                else
                {
                    SetCompileState("up to date");
                    // Exact undo emits no applied generation. Only retire the
                    // edit warning on a clean, current poll covering every active mod.
                    if (mods.Count > 0 && mods.All(m => (string)m["result"] is "applied" or "up to date"))
                    {
                        main.Problems.ClearCompileProblems();
                        if (HasEditWarning && CanShowEditStatus)
                            main.SetStatus("Running · up to date", "Good");
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                if (ReferenceEquals(game, main.Game.session) && !requestingCompile && editsAtRequest == editRevision)
                    SetCompileState("unavailable");
            }
            finally
            {
                nextCompilePoll = Environment.TickCount64 + 750;
                pollingCompile = false;
            }
        }

        // The toolbar and status light share the same severity order.
        static string CompileProblem(IEnumerable<string> results)
        {
            string problem = null;
            foreach (var result in results)
            {
                if (result == "partial") return "partial";
                if (result == "unsupported") problem = "unsupported";
                if (result is "failed" or "refused") problem ??= "failed";
            }
            return problem;
        }

        internal void ShowCompileProblem(string problem, bool peerApplied = false)
        {
            if (!requestingCompile) SetCompileState(problem);
            if (!CanShowEditStatus) return;
            main.SetStatus(problem switch
            {
                "partial" => EditPartialStatus,
                "unsupported" => EditUnsupportedStatus,
                _ => peerApplied ? EditMixedStatus : EditFailedStatus
            }, "Bad");
        }

        internal void AppliedEdit()
        {
            // An individual method update says nothing about the other active
            // mods or the content step. Only a fresh clean poll clears a warning.
            if (HasEditWarning || !CanShowEditStatus) return;
            main.SetStatus($"Running · {main.Game.generation} live edit{(main.Game.generation == 1 ? "" : "s")} applied", "Good");
        }

        internal void SetCompileState(string state, int pending = 0)
        {
            if (recoveryBlocked != null) state = "blocked";
            compileState = state;
            main.CompileButton.IsEnabled = state is not ("unavailable" or "compiling" or "blocked");
            main.CompileOneButton.IsEnabled = main.CompileButton.IsEnabled;
            main.CompileOneButton.Visibility = activeMods.Length > 1 && state != "unavailable" ? Visibility.Visible : Visibility.Collapsed;
            (main.CompileText.Text, main.CompileText.Foreground) = state switch
            {
                "blocked" => ("Blocked", (Brush)main.FindResource("Bad")),
                "compiling" => ("Compiling…", (Brush)main.FindResource("Dim")),
                "failed" => ("✕ Compile", (Brush)main.FindResource("Bad")),
                "partial" => ("Partial · Retry", (Brush)main.FindResource("Bad")),
                "unsupported" => ("Unsupported", (Brush)main.FindResource("Bad")),
                "pending" => ($"● Compile ({pending})", Brushes.Goldenrod),
                "up to date" => ("✓ Compile", (Brush)main.FindResource("Good")),
                _ => ("Compile", (Brush)main.FindResource("Dim")),
            };
            main.CompileButton.ToolTip = state is "failed" or "partial" or "unsupported" ? "Compile incomplete. See Live edits for details." : "Apply pending changes in all active mods";
            main.Release.UpdatePackageButton();
        }

        // The game API reads Content-Length. Send a buffered body even for the mode switch.
        internal static StringContent JsonBody(object value) => new(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json");

        internal void CompileOne_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu { PlacementTarget = main.CompileOneButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            foreach (var mod in activeMods)
            {
                var item = new MenuItem { Header = $"Compile {mod}" };
                item.Click += async (_, _) => await CompileMods(mod);
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
            var check = new MenuItem { Header = checkingMods ? "Checking mods…" : "Check server compatibility…",
                IsEnabled = !checkingMods, ToolTip = "Test the saved sources together on a separate local server" };
            check.Click += async (_, _) => await CheckMods();
            menu.Items.Add(check);
            menu.IsOpen = true;
        }

        internal async Task CheckMods()
        {
            if (main.Game.session == null || checkingMods) return;
            var game = main.Game.session;
            checkingMods = true;
            string Time() => DateTime.Now.ToString("HH:mm:ss");
            main.AddEntry(Time(), "Checking server compatibility", "Dim", "Testing saved mods in a separate world. Client behavior is untested.");
            try
            {
                using var response = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/compatibility", JsonBody(new { }));
                response.EnsureSuccessStatusCode();
                var report = await response.Content.ReadFromJsonAsync<JsonObject>();
                if (!ReferenceEquals(game, main.Game.session)) return;
                var result = (string)report["result"];
                var entry = main.AddEntry(Time(), $"Server check · {result}", result == "passed" ? "Good" : "Bad", null);
                foreach (var pair in report["selected"].AsObject()) entry.AddDetail($"{pair.Key} {pair.Value}");
                foreach (var error in report["errors"].AsArray()) entry.AddDetail((string)error);
                if (report["orderChanged"].GetValue<bool>())
                {
                    entry.AddDetail("Live · " + string.Join(", ", report["live"].AsArray()));
                    entry.AddDetail("Server · " + string.Join(", ", report["ordinary"].AsArray()));
                }
                if (report["pid"] != null) entry.AddDetail((string)report["profile"]);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                if (ReferenceEquals(game, main.Game.session)) main.AddEntry(Time(), "Server check · inconclusive", "Bad", ex.Message);
            }
            finally { checkingMods = false; }
        }

        internal async void Compile_Click(object sender, RoutedEventArgs e) => await CompileMods(null);

        async Task CompileMods(string mod)
        {
            if (main.Game.session == null || requestingCompile || recoveryBlocked != null) return;
            var game = main.Game.session;
            requestingCompile = true;
            SetCompileState("compiling");
            try
            {
                using var response = await GameClient.http.PostAsync(CompileUrl, JsonBody(new { mod }));
                response.EnsureSuccessStatusCode(); // The core writes the report to Live edits for all callers.
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(game, main.Game.session))
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Compile did not complete", "Bad", ex.Message);
            }
            finally
            {
                requestingCompile = false;
                nextCompilePoll = 0;
                if (ReferenceEquals(game, main.Game.session)) await PollCompile();
            }
        }

        internal void AddCompileReport(string time, string json)
        {
            using var report = JsonDocument.Parse(json);
            var modsArray = report.RootElement.GetProperty("mods");
            main.Problems.UpdateCompileProblems(modsArray);
            var mods = modsArray.EnumerateArray();
            editRevision++;
            var active = mods.Where(m => m.TryGetProperty("inWorld", out var activeFlag) && activeFlag.ValueKind == JsonValueKind.True)
                .Select(m => m.GetProperty("result").GetString()).ToArray();
            if (CompileProblem(active) is { } problem)
                ShowCompileProblem(problem, active.Contains("applied"));
            foreach (var mod in mods)
            {
                string modName = mod.GetProperty("mod").GetString();
                string result = mod.GetProperty("result").GetString();
                var entry = main.AddEntry(time, $"Compile · {modName} · {result}",
                    result is "failed" or "refused" or "partial" or "unsupported" ? "Bad" : result == "applied" ? "Good" : "Dim", null);
                foreach (var finding in mod.GetProperty("doctor").EnumerateArray()) entry.AddDetail(finding.GetString());
                foreach (string phase in new[] { "code", "content" })
                {
                    var step = mod.GetProperty(phase);
                    var outcome = step.GetProperty("result").GetString();
                    entry.AddDetail($"{(phase == "code" ? "Code" : "Content")} · {outcome}");
                    if (step.GetProperty("detail").GetString() is { } detail && (outcome != "failed" || phase == "content")) entry.AddDetail(detail);
                    foreach (var error in step.GetProperty("errors").EnumerateArray()) AddDiagnostic(entry, error.GetString(), modName);
                }
            }
        }

        void AddDiagnostic(EditEntry entry, string error, string modName = null)
        {
            var where = diagnosticLocation.Match(error);
            if (!where.Success)
            {
                entry.AddDetail(error);
                return;
            }
            var path = where.Groups["file"].Value;
            var line = where.Groups["line"].Value;
            var column = where.Groups["column"].Value;
            entry.AddDetail(error, () =>
            {
                try
                {
                    var full = Path.GetFullPath(path);
                    if (new Uri(full).IsUnc || !File.Exists(full)) throw new FileNotFoundException(null, full);
                    main.Code.OpenInCode(full, int.Parse(line), int.Parse(column), modHint: modName);
                }
                catch (Exception ex) { main.SetStatus($"Could not open diagnostic in {main.Code.ActiveIde().Name}: " + ex.Message, "Bad"); }
            }, $"Double-click to open this error in {main.Code.ActiveIde().Name}");
        }

        async Task<object> TriggerCompileCoreAsync(System.Text.Json.Nodes.JsonNode body)
        {
            if (main.Game.session == null || main.Game.session.HasExited)
                throw new InvalidOperationException("Start the game with Play before compiling.");
            if (recoveryBlocked != null)
                throw new InvalidOperationException(recoveryBlocked);
            var payload = new System.Text.Json.Nodes.JsonObject();
            if (body?["mod"] is System.Text.Json.Nodes.JsonValue mv && mv.TryGetValue(out string m) && !string.IsNullOrWhiteSpace(m))
                payload["mod"] = m;
            using var response = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/compile", JsonBody(payload));
            var raw = await response.Content.ReadAsStringAsync();
            System.Text.Json.Nodes.JsonNode parsed = null;
            try { parsed = string.IsNullOrWhiteSpace(raw) ? new System.Text.Json.Nodes.JsonObject() : System.Text.Json.Nodes.JsonNode.Parse(raw); }
            catch (System.Text.Json.JsonException) { }
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException((string)parsed?["error"] ?? (string.IsNullOrWhiteSpace(raw) ? $"Compile failed ({(int)response.StatusCode})." : raw));
            nextCompilePoll = 0;
            _ = PollCompile();
            return parsed;
        }
        public Task<object> TriggerCompile(System.Text.Json.Nodes.JsonNode body) => TriggerCompileCoreAsync(body);
    }
}
