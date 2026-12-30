using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsLive.Editor
{
    /// <summary>What a JSON patch would change in its target.</summary>
    internal sealed class PatchPanel(MainWindow main)
    {
        internal void RenderPatchPreviewPanel(InspectedAsset inspected)
        {
            var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            var addBtn = new Button { Content = "+ Patch entry", Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 0, 6, 0) };
            addBtn.Click += (_, _) =>
            {
                try
                {
                    var arr = JToken.Parse(CommentPreservingJson.StripUtf8Bom(inspected.RawText), AssetModel.RelaxedJson) as JArray ?? new JArray();
                    arr.Add(new JObject
                    {
                        ["op"] = "replace",
                        ["file"] = "game:itemtypes/resource/stick.json",
                        ["path"] = "/maxstacksize",
                        ["value"] = 64,
                        ["side"] = "Server"
                    });
                    var nextRaw = arr.ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n";
                    var updated = AssetModel.ApplyEditsFromRequest(main.paths.ModDir, inspected.Path, null, nextRaw, null, null, main.Inspector.assetHistory, main.Inspector.liveSchema, main.paths.GameDir);
                    main.Inspector.ApplyInspectedModel(updated, focusTab: false);
                    main.Problems.RefreshDoctorProblems();
                    main.Browser.RefreshContentBrowser();
                }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            };
            top.Children.Add(addBtn);

            PatchPreviewResult preview;
            try
            {
                preview = PatchPreviewService.PreviewPatchFile(main.paths.ModDir, main.paths.GameDir, inspected.Path);
            }
            catch (Exception ex)
            {
                var errStatus = new TextBlock
                {
                    Text = "Patch error: " + ex.Message,
                    Foreground = (Brush)main.FindResource("Bad"),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(errStatus, "PatchPreviewStatus");
                main.InspectorTools.Children.Add(top);
                main.InspectorTools.Children.Add(errStatus);
                main.InspectorToolsPanel.Visibility = Visibility.Visible;
                return;
            }

            var status = new TextBlock
            {
                Text = preview.Ok
                    ? $"{preview.AppliedCount}/{preview.TotalEntries} patch entry(ies) applied cleanly (live preview)"
                    : $"Patch error ({preview.FailedCount} failed, {preview.AppliedCount} ok): {preview.ErrorSummary}",
                Foreground = preview.Ok ? new SolidColorBrush(Color.FromRgb(0x88, 0xD4, 0x98)) : (Brush)main.FindResource("Bad"),
                FontWeight = FontWeights.SemiBold,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(status, "PatchPreviewStatus");
            main.InspectorTools.Children.Add(top);
            main.InspectorTools.Children.Add(status);

            var sb = new System.Text.StringBuilder();
            foreach (var target in preview.Targets)
            {
                sb.AppendLine($"=== {target.File} ({target.ResolvedSource ?? "unresolved"}) ===");
                sb.AppendLine(target.Diff);
            }
            var diffBox = new TextBox
            {
                Text = sb.ToString().TrimEnd(),
                IsReadOnly = true,
                AcceptsReturn = true,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11,
                MaxHeight = 180,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = new SolidColorBrush(Color.FromRgb(0x16, 0x18, 0x1C)),
                Foreground = (Brush)main.FindResource("Text")
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(diffBox, "PatchPreviewDiff");
            main.InspectorTools.Children.Add(diffBox);
            main.InspectorToolsPanel.Visibility = Visibility.Visible;
        }

        public object PreviewPatch(string relPath)
        {
            var target = string.IsNullOrWhiteSpace(relPath) ? main.Inspector.currentAsset?.Path : relPath;
            if (string.IsNullOrWhiteSpace(target))
                throw new ArgumentException("Specify a patch asset path or inspect a patch first.");
            var res = PatchPreviewService.PreviewPatchFile(main.paths.ModDir, main.paths.GameDir, target);
            return new
            {
                ok = res.Ok,
                path = res.Path,
                totalEntries = res.TotalEntries,
                appliedCount = res.AppliedCount,
                failedCount = res.FailedCount,
                errorSummary = res.ErrorSummary,
                entries = res.Entries.Select(e => new
                {
                    index = e.Index,
                    op = e.Op,
                    file = e.File,
                    path = e.Path,
                    side = e.Side,
                    hasDependsOn = e.HasDependsOn,
                    ok = e.Ok,
                    error = e.Error,
                    before = e.Before,
                    after = e.After
                }).ToArray(),
                targets = res.Targets.Select(t => new
                {
                    file = t.File,
                    resolvedSource = t.ResolvedSource,
                    ok = t.Ok,
                    appliedCount = t.AppliedCount,
                    failedCount = t.FailedCount,
                    diff = t.Diff,
                    patchedJson = t.PatchedJson,
                    truncated = t.Truncated
                }).ToArray()
            };
        }
    }
}
