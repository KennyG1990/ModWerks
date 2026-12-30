using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

using VsLive.Checks;

namespace VsLive.Editor
{
    public partial class MainWindow : Window, EditorApi.IHost
    {
        internal readonly EditorPaths paths = EditorPaths.From(Environment.GetCommandLineArgs());
        internal readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(300) };
        readonly EditorApi api;

        // The parts of the window. Each has its own file, says there what it does, and reaches the rest through the window.
        internal readonly GamePanel Game;
        internal readonly GameClient GameApi;
        internal readonly ModFiles Files;
        internal readonly NewAssets Creating;
        internal readonly AssetInspector Inspector;
        internal readonly LiveEdits Edits;
        internal readonly ContentBrowserPanel Browser;
        internal readonly Outliner Outline;
        internal readonly AgentsPanel Agents;
        internal readonly RecipePanel Recipes;
        internal readonly TranslationPanel Translations;
        internal readonly PatchPanel Patches;
        internal readonly CreaturePanel Creatures;
        internal readonly CharacterPanel Characters;
        internal readonly ShapePanel Shapes;
        internal readonly MediaPanel Media;
        internal readonly CodePanel Code;
        internal readonly WorldPanel World;
        internal readonly ReleasePanel Release;
        internal readonly ProblemsPanel Problems;
        internal readonly CostPanel Cost;
        internal readonly RenamePanel Renames;
        internal readonly UiDriver Ui;

        public MainWindow()
        {
            // Before the controls: some report a change while they are being made.
            Game = new(this);
            GameApi = new(this);
            Files = new(this);
            Creating = new(this);
            Inspector = new(this);
            Edits = new(this);
            Browser = new(this);
            Outline = new(this);
            Agents = new(this);
            Recipes = new(this);
            Translations = new(this);
            Patches = new(this);
            Creatures = new(this);
            Characters = new(this);
            Shapes = new(this);
            Media = new(this);
            Code = new(this);
            World = new(this);
            Release = new(this);
            Problems = new(this);
            Cost = new(this);
            Renames = new(this);
            Ui = new(this);
            InitializeComponent();
            PreviewMouseDown += MainWindow_PreviewMouseDown;
            if (paths.InitialWidth is int initW) Width = initW;
            if (paths.InitialHeight is int initH) Height = initH;
            if (paths.Headless)
            {
                Environment.SetEnvironmentVariable("VSLIVE_HEADLESS", "1");
                Native.ConfigureHeadlessWindow(this);
            }
            Title = paths.ApiPort == 47800 ? "ModWerks" : $"ModWerks (port {paths.ApiPort})";
            Files.openModDirs[paths.ModName] = paths.ModDir;
            InitializeLayout();
            Edits.LoadCompileSettings();
            WorldBox.Text = paths.JoinAddress ?? ModWorlds.For(paths.ModName);
            ModTitle.Text = "MOD · " + paths.ModName.ToUpperInvariant();
            foreach (var box in new[] { LiveLogBox, GameLogBox, ServerLogBox }) StyleLogBox(box);
            Files.LoadFileTree();
            Browser.InitializeContentBrowser();
            Code.InitializeIdeAndProblems();
            Agents.InitializeMcpPlugin();
            Release.RefreshShipTab();
            poll.Tick += (_, _) => Poll();
            var args = Environment.GetCommandLineArgs();
            int w = Array.IndexOf(args, "--world");
            if (w >= 0 && w + 1 < args.Length) WorldBox.Text = args[w + 1];
            if (args.Contains("--play"))
            {
                ShowActivated = false;
                Loaded += (_, _) =>
                {
                    var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                    if (hwnd != IntPtr.Zero) Native.SendToBottom(hwnd);
                    Game.Play_Click(this, null);
                };
            }
            api = new EditorApi(this, Dispatcher, paths.ApiPort + 1, Agents.editorSecret, Agents.testApprovals);
        }

        // ---------------------------------------------------------------- the editor API (agents)

        /// <summary>The one open route: which install holds this port, how to close it, and where agents ask to connect.</summary>
        object EditorApi.IHost.Health() => new
        {
            app = "vs-live editor",
            version = typeof(MainWindow).Assembly.GetName().Version?.ToString(),
            root = paths.Root,
            pid = Environment.ProcessId,
            hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle.ToInt64(),
            apiPort = paths.ApiPort,
            mcp = Agents.McpStateSummary(),
        };

