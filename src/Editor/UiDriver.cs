using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace VsLive.Editor
{
    /// <summary>Lets a test or an agent press the window's own buttons and read its controls.</summary>
    internal sealed class UiDriver(MainWindow main)
    {
        /// <summary>
        /// In-process WPF UI automation endpoint executed on the UI Dispatcher without Win32 SetFocus or UIAutomationCore.
        /// </summary>
        public object DriveUi(JsonNode body)
        {
            string action = (body?["action"]?.GetValue<string>() ?? "query").Trim().ToLowerInvariant();
            string windowFilter = body?["window"]?.GetValue<string>();
            string parentId = body?["parent_id"]?.GetValue<string>();
            string parentName = body?["parent_name"]?.GetValue<string>();
            string id = body?["id"]?.GetValue<string>();
            string name = body?["name"]?.GetValue<string>();
            string containsText = body?["contains_text"]?.GetValue<string>();
            string controlType = body?["control_type"]?.GetValue<string>();
            string value = body?["value"]?.GetValue<string>();
            bool runAsync = body?["async"]?.GetValue<bool>() ?? false;

            var windows = Application.Current.Windows.OfType<Window>()
                .Where(w => w.IsVisible && (string.IsNullOrWhiteSpace(windowFilter)
                    || (w.Title?.Contains(windowFilter, StringComparison.OrdinalIgnoreCase) ?? false)))
                .OrderBy(w => ReferenceEquals(w, main) ? 1 : 0)
                .ToList();

            var matches = new List<(Window Win, FrameworkElement Element)>();
            bool refused = false;
            foreach (var win in windows)
            {
                win.UpdateLayout();
                var roots = ResolveUiRoots(win, parentId, parentName);
                foreach (var root in roots)
                {
                    foreach (var fe in CollectVisibleElements(root))
                    {
                        if (!MatchesUiFilter(fe, id, name, controlType, containsText)) continue;
                        if (action != "query" && UserOnly(win, fe)) { refused = true; continue; }
                        if (!matches.Any(m => ReferenceEquals(m.Element, fe)))
                            matches.Add((win, fe));
                    }
                }
            }

            if (refused && matches.Count == 0)
                throw new EditorApi.ForbiddenException("forbidden: only the user can press this, because it decides which agents may use the editor.");
            return action switch
            {
                "query" => BuildUiQueryResult(matches),
                "click" => ExecuteUiClick(matches, runAsync),
                "select" => ExecuteUiSelect(windows, matches, parentId, parentName, containsText),
                "set_value" => ExecuteUiSetValue(matches, value),
                "toggle" => ExecuteUiToggle(matches),
                "select_combo" => ExecuteUiSelectCombo(matches, value),
                _ => throw new ArgumentException($"Unknown /ui action '{action}'. Choose query, click, select, set_value, toggle, or select_combo.")
            };
        }

        /// <summary>The window that is open in front of the editor, for a picture of it. The ones above stay a person's own: they show codes.</summary>
        internal Window InFront()
        {
            var front = Application.Current.Windows.OfType<Window>().LastOrDefault(w => !ReferenceEquals(w, main) && w.IsVisible && w is not AvalonDock.Controls.LayoutFloatingWindowControl)
                ?? throw new InvalidOperationException("No window is open in front of the editor. Target editor shows the editor itself.");
            return !UserOnly(front, front) ? front : throw new InvalidOperationException($"The window {front.Title} is for the person at the computer.");
        }

        /// <summary>
        /// What decides who may drive the editor: the approval and Plugins windows, and everything on the Agents tab.
        /// Nothing sent over HTTP can use it.
        /// </summary>
        bool UserOnly(Window win, DependencyObject element)
        {
            if (main.Agents.testApprovals) return false;
            if (win is AgentApprovalDialog or PluginsDialog) return true;
            for (; element != null; element = VisualTreeHelper.GetParent(element))
                if (ReferenceEquals(element, main.AgentsTab.Content)) return true;
            return false;
        }

        static List<DependencyObject> ResolveUiRoots(Window win, string parentId, string parentName)
        {
            if (string.IsNullOrEmpty(parentId) && string.IsNullOrEmpty(parentName))
                return new List<DependencyObject> { win };

            var parents = new List<DependencyObject>();
            foreach (var fe in CollectVisibleElements(win))
            {
                if (!string.IsNullOrEmpty(parentId) && !string.Equals(ElementId(fe), parentId, StringComparison.Ordinal)) continue;
                if (!string.IsNullOrEmpty(parentName) && !string.Equals(ElementName(fe), parentName, StringComparison.Ordinal)) continue;
                parents.Add(fe);
            }
            return parents;
        }

        static IEnumerable<FrameworkElement> CollectVisibleElements(DependencyObject root)
        {
            if (root == null) yield break;
            if (root is UIElement uie && !uie.IsVisible) yield break;
            if (root is FrameworkElement self) yield return self;

            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                foreach (var desc in CollectVisibleElements(child))
                    yield return desc;
            }
        }

        static string ElementId(FrameworkElement fe)
        {
            var autoId = AutomationProperties.GetAutomationId(fe);
            return !string.IsNullOrEmpty(autoId) ? autoId : (fe.Name ?? "");
        }

        static string ItemLabel(object item) => item switch
        {
            ContentControl cc => cc.Content is TextBlock inner ? (inner.Text ?? "") : (cc.Content?.ToString() ?? ""),
            TextBlock tb => tb.Text ?? "",
            _ => item?.ToString() ?? ""
        };

        static string ElementName(FrameworkElement fe)
        {
            var autoName = AutomationProperties.GetName(fe);
            if (!string.IsNullOrEmpty(autoName)) return autoName;
            return fe switch
            {
                TextBlock tb => tb.Text ?? "",
                HeaderedContentControl hcc => hcc.Header?.ToString() ?? "",
                ContentControl cc => cc.Content is TextBlock inner ? (inner.Text ?? "") : (cc.Content?.ToString() ?? ""),
                _ => ""
            };
        }

        static string ElementText(FrameworkElement fe) => fe switch
        {
            TextBlock tb => tb.Text ?? "",
            TextBox tb => tb.Text ?? "",
            ComboBox cb => ItemLabel(cb.SelectedItem),
            ListBoxItem or TreeViewItem => string.Join(" ", CollectVisibleElements(fe).OfType<TextBlock>()
                .Select(t => t.Text?.Trim()).Where(s => !string.IsNullOrEmpty(s))),
            HeaderedContentControl hcc => hcc.Header?.ToString() ?? "",
            ContentControl cc => cc.Content is TextBlock inner ? (inner.Text ?? "") : (cc.Content?.ToString() ?? ""),
            _ => ""
        };

        static string ElementValue(FrameworkElement fe) => fe switch
        {
            TextBox tb => tb.Text ?? "",
            ComboBox cb => ItemLabel(cb.SelectedItem),
            _ => null
        };

        static bool? ElementSelected(FrameworkElement fe) => fe switch
        {
            TabItem ti => ti.IsSelected,
            ListBoxItem lbi => lbi.IsSelected,
            TreeViewItem tvi => tvi.IsSelected,
            _ => null
        };

        static bool MatchesUiFilter(FrameworkElement fe, string id, string name, string controlType, string containsText)
        {
            if (!string.IsNullOrEmpty(id) && !string.Equals(ElementId(fe), id, StringComparison.Ordinal)) return false;
            if (!string.IsNullOrEmpty(name) && !string.Equals(ElementName(fe), name, StringComparison.Ordinal)) return false;
            if (!string.IsNullOrEmpty(controlType) && !string.Equals(fe.GetType().Name, controlType, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(containsText))
            {
                bool hit = ElementId(fe).Contains(containsText, StringComparison.OrdinalIgnoreCase)
                    || ElementName(fe).Contains(containsText, StringComparison.OrdinalIgnoreCase)
                    || ElementText(fe).Contains(containsText, StringComparison.OrdinalIgnoreCase);
                if (!hit) return false;
            }
            return true;
        }

        static object BuildUiQueryResult(List<(Window Win, FrameworkElement Element)> matches)
        {
            var items = matches.Select(m =>
            {
                var (win, fe) = m;
                var rect = new Rect(0, 0, fe.ActualWidth, fe.ActualHeight);
                try { rect = fe.TransformToAncestor(win).TransformBounds(rect); } catch { }
                return new
                {
                    id = ElementId(fe),
                    name = ElementName(fe),
                    type = fe.GetType().Name,
                    enabled = fe.IsEnabled,
                    visible = fe.IsVisible,
                    text = ElementText(fe),
                    value = ElementValue(fe),
                    selected = ElementSelected(fe),
                    @checked = fe is ToggleButton tb ? tb.IsChecked : null,
                    runtimeId = RuntimeHelpers.GetHashCode(fe),
                    windowTitle = win.Title ?? "",
                    windowHwnd = new WindowInteropHelper(win).Handle.ToInt64(),
                    windowWidth = win.ActualWidth,
                    windowHeight = win.ActualHeight,
                    rect = new { left = rect.Left, top = rect.Top, right = rect.Right, bottom = rect.Bottom, width = rect.Width, height = rect.Height }
                };
            }).ToArray();
            return new { found = items.Length > 0, count = items.Length, items };
        }

        static void TriggerButton(ButtonBase btn)
        {
            if (btn is ToggleButton tb && btn is not RadioButton)
                tb.IsChecked = !(tb.IsChecked ?? false);
            btn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btn));
            if (btn.Command != null && btn.Command.CanExecute(btn.CommandParameter))
                btn.Command.Execute(btn.CommandParameter);
        }

        static object ExecuteUiClick(List<(Window Win, FrameworkElement Element)> matches, bool runAsync)
        {
            var match = matches.FirstOrDefault(m => m.Element is ButtonBase);
            if (match.Element is not ButtonBase btn || !btn.IsVisible || !btn.IsEnabled)
                throw new InvalidOperationException("No visible enabled ButtonBase matched click target.");
            var win = match.Win;
            Action invoke = () =>
            {
                if (!btn.IsVisible || !btn.IsEnabled) return;
                TriggerButton(btn);
                win.UpdateLayout();
            };
            if (runAsync)
            {
                win.Dispatcher.BeginInvoke(DispatcherPriority.Normal, invoke);
                return new { ok = true, async = true, id = ElementId(btn), name = ElementName(btn) };
            }
            invoke();
            return new { ok = true, id = ElementId(btn), name = ElementName(btn) };
        }

        static object ExecuteUiSelect(List<Window> windows, List<(Window Win, FrameworkElement Element)> matches,
            string parentId, string parentName, string containsText)
        {
            foreach (var (win, fe) in matches)
            {
                if (!fe.IsVisible || !fe.IsEnabled) continue;
                switch (fe)
                {
                    case TabItem ti:
                        ti.IsSelected = true;
                        win.UpdateLayout();
                        return new { ok = true, selected = true, id = ElementId(ti), name = ElementName(ti), text = ElementText(ti) };
                    case ListBoxItem lbi:
                        lbi.IsSelected = true;
                        win.UpdateLayout();
                        return new { ok = true, selected = true, id = ElementId(lbi), name = ElementName(lbi), text = ElementText(lbi) };
                    case TreeViewItem tvi:
                        tvi.IsSelected = true;
                        win.UpdateLayout();
                        return new { ok = true, selected = true, id = ElementId(tvi), name = ElementName(tvi), text = ElementText(tvi) };
                }
            }

            if ((!string.IsNullOrEmpty(parentId) || !string.IsNullOrEmpty(parentName)) && !string.IsNullOrEmpty(containsText))
            {
                foreach (var win in windows)
                {
                    foreach (var lb in ResolveUiRoots(win, parentId, parentName).OfType<ListBox>())
                    {
                        if (!lb.IsVisible || !lb.IsEnabled) continue;
                        foreach (var item in lb.Items)
                        {
                            var label = ItemLabel(item);
                            if (!label.Contains(containsText, StringComparison.OrdinalIgnoreCase)) continue;
                            lb.ScrollIntoView(item);
                            lb.UpdateLayout();
                            lb.SelectedItem = item;
                            win.UpdateLayout();
                            return new { ok = true, selected = true, id = ElementId(lb), name = ElementName(lb), text = label };
                        }
                    }
                }
            }
            throw new InvalidOperationException("No selectable element matched.");
        }

        static object ExecuteUiSetValue(List<(Window Win, FrameworkElement Element)> matches, string value)
        {
            var match = matches.FirstOrDefault(m => m.Element is TextBox);
            if (match.Element is not TextBox tb || !tb.IsVisible || !tb.IsEnabled || tb.IsReadOnly)
                throw new InvalidOperationException("No visible enabled writable TextBox matched set_value target.");
            tb.Text = value ?? "";
            tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            match.Win.UpdateLayout();
            return new { ok = true, id = ElementId(tb), value = tb.Text, runtimeId = RuntimeHelpers.GetHashCode(tb) };
        }

        static object ExecuteUiToggle(List<(Window Win, FrameworkElement Element)> matches)
        {
            if (matches.FirstOrDefault(m => m.Element is Expander) is { Element: Expander { IsVisible: true, IsEnabled: true } section, Win: var win })
            {
                section.IsExpanded = !section.IsExpanded;
                win.UpdateLayout();
                return new { ok = true, id = ElementId(section), @checked = (bool?)section.IsExpanded };
            }
            var match = matches.FirstOrDefault(m => m.Element is ToggleButton);
            if (match.Element is not ToggleButton tb || !tb.IsVisible || !tb.IsEnabled)
                throw new InvalidOperationException("No visible enabled ToggleButton matched toggle target.");
            TriggerButton(tb);
            match.Win.UpdateLayout();
            return new { ok = true, id = ElementId(tb), @checked = tb.IsChecked };
        }

        static object ExecuteUiSelectCombo(List<(Window Win, FrameworkElement Element)> matches, string value)
        {
            var match = matches.FirstOrDefault(m => m.Element is ComboBox);
            if (match.Element is not ComboBox cb || !cb.IsVisible || !cb.IsEnabled)
                throw new InvalidOperationException("No visible enabled ComboBox matched select_combo target.");
            var target = value ?? "";
            object picked = cb.Items.Cast<object>().FirstOrDefault(x => string.Equals(ItemLabel(x), target, StringComparison.OrdinalIgnoreCase))
                ?? cb.Items.Cast<object>().FirstOrDefault(x => ItemLabel(x).StartsWith(target, StringComparison.OrdinalIgnoreCase));
            if (picked == null)
                throw new InvalidOperationException($"ComboBox '{ElementId(cb)}' has no item matching '{target}'.");
            cb.SelectedItem = picked;
            match.Win.UpdateLayout();
            return new { ok = true, id = ElementId(cb), selected = ItemLabel(picked) };
        }
    }
}
