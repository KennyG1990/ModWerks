using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace VsLive.Editor
{
    /// <summary>One line of the Performance tab: a mod, or one part of the mod that is opened up above it.</summary>
    public sealed record CostRow(string Name, string Tick, string Worst, string Picture, string Tip, Brush Color, string Mod = null, string Arrow = null)
    {
        public Visibility HasParts => Arrow == null ? Visibility.Hidden : Visibility.Visible;
        public FontWeight Weight => Mod == null ? FontWeights.Normal : FontWeights.SemiBold;
        public string Opens => $"Parts of {Name}";
    }

    /// <summary>The Performance tab: what each mod takes of a server tick and of a picture (COST-1).</summary>
    internal sealed class CostPanel(MainWindow main)
    {
        readonly ObservableCollection<CostRow> rows = new();
        readonly HashSet<string> open = new();
        JsonNode last;
        bool measuring;

        internal async void Measure_Click()
        {
            try { await Measure(new JsonObject { ["seconds"] = 5 }); }
            catch (Exception) { }   // the tab says what was wrong
        }

        /// <summary>Asks the game, and shows the answer here whoever asked.</summary>
        internal async Task<object> Measure(JsonNode body)
        {
            // The game refuses a second one and says why. The first goes on, and so does what the tab shows of it.
            if (measuring) return await Ask(body);
            try { main.GameApi.RequireRunningGame("measuring"); }
            catch (InvalidOperationException e) { main.CostSummary.Text = e.Message; throw; }
            double seconds = body?["seconds"] is JsonValue v && v.TryGetValue(out double s) && s is >= 1 and <= 60 ? s : 5;
            var end = DateTime.UtcNow.AddSeconds(seconds);
            var clock = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Left(), main.Dispatcher);
            void Left() => main.MeasureCostButton.Content = (end - DateTime.UtcNow).TotalSeconds is > 0 and var left ? $"Measuring… {Math.Ceiling(left)} s" : "Measuring…";
            main.MeasureCostButton.IsEnabled = false;
            measuring = true;
            Left();
            clock.Start();
            try
            {
                last = await Ask(body);
                Show();
                return last;
            }
            catch (Exception e)
            {
                main.CostSummary.Text = char.ToUpperInvariant(e.Message[0]) + e.Message[1..];
                throw;
            }
            finally
            {
                clock.Stop();
                measuring = false;
                main.MeasureCostButton.Content = "Measure 5 s";
                main.MeasureCostButton.IsEnabled = true;
            }
        }

        async Task<JsonNode> Ask(JsonNode body)
        {
            try { return await main.GameApi.CallGameApiAsync(HttpMethod.Post, "cost", body); }
            catch (HttpRequestException) { throw new InvalidOperationException("The game is still starting. Measure when its world is open."); }
        }

        static double? Number(JsonNode n, string name) => n?[name] is JsonValue v && v.TryGetValue(out double d) ? d : null;
        static string Show(double? ms) => ms is not { } d ? "–" : d == 0 ? "0" : d < 0.001 ? "<0.001" : d.ToString(d < 10 ? "0.000" : "0.0", CultureInfo.InvariantCulture);

        void Show()
        {
            var (server, client) = (last["server"], last["client"]);
            string One(JsonNode n, string what, string unit) => n == null ? null :
                $"{Show(Number(n, "ms"))} ms per {what} ({Show(Number(n, "worst_ms"))} at worst), {Number(n, "per_second"):0} {unit}";
            main.CostSummary.Text = string.Join("\n", new[] { One(server, "server tick", "ticks/s"), One(client, "picture", "pictures/s") }
                .Concat(last["notes"] is JsonArray notes ? notes.Select(n => (string)n) : []).Where(t => t != null));
            rows.Clear();
            foreach (var one in (last["mods"] as JsonArray ?? []).Append(last["game"]).Append(last["editor"])) Add(one);
            main.CostList.ItemsSource = rows;
        }

        void Add(JsonNode one)
        {
            var id = (string)one["id"];
            var parts = one["parts"] as JsonArray ?? [];
            int patches = (int)(Number(one, "patches") ?? 0);
            bool over = one["within_limit"] is JsonValue w && w.TryGetValue(out bool within) && !within;
            var tip = $"{(string)one["name"]} ({id})\n{Show(Number(one, "tick_percent"))} % of the 33 ms a tick may take" +
                $"\n{Show(Number(one, "worst_picture_ms"))} ms of a picture at worst" +
                (patches > 0 ? $"\n{patches} of the game's methods changed by it: their time counts for the game" : "");
            rows.Add(new CostRow((string)one["name"], Show(Number(one, "tick_ms")), Show(Number(one, "worst_tick_ms")),
                Show(Number(one, "picture_ms")), tip, (Brush)main.FindResource(over ? "Bad" : "Text"), id, parts.Count == 0 ? null : open.Contains(id) ? "▾" : "▸"));
            if (!open.Contains(id)) return;
            foreach (var part in parts)
            {
                bool tick = (string)part["where"] == "server";
                var copies = Number(part, "copies");
                var what = (string)part["what"];
                var name = (string)part["name"];
                rows.Add(new CostRow((name ?? what) + (copies > 1 ? $" ×{copies:0}" : ""), tick ? Show(Number(part, "ms")) : "", "", tick ? "" : Show(Number(part, "ms")),
                    $"{what}{(name == null ? "" : ": " + ((string)part["type"] ?? name))}" + (Number(part, "calls_per_second") is { } calls
                        ? $"\n{calls.ToString("0.#", CultureInfo.InvariantCulture)} calls per second, {Show(Number(part, "us_per_call"))} µs each" : ""), (Brush)main.FindResource("Dim")));
            }
        }

        void Toggle(CostRow row, bool? to = null)
        {
            if (row?.Arrow == null || to == open.Contains(row.Mod)) return;
            if (!open.Remove(row.Mod)) open.Add(row.Mod);
            Show();
            main.CostList.SelectedItem = rows.FirstOrDefault(r => r.Mod == row.Mod);
            main.CostList.UpdateLayout();
            (main.CostList.ItemContainerGenerator.ContainerFromItem(main.CostList.SelectedItem) as UIElement)?.Focus();
        }

        internal void Open(object source) => Toggle((source as FrameworkElement)?.DataContext as CostRow);

        internal void Key(KeyEventArgs e)
        {
            var row = main.CostList.SelectedItem as CostRow;
            if (row?.Mod == null || e.Key is not (System.Windows.Input.Key.Enter or System.Windows.Input.Key.Right or System.Windows.Input.Key.Left)) return;
            Toggle(row, e.Key == System.Windows.Input.Key.Enter ? null : e.Key == System.Windows.Input.Key.Right);
            e.Handled = true;
        }
    }
}