        object EditorApi.IHost.State() => new
        {
            pid = Environment.ProcessId,
            hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle.ToInt64(),
            headless = paths.Headless,
            apiPort = paths.ApiPort,
            editorPort = paths.ApiPort + 1,
            title = Title,
            root = paths.Root,
            gameRunning = Game.session != null && !Game.session.HasExited,
            gameInViewport = Game.viewport != null,
            waitsFor = Game.waitsFor,
            mode = Game.IsJoinSession ? "join" : "singleplayer",
            joinAddress = Game.activeJoinAddress,
            Game.viewportMode,
            Game.viewportCamera,
            viewportHwnd = Game.viewport != null && Native.IsWindow(Game.viewport.Game) ? Game.viewport.Game.ToInt64() : 0L,
            viewportRect = Game.ViewportClientRectPx(),
            layout = LayoutState(),
            contentBrowser = Browser.ContentBrowserState(),
            outliner = Outline.InspectorState(),
            selection = Outline.SelectionSummary(),
            gamePoppedOut = Game.poppedOut != IntPtr.Zero,
            status = StatusText.Text,
            Game.entryError,
            needsSourceReview = Game.confirmation != null,
            world = WorldBox.Text,
            mod = paths.ModDir,
            dataPath = paths.DataPath,
            gameLogs = paths.GameLogs,
            gameApi = $"http://127.0.0.1:{paths.ApiPort}/",
            compile = new { state = Edits.compileState, text = CompileText.Text, Edits.applyOnSave, Edits.recoveryBlocked },
            package = new { busy = Release.packagingMod, mods = Edits.activeMods, last = Release.lastPackage },
            ship = Release.ShipState(),
            mcp = Agents.McpStateSummary(),
            liveEdits = EditList.Items.OfType<EditEntry>().Select(e => new { e.Time, e.Title, e.Details }).ToList(),
            inspector = Inspector.InspectorPanelState(),
            codeEditor = new
            {
                id = Code.ActiveIde().Id,
                name = Code.ActiveIde().Name,
                autoGenerateProjectFile = Code.prefs?.AutoGenerateProjectFile ?? true,
            },
            problems = Problems.ProblemsSummaryObject(),
            check = Problems.lastCheck?.Select(f => f.ToString()).ToList(),
            lastCrash = Game.lastCrash == null ? null : new { at = Game.lastCrash.At, error = Game.lastCrash.Error, frames = Game.lastCrash.Frames, knownCause = Game.lastCrash.KnownCause, fix = Game.lastCrash.Fix, lesson = Game.lastCrash.Lesson, summary = CrashLog.Describe(Game.lastCrash) },
        };
        Task<object> EditorApi.IHost.Package(string mod) => Release.PackageModAsync(mod);

        byte[] EditorApi.IHost.Screenshot(int maxWidth, bool dialog)
        {
            FrameworkElement window = dialog ? Ui.InFront() : this;
            window.UpdateLayout();
            if (dialog && VisualTreeHelper.GetChildrenCount(window) > 0 && VisualTreeHelper.GetChild(window, 0) is FrameworkElement inside) window = inside;   // without the frame, which Windows draws
            double w = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
            double h = window.ActualHeight > 0 ? window.ActualHeight : window.Height;
            var dpi = VisualTreeHelper.GetDpi(window);
            int pxW = Math.Max(1, (int)Math.Round(w * dpi.DpiScaleX));
            int pxH = Math.Max(1, (int)Math.Round(h * dpi.DpiScaleY));
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                pxW, pxH, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            rtb.Render(window);
            System.Windows.Media.Imaging.BitmapSource source = rtb;
            if (maxWidth > 0 && pxW > maxWidth)
            {
                double scale = (double)maxWidth / pxW;
                source = new System.Windows.Media.Imaging.TransformedBitmap(rtb, new ScaleTransform(scale, scale));
            }
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }

        object EditorApi.IHost.Check() => VsLive.Checks.ModDoctor.Check(paths.ModDir).Select(f => f.ToString()).ToList();
        internal DateTime startedAt;

