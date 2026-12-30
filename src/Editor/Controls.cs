using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Automation;

namespace VsLive.Editor
{
    /// <summary>The small controls the inspector's panels are built from.</summary>
    internal static class Controls
    {
        internal static StackPanel MakeLabeledControl(string label, UIElement control, Brush labelBrush)
        {
            var pair = new StackPanel { Orientation = Orientation.Horizontal };
            pair.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = labelBrush,
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 3, 2)
            });
            pair.Children.Add(control);
            return pair;
        }

        internal static TextBlock MakeLabel(string text, Brush brush, double fontSize = 11, FontWeight? weight = null, Thickness? margin = null) => new()
        {
            Text = text,
            Foreground = brush,
            FontSize = fontSize,
            FontWeight = weight ?? FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap,
            Margin = margin ?? new Thickness(0)
        };

        internal static Button MakeButton(string label, string autoId, Brush textBrush, bool enabled = true, Thickness? margin = null)
        {
            var btn = new Button
            {
                Content = label,
                Foreground = textBrush,
                Padding = new Thickness(8, 2, 8, 2),
                IsEnabled = enabled,
                Margin = margin ?? new Thickness(0, 0, 6, 0)
            };
            if (!string.IsNullOrEmpty(autoId))
                AutomationProperties.SetAutomationId(btn, autoId);
            AutomationProperties.SetName(btn, label);
            return btn;
        }

        internal static TextBox MakeTextBox(string autoId, string text, string tooltip = null, double width = double.NaN)
        {
            var tb = new TextBox
            {
                Text = text ?? "",
                ToolTip = tooltip,
                Margin = new Thickness(0, 0, 6, 4)
            };
            if (!double.IsNaN(width)) tb.Width = width;
            if (!string.IsNullOrEmpty(autoId))
                AutomationProperties.SetAutomationId(tb, autoId);
            return tb;
        }

        internal static Border MakeCard(UIElement child, Brush bg, Brush borderBrush) => new()
        {
            Background = bg,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 4, 0, 4),
            Child = child
        };

        internal static StackPanel MakeHeaderBlock(string title, Brush accentBrush, params UIElement[] buttons)
        {
            var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
            stack.Children.Add(MakeLabel(title, accentBrush, 12, FontWeights.SemiBold, new Thickness(0, 0, 0, 4)));
            if (buttons.Length > 0)
            {
                var row = new WrapPanel { Orientation = Orientation.Horizontal };
                foreach (var b in buttons)
                    row.Children.Add(b);
                stack.Children.Add(row);
            }
            return stack;
        }

        internal static StackPanel MakeLabeledField(string caption, FrameworkElement field, Brush dimBrush)
        {
            var box = new StackPanel { Margin = new Thickness(0, 0, 6, 2) };
            box.Children.Add(MakeLabel(caption, dimBrush, 10, margin: new Thickness(0, 0, 0, 1)));
            field.Margin = new Thickness(0, 0, 0, 2);
            box.Children.Add(field);
            return box;
        }
    }
}
