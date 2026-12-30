using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AvalonDock.Layout;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace VsLive.Editor
{
    /// <summary>Shows one asset as a form or as its JSON, saves it, undoes and redoes, and previews it in the game.</summary>
    internal sealed class AssetInspector(MainWindow main)
    {
        internal readonly AssetUndoHistory assetHistory = new();
        readonly Dictionary<string, (string InitialValue, Func<string> ReadValue)> inspectorBindings = new();
        internal readonly Dictionary<string, TextBox> inspectorTextBoxes = new();
        internal InspectedAsset currentAsset;
        internal EngineSchemaSnapshot liveSchema;
        static readonly TimeSpan AssetCodeCacheTtl = TimeSpan.FromSeconds(2);
        long assetCodeCacheAt;
        string assetCodeCacheModDir;
        string assetCodeCacheModId;
        (string Path, string Kind, string CleanCode)[] assetCodeCache = Array.Empty<(string, string, string)>();

        internal void InvalidateAssetCodeCache() => assetCodeCacheAt = 0;

        internal object InspectorPanelState() => new
        {
            activeTab = main.RightTabs?.SelectedItem == main.AssetInspectorTab ? "inspector" : "edits",
            path = currentAsset?.Path,
            kind = currentAsset?.Kind,
            mediaFormat = currentAsset?.Media?.Format,
            mediaRef = currentAsset?.Media?.AssetRef,
            previewCode = currentAsset?.PreviewCode,
            canPreview = main.PreviewAssetButton?.IsEnabled == true,
            schemaLoaded = liveSchema != null,
            rawMode = main.RawJsonToggle?.IsChecked == true,
            canUndo = currentAsset?.CanUndo ?? false,
            canRedo = currentAsset?.CanRedo ?? false,
            undoCount = currentAsset?.UndoCount ?? 0,
            redoCount = currentAsset?.RedoCount ?? 0,
            fieldKeys = currentAsset?.Fields.Select(f => f.Key).ToArray() ?? Array.Empty<string>(),
        };

        internal void UpdateInspectorActionButtons()
        {
            if (main.PreviewAssetButton != null)
                main.PreviewAssetButton.IsEnabled = main.Game.session != null && !main.Game.session.HasExited &&
                    (currentAsset?.PreviewCode != null || currentAsset?.Kind is "shape" or "sound");
            if (main.RenameAssetButton != null)
                main.RenameAssetButton.IsEnabled = ContentBrowserPanel.CanRename(currentAsset?.Kind, currentAsset?.Path);
            if (main.AttachDebuggerButton != null)
                main.AttachDebuggerButton.IsEnabled = main.Game.session != null && !main.Game.session.HasExited;
            main.World.UpdateWorldTabButtons();
            main.Release.UpdateShipTabButtons();
        }

        internal void ClearAssetInspector(bool clearHistory = true)
        {
            currentAsset = null;
            inspectorBindings.Clear();
            inspectorTextBoxes.Clear();
            if (clearHistory) assetHistory.Clear();
            if (main.InspectorPathText != null) main.InspectorPathText.Text = "Select an asset file in Mod files…";
            if (main.InspectorKindBadge != null) main.InspectorKindBadge.Text = "";
            if (main.InspectorFieldsPanel != null) main.InspectorFieldsPanel.Children.Clear();
            if (main.InspectorTools != null) main.InspectorTools.Children.Clear();
            if (main.InspectorToolsPanel != null) main.InspectorToolsPanel.Visibility = Visibility.Collapsed;
            if (main.RawJsonBox != null) main.RawJsonBox.Text = "";
            if (main.InspectorNotice != null) { main.InspectorNotice.Text = ""; main.InspectorNotice.Visibility = Visibility.Collapsed; }
            if (main.InspectorMediaPanel != null) main.InspectorMediaPanel.Visibility = Visibility.Collapsed;
            if (main.InspectorImagePreview != null) { main.InspectorImagePreview.Source = null; main.InspectorImagePreview.Visibility = Visibility.Collapsed; }
            if (main.InspectorMediaSummary != null) main.InspectorMediaSummary.Text = "";
            if (main.InspectorMediaRef != null) main.InspectorMediaRef.Text = "";
            if (main.InspectorVariantsPanel != null) main.InspectorVariantsPanel.Visibility = Visibility.Collapsed;
            if (main.InspectorVariantsSummary != null) main.InspectorVariantsSummary.Text = "";
            if (main.SaveAssetButton != null) main.SaveAssetButton.IsEnabled = false;
            if (main.UndoAssetButton != null) main.UndoAssetButton.IsEnabled = false;
            if (main.RedoAssetButton != null) main.RedoAssetButton.IsEnabled = false;
            if (main.PreviewAssetButton != null) main.PreviewAssetButton.IsEnabled = false;
            if (main.RenameAssetButton != null) main.RenameAssetButton.IsEnabled = false;
            if (main.RawJsonToggle != null) { main.RawJsonToggle.IsChecked = false; main.RawJsonToggle.IsEnabled = false; }
            if (main.InspectorCodeButton != null) main.InspectorCodeButton.IsEnabled = false;
        }

        internal async void PreviewInspector_Click(object sender, RoutedEventArgs e)
        {
            if (currentAsset == null) return;
            try
            {
                await PreviewAssetAsync(currentAsset.Path);
            }
            catch (Exception ex)
            {
                ShowInspectorError(ex.Message);
                main.SetStatus("Preview failed", "Bad");
            }
        }

        internal void LoadAssetIntoInspector(string relPath, bool focusTab = false)
        {
            var inspected = AssetModel.InspectAsset(main.paths.ModDir, relPath, assetHistory, liveSchema, main.paths.GameDir);
            ApplyInspectedModel(inspected, focusTab);
        }

        bool engineFieldsOpen;

        /// <summary>A closed section for the many fields that come from the engine, those the file has first. It stays as
        /// the user left it from one asset to the next.</summary>
        StackPanel EngineSection(AssetField[] fields)
        {
            var from = fields.Where(f => f.Group == EngineFields.Group).ToArray();
            int used = from.Count(f => !string.IsNullOrEmpty(f.Value));
            var inside = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            var section = new Expander
            {
                Header = $"{EngineFields.Group} ({from.Length}{(used > 0 ? $", {used} used here" : "")})",
                ToolTip = "Everything else the installed game reads from this kind of file. An empty field is left out of the file.",
                Foreground = main.ThemeBrush("Dim"),
                IsExpanded = engineFieldsOpen,
                Content = inside,
                Margin = new Thickness(0, 10, 0, 4),
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(section, "InspectorEngineFields");
            section.Expanded += (_, _) =>
            {
                engineFieldsOpen = true;
                // It opens below what is in sight: bring its first fields up, once they are laid out.
                main.InspectorFieldsPanel.UpdateLayout();
                main.InspectorFieldsScroll.ScrollToVerticalOffset(section.TransformToAncestor(main.InspectorFieldsPanel).Transform(default).Y);
            };
            section.Collapsed += (_, _) => engineFieldsOpen = false;
            main.InspectorFieldsPanel.Children.Add(section);
            return inside;
        }

        internal void ApplyInspectedModel(InspectedAsset inspected, bool focusTab)
        {
            currentAsset = inspected;
            inspectorBindings.Clear();
            inspectorTextBoxes.Clear();
            main.InspectorPathText.Text = inspected.Path;
            main.InspectorKindBadge.Text = inspected.Kind.ToUpperInvariant();
            main.RawJsonBox.Text = inspected.RawText;

            main.InspectorFieldsPanel.Children.Clear();
            var into = main.InspectorFieldsPanel;
            string lastGroup = null;
            foreach (var field in inspected.Fields.OrderBy(f => f.Group switch
            {
                "Common" => 0,
                "Variants" => 1,
                "Spawn Rules" => 2,
                "Nutrition & Spoilage" => 2,
                "Distribution" => 2,
                "Gameplay" => 3,
                EngineFields.Group => string.IsNullOrEmpty(f.Value) ? 6 : 5,
                _ => 4
            }))
            {
                if (field.Group != lastGroup)
                {
                    lastGroup = field.Group;
                    into = field.Group == EngineFields.Group ? EngineSection(inspected.Fields) : main.InspectorFieldsPanel;
                    if (into == main.InspectorFieldsPanel) into.Children.Add(new TextBlock
                    {
                        Text = field.Group.ToUpperInvariant(),
                        Foreground = (Brush)main.FindResource("Dim"),
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, into.Children.Count == 0 ? 0 : 10, 0, 4)
                    });
                }

                var label = new TextBlock
                {
                    Text = field.Label,
                    Foreground = (Brush)main.FindResource("Dim"),
                    FontSize = 11,
                    ToolTip = field.Help,
                    Margin = new Thickness(0, 2, 0, 2)
                };
                into.Children.Add(label);

                if (field.Choices != null && field.Choices.Length > 0)
                {
                    bool isCombo = string.Equals(field.Type, "combo", StringComparison.OrdinalIgnoreCase);
                    var items = (!field.Choices.Contains(field.Value) && !string.IsNullOrEmpty(field.Value))
                        ? field.Choices.Append(field.Value).ToArray()
                        : field.Choices;
                    var box = new ComboBox
                    {
                        ItemsSource = items,
                        IsEditable = isCombo,
                        SelectedItem = items.Contains(field.Value) ? field.Value : items[0],
                        Foreground = new SolidColorBrush(Color.FromRgb(0x17, 0x19, 0x1C)),
                        ToolTip = field.Help,
                        Margin = new Thickness(0, 0, 0, 6)
                    };
                    if (isCombo)
                        box.Text = field.Value ?? "";
                    System.Windows.Automation.AutomationProperties.SetAutomationId(box, "InspectorField_" + field.Key);
                    System.Windows.Automation.AutomationProperties.SetName(box, field.Label);
                    into.Children.Add(box);
                    inspectorBindings[field.Key] = isCombo
                        ? (field.Value ?? "", () => (box.Text ?? box.SelectedItem?.ToString() ?? "").Trim())
                        : (field.Value ?? "", () => box.SelectedItem?.ToString() ?? "");
                }
                else if (field.Type == "multiline")
                {
                    var tb = new TextBox
                    {
                        Text = field.Value ?? "",
                        ToolTip = field.Help,
                        AcceptsReturn = true,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        FontSize = 12,
                        MinHeight = 76,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Margin = new Thickness(0, 0, 0, 6)
                    };
                    System.Windows.Automation.AutomationProperties.SetAutomationId(tb, "InspectorField_" + field.Key);
                    System.Windows.Automation.AutomationProperties.SetName(tb, field.Label);
                    into.Children.Add(tb);
                    inspectorTextBoxes[field.Key] = tb;
                    inspectorBindings[field.Key] = (field.Value ?? "", () => tb.Text);
                }
                else
                {
                    var tb = new TextBox
                    {
                        Text = field.Value ?? "",
                        ToolTip = field.Help,
                        Margin = new Thickness(0, 0, 0, 6)
                    };
                    System.Windows.Automation.AutomationProperties.SetAutomationId(tb, "InspectorField_" + field.Key);
                    System.Windows.Automation.AutomationProperties.SetName(tb, field.Label);
                    into.Children.Add(tb);
                    inspectorTextBoxes[field.Key] = tb;
                    inspectorBindings[field.Key] = (field.Value ?? "", () => tb.Text);
                }
            }

            if (inspected.Media != null)
            {
                main.InspectorMediaPanel.Visibility = Visibility.Visible;
                main.InspectorMediaSummary.Text = inspected.Media.Summary ?? "";
                main.InspectorMediaRef.Text = string.IsNullOrEmpty(inspected.Media.AssetRef) ? "" : "Asset ref: " + inspected.Media.AssetRef;
                if (inspected.Media.Format == "png" && File.Exists(inspected.FullPath))
                {
                    var bmp = new BitmapImage();
                    using (var ms = new MemoryStream(File.ReadAllBytes(inspected.FullPath)))
                    {
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.StreamSource = ms;
                        bmp.EndInit();
                    }
                    bmp.Freeze();
                    main.InspectorImagePreview.Source = bmp;
                    main.InspectorImagePreview.Visibility = Visibility.Visible;
                }
                else
                {
                    main.InspectorImagePreview.Source = null;
                    main.InspectorImagePreview.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                main.InspectorMediaPanel.Visibility = Visibility.Collapsed;
                main.InspectorImagePreview.Source = null;
                main.InspectorImagePreview.Visibility = Visibility.Collapsed;
                main.InspectorMediaSummary.Text = "";
                main.InspectorMediaRef.Text = "";
            }

            if (main.InspectorVariantsPanel != null && main.InspectorVariantsSummary != null)
            {
                if (inspected.Variants != null && (inspected.Variants.TotalCount > 1 || inspected.Variants.Groups.Length > 0 || inspected.Variants.ByTypeKeys.Length > 0))
                {
                    var sample = string.Join(", ", inspected.Variants.SampleCodes.Take(6));
                    if (inspected.Variants.TotalCount > 6) sample += $" … (+{inspected.Variants.TotalCount - 6})";
                    var byTypeNote = inspected.Variants.ByTypeKeys.Length > 0
                        ? $"\nByType overrides: {string.Join(", ", inspected.Variants.ByTypeKeys)}"
                        : "";
                    main.InspectorVariantsSummary.Text = $"Variant Matrix · {inspected.Variants.TotalCount} resolved variant(s): {sample}{byTypeNote}";
                    main.InspectorVariantsPanel.Visibility = Visibility.Visible;
                }
                else
                {
                    main.InspectorVariantsPanel.Visibility = Visibility.Collapsed;
                    main.InspectorVariantsSummary.Text = "";
                }
            }

            RenderDataPanels(inspected);
            RenderCreaturePanels(inspected);
            RenderMediaPanels(inspected);
            main.Code.RenderCodePanel(inspected);
            RenderWorldPanels(inspected);
            main.Release.RenderManifestPanel(inspected);

            if (main.InspectorFieldsPanel.Children.Count == 0 && inspected.Fields.Length == 0 &&
                (main.InspectorToolsPanel == null || main.InspectorToolsPanel.Visibility != Visibility.Visible))
            {
                main.InspectorFieldsPanel.Children.Add(new TextBlock
                {
                    Text = inspected.Kind == "code"
                        ? "C# source summary and IDE workflow actions are shown above. Edit C# files in your configured IDE."
                        : inspected.Media != null
                        ? "Binary/shape media preview is shown above. Select a JSON asset to edit structured fields or raw JSON."
                        : "No structured form fields for this file yet. Toggle Raw JSON above to inspect or edit directly.",
                    Foreground = (Brush)main.FindResource("Dim"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 4)
                });
            }

            bool isEditableJson = inspected.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            main.SaveAssetButton.IsEnabled = isEditableJson;
            main.RawJsonToggle.IsEnabled = isEditableJson;
            if (!isEditableJson)
            {
                main.RawJsonToggle.IsChecked = false;
                main.RawJsonBox.Visibility = Visibility.Collapsed;
                main.InspectorFieldsScroll.Visibility = Visibility.Visible;
            }
            main.InspectorCodeButton.IsEnabled = true;
            main.UndoAssetButton.IsEnabled = inspected.CanUndo;
            main.RedoAssetButton.IsEnabled = inspected.CanRedo;
            UpdateInspectorActionButtons();

            if (inspected.Findings.Count > 0)
            {
                main.InspectorNotice.Text = string.Join("\n", inspected.Findings);
                main.InspectorNotice.Foreground = (Brush)main.FindResource("Bad");
                main.InspectorNotice.Visibility = Visibility.Visible;
            }
            else
            {
                main.InspectorNotice.Text = "";
                main.InspectorNotice.Visibility = Visibility.Collapsed;
            }

            if (focusTab)
            {
                var editsPane = main.Contents.OfType<LayoutAnchorable>().Single(p => p.ContentId == "edits");
                editsPane.IsSelected = true;
                main.AssetInspectorTab.IsSelected = true;
            }
        }

        internal void ShowInspectorError(string message)
        {
            main.InspectorNotice.Text = message;
            main.InspectorNotice.Foreground = (Brush)main.FindResource("Bad");
            main.InspectorNotice.Visibility = Visibility.Visible;
        }

        internal void SaveInspector_Click(object sender, RoutedEventArgs e)
        {
            if (currentAsset == null) return;
            try
            {
                InspectedAsset updated;
                if (main.RawJsonToggle.IsChecked == true)
                {
                    updated = AssetModel.ApplyEditsFromRequest(main.paths.ModDir, currentAsset.Path, null, main.RawJsonBox.Text, null, null, assetHistory, liveSchema, main.paths.GameDir);
                }
                else
                {
                    var changed = new JsonObject();
                    foreach (var (key, (initialVal, readVal)) in inspectorBindings)
                    {
                        var nextVal = readVal();
                        if (!string.Equals(nextVal, initialVal, StringComparison.Ordinal))
                            changed[key] = JsonValue.Create(nextVal);
                    }
                    updated = AssetModel.ApplyEditsFromRequest(main.paths.ModDir, currentAsset.Path, changed, null, null, null, assetHistory, liveSchema, main.paths.GameDir);
                }
                ApplyInspectedModel(updated, focusTab: false);
                InvalidateAssetCodeCache();
                main.Problems.RefreshDoctorProblems();
                main.Browser.RefreshContentBrowser();
                if (updated.Kind == "modinfo") main.Release.RefreshShipTab();
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Saved {updated.Path}", "Good", "Updated from Inspector with comments kept.");
                main.SetStatus($"Saved {updated.Path}", "Good");
            }
            catch (Exception ex)
            {
                ShowInspectorError(ex.Message);
            }
        }

        internal void UndoInspector_Click(object sender, RoutedEventArgs e)
        {
            if (currentAsset == null) return;
            try
            {
                if (assetHistory.TryUndo(currentAsset.FullPath, out _))
                {
                    LoadAssetIntoInspector(AssetModel.ForwardRel(main.paths.ModDir, assetHistory.Follow(currentAsset.FullPath)));
                    InvalidateAssetCodeCache();
                    main.Problems.RefreshDoctorProblems();
                    main.Browser.RefreshContentBrowser();
                    if (currentAsset.Kind == "modinfo") main.Release.RefreshShipTab();
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Undid {currentAsset.Path}", "Dim", null);
                }
            }
            catch (Exception ex)
            {
                ShowInspectorError(ex.Message);
            }
        }

        internal void RedoInspector_Click(object sender, RoutedEventArgs e)
        {
            if (currentAsset == null) return;
            try
            {
                if (assetHistory.TryRedo(currentAsset.FullPath, out _))
                {
                    LoadAssetIntoInspector(AssetModel.ForwardRel(main.paths.ModDir, assetHistory.Follow(currentAsset.FullPath)));
                    InvalidateAssetCodeCache();
                    main.Problems.RefreshDoctorProblems();
                    main.Browser.RefreshContentBrowser();
                    if (currentAsset.Kind == "modinfo") main.Release.RefreshShipTab();
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Redid {currentAsset.Path}", "Dim", null);
                }
            }
            catch (Exception ex)
            {
                ShowInspectorError(ex.Message);
            }
        }

        internal string ResolveAssetPathForCode(string fullCode, string kindHint = null)
        {
            if (string.IsNullOrWhiteSpace(fullCode) || string.IsNullOrWhiteSpace(main.paths.ModDir) || !Directory.Exists(main.paths.ModDir))
                return null;

            long now = Environment.TickCount64;
            if (!string.Equals(assetCodeCacheModDir, main.paths.ModDir, StringComparison.OrdinalIgnoreCase) ||
                now - assetCodeCacheAt > (long)AssetCodeCacheTtl.TotalMilliseconds)
            {
                var project = AssetModel.ReadProjectInfo(main.paths.ModDir);
                assetCodeCacheModDir = main.paths.ModDir;
                assetCodeCacheModId = project?.ModId;
                assetCodeCacheAt = now;
                if (project == null)
                {
                    assetCodeCache = Array.Empty<(string, string, string)>();
                    return null;
                }

                var entries = new List<(string Path, string Kind, string CleanCode)>();
                foreach (var entry in AssetModel.ListModAssets(main.paths.ModDir))
                {
                    if (entry.Kind is not ("block" or "item" or "creature")) continue;
                    try
                    {
                        var full = AssetModel.SafeResolveInside(main.paths.ModDir, entry.Path);
                        var token = Newtonsoft.Json.Linq.JToken.Parse(File.ReadAllText(full), AssetModel.RelaxedJson);
                        var baseCode = (token as Newtonsoft.Json.Linq.JObject)?.Properties()
                            .FirstOrDefault(p => p.Name.Equals("code", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
                        if (string.IsNullOrWhiteSpace(baseCode)) continue;
                        int c = baseCode.IndexOf(':');
                        string cleanBase = c >= 0 ? baseCode[(c + 1)..] : baseCode;
                        entries.Add((entry.Path, entry.Kind, cleanBase));
                    }
                    catch { }
                }
                assetCodeCache = entries.ToArray();
            }

            if (string.IsNullOrWhiteSpace(assetCodeCacheModId)) return null;
            string target = fullCode.Trim();
            int colon = target.IndexOf(':');
            string targetDomain = colon > 0 ? target[..colon] : assetCodeCacheModId;
            string targetCode = colon >= 0 ? target[(colon + 1)..] : target;
            if (!string.Equals(targetDomain, assetCodeCacheModId, StringComparison.OrdinalIgnoreCase))
                return null;

            string desiredKind = kindHint?.Trim().ToLowerInvariant();
            // Of lamp and lamp-post, lamp-post-oak is one of the second.
            (string Path, int Length) prefix = default;
            foreach (var entry in assetCodeCache)
            {
                if (!string.IsNullOrEmpty(desiredKind) && desiredKind is "block" or "item" or "creature"
                    && !string.Equals(entry.Kind, desiredKind, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(entry.CleanCode, targetCode, StringComparison.OrdinalIgnoreCase))
                    return entry.Path;
                if (entry.CleanCode.Length > prefix.Length && targetCode.StartsWith(entry.CleanCode + "-", StringComparison.OrdinalIgnoreCase))
                    prefix = (entry.Path, entry.CleanCode.Length);
            }
            return prefix.Path;
        }

        internal void RawJsonToggle_Click(object sender, RoutedEventArgs e)
        {
            bool raw = main.RawJsonToggle.IsChecked == true;
            main.RawJsonBox.Visibility = raw ? Visibility.Visible : Visibility.Collapsed;
            main.InspectorFieldsScroll.Visibility = raw ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void InspectorOpenCode_Click(object sender, RoutedEventArgs e)
        {
            if (currentAsset != null && File.Exists(currentAsset.FullPath))
                main.Code.SafeOpenInCodeFromUi(currentAsset.FullPath);
        }

        public object ListAssets()
        {
            var assets = AssetModel.ListModAssets(main.paths.ModDir)
                .Select(a => new { path = a.Path, kind = a.Kind, name = a.Name })
                .ToArray();
            return new { ok = true, mod = main.paths.ModDir, count = assets.Length, assets };
        }

        public object InspectAsset(string relPath)
        {
            var inspected = AssetModel.InspectAsset(main.paths.ModDir, relPath, assetHistory, liveSchema, main.paths.GameDir);
            ApplyInspectedModel(inspected, focusTab: true);
            return FormatInspectedResponse(inspected);
        }

        public object EditAsset(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string relPath = obj["path"]?.GetValue<string>() ?? currentAsset?.Path ?? throw new ArgumentException("Asset path is required.");
            var updates = obj["updates"] as JsonObject;
            string rawText = obj["raw_text"]?.GetValue<string>();
            string nameEn = obj["display_name_en"]?.GetValue<string>();
            string nameFr = obj["display_name_fr"]?.GetValue<string>();

            var updated = AssetModel.ApplyEditsFromRequest(main.paths.ModDir, relPath, updates, rawText, nameEn, nameFr, assetHistory, liveSchema, main.paths.GameDir);
            main.Files.RefreshFileTreePreservingSelection();
            ApplyInspectedModel(updated, focusTab: true);
            InvalidateAssetCodeCache();
            main.Problems.RefreshDoctorProblems();
            main.Browser.RefreshContentBrowser();
            if (updated.Kind == "modinfo") main.Release.RefreshShipTab();
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Edited {updated.Path}", "Good", "Saved with comments kept.");
            return FormatInspectedResponse(updated);
        }

        /// <summary>The boxes that were shaped in the viewport, with their files before and after.</summary>
        readonly List<(string Path, byte[] Before, byte[] After)> shaped = new();

        internal bool HasUnsavedText => currentAsset != null && (inspectorBindings.Any(kv => !string.Equals(kv.Value.InitialValue, kv.Value.ReadValue(), StringComparison.Ordinal))
            || main.RawJsonToggle?.IsChecked == true && main.RawJsonBox.Text.ReplaceLineEndings() != (currentAsset.RawText ?? "").ReplaceLineEndings());

        /// <summary>Writes a box that was shaped in the viewport into the block's file, as one edit that can be undone.</summary>
        internal void ShapeBlock(string json)
        {
            string code = null;
            try
            {
                var told = JsonNode.Parse(json);
                code = (string)told["code"];
                var path = ResolveAssetPathForCode(code, "block") ?? throw new InvalidOperationException("it is not a block of the mod that is open here.");
                if (HasUnsavedText) throw new InvalidOperationException($"the inspector has changes to {currentAsset.Path} that are not saved. Save them first, or choose the file again to drop them.");
                var file = AssetModel.SafeResolveInside(main.paths.ModDir, path);
                if ((bool?)told["undo"] == true)
                {
                    int last = shaped.FindLastIndex(s => s.Path == path);
                    if (last < 0) throw new InvalidOperationException("no box of it was shaped here that could go back.");
                    if (!assetHistory.TryTakeBack(file, shaped[last].Before, shaped[last].After))
                        throw new InvalidOperationException($"{path} was changed after its box, so only the box cannot go back. Undo the later change first.");
                    shaped.RemoveAt(last);
                    ShowChanged(path, "undo");
                    return;
                }
                double[] Edges(string of) => told[of].AsArray().Select(n => (double)n).ToArray();
                var before = File.ReadAllBytes(file);
                var text = File.ReadAllText(file);
                var block = Newtonsoft.Json.Linq.JToken.Parse(text, AssetModel.RelaxedJson) as Newtonsoft.Json.Linq.JObject ?? throw new InvalidOperationException($"{path} holds a list and not one block.");
                var (changes, shared) = BlockBoxes.Change(block, code, (int)told["hit"], (int)told["pick"], Edges("was"), Edges("now"));
                EditAsset(new JsonObject { ["path"] = path, ["raw_text"] = CommentPreservingJson.ApplyUpdates(text, changes) });
                shaped.Add((path, before, File.ReadAllBytes(file)));
                main.SetStatus($"The box of {code} is saved in {Path.GetFileName(path)}{(shared == null ? "" : $". It is also the box of {shared}")}", "Good");
            }
            catch (Exception e)   // whatever is wrong with that file, the editor goes on and the game shows the old box
            {
                _ = main.Game.SetViewportSafeAsync(new JsonObject { ["box_refused"] = $"The box was not changed: {e.Message}" });
                main.SetStatus($"The box of {code} was not changed: {e.Message}", "Bad");
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Box not changed", "Bad", $"{code}: {e.Message}");
            }
        }

        public object AssetHistory(string action, string relPath)
        {
            var targetRel = string.IsNullOrWhiteSpace(relPath) ? currentAsset?.Path : relPath;
            if (string.IsNullOrWhiteSpace(targetRel))
                throw new ArgumentException("Specify an asset path or inspect an asset first.");
            var fullPath = AssetModel.SafeResolveInside(main.paths.ModDir, targetRel);
            bool changed = action switch
            {
                "undo" => assetHistory.TryUndo(fullPath, out _),
                "redo" => assetHistory.TryRedo(fullPath, out _),
                _ => throw new ArgumentException("History action must be 'undo' or 'redo'.")
            };
            if (!changed)
                throw new InvalidOperationException($"Nothing to {action} for {targetRel}.");
            main.Files.RefreshFileTreePreservingSelection();
            return ShowChanged(AssetModel.ForwardRel(main.paths.ModDir, assetHistory.Follow(fullPath)), action);
        }

        object ShowChanged(string path, string action)
        {
            var inspected = AssetModel.InspectAsset(main.paths.ModDir, path, assetHistory, liveSchema, main.paths.GameDir);
            ApplyInspectedModel(inspected, focusTab: true);
            InvalidateAssetCodeCache();
            main.Problems.RefreshDoctorProblems();
            main.Browser.RefreshContentBrowser();
            if (inspected.Kind == "modinfo") main.Release.RefreshShipTab();
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Asset {action} · {inspected.Path}", "Dim", null);
            return FormatInspectedResponse(inspected);
        }

        public async Task<object> PreviewAsset(JsonNode body)
        {
            string relPath = (body as JsonObject)?["path"]?.GetValue<string>();
            return await PreviewAssetAsync(relPath);
        }

        internal async Task<object> PreviewAssetAsync(string relPath)
        {
            if (main.Game.session == null || main.Game.session.HasExited)
                throw new InvalidOperationException("Start the game with Play before previewing an asset.");
            var targetRel = string.IsNullOrWhiteSpace(relPath) ? currentAsset?.Path : relPath;
            if (string.IsNullOrWhiteSpace(targetRel))
                throw new ArgumentException("Specify an asset path or inspect a block, item, or creature first.");

            var inspected = AssetModel.InspectAsset(main.paths.ModDir, targetRel, assetHistory, liveSchema, main.paths.GameDir);
            ApplyInspectedModel(inspected, focusTab: true);

            if (inspected.Kind == "sound")
            {
                var soundCode = inspected.Media?.AssetRef
                    ?? throw new ArgumentException($"Sound '{inspected.Path}' is missing an asset reference.");
                var playRes = await main.Media.PlaySoundAsync(new JsonObject { ["code"] = soundCode });
                return new { ok = true, action = "play_sound", code = soundCode, path = inspected.Path, play = playRes };
            }

            if (inspected.Kind == "shape")
            {
                var shapeRef = inspected.Media?.AssetRef;
                var refs = MediaReferenceService.FindReferences(main.paths.ModDir, shapeRef);
                var hostRef = refs.FirstOrDefault(r => r.Kind is "block" or "item" or "creature")
                    ?? throw new ArgumentException($"Shape '{inspected.Path}' ({shapeRef}) is not referenced by any block, item, or creature in this mod yet.");
                var host = AssetModel.InspectAsset(main.paths.ModDir, hostRef.Path, assetHistory, liveSchema, main.paths.GameDir);
                if (string.IsNullOrEmpty(host.PreviewCode))
                    throw new ArgumentException($"Referenced host '{hostRef.Path}' has no preview code.");
                var hostPreview = await PreviewResolvedAssetAsync(host);
                return new { ok = true, shape = inspected.Path, hostPath = hostRef.Path, hostKind = host.Kind, hostCode = host.PreviewCode, preview = hostPreview };
            }

            if (string.IsNullOrEmpty(inspected.PreviewCode) || inspected.Kind is not ("block" or "item" or "creature"))
                throw new ArgumentException($"Live preview is supported for block, item, creature, sound, and shape assets; '{inspected.Path}' is '{inspected.Kind}'.");

            return await PreviewResolvedAssetAsync(inspected);
        }

        async Task<object> PreviewResolvedAssetAsync(InspectedAsset inspected)
        {
            async Task<JsonNode> PostAgent(string route, object payload)
            {
                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var reply = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/{route}", content);
                var raw = await reply.Content.ReadAsStringAsync();
                var parsed = string.IsNullOrWhiteSpace(raw) ? null : JsonNode.Parse(raw);
                if (!reply.IsSuccessStatusCode)
                    throw new InvalidOperationException((string)parsed?["error"] ?? $"Preview request failed ({(int)reply.StatusCode}).");
                return parsed;
            }

            async Task<(int x, int y, int z)> PlayerBlockBase()
            {
                var vp = JsonNode.Parse(await GameClient.http.GetStringAsync($"http://127.0.0.1:{main.paths.ApiPort}/viewport"));
                var p = vp?["player"] ?? throw new InvalidOperationException("Player viewport coordinates unavailable yet.");
                return ((int)Math.Floor((double)p["x"]), (int)Math.Floor((double)p["y"]), (int)Math.Floor((double)p["z"]));
            }

            object result;
            switch (inspected.Kind)
            {
                case "block":
                {
                    var (px, py, pz) = await PlayerBlockBase();
                    int tx = px + 2, ty = py, tz = pz;
                    await PostAgent("block", new { x = tx, y = ty, z = tz, code = inspected.PreviewCode });
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Previewed block {inspected.PreviewCode}", "Good", $"{tx}, {ty}, {tz}");
                    main.SetStatus($"Placed {inspected.PreviewCode} ahead of player", "Good");
                    result = new { ok = true, action = "set_block", code = inspected.PreviewCode, x = tx, y = ty, z = tz };
                    break;
                }
                case "item":
                {
                    await PostAgent("give", new { code = inspected.PreviewCode, count = 1 });
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Previewed item {inspected.PreviewCode}", "Good", "Added 1x to hotbar");
                    main.SetStatus($"Gave {inspected.PreviewCode} to hotbar", "Good");
                    result = new { ok = true, action = "give", code = inspected.PreviewCode, count = 1 };
                    break;
                }
                case "creature":
                {
                    var (px, py, pz) = await PlayerBlockBase();
                    double sx = px + 2.5, sy = py + 1.0, sz = pz + 0.5;
                    var res = await PostAgent("entity/spawn", new { code = inspected.PreviewCode, x = sx, y = sy, z = sz });
                    long id = (long?)res?["id"] ?? 0;
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Spawned {inspected.PreviewCode} #{id}", "Good", $"{sx}, {sy}, {sz}");
                    main.SetStatus($"Spawned {inspected.PreviewCode} ahead of player", "Good");
                    result = new { ok = true, action = "spawn_entity", code = inspected.PreviewCode, id, x = sx, y = sy, z = sz };
                    break;
                }
                default:
                    throw new ArgumentException($"Unsupported preview kind: {inspected.Kind}");
            }
            return result;
        }

        async Task<JsonNode> FetchLiveSchemaJsonAsync(string kind = null, string filter = null, string domain = null, int limit = 50)
        {
            var running = main.Game.session;
            if (running == null || running.HasExited) return null;
            var query = new List<string>();
            if (!string.IsNullOrWhiteSpace(kind)) query.Add("kind=" + Uri.EscapeDataString(kind));
            if (!string.IsNullOrWhiteSpace(filter)) query.Add("filter=" + Uri.EscapeDataString(filter));
            if (!string.IsNullOrWhiteSpace(domain)) query.Add("domain=" + Uri.EscapeDataString(domain));
            query.Add("limit=" + Math.Clamp(limit, 1, 200));
            var url = $"http://127.0.0.1:{main.paths.ApiPort}/schema" + (query.Count > 0 ? "?" + string.Join("&", query) : "");
            using var reply = await GameClient.http.GetAsync(url);
            var raw = await reply.Content.ReadAsStringAsync();
            var parsed = string.IsNullOrWhiteSpace(raw) ? null : JsonNode.Parse(raw);
            if (!reply.IsSuccessStatusCode)
                throw new ArgumentException((string)parsed?["error"] ?? $"Schema request failed ({(int)reply.StatusCode}).");
            if (main.Game.session == running && !running.HasExited)
                liveSchema = EngineSchemaSnapshot.FromJson(parsed) ?? liveSchema;
            return parsed;
        }

        internal async Task RefreshLiveSchemaAsync()
        {
            try
            {
                var node = await FetchLiveSchemaJsonAsync();
                if (node != null && currentAsset != null)
                {
                    bool dirty = inspectorBindings.Any(kv => !string.Equals(kv.Value.InitialValue, kv.Value.ReadValue(), StringComparison.Ordinal));
                    if (!dirty && main.RawJsonToggle?.IsChecked != true)
                        LoadAssetIntoInspector(currentAsset.Path, focusTab: false);
                }
            }
            catch { }
        }

        public async Task<object> EngineSchema(string kind, string filter, string domain, int limit)
        {
            var node = await FetchLiveSchemaJsonAsync(kind, filter, domain, limit);
            if (node != null)
            {
                if (currentAsset != null)
                {
                    bool dirty = inspectorBindings.Any(kv => !string.Equals(kv.Value.InitialValue, kv.Value.ReadValue(), StringComparison.Ordinal));
                    if (!dirty && main.RawJsonToggle?.IsChecked != true)
                        LoadAssetIntoInspector(currentAsset.Path, focusTab: false);
                }
                return new { ok = true, live = true, schema = node };
            }
            return new { ok = true, live = false, schema = EngineSchemaSnapshot.OfflineFallback() };
        }

        internal static object FormatMediaResponse(AssetMediaInfo m) => m == null ? null : new
        {
            format = m.Format,
            assetRef = m.AssetRef,
            sizeBytes = m.SizeBytes,
            width = m.Width,
            height = m.Height,
            sampleRate = m.SampleRate,
            channels = m.Channels,
            elementCount = m.ElementCount,
            animationCount = m.AnimationCount,
            summary = m.Summary
        };

        static object FormatInspectedResponse(InspectedAsset inspected) => new
        {
            ok = true,
            path = inspected.Path,
            kind = inspected.Kind,
            modId = inspected.ModId,
            previewCode = inspected.PreviewCode,
            variants = inspected.Variants == null ? null : new
            {
                totalCount = inspected.Variants.TotalCount,
                byTypeKeys = inspected.Variants.ByTypeKeys,
                codes = inspected.Variants.SampleCodes,
            },
            media = FormatMediaResponse(inspected.Media),
            rawText = inspected.RawText,
            canUndo = inspected.CanUndo,
            canRedo = inspected.CanRedo,
            undoCount = inspected.UndoCount,
            redoCount = inspected.RedoCount,
            findings = inspected.Findings,
            fields = inspected.Fields.Select(f => new
            {
                key = f.Key,
                label = f.Label,
                type = f.Type,
                value = f.Value,
                group = f.Group,
                choices = f.Choices,
                help = f.Help
            }).ToArray()
        };

        void RenderDataPanels(InspectedAsset inspected)
        {
            if (main.InspectorToolsPanel == null || main.InspectorTools == null) return;
            main.InspectorTools.Children.Clear();
            main.InspectorToolsPanel.Visibility = Visibility.Collapsed;
            if (inspected == null || inspected.Kind != "lang" ||
                !string.Equals(main.Translations.transLoadedModDir, main.paths.ModDir, StringComparison.OrdinalIgnoreCase))
            {
                main.Translations.pendingTranslationEdits.Clear();
            }
            main.Translations.transLoadedModDir = main.paths.ModDir;
            if (inspected == null) return;

            if (inspected.Kind == "recipe")
                main.Recipes.RenderRecipeVisualPanel(inspected);
            else if (inspected.Kind == "lang")
                main.Translations.RenderTranslationTablePanel(inspected);
            else if (inspected.Kind == "patch")
                main.Patches.RenderPatchPreviewPanel(inspected);
        }
        void RenderCreaturePanels(InspectedAsset inspected)
        {
            if (main.InspectorToolsPanel == null || main.InspectorTools == null) return;
            if (inspected == null)
            {
                main.InspectorToolsPanel.MaxHeight = 320;
                return;
            }

            if (inspected.Kind == "creature")
            {
                main.InspectorToolsPanel.MaxHeight = 380;
                main.Creatures.RenderCreatureVisualPanel(inspected);
            }
            else if (inspected.Kind == "trait")
            {
                main.InspectorToolsPanel.MaxHeight = 520;
                main.Characters.RenderTraitsVisualPanel(inspected);
            }
            else if (inspected.Kind == "characterclass")
            {
                main.InspectorToolsPanel.MaxHeight = 520;
                main.Characters.RenderCharacterClassesVisualPanel(inspected);
            }
            else
            {
                main.InspectorToolsPanel.MaxHeight = 320;
            }
        }

        internal void RefreshAfterEdit(string path, string logTitle, string logDetail = null)
        {
            InvalidateAssetCodeCache();
            main.Files.RefreshFileTreePreservingSelection();
            main.Problems.RefreshDoctorProblems();
            main.Browser.RefreshContentBrowser();
            LoadAssetIntoInspector(path, focusTab: false);
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), logTitle, "Good", logDetail ?? path);
            main.SetStatus(logTitle, "Good");
        }

        internal void ShowNotice(string message, bool isError)
        {
            if (main.InspectorNotice == null) return;
            main.InspectorNotice.Text = message;
            main.InspectorNotice.Foreground = main.ThemeBrush(isError ? "Bad" : "Good");
            main.InspectorNotice.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void RequireOpenMod()
        {
            if (string.IsNullOrEmpty(main.paths.ModDir))
                throw new InvalidOperationException("Open a mod before inspecting or editing assets.");
        }

        /// <summary>
        /// The inspector's own tools for shapes, sounds, textures, shaders, and
        /// live particle bursts onto <see cref="InspectorTools"/>.
        /// </summary>
        void RenderMediaPanels(InspectedAsset inspected)
        {
            if (main.InspectorToolsPanel == null || main.InspectorTools == null || inspected == null)
                return;

            switch (inspected.Kind)
            {
                case "shape":
                    main.InspectorToolsPanel.MaxHeight = 540;
                    main.Shapes.RenderShapeTreePanel(inspected);
                    main.InspectorToolsPanel.Visibility = Visibility.Visible;
                    break;
                case "sound":
                    main.InspectorToolsPanel.MaxHeight = 420;
                    main.Media.RenderSoundMediaPanel(inspected);
                    main.InspectorToolsPanel.Visibility = Visibility.Visible;
                    break;
                case "texture":
                    main.InspectorToolsPanel.MaxHeight = 360;
                    main.Media.RenderTextureMediaPanel(inspected);
                    main.InspectorToolsPanel.Visibility = Visibility.Visible;
                    break;
                case "shader":
                    main.InspectorToolsPanel.MaxHeight = 460;
                    main.Media.RenderShaderInspectorPanel(inspected);
                    main.Media.RenderParticleBurstBar(inspected, expandByDefault: true);
                    main.InspectorToolsPanel.Visibility = Visibility.Visible;
                    break;
                case "block":
                case "item":
                case "creature":
                    main.InspectorToolsPanel.MaxHeight = inspected.Kind == "creature" ? 460 : 320;
                    main.Media.RenderParticleBurstBar(inspected, expandByDefault: false);
                    main.InspectorToolsPanel.Visibility = Visibility.Visible;
                    break;
            }
        }

        void RenderWorldPanels(InspectedAsset inspected)
        {
            main.World.regenButton = null;
            main.World.scanButton = null;
            if (main.InspectorToolsPanel == null || main.InspectorTools == null || inspected == null) return;
            if (inspected.Kind == "worldgen")
                main.World.RenderWorldgenInspectorPanel(inspected);
            else if (inspected.Kind == "worldconfig")
                main.World.RenderWorldConfigInspectorPanel(inspected);
        }
    }
}
