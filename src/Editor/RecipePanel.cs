using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json.Linq;

namespace VsLive.Editor
{
    /// <summary>The recipe grid and voxel layers in the inspector.</summary>
    internal sealed class RecipePanel(MainWindow main)
    {
        int activeVoxelLayer;
        char activeGridSymbol = 'A';

        internal void RenderRecipeVisualPanel(InspectedAsset inspected)
        {
            JToken parsed;
            try { parsed = JToken.Parse(CommentPreservingJson.StripUtf8Bom(inspected.RawText), AssetModel.RelaxedJson); }
            catch { return; }

            var visual = RecipeVisualModel.AnalyzeRecipe(inspected.Path, parsed);
            if (visual == null) return;

            string keyPrefix = visual.IsArrayRoot ? "0." : "";
            var dimBrush = (Brush)main.FindResource("Dim");
            var textBrush = (Brush)main.FindResource("Text");
            var accentBrush = (Brush)main.FindResource("Accent");
            var panelBg = new SolidColorBrush(Color.FromRgb(0x1E, 0x21, 0x26));
            var filledBrush = new SolidColorBrush(Color.FromRgb(0x7A, 0x52, 0x1E));
            var emptyBrush = new SolidColorBrush(Color.FromRgb(0x26, 0x29, 0x30));

            if (visual.Family == "grid")
            {
                string patKey = keyPrefix + "ingredientPattern";
                var symbols = visual.Ingredients
                    .Select(i => string.IsNullOrEmpty(i.Symbol) ? 'A' : i.Symbol[0])
                    .Append('_')
                    .Distinct()
                    .ToArray();
                if (!symbols.Contains(activeGridSymbol))
                    activeGridSymbol = symbols.FirstOrDefault(c => c != '_', 'A');

                main.InspectorTools.Children.Add(new TextBlock
                {
                    Text = $"GRID RECIPE · {visual.Width}x{visual.Height}{(visual.Shapeless ? " · Shapeless" : "")} -> {visual.OutputQuantity}x {visual.OutputCode}",
                    Foreground = accentBrush,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 6)
                });

                var palette = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
                palette.Children.Add(new TextBlock { Text = "Brush:", Foreground = dimBrush, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
                var paletteBtns = new List<(char Sym, Button Btn)>();
                foreach (var sym in symbols)
                {
                    var symCap = sym;
                    var ingInfo = visual.Ingredients.FirstOrDefault(i => i.Symbol.Length > 0 && i.Symbol[0] == symCap);
                    var b = new Button
                    {
                        Content = symCap == '_' ? "_ (empty)" : $"{symCap} ({ShortAssetLabel(ingInfo?.Code)})",
                        Padding = new Thickness(7, 2, 7, 2),
                        Margin = new Thickness(0, 0, 4, 2),
                        Background = symCap == activeGridSymbol ? filledBrush : emptyBrush,
                        Tag = symCap
                    };
                    b.Click += (_, _) =>
                    {
                        activeGridSymbol = symCap;
                        foreach (var (s, btn) in paletteBtns)
                            btn.Background = s == activeGridSymbol ? filledBrush : emptyBrush;
                    };
                    paletteBtns.Add((symCap, b));
                    palette.Children.Add(b);
                }
                main.InspectorTools.Children.Add(palette);

                var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
                for (int r = 0; r < visual.Height; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (int c = 0; c < visual.Width; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                for (int r = 0; r < visual.Height; r++)
                {
                    for (int c = 0; c < visual.Width; c++)
                    {
                        int rr = r, cc = c;
                        char ch = rr < visual.GridRows.Length && cc < visual.GridRows[rr].Length ? visual.GridRows[rr][cc] : '_';
                        var cell = new Button
                        {
                            Width = 44,
                            Height = 32,
                            Margin = new Thickness(2),
                            FontWeight = FontWeights.SemiBold,
                            Content = ch.ToString(),
                            Background = ch == '_' ? emptyBrush : filledBrush,
                            Foreground = textBrush,
                            ToolTip = $"Row {rr + 1}, Col {cc + 1} — click to paint '{activeGridSymbol}'"
                        };
                        System.Windows.Automation.AutomationProperties.SetAutomationId(cell, $"RecipeGridCell_{rr}_{cc}");
                        System.Windows.Automation.AutomationProperties.SetName(cell, $"Grid cell {rr},{cc}");
                        cell.Click += (_, _) =>
                        {
                            string curPat = main.Inspector.inspectorTextBoxes.TryGetValue(patKey, out var tb) ? tb.Text : string.Join(",", visual.GridRows);
                            string nextPat = RecipeVisualModel.SetGridCell(curPat, visual.Width, visual.Height, rr, cc, activeGridSymbol);
                            if (tb != null) tb.Text = nextPat;
                            cell.Content = activeGridSymbol.ToString();
                            cell.Background = activeGridSymbol == '_' ? emptyBrush : filledBrush;
                        };
                        Grid.SetRow(cell, r);
                        Grid.SetColumn(cell, c);
                        grid.Children.Add(cell);
                    }
                }
                main.InspectorTools.Children.Add(grid);
                main.InspectorToolsPanel.Visibility = Visibility.Visible;
                return;
            }

            if (visual.Family is "smithing" or "knapping" or "clayforming" && visual.Layers.Length > 0)
            {
                string patKey = keyPrefix + "pattern";
                activeVoxelLayer = Math.Clamp(activeVoxelLayer, 0, visual.Layers.Length - 1);

                main.InspectorTools.Children.Add(new TextBlock
                {
                    Text = $"{visual.Family.ToUpperInvariant()} VOXELS · {visual.Layers.Length} layer(s) ({visual.Rows}x{visual.Cols}) -> {visual.OutputQuantity}x {visual.OutputCode}",
                    Foreground = accentBrush,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 6)
                });

                var nav = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
                var layerLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = textBrush, FontSize = 11, Margin = new Thickness(0, 0, 8, 0) };
                var prevBtn = new Button { Content = "<", Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 0, 4, 0) };
                var nextBtn = new Button { Content = ">", Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 0, 6, 0) };
                var addBtn = new Button { Content = "+ Layer", Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 0, 4, 0) };
                var delBtn = new Button { Content = "- Layer", Padding = new Thickness(7, 2, 7, 2) };
                nav.Children.Add(layerLabel);
                nav.Children.Add(prevBtn);
                nav.Children.Add(nextBtn);
                nav.Children.Add(addBtn);
                nav.Children.Add(delBtn);
                main.InspectorTools.Children.Add(nav);

