using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VsLive.Checks;

namespace VsLive.Editor
{
    /// <summary>The game inside the editor: start and stop it, show it in the viewport, and read its logs.</summary>
    internal sealed class GamePanel(MainWindow main)
    {
        internal void FitViewport()
        {
            if (!main.GameArea.IsVisible || !main.Workspace.IsAncestorOf(main.GameArea)) return;
            var point = main.GameArea.TranslatePoint(new Point(), main.Workspace);
            var inset = new Thickness(point.X, point.Y, 0, 0);
            if (main.ViewportHost.Margin != inset) main.ViewportHost.Margin = inset;
            if (main.ViewportHost.Width != main.GameArea.ActualWidth) main.ViewportHost.Width = main.GameArea.ActualWidth;
            if (main.ViewportHost.Height != main.GameArea.ActualHeight) main.ViewportHost.Height = main.GameArea.ActualHeight;
        }
        internal GameSession session;
        internal GameViewport viewport;
        internal LogTail liveTail, gameTail, serverTail;
        internal int generation;
        internal bool closingAfterStop, stopping;
        IntPtr waitingToEmbed;
        internal string entryError, confirmation;
        string lastEnd;   // why the last game is no longer there
        internal string viewportMode = "none";
        string viewportHandles = "move";
        internal System.Text.Json.Nodes.JsonNode viewportCamera;
        bool debugOverlayEnabled;
        internal string activeJoinAddress;
        internal bool IsJoinSession => !string.IsNullOrEmpty(activeJoinAddress);

        internal object ViewportClientRectPx()
        {
            if (viewport == null || main.ViewportHost == null || !main.ViewportHost.IsVisible ||
                main.ViewportHost.ActualWidth < 4 || main.ViewportHost.ActualHeight < 4)
                return null;
            try
            {
                var bounds = main.ViewportHost.TransformToAncestor(main)
                    .TransformBounds(new Rect(0, 0, main.ViewportHost.ActualWidth, main.ViewportHost.ActualHeight));
                var dpi = VisualTreeHelper.GetDpi(main);
                int x = Math.Max(0, (int)Math.Round(bounds.X * dpi.DpiScaleX));
                int y = Math.Max(0, (int)Math.Round(bounds.Y * dpi.DpiScaleY));
                int width = Math.Max(0, (int)Math.Round(bounds.Width * dpi.DpiScaleX));
                int height = Math.Max(0, (int)Math.Round(bounds.Height * dpi.DpiScaleY));
                return width > 4 && height > 4 ? new { x, y, width, height } : null;
            }
            catch { return null; }
        }

        public async Task<object> Play(string world, string playStyle, string join, string password, string[] addModPaths, bool? loadOpenMod)
        {
            if (Waiting && waitsFor is { } still) return StartsByItself(still);
            if (session != null || !main.PlayButton.IsEnabled) return new { started = false, reason = "the game is already running or starting" };
            if (!string.IsNullOrWhiteSpace(world)) main.WorldBox.Text = world;
            if (!string.IsNullOrWhiteSpace(playStyle)) main.paths.PlayStyle = EditorPaths.NormalizePlayStyle(playStyle);
            // A game that waits for its turn starts by itself. Whoever asked for it need not hold the line until then.
            var starting = StartPlay(null, join, password, addModPaths, loadOpenMod);
            while (!starting.IsCompleted && (waitsFor == null || waitedSince.Elapsed < TimeSpan.FromSeconds(10))) await Task.WhenAny(starting, Task.Delay(250));
            if (starting.IsCompleted) await starting;
            else if (waitsFor is { } what) return StartsByItself(what);
            var problems = main.Problems.lastCheck?.Where(f => f.Severity == VsLive.Checks.Severity.Error).Select(f => f.ToString()).ToList();
            return new { started = session != null && !session.HasExited, mode = IsJoinSession ? "join" : "singleplayer", join = activeJoinAddress, world = main.WorldBox.Text, playStyle = main.paths.PlayStyle, reason = entryError ?? (session == null ? lastEnd : null), problems };
        }

        object StartsByItself(string what) => new { started = true, waiting = what, world = main.WorldBox.Text, reason = $"It starts by itself: {what}." };

        public async Task<object> Stop()
        {
            if (await CallOff()) return new { stopped = true, reason = "the game was waiting for its turn to start" };
            if (session == null) return new { stopped = false, reason = "the game is not running" };
            var reason = await StopGameAsync();
            return new { stopped = reason == null, reason };
        }

        // ---------------------------------------------------------------- play / stop