        void MainWindow_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (!string.Equals(Game.viewportMode, "play", StringComparison.OrdinalIgnoreCase)) return;
            if (Game.session == null || Game.session.HasExited) return;
            if (e.OriginalSource is DependencyObject d && IsDescendantOf(d, ViewportHost)) return;
            _ = Game.SetViewportSafeAsync(new System.Text.Json.Nodes.JsonObject { ["mode"] = "free" });
        }

        static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
        {
            for (var cur = node; cur != null;)
            {
                if (ReferenceEquals(cur, ancestor)) return true;
                cur = cur is Visual || cur is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(cur)
                    : LogicalTreeHelper.GetParent(cur);
            }
            return false;
        }

        protected override async void OnClosing(CancelEventArgs e)
        {
            if (Game.Waiting)
            {
                e.Cancel = true;
                await Game.CallOff();
                await Dispatcher.InvokeAsync(() => { if (Game.session == null) Close(); });
                return;
            }
            // The game window lives inside this one: close the game first so it can save.
            if (Game.closingAfterStop || Game.stopping || (Game.session == null && !PlayButton.IsEnabled))
            {
                e.Cancel = true;
                if (Game.session == null) SetStatus("The game is about to start. Close the window when it has.", "Bad");
                return;
            }
            if (Game.session != null && !Game.session.HasExited)
            {
                e.Cancel = true;
                Game.closingAfterStop = true;
                string reason;
                try { reason = await Game.StopGameAsync(); }
                finally { Game.closingAfterStop = false; }
                if (reason == null) await Dispatcher.InvokeAsync(() => { if (Game.session == null) Close(); });
                return;
            }
            base.OnClosing(e);
            if (!e.Cancel)
            {
                Agents.StopMcpOnClose();
                SaveLayout();
            }
        }

        // ---------------------------------------------------------------- polling the logs

        void Poll()
        {
            if (Game.session == null) return;
            Game.ReadLogs();
            if (Game.session.HasExited) Game.OnGameEnded();
            else if (!Game.IsJoinSession)
            {
                _ = Edits.PollCompile();
                if (OutlinerTab.IsSelected && EntityList.IsVisible) _ = Outline.PollEntities();
            }
        }

        internal EditEntry AddEntry(string time, string title, string brush, string detail)
        {
            var entry = new EditEntry(time, title, (Brush)FindResource(brush));
            if (detail != null) entry.AddDetail(detail);
            EditList.Items.Add(entry);
            EditList.ScrollIntoView(entry);
            return entry;
        }

        internal void SetStatus(string text, string brush)
        {
            if (Edits.recoveryBlocked != null && StopButton.IsEnabled)
            {
                text = "Live edits blocked";
                brush = "Bad";
            }
            StatusText.Text = text;
            StatusDot.Fill = (Brush)FindResource(brush);
        }

        internal Brush ThemeBrush(string key) => (Brush)FindResource(key);

        static void StyleLogBox(TextBox box)
        {
            box.IsReadOnly = true;
            box.FontFamily = new FontFamily("Cascadia Mono, Consolas");
            box.FontSize = 12;
            box.Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1F, 0x22));
            box.Foreground = new SolidColorBrush(Color.FromRgb(0xC9, 0xCC, 0xD1));
            box.BorderThickness = new Thickness(0);
            box.Padding = new Thickness(8, 4, 8, 4);
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            box.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        }

        internal static void Append(TextBox box, string line)
        {
            if (box.Text.Length > 400_000) box.Text = box.Text[^200_000..];
            box.AppendText(line + "\n");
            box.ScrollToEnd();
        }
    }

    /// <summary>One row in the Live edits panel.</summary>
    sealed class EditEntry : StackPanel
    {
        readonly StackPanel details = new() { Margin = new Thickness(14, 2, 0, 0) };
        public string Time { get; }
        public string Title { get; }
        public List<string> Details { get; } = new();

        public EditEntry(string time, string title, Brush colour)
        {
            Time = time;
            Title = title;
            Margin = new Thickness(4, 4, 4, 6);
            var head = new DockPanel();
            var stamp = new TextBlock { Text = time, Foreground = Brushes.Gray, FontSize = 11, Margin = new Thickness(0, 1, 8, 0) };
            DockPanel.SetDock(stamp, Dock.Right);
            head.Children.Add(stamp);
            head.Children.Add(new TextBlock { Text = "● " + title, Foreground = colour, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            Children.Add(head);
            Children.Add(details);
        }

        public void AddDetail(string text, Action open = null, string openToolTip = null)
        {
            Details.Add(text);
            var row = new TextBlock
            {
                Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(0xB4, 0xB8, 0xBF)), Margin = new Thickness(0, 1, 0, 0),
            };
            if (open != null)
            {
                row.Cursor = System.Windows.Input.Cursors.Hand;
                row.ToolTip = openToolTip ?? "Double-click to open this error in your code editor";
                row.MouseLeftButtonDown += (_, e) =>
                {
                    if (e.ClickCount != 2) return;
                    e.Handled = true;
                    open();
                };
            }
            details.Children.Add(row);
        }
    }
}
