using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VsLive.Editor
{
    /// <summary>The content browser: the mod's assets and the game's own, to look at, copy, duplicate and delete.</summary>
    internal sealed class ContentBrowserPanel(MainWindow main)
    {
        internal sealed record ContentRow(
            ContentBrowserItem Item,
            string Title,
            string Subtitle,
            string Badge,
            ImageSource Thumbnail);

        readonly Dictionary<string, (long Ticks, ImageSource Image)> thumbnailCache = new(StringComparer.OrdinalIgnoreCase);
        bool contentBrowserReady;
        int vanillaWarmSeq;
        string contentSource = "mod";
        string cachedGameDir;
        string cachedGameVersion;

        string VanillaVersionLabel()
        {
            var gameDir = main.paths.GameDir ?? "";
            if (!string.Equals(cachedGameDir, gameDir, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(cachedGameVersion))
            {
                cachedGameDir = gameDir;
                cachedGameVersion = ReleaseService.DetectInstalledGameVersion(gameDir);
            }
            return $"vanilla {cachedGameVersion}";
        }

        internal void InitializeContentBrowser()
        {
            if (main.ContentSourceModButton == null || main.ContentSourceVanillaButton == null || main.ContentKindCombo == null) return;
            SetContentSource("mod", refresh: false);
            main.ContentKindCombo.ItemsSource = new[]
            {
                "All", "Blocks", "Items", "Creatures", "Recipes", "Patches", "Media", "Worldgen", "Lang", "Code", "Character"
            };
            main.ContentKindCombo.SelectedIndex = 0;
            contentBrowserReady = true;
            RefreshContentBrowser();
        }

        void SetContentSource(string source, bool refresh = true)
        {
            contentSource = string.Equals(source, "vanilla", StringComparison.OrdinalIgnoreCase) ? "vanilla" : "mod";
            var activeBg = (Brush)main.FindResource("Accent");
            var idleBg = new SolidColorBrush(Color.FromRgb(0x3A, 0x3D, 0x42));
            if (main.ContentSourceModButton != null)
                main.ContentSourceModButton.Background = contentSource == "mod" ? activeBg : idleBg;
            if (main.ContentSourceVanillaButton != null)
                main.ContentSourceVanillaButton.Background = contentSource == "vanilla" ? activeBg : idleBg;
            if (refresh && contentBrowserReady)
                RefreshContentBrowser();
        }

        string ActiveContentSource() => contentSource;

        string ActiveContentKind() =>
            ((main.ContentKindCombo?.SelectedItem as string) ?? "All").Trim().ToLowerInvariant();

        internal void RefreshContentBrowser()
        {
            if (!contentBrowserReady || main.ContentList == null) return;
            var source = ActiveContentSource();
            var kind = ActiveContentKind();
            var query = main.ContentSearchBox?.Text ?? "";
            int warmSeq = ++vanillaWarmSeq;

            if (source == "vanilla" && !ContentBrowserService.IsVanillaCached(main.paths.GameDir))
            {
                main.ContentList.ItemsSource = Array.Empty<ContentRow>();
                if (main.ContentStatusText != null)
                    main.ContentStatusText.Text = $"Indexing {VanillaVersionLabel()} assets…";
                UpdateContentBrowserButtons();
                var gameDir = main.paths.GameDir;
                _ = Task.Run(() => ContentBrowserService.WarmVanillaCache(gameDir)).ContinueWith(_ =>
                    main.Dispatcher.Invoke(() =>
                    {
                        if (warmSeq == vanillaWarmSeq && ActiveContentSource() == "vanilla")
                            RefreshContentBrowser();
                    }), TaskScheduler.Default);
                return;
            }

            var items = ContentBrowserService.Browse(main.paths.ModDir, main.paths.GameDir, source, kind, query, limit: 150);
            var rows = items.Select(item =>
            {
                var badge = item.VariantCount > 1
                    ? $"{item.Kind.ToUpperInvariant()} · {item.VariantCount} var"
                    : item.Kind.ToUpperInvariant();
                var title = string.IsNullOrEmpty(item.DisplayName) || string.Equals(item.DisplayName, item.Code, StringComparison.OrdinalIgnoreCase)
                    ? item.Code
                    : $"{item.DisplayName}  ({item.Code})";
                return new ContentRow(item, title, item.Path, badge, LoadThumbnail(item.ThumbnailPath));
            }).ToArray();

            main.ContentList.ItemsSource = rows;
            if (main.ContentStatusText != null)
            {
                var scope = source == "vanilla" ? VanillaVersionLabel() : main.paths.ModName;
                main.ContentStatusText.Text = rows.Length == 150
                    ? $"150+ in {scope} (refine search)"
                    : $"{rows.Length} item(s) in {scope}";
            }
            UpdateContentBrowserButtons();
        }

        ImageSource LoadThumbnail(string pngPath)
        {
            if (string.IsNullOrWhiteSpace(pngPath) || !File.Exists(pngPath)) return null;
            try
            {
                long ticks = File.GetLastWriteTimeUtc(pngPath).Ticks;
                if (thumbnailCache.TryGetValue(pngPath, out var cached) && cached.Ticks == ticks)
                    return cached.Image;

                var bmp = new BitmapImage();
                using (var fs = File.OpenRead(pngPath))
                {
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 32;
                    bmp.StreamSource = fs;
                    bmp.EndInit();
                }
                bmp.Freeze();
                if (thumbnailCache.Count > 400) thumbnailCache.Clear();
                thumbnailCache[pngPath] = (ticks, bmp);
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        static bool CanCloneVanillaItem(ContentBrowserItem item) =>
            item?.Source == "vanilla" &&
            item.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
            item.Kind is "block" or "item" or "creature" or "recipe" or "worldgen" or "patch";

        void UpdateContentBrowserButtons()
        {
            var row = main.ContentList?.SelectedItem as ContentRow;
            bool hasRow = row != null;
            bool isVanilla = row?.Item.Source == "vanilla";
            bool isJson = row?.Item.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) == true;
            bool inAssets = row?.Item.Path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) == true;

            if (main.ContentInspectButton != null)
                main.ContentInspectButton.IsEnabled = hasRow && !isVanilla;
            if (main.ContentCopyVanillaButton != null)
                main.ContentCopyVanillaButton.IsEnabled = CanCloneVanillaItem(row?.Item);
            if (main.ContentDuplicateButton != null)
                main.ContentDuplicateButton.IsEnabled = hasRow && !isVanilla && isJson && inAssets;
            if (main.ContentRenameButton != null)
                main.ContentRenameButton.IsEnabled = !isVanilla && CanRename(row?.Item.Kind, row?.Item.Path);
            if (main.ContentDeleteButton != null)
                main.ContentDeleteButton.IsEnabled = hasRow && !isVanilla && inAssets;
        }

        internal static bool CanRename(string kind, string path) =>
            kind is "block" or "item" or "creature" or "shape" or "texture" or "sound" && path?.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) == true;

        internal string SelectedModAsset => (main.ContentList?.SelectedItem as ContentRow)?.Item is { Source: "mod" } item ? item.Path : null;

        internal object ContentBrowserState() => new
        {
            tabActive = main.FilesTabs?.SelectedItem == main.ContentBrowserTab,
            source = ActiveContentSource(),
            kind = ActiveContentKind(),
            query = main.ContentSearchBox?.Text ?? "",
            count = (main.ContentList?.ItemsSource as ContentRow[])?.Length ?? 0,
            selected = (main.ContentList?.SelectedItem as ContentRow)?.Item is { } sel ? new
            {
                source = sel.Source,
                path = sel.Path,
                kind = sel.Kind,
                code = sel.Code,
                variants = sel.VariantCount,
            } : null,
        };

        internal void ContentSourceMod_Click(object sender, RoutedEventArgs e) => SetContentSource("mod");
        internal void ContentSourceVanilla_Click(object sender, RoutedEventArgs e) => SetContentSource("vanilla");
        internal void ContentKindCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshContentBrowser();
        internal void ContentSearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshContentBrowser();
        internal void ContentList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateContentBrowserButtons();

        internal void ContentList_DoubleClick(object sender, MouseButtonEventArgs e) => OpenSelectedContentRow();

        internal void ContentInspect_Click(object sender, RoutedEventArgs e) => OpenSelectedContentRow();

        void OpenSelectedContentRow()
        {
            if (main.ContentList?.SelectedItem is not ContentRow row) return;
            var item = row.Item;
            if (item.Source == "vanilla")
            {
                if (!CanCloneVanillaItem(item))
                {
                    main.SetStatus("Read-only vanilla media cannot be cloned directly.", "Dim");
                    return;
                }
                CopyVanillaFromUi(item);
                return;
            }
            if (string.Equals(item.Kind, "code", StringComparison.OrdinalIgnoreCase))
            {
                var full = AssetModel.SafeResolveInside(main.paths.ModDir, item.Path);
                if (File.Exists(full)) main.Code.SafeOpenInCodeFromUi(full);
                return;
            }
            if (AssetModel.IsSupportedAssetPath(item.Path))
            {
                try { main.Inspector.LoadAssetIntoInspector(item.Path, focusTab: true); }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            }
        }

        internal void ContentCopyVanilla_Click(object sender, RoutedEventArgs e)
        {
            if (main.ContentList?.SelectedItem is ContentRow row && row.Item.Source == "vanilla")
                CopyVanillaFromUi(row.Item);
        }

        void CopyVanillaFromUi(ContentBrowserItem item)
        {
            var rawShort = item.Code.Contains(':') ? item.Code[(item.Code.IndexOf(':') + 1)..] : item.Code;
            var cleanDefault = new string(rawShort.ToLowerInvariant().Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-').ToArray()).Trim('-');
            if (string.IsNullOrEmpty(cleanDefault) || !char.IsLetter(cleanDefault[0])) cleanDefault = "custom" + cleanDefault;
            var targetCode = PromptForCode("Clone Vanilla Asset", $"New code for '{item.Path}' inside {main.paths.ModName}:", cleanDefault + "copy");
            if (string.IsNullOrWhiteSpace(targetCode)) return;

            try
            {
                var res = ContentBrowserService.CopyVanillaAssetToMod(main.paths.ModDir, main.paths.GameDir, item.Path, targetCode, main.Inspector.assetHistory, main.paths.DataPath);
                var resNode = System.Text.Json.JsonSerializer.SerializeToNode(res);
                var relPath = resNode?["path"]?.GetValue<string>();
                main.Inspector.InvalidateAssetCodeCache();
                main.Files.RefreshFileTreePreservingSelection();
                main.Problems.RefreshDoctorProblems();
                SetContentSource("mod");
                if (!string.IsNullOrEmpty(relPath))
                    main.Inspector.LoadAssetIntoInspector(relPath, focusTab: true);
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Cloned {item.Code}", "Good", relPath);
                main.SetStatus($"Cloned vanilla asset to {relPath}", "Good");
            }
            catch (Exception ex)
            {
                main.SetStatus("Clone failed: " + ex.Message, "Bad");
            }
        }

        internal void ContentDuplicate_Click(object sender, RoutedEventArgs e)
        {
            if (main.ContentList?.SelectedItem is not ContentRow row || row.Item.Source != "mod") return;
            var rawShort = Path.GetFileNameWithoutExtension(row.Item.Path).ToLowerInvariant();
            var targetCode = PromptForCode("Duplicate Mod Asset", $"New code for duplicate of '{row.Item.Path}':", rawShort + "copy");
            if (string.IsNullOrWhiteSpace(targetCode)) return;

            try
            {
                var res = ContentBrowserService.DuplicateModAsset(main.paths.ModDir, row.Item.Path, targetCode, main.Inspector.assetHistory, main.paths.DataPath);
                var resNode = System.Text.Json.JsonSerializer.SerializeToNode(res);
                var relPath = resNode?["path"]?.GetValue<string>();
                main.Inspector.InvalidateAssetCodeCache();
                main.Files.RefreshFileTreePreservingSelection();
                main.Problems.RefreshDoctorProblems();
                RefreshContentBrowser();
                if (!string.IsNullOrEmpty(relPath))
                    main.Inspector.LoadAssetIntoInspector(relPath, focusTab: true);
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Duplicated {row.Item.Path}", "Good", relPath);
                main.SetStatus($"Duplicated asset to {relPath}", "Good");
            }
            catch (Exception ex)
            {
                main.SetStatus("Duplicate failed: " + ex.Message, "Bad");
            }
        }

        internal void ContentDelete_Click(object sender, RoutedEventArgs e)
        {
            if (main.ContentList?.SelectedItem is not ContentRow row || row.Item.Source != "mod") return;
            var named = StillNamed(row.Item.Path);
            var confirm = MessageBox.Show(main,
                $"Delete '{row.Item.Path}' from {main.paths.ModName}?" + (named.Length == 0 ? "" :
                    $"\n\n{named.Length} place{(named.Length == 1 ? " names" : "s name")} it and would point to nothing:\n" +
                    string.Join("\n", named.Take(8)) + (named.Length > 8 ? $"\n… and {named.Length - 8} more" : "")),
                "Delete Mod Asset",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;

            try
            {
                Delete(row.Item.Path, confirm: true);
                main.Inspector.InvalidateAssetCodeCache();
                main.Files.RefreshFileTreePreservingSelection();
                main.Problems.RefreshDoctorProblems();
                RefreshContentBrowser();
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Deleted {row.Item.Path}", "Dim", null);
                main.SetStatus($"Deleted {row.Item.Path}", "Dim");
            }
            catch (Exception ex)
            {
                main.SetStatus("Delete failed: " + ex.Message, "Bad");
            }
        }

        /// <summary>Deletes a file of the mod, and with it what could have been undone in it.</summary>
        object Delete(string path, bool confirm)
        {
            var told = ContentBrowserService.DeleteModAsset(main.paths.ModDir, path, confirm);
            main.Inspector.assetHistory.Forget(AssetModel.SafeResolveInside(main.paths.ModDir, path));
            return told;
        }

        internal string PromptForCode(string title, string prompt, string defaultValue)
        {
            var dlg = new Window
            {
                Title = title,
                Owner = main,
                Width = 400,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = (Brush)main.FindResource("Bg"),
                Foreground = (Brush)main.FindResource("Text"),
                FontFamily = main.FontFamily,
                FontSize = 13,
            };
            var box = new TextBox { Text = defaultValue ?? "", Margin = new Thickness(0, 6, 0, 12) };
            string accepted = null;
            var ok = new Button { Content = "OK", IsDefault = true, Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 6, 0), Background = new SolidColorBrush(Color.FromRgb(0x2F, 0x6B, 0x3A)) };
            var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(12, 4, 12, 4) };
            ok.Click += (_, _) => { accepted = box.Text?.Trim(); dlg.DialogResult = true; };
            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            btns.Children.Add(ok);
            btns.Children.Add(cancel);
            var panel = new StackPanel { Margin = new Thickness(14) };
            panel.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(box);
            panel.Children.Add(btns);
            dlg.Content = panel;
            if (main.paths.Headless) Native.ConfigureHeadlessWindow(dlg);
            box.SelectAll();
            return dlg.ShowDialog() == true ? accepted : null;
        }

        // ---------------------------------------------------------------- EditorApi Content Browser & Variants

        public object BrowseContent(string source, string kind, string query, int limit)
        {
            var items = ContentBrowserService.Browse(main.paths.ModDir, main.paths.GameDir, source, kind, query, limit);
            return new
            {
                ok = true,
                source = string.IsNullOrWhiteSpace(source) ? "mod" : source.Trim().ToLowerInvariant(),
                kind = string.IsNullOrWhiteSpace(kind) ? "all" : kind.Trim().ToLowerInvariant(),
                count = items.Count,
                items = items.Select(i => new
                {
                    source = i.Source,
                    domain = i.Domain,
                    path = i.Path,
                    kind = i.Kind,
                    code = i.Code,
                    displayName = i.DisplayName,
                    variantCount = i.VariantCount,
                    thumbnailPath = i.ThumbnailPath,
                }).ToArray()
            };
        }

        public object CopyVanillaAsset(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string vanillaPath = obj["vanilla_path"]?.GetValue<string>() ?? obj["vanillaPath"]?.GetValue<string>()
                ?? throw new ArgumentException("vanilla_path is required.");
            string newCode = obj["new_code"]?.GetValue<string>() ?? obj["newCode"]?.GetValue<string>()
                ?? throw new ArgumentException("new_code is required.");
            bool openInInspector = obj["open_in_inspector"]?.GetValue<bool>() ?? obj["openInInspector"]?.GetValue<bool>() ?? true;

            var res = ContentBrowserService.CopyVanillaAssetToMod(main.paths.ModDir, main.paths.GameDir, vanillaPath, newCode, main.Inspector.assetHistory, main.paths.DataPath);
            var resNode = System.Text.Json.JsonSerializer.SerializeToNode(res)?.AsObject();
            var relPath = resNode?["path"]?.GetValue<string>();
            main.Inspector.InvalidateAssetCodeCache();
            main.Files.RefreshFileTreePreservingSelection();
            main.Problems.RefreshDoctorProblems();
            RefreshContentBrowser();
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Cloned vanilla {vanillaPath}", "Good", relPath);
            if (openInInspector && !string.IsNullOrEmpty(relPath))
                main.Inspector.LoadAssetIntoInspector(relPath, focusTab: true);
            return res;
        }

        public object DuplicateAsset(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string relPath = obj["path"]?.GetValue<string>() ?? main.Inspector.currentAsset?.Path
                ?? throw new ArgumentException("Asset path is required.");
            string newCode = obj["new_code"]?.GetValue<string>() ?? obj["newCode"]?.GetValue<string>()
                ?? throw new ArgumentException("new_code is required.");
            bool openInInspector = obj["open_in_inspector"]?.GetValue<bool>() ?? obj["openInInspector"]?.GetValue<bool>() ?? true;

            var res = ContentBrowserService.DuplicateModAsset(main.paths.ModDir, relPath, newCode, main.Inspector.assetHistory, main.paths.DataPath);
            var resNode = System.Text.Json.JsonSerializer.SerializeToNode(res)?.AsObject();
            var newRelPath = resNode?["path"]?.GetValue<string>();
            main.Inspector.InvalidateAssetCodeCache();
            main.Files.RefreshFileTreePreservingSelection();
            main.Problems.RefreshDoctorProblems();
            RefreshContentBrowser();
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Duplicated {relPath}", "Good", newRelPath);
            if (openInInspector && !string.IsNullOrEmpty(newRelPath))
                main.Inspector.LoadAssetIntoInspector(newRelPath, focusTab: true);
            return res;
        }

        /// <summary>The places that certainly name an asset, for whoever is about to delete it.</summary>
        string[] StillNamed(string path)
        {
            if (!CanRename(AssetModel.ClassifyAsset(path), path.Replace('\\', '/'))) return Array.Empty<string>();
            try { return main.Renames.Find(path).Uses.Where(u => u.Certain && u.Why == null && u.Path != path).Select(u => $"{u.Path}:{u.Line}").Distinct().ToArray(); }
            catch (Exception e) when (RenamePanel.Expected(e)) { return Array.Empty<string>(); }   // a file that cannot be read can still go
        }

        public object DeleteAsset(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string relPath = obj["path"]?.GetValue<string>()
                ?? throw new ArgumentException("Asset path is required.");
            bool confirm = obj["confirm"]?.GetValue<bool>() ?? false;

            var named = confirm ? StillNamed(relPath) : Array.Empty<string>();
            var res = System.Text.Json.JsonSerializer.SerializeToNode(Delete(relPath, confirm));
            res["still_named"] = new JsonArray(named.Take(100).Select(n => (JsonNode)n).ToArray());
            main.Inspector.InvalidateAssetCodeCache();
            main.Files.RefreshFileTreePreservingSelection();
            main.Problems.RefreshDoctorProblems();
            RefreshContentBrowser();
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Deleted {relPath}", "Dim", null);
            return res;
        }

        public object GetAssetVariants(string relPath)
        {
            var targetRel = string.IsNullOrWhiteSpace(relPath) ? main.Inspector.currentAsset?.Path : relPath;
            if (string.IsNullOrWhiteSpace(targetRel))
                throw new ArgumentException("Specify an asset path or inspect a block/item/creature first.");
            var inspected = AssetModel.InspectAsset(main.paths.ModDir, targetRel, main.Inspector.assetHistory, main.Inspector.liveSchema, main.paths.GameDir);
            if (inspected.Variants == null)
                throw new ArgumentException($"Asset '{inspected.Path}' ({inspected.Kind}) does not expand variants.");
            return new
            {
                ok = true,
                path = inspected.Path,
                kind = inspected.Kind,
                totalCount = inspected.Variants.TotalCount,
                groups = inspected.Variants.Groups.Select(g => new
                {
                    code = g.Code,
                    states = g.States,
                    loadFromProperties = g.LoadFromProperties,
                    combine = g.Combine,
                }).ToArray(),
                byTypeKeys = inspected.Variants.ByTypeKeys,
                codes = inspected.Variants.SampleCodes,
            };
        }
    }
}