        internal async void Play_Click(object sender, RoutedEventArgs e) => await StartPlay();

        internal async void ConfirmSources_Click(object sender, RoutedEventArgs e) => await StartPlay(confirmation);

        internal void ClearEntryError()
        {
            if (entryError != null) main.PlaceholderText.Text = "Press Play to start Vintage Story inside the editor.";
            entryError = confirmation = null;
            main.ConfirmSources.Visibility = Visibility.Collapsed;
        }

        void RefuseEntry(string message, string token = null)
        {
            entryError = message;
            confirmation = token;
            main.PlaceholderText.Text = message;
            main.ConfirmSources.Visibility = token == null ? Visibility.Collapsed : Visibility.Visible;
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "World entry blocked", "Bad", message);
            main.SetStatus("World entry blocked", "Bad");
            main.PlayButton.IsEnabled = true;
        }

        /// <summary>What a game that is about to start waits for, or null.</summary>
        internal volatile string waitsFor;
        readonly System.Diagnostics.Stopwatch waitedSince = new();
        System.Threading.CancellationTokenSource calledOff;
        VsLive.Checks.LoadingTurn turn;

        /// <summary>A game was asked for and has not started: it waits for its turn.</summary>
        internal bool Waiting => calledOff != null;

        /// <summary>Calls such a game off, and returns when Play can be pressed again. False when none was waiting.</summary>
        internal async Task<bool> CallOff()
        {
            if (calledOff is not { } waiting) return false;
            waiting.Cancel();
            while (!main.PlayButton.IsEnabled) await Task.Delay(50);
            return true;
        }

        /// <summary>False when it was called off while it waited.</summary>
        async Task<bool> WaitForTurn()
        {
            EndTurn();
            using var off = calledOff = new System.Threading.CancellationTokenSource();
            waitedSince.Restart();
            try
            {
                turn = await VsLive.Checks.LoadingTurn.Take(main.paths.Headless, what =>
                {
                    waitsFor = what;
                    main.Dispatcher.InvokeAsync(() =>
                    {
                        if (waitsFor == null) return;
                        main.SetStatus("Waiting to start: " + what, "Dim");
                        main.PlaceholderText.Text = "Waiting to start: " + what + ".";
                    });
                }, off.Token);
                if (waitsFor != null)
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Waited {waitedSince.Elapsed.TotalSeconds:0} s before the game started", "Dim", $"Because {waitsFor}. Games on one computer load one after another.");
                if (off.IsCancellationRequested) EndTurn();   // in the moment between the turn and here
                return turn != null;
            }
            finally { waitsFor = null; calledOff = null; }
        }

        /// <summary>The world is there, or the game is gone: the next game may load.</summary>
        void EndTurn()
        {
            turn?.Dispose();
            turn = null;
        }

