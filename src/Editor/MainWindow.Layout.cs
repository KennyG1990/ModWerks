using System.Collections;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;
using AvalonDock;
using AvalonDock.Controls;
using AvalonDock.Core;
using AvalonDock.Core.Serialization.Dto;
using AvalonDock.Layout;

namespace VsLive.Editor
{
    public partial class MainWindow
    {
        internal sealed class LayoutStore(DockingManager manager) : LayoutSerializerBase(manager)
        {
            static readonly XmlSerializer xml = new(typeof(LayoutRootDto));
            protected override void SerializeCore(Stream stream, LayoutRootDto layout) => xml.Serialize(stream, layout);

            protected override LayoutRootDto DeserializeCore(Stream stream)
            {
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 262144
                });
                var root = XElement.Load(reader);
                var ids = root.Descendants().Attributes("ContentId").Select(a => a.Value).Order().ToArray();
                if (root.Name != "LayoutRoot" ||
                    !ids.SequenceEqual(new[] { "edits", "files", "output", "viewport" }) ||
                    root.Element("RootPanel")?.Descendants("LayoutDocument")
                        .Count(d => (string)d.Attribute("ContentId") == "viewport") != 1 ||
                    root.Descendants("LayoutAnchorable").Count() != 3 ||
                    root.Elements("Hidden").Any(e => e.HasElements) ||
                    root.Descendants().Any(e => e.Ancestors().Take(33).Count() > 32))
                    throw new InvalidDataException("Invalid panel set.");
                using var input = root.CreateReader();
                return (LayoutRootDto)xml.Deserialize(input);
            }
        }

        static int avalonDockFocusFixApplied;
        static int headlessAvalonDockApplied;
        static volatile bool isHeadlessMode;

        static void ConfigureNonActivatingAvalonDock(bool headless)
        {
            if (headless) isHeadlessMode = true;
            if (Interlocked.Exchange(ref avalonDockFocusFixApplied, 1) == 0)
            {
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(LayoutFloatingWindowControl).TypeHandle);
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(LayoutAnchorableFloatingWindowControl).TypeHandle);
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(LayoutDocumentFloatingWindowControl).TypeHandle);

                // AvalonDock 5.1.0 only raises LayoutFloatingWindowControlCreated on drag-float, not on
                // layout deserialization or LayoutAnchorable.Float(). Coerce ShowActivated on
                // LayoutFloatingWindowControl so restored and floated tool windows never steal OS focus.
                foreach (var fwType in new[] { typeof(LayoutFloatingWindowControl), typeof(LayoutAnchorableFloatingWindowControl), typeof(LayoutDocumentFloatingWindowControl) })
                    Window.ShowActivatedProperty.OverrideMetadata(
                        fwType,
                        new FrameworkPropertyMetadata(false, null, (d, _) =>
                        {
                            if (isHeadlessMode && d is Window fw) Native.EnsureHeadlessSourceHook(fw);
                            return false;
                        }));

                // AvalonDock 5.1.0's Microsoft.Windows.Shell.SystemParameters2.Current never caches into
                // its initonly _threadLocalSingleton and calls ShowWindow(SW_SHOW) on a temporary
                // MessageWindowClass+<guid> HWND for every WindowChrome binding, flashing foreground focus.
                // Clearing WindowChrome._BoundProperties stops WindowChrome..ctor from hitting it;
                // Vs2013DarkTheme and LayoutFloatingWindowControl.ApplyResizeBorderThickness set explicit metrics.
                try
                {
                    var wcType = typeof(DockingManager).Assembly.GetType("Microsoft.Windows.Shell.WindowChrome");
                    var bound = wcType?.GetField("_BoundProperties", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as IList;
                    bound?.Clear();
                }
                catch
                {
                    // Best-effort guard for future AvalonDock versions.
                }
            }

            if (headless && Interlocked.Exchange(ref headlessAvalonDockApplied, 1) == 0)
            {
                foreach (var fwType in new[] { typeof(LayoutFloatingWindowControl), typeof(LayoutAnchorableFloatingWindowControl), typeof(LayoutDocumentFloatingWindowControl) })
                {
                    Window.LeftProperty.OverrideMetadata(
                        fwType,
                        new FrameworkPropertyMetadata((double)Native.HeadlessOffscreenX, null, (d, _) =>
                        {
                            if (d is Window fw) Native.EnsureHeadlessSourceHook(fw);
                            return (double)Native.HeadlessOffscreenX;
                        }));
                    Window.TopProperty.OverrideMetadata(
                        fwType,
                        new FrameworkPropertyMetadata((double)Native.HeadlessOffscreenY, null, (_, _) => (double)Native.HeadlessOffscreenY));
                }
                EventManager.RegisterClassHandler(
                    typeof(LayoutFloatingWindowControl),
                    FrameworkElement.LoadedEvent,
                    new RoutedEventHandler((s, _) => { if (s is Window fw) Native.ConfigureHeadlessWindow(fw); }));
            }
        }

        LayoutStore layoutStore;
        byte[] initialLayout;
        string layoutFile;
        bool preserveLayout;
        internal IEnumerable<LayoutContent> Contents => Panels.Layout.Descendents().OfType<LayoutContent>();

        void InitializeLayout()
        {
            ConfigureNonActivatingAvalonDock(paths.Headless);
            var profile = Environment.GetEnvironmentVariable("VSLIVE_LAYOUT_PROFILE") ?? "default";
            if (Regex.IsMatch(profile, @"\A[a-zA-Z0-9_-]{1,48}\z"))
                layoutFile = Path.Combine(paths.RunDir, $"layout-v1-{profile}.xml");
            var views = Contents.ToDictionary(panel => panel.ContentId, panel => panel.Content);
            // Restoring a floating tool during an unattended launch must not activate the editor.
            Panels.LayoutFloatingWindowControlCreated += (_, e) =>
            {
                e.LayoutFloatingWindowControl.ShowActivated = false;
                if (paths.Headless) Native.ConfigureHeadlessWindow(e.LayoutFloatingWindowControl);
            };
            if (paths.Headless)
            {
                Panels.Loaded += (_, _) => Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Loaded,
                    () =>
                    {
                        try
                        {
                            var fem = typeof(DockingManager).Assembly.GetType("AvalonDock.Controls.FocusElementManager");
                            fem?.GetMethod("FinalizeFocusManagement", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                                ?.Invoke(null, new object[] { Panels });
                        }
                        catch
                        {
                            // Best-effort guard for future AvalonDock versions.
                        }
                    });
            }
            layoutStore = new LayoutStore(Panels);
            layoutStore.LayoutSerializationCallback += (_, args) =>
            {
                var content = (LayoutContent)args.Model;
                if (content is LayoutDocument doc && content.ContentId == "viewport")
                {
                    doc.CanMove = doc.CanFloat = doc.CanClose = false;
                }
                else if (content is LayoutAnchorable tool && content.ContentId != "viewport")
                {
                    tool.CanHide = tool.CanClose = tool.CanAutoHide = tool.CanDockAsTabbedDocument = false;
                }
                else throw new InvalidDataException("Unexpected panel type.");
                args.Content = views[content.ContentId];
            };
            initialLayout = LayoutBytes();
            Workspace.LayoutUpdated += (_, _) => Game.FitViewport();
            Loaded += (_, _) =>
            {
                if (!File.Exists(layoutFile)) return;
                try
                {
                    using var stream = File.OpenRead(layoutFile);
                    if (stream.Length > 262144) throw new InvalidDataException();
                    layoutStore.Deserialize(stream);
                    if (Contents.Count() != 4 || Contents.OfType<LayoutDocument>().Single().IsFloating)
                        throw new InvalidDataException();
                    if (paths.Headless)
                        foreach (var fw in Panels.FloatingWindows) Native.ConfigureHeadlessWindow(fw);
                }
                catch (Exception)
                {
                    preserveLayout = true;
                    RestoreDefault();
                    LayoutNotice.Text = "Could not load saved panels. Reset layout to replace the file.";
                }
            };
        }

        byte[] LayoutBytes()
        {
            using var stream = new MemoryStream();
            layoutStore.Serialize(stream);
            return stream.ToArray();
        }

        void SaveLayout()
        {
            if (preserveLayout || layoutFile == null ||
                (paths.Headless && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VSLIVE_LAYOUT_PROFILE"))))
                return;
            try
            {
                var bytes = LayoutBytes();
                Directory.CreateDirectory(paths.RunDir);
                var temp = layoutFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, layoutFile, true);
                LayoutNotice.Text = "";
            }
            catch (Exception) { LayoutNotice.Text = "Could not save panel positions."; }
        }

        void RestoreDefault()
        {
            using var stream = new MemoryStream(initialLayout);
            layoutStore.Deserialize(stream);
        }

        void ResetLayout_Click(object sender, RoutedEventArgs e)
        {
            RestoreDefault();
            preserveLayout = false;
            SaveLayout();
        }

        object LayoutState() => new
        {
            notice = LayoutNotice.Text,
            panels = Contents.Select(p => new
            {
                id = p.ContentId, floating = p.IsFloating, selected = p.IsSelected,
                tabs = (p.Parent as LayoutAnchorablePane)?.Children.Select(c => c.ContentId).ToArray()
            }).ToArray(),
            width = ViewportHost.ActualWidth, height = ViewportHost.ActualHeight
        };

        object EditorApi.IHost.ArrangePanels(string action, string panel, string target)
        {
            LayoutAnchorable Tool(string id) => Contents.OfType<LayoutAnchorable>().SingleOrDefault(p => p.ContentId == id)
                ?? throw new ArgumentException("Choose files, output or edits.");
            switch (action)
            {
                case "save": SaveLayout(); break;
                case "reset": ResetLayout_Click(null, null); break;
                case "float":
                    var floating = Tool(panel);
                    if (paths.Headless)
                    {
                        floating.FloatingLeft = Native.HeadlessOffscreenX;
                        floating.FloatingTop = Native.HeadlessOffscreenY;
                    }
                    if (!floating.IsFloating) floating.Float();
                    if (paths.Headless)
                        foreach (var fw in Panels.FloatingWindows) Native.ConfigureHeadlessWindow(fw);
                    break;
                case "dock":
                    var docked = Tool(panel);
                    if (docked.IsFloating) docked.Dock();
                    break;
                case "tab":
                    var source = Tool(panel);
                    var destination = Tool(target);
                    if (source == destination || destination.IsFloating || source.IsFloating)
                        throw new ArgumentException("Choose two different docked panels.");
                    var pane = (LayoutAnchorablePane)destination.Parent;
                    if (source.Parent != pane) pane.Children.Add(source);
                    source.IsSelected = true;
                    Panels.Layout.CollectGarbage();
                    break;
                default: throw new ArgumentException("Choose float, dock, tab, save or reset.");
            }
            return LayoutState();
        }
    }
}
