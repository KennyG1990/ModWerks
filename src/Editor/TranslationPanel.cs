using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VsLive.Editor
{
    /// <summary>The table of the mod's translations.</summary>
    internal sealed class TranslationPanel(MainWindow main)
    {
        string transQuery = "";
        bool transMissingOnly;
        internal string transLoadedModDir;
        internal readonly Dictionary<(string Locale, string Key), string> pendingTranslationEdits = new();

        internal void RenderTranslationTablePanel(InspectedAsset inspected)
        {
            TranslationTableResult table;
            try { table = TranslationTableService.LoadTable(main.paths.ModDir, null, transMissingOnly, transQuery); }
            catch (Exception ex)
            {
                main.InspectorTools.Children.Add(new TextBlock { Text = ex.Message, Foreground = (Brush)main.FindResource("Bad"), TextWrapping = TextWrapping.Wrap });
                main.InspectorToolsPanel.Visibility = Visibility.Visible;
                return;
            }

            var dimBrush = (Brush)main.FindResource("Dim");
            var textBrush = (Brush)main.FindResource("Text");
            var warnBg = new SolidColorBrush(Color.FromRgb(0x46, 0x2B, 0x22));

            var summary = new TextBlock
            {
                Text = $"Translations · {table.TotalKeys} key(s) · {table.MissingCount} missing · Locales: {string.Join(", ", table.Locales)}",
                Foreground = table.MissingCount > 0 ? new SolidColorBrush(Color.FromRgb(0xF0, 0xB8, 0x5A)) : new SolidColorBrush(Color.FromRgb(0x88, 0xD4, 0x98)),
                FontWeight = FontWeights.SemiBold,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(summary, "TranslationsSummary");
            main.InspectorTools.Children.Add(summary);

            var tableScroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var rowsNotice = new TextBlock
            {
                Foreground = dimBrush,
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
                Visibility = Visibility.Collapsed
            };

            void RebuildTranslationRows(TranslationTableResult curTable)
            {
                summary.Text = $"Translations · {curTable.TotalKeys} key(s) · {curTable.MissingCount} missing · Locales: {string.Join(", ", curTable.Locales)}";
                summary.Foreground = curTable.MissingCount > 0
                    ? new SolidColorBrush(Color.FromRgb(0xF0, 0xB8, 0x5A))
                    : new SolidColorBrush(Color.FromRgb(0x88, 0xD4, 0x98));

                var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(125) });
                foreach (var _ in curTable.Locales)
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(135) });

                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var keyHdr = new TextBlock { Text = "Key", Foreground = dimBrush, FontSize = 10, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 4, 4) };
                Grid.SetRow(keyHdr, 0); Grid.SetColumn(keyHdr, 0);
                grid.Children.Add(keyHdr);
                for (int c = 0; c < curTable.Locales.Length; c++)
                {
                    var loc = curTable.Locales[c];
                    int missCount = curTable.MissingByLocale.GetValueOrDefault(loc);
                    var locHdr = new TextBlock
                    {
                        Text = missCount > 0 ? $"{loc} ({missCount} miss)" : loc,
                        Foreground = missCount > 0 ? new SolidColorBrush(Color.FromRgb(0xF0, 0xB8, 0x5A)) : dimBrush,
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(2, 0, 4, 4)
                    };
                    Grid.SetRow(locHdr, 0); Grid.SetColumn(locHdr, c + 1);
                    grid.Children.Add(locHdr);
                }

                int shown = 0;
                foreach (var row in curTable.Rows.Take(60))
                {
                    shown++;
                    grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var kt = new TextBlock
                    {
                        Text = row.Key,
                        Foreground = row.MissingLocales.Length > 0 ? new SolidColorBrush(Color.FromRgb(0xF0, 0xB8, 0x5A)) : textBrush,
                        FontSize = 11,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        ToolTip = row.Key,
                        Margin = new Thickness(2, 1, 4, 1)
                    };
                    Grid.SetRow(kt, shown); Grid.SetColumn(kt, 0);
                    grid.Children.Add(kt);

                    for (int c = 0; c < curTable.Locales.Length; c++)
                    {
                        var loc = curTable.Locales[c];
                        var rowKey = row.Key;
                        var initialVal = row.Values.GetValueOrDefault(loc, "");
                        var displayVal = pendingTranslationEdits.TryGetValue((loc, rowKey), out var pendingVal) ? pendingVal : initialVal;
                        bool isMissing = row.MissingLocales.Contains(loc, StringComparer.OrdinalIgnoreCase);
                        var tb = new TextBox
                        {
                            Text = displayVal,
                            FontSize = 11,
                            Padding = new Thickness(4, 2, 4, 2),
                            Margin = new Thickness(2, 1, 2, 1),
                            Background = isMissing ? warnBg : new SolidColorBrush(Color.FromRgb(0x20, 0x23, 0x28))
                        };
                        System.Windows.Automation.AutomationProperties.SetAutomationId(tb, $"TransCell_{loc}_{rowKey}");
                        tb.TextChanged += (_, _) =>
                        {
                            var cur = tb.Text ?? "";
                            if (string.Equals(cur, initialVal, StringComparison.Ordinal))
                                pendingTranslationEdits.Remove((loc, rowKey));
                            else
                                pendingTranslationEdits[(loc, rowKey)] = cur;
                        };
                        Grid.SetRow(tb, shown); Grid.SetColumn(tb, c + 1);
                        grid.Children.Add(tb);
                    }
                }

                tableScroll.Content = grid;
                if (curTable.Rows.Length > 60)
                {
                    rowsNotice.Text = $"Showing 60 of {curTable.Rows.Length} key(s); refine filter to narrow.";
                    rowsNotice.Visibility = Visibility.Visible;
                }
                else
                {
                    rowsNotice.Visibility = Visibility.Collapsed;
                }
            }

            var controls = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            var missingCb = new CheckBox
            {
                Content = "Missing only",
                IsChecked = transMissingOnly,
                Foreground = textBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 2)
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(missingCb, "TranslationsMissingOnly");
            missingCb.Click += (_, _) =>
            {
                transMissingOnly = missingCb.IsChecked == true;
                try { RebuildTranslationRows(TranslationTableService.LoadTable(main.paths.ModDir, null, transMissingOnly, transQuery)); }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            };

            var filterBox = new TextBox
            {
                Width = 110,
                Text = transQuery,
                ToolTip = "Filter translation keys or values",
                Margin = new Thickness(0, 0, 6, 2)
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(filterBox, "TranslationsFilterBox");
            filterBox.TextChanged += (_, _) =>
            {
                transQuery = filterBox.Text ?? "";
                try { RebuildTranslationRows(TranslationTableService.LoadTable(main.paths.ModDir, null, transMissingOnly, transQuery)); }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            };

            var addKeyBtn = new Button { Content = "+ Key", Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 0, 4, 2) };
            addKeyBtn.Click += (_, _) =>
            {
                var key = main.Browser.PromptForCode("Add Translation Key", "Enter translation key (e.g. item-spicedloaf):", "");
                if (string.IsNullOrWhiteSpace(key)) return;
                try
                {
                    TranslationTableService.SetTranslations(main.paths.ModDir, new[] { ("en", key.Trim(), "") }, main.Inspector.assetHistory);
                    main.Files.RefreshFileTreePreservingSelection();
                    main.Problems.RefreshDoctorProblems();
                    main.Browser.RefreshContentBrowser();
                    main.Inspector.LoadAssetIntoInspector(inspected.Path, focusTab: false);
                }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            };

            var addLocaleBtn = new Button { Content = "+ Locale", Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 0, 4, 2) };
            addLocaleBtn.Click += (_, _) =>
            {
                var loc = main.Browser.PromptForCode("Add Translation Locale", "Enter BCP-47 locale code (e.g. de, es, pt-br):", "de");
                if (string.IsNullOrWhiteSpace(loc)) return;
                try
                {
                    var norm = TranslationTableService.NormalizeLocale(loc);
                    TranslationTableService.SetTranslations(main.paths.ModDir, new[] { (norm, "tabname-" + table.ModId, main.paths.ModName) }, main.Inspector.assetHistory);
                    main.Files.RefreshFileTreePreservingSelection();
                    main.Problems.RefreshDoctorProblems();
                    main.Browser.RefreshContentBrowser();
                    main.Inspector.LoadAssetIntoInspector($"assets/{table.ModId}/lang/{norm}.json", focusTab: true);
                }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            };

            var saveTransBtn = new Button
            {
                Content = "Save table",
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, 0, 2),
                Background = new SolidColorBrush(Color.FromRgb(0x2F, 0x6B, 0x3A))
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(saveTransBtn, "SaveTranslationsButton");
            saveTransBtn.Click += (_, _) =>
            {
                if (pendingTranslationEdits.Count == 0)
                {
                    main.SetStatus("No translation table changes to save.", "Dim");
                    return;
                }
                var dirty = pendingTranslationEdits.Select(kv => (kv.Key.Locale, kv.Key.Key, kv.Value)).ToList();
                try
                {
                    var (_, _, touched) = TranslationTableService.SetTranslations(main.paths.ModDir, dirty, main.Inspector.assetHistory);
                    pendingTranslationEdits.Clear();
                    main.Files.RefreshFileTreePreservingSelection();
                    main.Inspector.InvalidateAssetCodeCache();
                    main.Problems.RefreshDoctorProblems();
                    main.Browser.RefreshContentBrowser();
                    main.Inspector.LoadAssetIntoInspector(inspected.Path, focusTab: false);
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Saved translations", "Good", string.Join(", ", touched));
                    main.SetStatus($"Saved {dirty.Count} translation(s)", "Good");
                }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            };

            controls.Children.Add(missingCb);
            controls.Children.Add(filterBox);
            controls.Children.Add(addKeyBtn);
            controls.Children.Add(addLocaleBtn);
            controls.Children.Add(saveTransBtn);
            main.InspectorTools.Children.Add(controls);
            main.InspectorTools.Children.Add(tableScroll);
            main.InspectorTools.Children.Add(rowsNotice);
            RebuildTranslationRows(table);
            main.InspectorToolsPanel.Visibility = Visibility.Visible;
        }

        internal void OpenTranslations_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(main.paths.ModDir)) return;
            var info = AssetModel.ReadProjectInfo(main.paths.ModDir);
            if (info == null)
            {
                main.Inspector.ShowInspectorError("Open a mod with modinfo.json before editing translations.");
                return;
            }
            string enRel = $"assets/{info.ModId}/lang/en.json";
            string enFull = AssetModel.SafeResolveInside(main.paths.ModDir, enRel);
            if (!File.Exists(enFull))
                TranslationTableService.SetTranslations(main.paths.ModDir, new[] { ("en", "tabname-" + info.ModId, info.Name ?? main.paths.ModName) }, main.Inspector.assetHistory);
            main.Inspector.LoadAssetIntoInspector(enRel, focusTab: true);
        }

        // ---------------------------------------------------------------- EditorApi Translations & Patch Preview

        public object GetTranslations(string locale, bool missingOnly, string query)
        {
            var res = TranslationTableService.LoadTable(main.paths.ModDir, locale, missingOnly, query);
            return new
            {
                ok = true,
                modId = res.ModId,
                locales = res.Locales,
                totalKeys = res.TotalKeys,
                missingCount = res.MissingCount,
                missingByLocale = res.MissingByLocale,
                rows = res.Rows.Select(r => new
                {
                    key = r.Key,
                    values = r.Values,
                    isExpected = r.IsExpected,
                    missingLocales = r.MissingLocales
                }).ToArray()
            };
        }

        public object SetTranslations(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            var edits = new List<(string Locale, string Key, string Value)>();
            string topLocale = obj["locale"]?.GetValue<string>();

            if (obj["entries"] is JsonArray arr && arr.Count > 0)
            {
                foreach (var item in arr)
                {
                    if (item is not JsonObject eo)
                        throw new ArgumentException("Each translation entry must be an object with locale, key, and value.");
                    string loc = eo["locale"]?.GetValue<string>() ?? topLocale;
                    string key = eo["key"]?.GetValue<string>();
                    string val = eo.TryGetPropertyValue("value", out var vn) ? vn?.ToString() : null;
                    edits.Add((loc, key, val));
                }
            }
            else
            {
                string key = obj["key"]?.GetValue<string>();
                string val = obj.TryGetPropertyValue("value", out var vn) ? vn?.ToString() : null;
                edits.Add((topLocale, key, val));
            }

            var (table, findings, touched) = TranslationTableService.SetTranslations(main.paths.ModDir, edits, main.Inspector.assetHistory);
            main.Files.RefreshFileTreePreservingSelection();
            main.Inspector.InvalidateAssetCodeCache();
            main.Problems.RefreshDoctorProblems();
            main.Browser.RefreshContentBrowser();
            pendingTranslationEdits.Clear();
            if (main.Inspector.currentAsset?.Kind == "lang")
                main.Inspector.LoadAssetIntoInspector(main.Inspector.currentAsset.Path, focusTab: false);
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Updated translations", "Good", string.Join(", ", touched));

            return new
            {
                ok = true,
                modId = table.ModId,
                locales = table.Locales,
                totalKeys = table.TotalKeys,
                missingCount = table.MissingCount,
                missingByLocale = table.MissingByLocale,
                touched,
                findings
            };
        }
    }
}