        async Task StartPlay(
            string consent = null,
            string joinOverride = null,
            string joinPasswordOverride = null,
            IReadOnlyList<string> extraModPaths = null,
            bool? loadOpenModOverride = null)
        {
            if (session != null || !main.PlayButton.IsEnabled) return;
            ClearEntryError();
            lastEnd = null;
            main.Problems.ClearCompileProblems();
            main.PlayButton.IsEnabled = false;
            main.EditList.Items.Clear();
            main.LiveLogBox.Clear(); main.GameLogBox.Clear(); main.ServerLogBox.Clear();
            main.Release.lastPackage = null;
            generation = 0;
            lastCrash = null;

            string rawJoin = !string.IsNullOrWhiteSpace(joinOverride) ? joinOverride : main.paths.JoinAddress;
            string joinTarget = null;
            if (!string.IsNullOrWhiteSpace(rawJoin))
            {
                try { joinTarget = VsLive.Checks.LoopbackAddress.NormalizeOrThrow(rawJoin); }
                catch (Exception ex) { main.Problems.ApplyDoctorFindings(null); RefuseEntry(ex.Message); return; }
            }

            bool runDoctor = joinTarget == null || (loadOpenModOverride ?? main.paths.ExplicitMod);
            if (runDoctor)
            {
                // The Mod Doctor: mistakes made once are caught here, before they reach the game (src/Checks).
                try { main.Problems.lastCheck = VsLive.Checks.ModDoctor.Check(main.paths.ModDir); }
                catch (Exception ex) { main.Problems.ApplyDoctorFindings(null); RefuseEntry($"Cannot check {main.paths.ModDir}. {ex.Message}"); return; }
                main.Problems.ApplyDoctorFindings(main.Problems.lastCheck);
                foreach (var f in main.Problems.lastCheck)
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Check {f.Rule}: {f.File}", f.Severity == VsLive.Checks.Severity.Error ? "Bad" : "Dim", f.Advice);
                int errors = main.Problems.lastCheck.Count(f => f.Severity == VsLive.Checks.Severity.Error);
                if (errors > 0)
                {
                    RefuseEntry(string.Join("\n", main.Problems.lastCheck.Where(f => f.Severity == VsLive.Checks.Severity.Error)));
                    return;
                }
            }
            else
            {
                main.Problems.lastCheck = new List<VsLive.Checks.Finding>();
                main.Problems.ApplyDoctorFindings(main.Problems.lastCheck);
            }

            if (!await WaitForTurn())
            {
                main.PlayButton.IsEnabled = true;
                main.PlaceholderText.Text = "Press Play to start Vintage Story inside the editor.";
                main.SetStatus("Not started", "Dim");
                return;
            }
            try
            {
                main.startedAt = DateTime.Now;
                var secret = GameClient.GenerateOrInheritGameSecret();
                GameClient.activeGameSecret = secret;
                if (joinTarget != null)
                {
                    if (!main.paths.ExplicitDataPath)
                    {
                        main.paths.DataPath = Path.Combine(main.paths.RunDir, "join-" + Guid.NewGuid().ToString("N")[..8], "data");
                        main.paths.GameLogs = Path.Combine(main.paths.DataPath, "Logs");
                    }
                    activeJoinAddress = joinTarget;
                    main.WorldBox.Text = joinTarget;
                    bool includeOpenMod = loadOpenModOverride ?? main.paths.ExplicitMod;
                    var combinedMods = main.paths.AddModPaths.Concat(extraModPaths ?? Array.Empty<string>()).ToList();
                    var pw = joinPasswordOverride ?? main.paths.JoinPassword;
                    main.SetStatus($"Joining {joinTarget}…", "Dim");
                    session = await Task.Run(() => GameSession.StartJoin(main.paths, joinTarget, pw, combinedMods, includeOpenMod, secret));
                }
                else
                {
                    if (!main.paths.ExplicitDataPath)
                    {
                        main.paths.DataPath = Path.Combine(main.paths.RunDir, "data");
                        main.paths.GameLogs = Path.Combine(main.paths.DataPath, "Logs");
                    }
                    activeJoinAddress = null;
                    main.SetStatus("Starting the game…", "Dim");
                    string world = main.WorldBox.Text.Trim();
                    bool initialApplyOnSave = main.Edits.applyOnSave;
                    session = await Task.Run(() => GameSession.Start(main.paths, world, initialApplyOnSave, consent, secret));
                }
            }
            catch (Exception ex)
            {
                EndTurn();
                GameClient.activeGameSecret = null;
                activeJoinAddress = null;
                RefuseEntry("Could not start: " + ex.Message);
                return;
            }
            liveTail = new LogTail(main.paths.LiveLog, skipExisting: false);
            gameTail = new LogTail(Path.Combine(main.paths.GameLogs, "client-main.log"), skipExisting: true);
            serverTail = new LogTail(Path.Combine(main.paths.GameLogs, "server-main.log"), skipExisting: true);
            main.poll.Start();
            main.StopButton.IsEnabled = true;
            if (IsJoinSession)
            {
                main.OpenModButton.IsEnabled = main.ApplyOnSaveBox.IsEnabled = main.CompileButton.IsEnabled = main.PackageButton.IsEnabled = false;
                main.SetStatus($"Joining {activeJoinAddress}…", "Dim");
                main.PlaceholderText.Text = $"Connecting to {activeJoinAddress}…";
            }
            else
            {
                main.SetStatus("Starting the game…", "Dim");
                main.PlaceholderText.Text = "Starting Vintage Story…";
            }

            var starting = session;
            // Its first start, or a full computer, can take minutes. As long as it lives its window may still come, and has to be shown.
            var usual = main.PlaceholderText.Text;
            var window = await starting.WaitForWindowAsync(TimeSpan.FromSeconds(45));
            while (window == IntPtr.Zero && session == starting && !starting.HasExited)
            {
                main.PlaceholderText.Text = "The game has not opened its window yet. A full computer, or a virus scanner that sees the game for the first time, " +
                    "can take minutes. It appears here by itself. Stop ends it.";
                window = await starting.WaitForWindowAsync(TimeSpan.FromSeconds(5));
            }
            if (session != starting) return;
            if (starting.HasExited) { OnGameEnded(); return; }
            main.PlaceholderText.Text = usual;
            // The game must not be resized while it loads its shaders, so it loads out of sight
            // and moves into the viewport once the world is in (see OnGameLogLine).
            Native.Park(window);
            if (main.paths.Headless) Native.ApplyHeadlessWindowStyle(window);
            waitingToEmbed = window;
            main.SetStatus(IsJoinSession ? $"Joining {activeJoinAddress}…" : "Loading the world…", "Dim");
        }