                var voxelHost = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
                var voxelScroll = new ScrollViewer
                {
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = voxelHost
                };
                main.InspectorTools.Children.Add(voxelScroll);

                void RebuildVoxelLayerGrid()
                {
                    string curText = main.Inspector.inspectorTextBoxes.TryGetValue(patKey, out var tb) ? tb.Text : RecipeVisualModel.FormatVoxelText(visual.Layers);
                    var layers = RecipeVisualModel.ParseVoxelText(curText);
                    if (layers.Count == 0) layers = visual.Layers.ToList();
                    activeVoxelLayer = Math.Clamp(activeVoxelLayer, 0, layers.Count - 1);
                    layerLabel.Text = $"Layer {activeVoxelLayer + 1}/{layers.Count}";
                    prevBtn.IsEnabled = activeVoxelLayer > 0;
                    nextBtn.IsEnabled = activeVoxelLayer + 1 < layers.Count;
                    delBtn.IsEnabled = layers.Count > 1;

                    voxelHost.Children.Clear();
                    voxelHost.RowDefinitions.Clear();
                    voxelHost.ColumnDefinitions.Clear();
                    var activeRows = layers[activeVoxelLayer];
                    int rCount = activeRows.Length;
                    int cCount = rCount > 0 ? activeRows.Max(r => r.Length) : 0;
                    for (int r = 0; r < rCount; r++) voxelHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    for (int c = 0; c < cCount; c++) voxelHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    for (int r = 0; r < rCount; r++)
                    {
                        for (int c = 0; c < cCount; c++)
                        {
                            int rr = r, cc = c;
                            char ch = cc < activeRows[rr].Length ? activeRows[rr][cc] : '_';
                            bool isSolid = ch == '#';
                            var vBtn = new Button
                            {
                                Width = 24,
                                Height = 24,
                                Margin = new Thickness(1),
                                Padding = new Thickness(0),
                                FontSize = 11,
                                Content = isSolid ? "#" : "_",
                                Background = isSolid ? filledBrush : panelBg,
                                Foreground = textBrush
                            };
                            System.Windows.Automation.AutomationProperties.SetAutomationId(vBtn, $"VoxelCell_{rr}_{cc}");
                            System.Windows.Automation.AutomationProperties.SetName(vBtn, $"Voxel {rr},{cc}");
                            vBtn.Click += (_, _) =>
                            {
                                string cur = main.Inspector.inspectorTextBoxes.TryGetValue(patKey, out var patBox) ? patBox.Text : curText;
                                string next = RecipeVisualModel.ToggleVoxelCell(cur, activeVoxelLayer, rr, cc);
                                if (patBox != null) patBox.Text = next;
                                RebuildVoxelLayerGrid();
                            };
                            Grid.SetRow(vBtn, r);
                            Grid.SetColumn(vBtn, c);
                            voxelHost.Children.Add(vBtn);
                        }
                    }
                }

                prevBtn.Click += (_, _) => { if (activeVoxelLayer > 0) { activeVoxelLayer--; RebuildVoxelLayerGrid(); } };
                nextBtn.Click += (_, _) => { activeVoxelLayer++; RebuildVoxelLayerGrid(); };
                addBtn.Click += (_, _) =>
                {
                    if (!main.Inspector.inspectorTextBoxes.TryGetValue(patKey, out var patBox)) return;
                    patBox.Text = RecipeVisualModel.AddVoxelLayer(patBox.Text, visual.Rows > 0 ? visual.Rows : 4, visual.Cols > 0 ? visual.Cols : 4);
                    activeVoxelLayer = RecipeVisualModel.ParseVoxelText(patBox.Text).Count - 1;
                    RebuildVoxelLayerGrid();
                };
                delBtn.Click += (_, _) =>
                {
                    if (!main.Inspector.inspectorTextBoxes.TryGetValue(patKey, out var patBox)) return;
                    patBox.Text = RecipeVisualModel.RemoveVoxelLayer(patBox.Text, activeVoxelLayer);
                    RebuildVoxelLayerGrid();
                };

                RebuildVoxelLayerGrid();
                main.InspectorToolsPanel.Visibility = Visibility.Visible;
                return;
            }

            if (visual.Family is "barrel" or "cooking" or "alloy")
            {
                var ingText = string.Join(" + ", visual.Ingredients.Select(i => $"{i.Quantity}x {ShortAssetLabel(i.Code)}"));
                main.InspectorTools.Children.Add(new TextBlock
                {
                    Text = $"{visual.Family.ToUpperInvariant()} RECIPE · {ingText} -> {visual.OutputQuantity}x {ShortAssetLabel(visual.OutputCode)}",
                    Foreground = accentBrush,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap
                });
                main.InspectorToolsPanel.Visibility = Visibility.Visible;
            }
        }

        static string ShortAssetLabel(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return "?";
            int c = code.IndexOf(':');
            return c >= 0 ? code[(c + 1)..] : code;
        }
    }
}