        void EmbedGame()
        {
            if (waitingToEmbed == IntPtr.Zero || session == null || session.HasExited) return;
            viewport = new GameViewport(waitingToEmbed);
            waitingToEmbed = IntPtr.Zero;
            main.ViewportHost.Child = viewport;
            main.ViewportPlaceholder.Visibility = Visibility.Collapsed;
            main.PopOutButton.IsEnabled = true;
            viewportMode = "free";
            UpdateViewportModeUi();
            main.Inspector.UpdateInspectorActionButtons();
            if (IsJoinSession)
            {
                main.SetStatus($"Joined {activeJoinAddress}", "Good");
                return;
            }
            _ = main.Inspector.RefreshLiveSchemaAsync();
            _ = main.World.RefreshWorldTabAsync();
        }
        internal VsLive.Checks.Crash lastCrash;
        internal IntPtr poppedOut;

        internal void PopOut_Click(object sender, RoutedEventArgs e) => SetPoppedOut(poppedOut == IntPtr.Zero);

        internal async void Eject_Click(object sender, RoutedEventArgs e)
        {
            var next = string.Equals(viewportMode, "eject", StringComparison.OrdinalIgnoreCase) ? "free" : "eject";
            await SetViewportSafeAsync(new System.Text.Json.Nodes.JsonObject { ["mode"] = next });
        }

        internal async void PossessHere_Click(object sender, RoutedEventArgs e)
        {
            await SetViewportSafeAsync(new System.Text.Json.Nodes.JsonObject
            {
                ["mode"] = "free",
                ["movePlayerToCamera"] = true,
            });
        }

        /// <summary>Another click on the chosen one takes the arrows away.</summary>
        internal async void ChooseHandles(string which) =>
            await SetViewportSafeAsync(new System.Text.Json.Nodes.JsonObject { ["handles"] = viewportHandles == which ? "off" : which });

        internal async void Gizmos_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await SetDebugOverlayCoreAsync(new System.Text.Json.Nodes.JsonObject { ["enabled"] = !debugOverlayEnabled });
            }
            catch (Exception ex) { main.SetStatus("Gizmos toggle failed: " + ex.Message, "Bad"); }
        }

        void UpdateViewportModeUi()
        {
            if (main.EjectButton == null || main.EjectText == null || main.PossessHereButton == null) return;
            bool running = session != null && !session.HasExited && (viewport != null || poppedOut != IntPtr.Zero);
            main.EjectButton.IsEnabled = running;
            bool ejected = running && string.Equals(viewportMode, "eject", StringComparison.OrdinalIgnoreCase);
            main.EjectText.Text = ejected ? "Possess (F8)" : "Eject (F8)";
            main.PossessHereButton.Visibility = ejected ? Visibility.Visible : Visibility.Collapsed;
            foreach (var (button, which) in new[] { (main.MoveHandlesButton, "move"), (main.TurnHandlesButton, "turn"), (main.BoxHandlesButton, "box") })
            {
                button.Visibility = main.PossessHereButton.Visibility;
                if (viewportHandles == which) button.Background = new SolidColorBrush(Color.FromRgb(0x2F, 0x6B, 0x3A));
                else button.ClearValue(Control.BackgroundProperty);
            }
            if (main.GizmosButton != null && main.GizmosText != null)
            {
                main.GizmosButton.IsEnabled = running;
                bool active = running && debugOverlayEnabled;
                main.GizmosText.Text = active ? "Gizmos: On" : "Gizmos";
                if (active)
                    main.GizmosButton.Background = new SolidColorBrush(Color.FromRgb(0x2F, 0x6B, 0x3A));
                else
                    main.GizmosButton.ClearValue(Control.BackgroundProperty);
            }
        }

        void ApplyViewportNode(System.Text.Json.Nodes.JsonNode node)
        {
            if (node == null) return;
            if (node["mode"] is System.Text.Json.Nodes.JsonValue mv && mv.TryGetValue(out string m) && !string.IsNullOrWhiteSpace(m))
                viewportMode = m.ToLowerInvariant();
            if (node["camera"] != null)
                viewportCamera = node["camera"].DeepClone();
            if (node["handles"] is System.Text.Json.Nodes.JsonValue hv && hv.TryGetValue(out string handles)) viewportHandles = handles;
            UpdateViewportModeUi();
        }

        void SyncViewportModeFromLog(string rawMode)
        {
            if (string.IsNullOrWhiteSpace(rawMode)) return;
            var word = rawMode.Trim().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(word)) return;
            viewportMode = word.ToLowerInvariant();
            UpdateViewportModeUi();
        }

        internal async Task SetViewportSafeAsync(System.Text.Json.Nodes.JsonObject body)
        {
            try { await SetViewportCoreAsync(body); }
            catch (Exception ex) { main.SetStatus("Viewport control failed: " + ex.Message, "Bad"); }
        }

        async Task<object> GetViewportCoreAsync()
        {
            if (session == null || session.HasExited)
                throw new InvalidOperationException("Start the game with Play before inspecting the viewport.");
            var raw = await GameClient.http.GetStringAsync($"http://127.0.0.1:{main.paths.ApiPort}/viewport");
            var node = System.Text.Json.Nodes.JsonNode.Parse(raw);
            ApplyViewportNode(node);
            return node;
        }

        async Task<object> SetViewportCoreAsync(System.Text.Json.Nodes.JsonNode body)
        {
            if (session == null || session.HasExited)
                throw new InvalidOperationException("Start the game with Play before controlling the viewport.");
            using var reply = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/viewport", LiveEdits.JsonBody(body ?? new System.Text.Json.Nodes.JsonObject()));
            var raw = await reply.Content.ReadAsStringAsync();
            System.Text.Json.Nodes.JsonNode parsed = null;
            try { parsed = string.IsNullOrWhiteSpace(raw) ? null : System.Text.Json.Nodes.JsonNode.Parse(raw); }
            catch (System.Text.Json.JsonException) { }
            if (!reply.IsSuccessStatusCode)
                throw new InvalidOperationException((string)parsed?["error"] ?? (string.IsNullOrWhiteSpace(raw) ? $"Viewport request failed ({(int)reply.StatusCode})." : raw));
            ApplyViewportNode(parsed);
            return parsed;
        }

        async Task<object> GetDebugOverlayCoreAsync()
        {
            if (session == null || session.HasExited)
                throw new InvalidOperationException("Start the game with Play before inspecting debug gizmos.");
            var raw = await GameClient.http.GetStringAsync($"http://127.0.0.1:{main.paths.ApiPort}/debug/overlay");
            var node = System.Text.Json.Nodes.JsonNode.Parse(raw);
            if (node?["enabled"] is System.Text.Json.Nodes.JsonValue ev && ev.TryGetValue(out bool en))
            {
                debugOverlayEnabled = en;
                UpdateViewportModeUi();
            }
            return node;
        }

        async Task<object> SetDebugOverlayCoreAsync(System.Text.Json.Nodes.JsonNode body)
        {
            if (session == null || session.HasExited)
                throw new InvalidOperationException("Start the game with Play before toggling debug gizmos.");
            using var reply = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/debug/overlay", LiveEdits.JsonBody(body ?? new System.Text.Json.Nodes.JsonObject()));
            var raw = await reply.Content.ReadAsStringAsync();
            System.Text.Json.Nodes.JsonNode parsed = null;
            try { parsed = string.IsNullOrWhiteSpace(raw) ? null : System.Text.Json.Nodes.JsonNode.Parse(raw); }
            catch (System.Text.Json.JsonException) { }
            if (!reply.IsSuccessStatusCode)
                throw new InvalidOperationException((string)parsed?["error"] ?? (string.IsNullOrWhiteSpace(raw) ? $"Debug overlay request failed ({(int)reply.StatusCode})." : raw));
            if (parsed?["enabled"] is System.Text.Json.Nodes.JsonValue ev && ev.TryGetValue(out bool en))
            {
                debugOverlayEnabled = en;
                UpdateViewportModeUi();
            }
            return parsed;
        }

        public Task<object> GetViewport() => GetViewportCoreAsync();
        public Task<object> SetViewport(System.Text.Json.Nodes.JsonNode body) => SetViewportCoreAsync(body);
        public Task<object> GetDebugOverlay() => GetDebugOverlayCoreAsync();
        public Task<object> SetDebugOverlay(System.Text.Json.Nodes.JsonNode body) => SetDebugOverlayCoreAsync(body);

        /// <summary>The game leaves the viewport for its own maximized window, or docks back.</summary>
        object SetPoppedOut(bool popOut)
        {
            if (popOut && viewport != null)
            {
                var oldViewport = viewport;
                poppedOut = oldViewport.Game;
                Native.Unembed(poppedOut, main.paths.Headless);          // unparent first, so removing the host leaves the game alive
                main.ViewportHost.Child = null;
                viewport = null;
                oldViewport.Dispose();
                main.PlaceholderText.Text = "The game is in its own window.\nPress Dock to bring it back.";
                main.ViewportPlaceholder.Visibility = Visibility.Visible;
                main.PopOutText.Text = "⧉  Dock";
            }
            else if (!popOut && poppedOut != IntPtr.Zero && Native.IsWindow(poppedOut))
            {
                viewport = new GameViewport(poppedOut);
                poppedOut = IntPtr.Zero;
                main.ViewportHost.Child = viewport;
                main.ViewportPlaceholder.Visibility = Visibility.Collapsed;
                main.PopOutText.Text = "⧉  Pop out";
            }
            return new { poppedOut = poppedOut != IntPtr.Zero, inViewport = viewport != null };
        }

        public Task<object> PopOut(bool popOut) => Task.FromResult(SetPoppedOut(popOut));

        static bool IsSameCrash(VsLive.Checks.Crash a, VsLive.Checks.Crash b) =>
            a != null && b != null && a.At == b.At && string.Equals(a.Error, b.Error, StringComparison.Ordinal);

        void ScheduleFatalCrashCheck()
        {
            var launchedAt = main.startedAt;
            main.Dispatcher.InvokeAsync(async () =>
            {
                await Task.Delay(1000);
                if (launchedAt != main.startedAt) return;
                var found = CrashLog.Latest(main.paths.GameLogs, main.startedAt);
                if (found == null || IsSameCrash(lastCrash, found)) return;
                lastCrash = found;
                EndTurn();   // it can stand there with its last words until somebody closes it
                var said = CrashLog.Describe(found);
                main.AddEntry(found.At.ToString("HH:mm:ss"), "The game crashed", "Bad", said + "\n" + string.Join("\n", found.Frames));
                main.SetStatus(said, "Bad");
                main.PlaceholderText.Text = said;
            });
        }

        void OnServerLogLine(string line)
        {
            if (line.Contains("[Fatal]")) ScheduleFatalCrashCheck();
        }

        void OnGameLogLine(string line)
        {
            // A thread crash logs [Fatal] and holds the game on a modal dialog; it writes no client-crash.log
            //. Report it now, once its exception lines are in.
            if (line.Contains("[Fatal]")) ScheduleFatalCrashCheck();
            bool there = line.Contains("Received level finalize");
            if (there) EndTurn();
            if (waitingToEmbed == IntPtr.Zero) return;
            // "11.12.2026 19:10:16 [Notification] Received level finalize" -> show the message as progress.
            int tag = line.IndexOf("] ", StringComparison.Ordinal);
            if (tag > 0 && line.Length < 160) main.PlaceholderText.Text = "Loading the world…\n" + line[(tag + 2)..];
            if (there) main.Dispatcher.InvokeAsync(async () => { await Task.Delay(1500); EmbedGame(); await main.Code.RefreshAttachSettingsAsync(); });
        }

        internal async void Stop_Click(object sender, RoutedEventArgs e) => await StopGameAsync();

        internal async Task<string> StopGameAsync()
        {
            if (session == null) return null;
            if (stopping) return "Stop is already in progress.";
            var target = session;
            stopping = true;
            main.StopButton.IsEnabled = false;
            main.SetStatus("Saving and closing the game…", "Dim");
            try
            {
                var reason = await target.StopAsync(TimeSpan.FromSeconds(45));
                if (session != target) return reason;
                if (target.HasExited) { OnGameEnded(); return null; }
                reason ??= "The game is still running.";
                main.StopButton.IsEnabled = true;
                main.SetStatus("Stop unconfirmed · see Live edits", "Bad");
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), reason, "Bad", null);
                return reason;
            }
            finally { stopping = false; }
        }

        // Runs once per game. It used to call Poll(), which called it back while the session was still set, until
        // the stack overflowed and the editor died whenever the game ended.
        internal void OnGameEnded()
        {
            if (session == null) return;
            EndTurn();
            var endedSession = session;
            var result = session.EntryResult;
            lastEnd = $"The game closed by itself (exit code {session.ExitCode}). Its last words are in {main.paths.LiveLog}.";
            ReadLogs();
            main.poll.Stop();
            var oldViewport = viewport;
            main.ViewportHost.Child = null;
            viewport = null;
            oldViewport?.Dispose();
            session = null;
            GameClient.activeGameSecret = null;
            activeJoinAddress = null;
            if (endedSession.ScrubSignIn)
                VsLive.Checks.LoopbackAddress.ScrubCopiedSignIn(main.paths.DataPath);
            else   // the engine does this itself, unless it crashed or was ended
                VsLive.Checks.LoopbackAddress.RemoveCopiedSignIn(main.paths.DataPath);
            main.Problems.ClearCompileProblems();
            main.Files.openModDirs.Clear();
            main.Files.openModDirs[main.paths.ModName] = main.paths.ModDir;
            main.Outline.ClearInspector("Play to inspect loaded entities");
            main.Edits.recoveryBlocked = null;
            main.Edits.activeMods = Array.Empty<string>();
            main.Release.packagingMod = false;
            main.OpenModButton.IsEnabled = main.ApplyOnSaveBox.IsEnabled = true;
            main.Edits.SetCompileState("unavailable");
            main.Release.UpdatePackageButton();
            main.Inspector.UpdateInspectorActionButtons();
            main.Inspector.liveSchema = null;
            waitingToEmbed = IntPtr.Zero;
            poppedOut = IntPtr.Zero;
            viewportMode = "none";
            viewportCamera = null;
            debugOverlayEnabled = false;
            main.PopOutButton.IsEnabled = false;
            main.PopOutText.Text = "⧉  Pop out";
            UpdateViewportModeUi();
            main.ViewportPlaceholder.Visibility = Visibility.Visible;
            main.PlayButton.IsEnabled = true;
            main.StopButton.IsEnabled = false;
            if (File.Exists(result))
            {
                var error = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(result));
                RefuseEntry((string)error["message"], (string)error["confirmation"]);
                return;
            }
            var latestCrash = CrashLog.Latest(main.paths.GameLogs, main.startedAt);
            if (latestCrash != null)
            {
                bool same = IsSameCrash(lastCrash, latestCrash);
                lastCrash = latestCrash;
                var said = lastEnd = CrashLog.Describe(latestCrash);
                main.PlaceholderText.Text = said;
                if (!same)
                    main.AddEntry(latestCrash.At.ToString("HH:mm:ss"), "The game crashed", "Bad", said + "\n" + string.Join("\n", latestCrash.Frames));
                main.SetStatus(said, "Bad");
            }
            else
            {
                main.PlaceholderText.Text = "The game has closed. Press Play to start it again.";
                main.SetStatus("Not running", "Dim");
            }
        }

        internal void ReadLogs()
        {
            foreach (var line in liveTail.ReadNewLines()) { MainWindow.Append(main.LiveLogBox, line); OnLiveCoreLine(line); }
            foreach (var line in gameTail.ReadNewLines()) { MainWindow.Append(main.GameLogBox, line); OnGameLogLine(line); }
            foreach (var line in serverTail.ReadNewLines()) { MainWindow.Append(main.ServerLogBox, line); OnServerLogLine(line); }
        }

        // Turns the live core's log into the Live edits list and the status light.
        void OnLiveCoreLine(string line)
        {
            int tag = line.IndexOf("[vs-live] ", StringComparison.Ordinal);
            if (tag < 0) return;
            string time = line[..Math.Min(8, tag)].Trim(), msg = line[(tag + 10)..];

            if (msg.StartsWith("COMPILED ", StringComparison.Ordinal))
                main.Edits.AddCompileReport(time, msg["COMPILED ".Length..]);
            else if (msg.StartsWith("  ") && main.EditList.Items.Count > 0 && main.EditList.Items[^1] is EditEntry last)
            {
                last.AddDetail(msg.Trim());
            }
            else if (msg.StartsWith("World recovery: "))
            {
                main.AddEntry(time, "World recovery", "Bad", msg["World recovery: ".Length..]);
            }
            else if (msg.StartsWith("compiled "))
            {
                main.AddEntry(time, "Mod compiled", "Dim", msg);
            }
            else if (msg.StartsWith("live mod bound"))
            {
                bool ok = msg.EndsWith("True");
                // An assembly can bind before a later phase refuses the import.
                main.AddEntry(time, ok ? "Assembly matched" : "Engine loaded a different build", ok ? "Dim" : "Bad", msg);
                if (!ok) main.SetStatus("Running · live edits off", "Bad");
            }
            else if (msg.StartsWith("APPLIED generation "))
            {
                generation++;
                // "APPLIED generation N live in <mod>: <edits>"
                var at = msg.IndexOf(" live in ", StringComparison.Ordinal);
                var colon = msg.IndexOf(": ", StringComparison.Ordinal);
                var mod = at > 0 && colon > at ? msg[(at + 9)..colon] : null;
                var entry = main.AddEntry(time, mod == null ? $"Edit {generation} applied" : $"Edit {generation} applied in {mod}", "Good", null);
                if (colon > 0) foreach (var part in msg[(colon + 2)..].Split("; ")) entry.AddDetail(part);
                main.Edits.AppliedEdit();
            }
            else if (msg.StartsWith("rebuilding "))
            {
                main.AddEntry(time, "Rebuilding the mod: this edit cannot apply in place", "Dim", msg["rebuilding ".Length..]);
            }
            else if (msg.StartsWith("REBUILT generation "))
            {
                generation++;
                // "REBUILT generation N live in <mod> (build rN): <reasons>; <what moved>"
                var at = msg.IndexOf(" live in ", StringComparison.Ordinal);
                var colon = msg.IndexOf(": ", StringComparison.Ordinal);
                var mod = at > 0 && colon > at ? msg[(at + 9)..colon] : null;
                var entry = main.AddEntry(time, mod == null ? $"Edit {generation} applied by a rebuild" : $"Edit {generation} applied by rebuilding {mod}", "Good", null);
                if (colon > 0) foreach (var part in msg[(colon + 2)..].Split("; ")) entry.AddDetail(part);
                main.Edits.AppliedEdit();
            }
            else if (msg.StartsWith("edit does not compile") || msg.StartsWith("delta emit failed") || msg.StartsWith("UPDATE FAILED") || msg.StartsWith("rebuild did not compile"))
            {
                main.AddEntry(time, "Edit not applied: the old code keeps running", "Bad", msg.StartsWith("UPDATE FAILED") ? msg : null);
                main.Edits.editRevision++;
                main.Edits.ShowCompileProblem("failed");
            }
            else if (msg.StartsWith("mod joined the world: "))
            {
                main.AddEntry(time, "Mod opened into this world", "Good", msg["mod joined the world: ".Length..]);
            }
            else if (msg.StartsWith("mod not opened into the world"))
            {
                main.AddEntry(time, "Mod not opened into this world", "Bad", msg);
            }
            else if (msg.StartsWith("content live: "))
            {
                main.AddEntry(time, "Content changed in the running game", "Good", msg["content live: ".Length..]);
            }
            else if (msg.StartsWith("content not applied"))
            {
                main.AddEntry(time, "Content change not applied", "Bad", msg);
            }
            else if (msg.StartsWith("world holds content the open mods do not have: "))
            {
                // These show as black icons and blocks.
                main.AddEntry(time, "This world has things no open mod provides", "Bad", msg["world holds content the open mods do not have: ".Length..]);
            }
            else if (msg.StartsWith("source changed but no code edits"))
            {
                main.AddEntry(time, "Saved, no code changes", "Dim", null);
            }
            else if (msg.StartsWith("initial compile failed"))
            {
                main.AddEntry(time, "The mod does not compile", "Bad", null);
                main.SetStatus("Running · mod did not compile", "Bad");
            }
            else if (msg.StartsWith("viewport: ", StringComparison.Ordinal))
            {
                SyncViewportModeFromLog(msg["viewport: ".Length..]);
            }
            else if (msg.StartsWith("viewport #", StringComparison.Ordinal))
            {
                var arrow = msg.IndexOf(" -> ", StringComparison.Ordinal);
                if (arrow > 0) SyncViewportModeFromLog(msg[(arrow + 4)..]);
            }
            else if (msg.StartsWith("handles: ", StringComparison.Ordinal))
            {
                viewportHandles = msg["handles: ".Length..].Trim();
                UpdateViewportModeUi();
            }
            else if (msg.StartsWith("BOX ", StringComparison.Ordinal))
            {
                main.Inspector.ShapeBlock(msg["BOX ".Length..]);
            }
            else if (msg.StartsWith("SELECTED ", StringComparison.Ordinal))
            {
                main.Outline.OnViewportSelected(msg["SELECTED ".Length..]);
            }
            else if (msg.StartsWith("reloading world ", StringComparison.Ordinal) || msg.StartsWith("opening mod ", StringComparison.Ordinal))
            {
                debugOverlayEnabled = false;
                UpdateViewportModeUi();
            }
            else if (msg.StartsWith("client disconnected: ", StringComparison.Ordinal))
            {
                EndTurn();
                var why = msg["client disconnected: ".Length..];
                main.AddEntry(time, "Disconnected from server", "Bad", why);
                main.SetStatus("Disconnected", "Bad");
                main.PlaceholderText.Text = "Disconnected: " + why;
            }
        }
    }
}
