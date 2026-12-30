using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VsLive.Mcp;

namespace VsLive.Editor
{
    public partial class PluginsDialog : Window
    {
        readonly EditorPreferences prefs;
        readonly int apiPort;
        readonly McpAuthStore store;
        readonly Func<EditorPreferences, Task<(bool ok, string err)>> onApply;
        readonly Action onAgentsChanged;

        internal PluginsDialog(
            EditorPreferences current,
            int apiPort,
            McpAuthStore store,
            Func<EditorPreferences, Task<(bool ok, string err)>> onApply,
            Action onAgentsChanged)
        {
            InitializeComponent();
            if (Environment.GetEnvironmentVariable("VSLIVE_HEADLESS") == "1")
                Native.ConfigureHeadlessWindow(this);

            prefs = current.Clone();
            this.apiPort = apiPort;
            this.store = store;
            this.onApply = onApply;
            this.onAgentsChanged = onAgentsChanged;

            McpPluginEnabledBox.IsChecked = prefs.McpPluginEnabled;
            StartOnLaunchBox.IsChecked = prefs.McpStartOnLaunch;
            PortBox.Text = prefs.McpPort.ToString();
            ExpiryDaysBox.Text = prefs.McpTokenExpiryDays.ToString();

            var defScope = McpPermissions.ParseScopes(prefs.McpDefaultScopes);
            if (defScope == McpScope.None) defScope = McpScope.All;
            DefWatchBox.IsChecked = (defScope & McpScope.Watch) != 0;
            DefPlayBox.IsChecked = (defScope & McpScope.Play) != 0;
            DefEditBox.IsChecked = (defScope & McpScope.Edit) != 0;
            DefControlBox.IsChecked = (defScope & McpScope.Control) != 0;

            RefreshPreviewAndAgents();
        }

        int PreviewPort()
        {
            if (int.TryParse(PortBox.Text.Trim(), out int p) && p is > 0 and <= 65535)
                return p;
            var env = Environment.GetEnvironmentVariable("VSLIVE_MCP_PORT");
            if (int.TryParse(env, out int ep) && ep is > 0 and <= 65535)
                return ep;
            return apiPort + 2;
        }

        void SettingsChanged(object sender, RoutedEventArgs e) => RefreshPreviewAndAgents();

        void PortBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshPreviewAndAgents();

        void RefreshPreviewAndAgents()
        {
            if (EffectiveUrlText == null) return;
            bool enabled = McpPluginEnabledBox.IsChecked == true;
            int port = PreviewPort();
            PluginStatusPill.Text = enabled ? $"Enabled (127.0.0.1:{port})" : "Off";
            PluginStatusPill.Foreground = (Brush)FindResource(enabled ? "Good" : "Dim");
            EffectiveUrlText.Text = $"Effective: http://127.0.0.1:{port}/mcp";

            var url = $"http://127.0.0.1:{port}/mcp";
            ClaudeSetupBox.Text = $"claude mcp add --transport http modwerks {url}";
            CodexSetupBox.Text = $"[mcp_servers.modwerks]\nurl = \"{url}\"";
            GeminiSetupBox.Text = $"{{\n  \"mcpServers\": {{\n    \"modwerks\": {{ \"httpUrl\": \"{url}\" }}\n  }}\n}}";
            BridgeSetupBox.Text = $"\"{System.IO.Path.Combine(AppContext.BaseDirectory, "VsLive.Mcp.exe")}\"";

            DialogAgentsList.Children.Clear();
            var list = store.ListAgents(includeInactive: true);
            AgentsCountText.Text = $"{list.Count(a => a.IsActive)} active · {list.Count} total";
            if (list.Count == 0)
            {
                DialogAgentsList.Children.Add(new TextBlock
                {
                    Text = "No connected agents yet. Point Claude Code, Codex, or Gemini at the address above.",
                    Foreground = (Brush)FindResource("Dim"),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                });
                return;
            }

            foreach (var ag in list)
            {
                var row = new Border
                {
                    BorderBrush = (Brush)FindResource("Line"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 6, 0, 6),
                };
                var dp = new DockPanel();
                if (ag.IsActive)
                {
                    var revokeBtn = new Button
                    {
                        Content = "Revoke",
                        Padding = new Thickness(8, 2, 8, 2),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    revokeBtn.Click += (_, _) =>
                    {
                        store.RevokeAgent(ag.AgentId);
                        onAgentsChanged?.Invoke();
                        RefreshPreviewAndAgents();
                    };
                    DockPanel.SetDock(revokeBtn, Dock.Right);
                    dp.Children.Add(revokeBtn);
                }

                var info = new StackPanel();
                var scopesText = McpPermissions.ToScopeString(ag.Scopes);
                var statusLabel = ag.Revoked ? "Revoked" : (ag.IsActive ? "Active" : "Expired");
                info.Children.Add(new TextBlock
                {
                    Text = $"{ag.AgentName} ({ag.ClientType}) · [{scopesText}] · {statusLabel}",
                    Foreground = (Brush)FindResource(ag.IsActive ? "Text" : "Dim"),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12,
                });
                var lastUsed = ag.LastUsedAtUtc.HasValue ? ag.LastUsedAtUtc.Value.ToLocalTime().ToString("g") : "never";
                info.Children.Add(new TextBlock
                {
                    Text = $"Approved: {ag.ApprovedAtUtc.ToLocalTime():g} · Last acted: {lastUsed} · Expires: {ag.ExpiresAtUtc.ToLocalTime():d}",
                    Foreground = (Brush)FindResource("Dim"),
                    FontSize = 11,
                });
                dp.Children.Add(info);
                row.Child = dp;
                DialogAgentsList.Children.Add(row);
            }
        }

        async void SaveApply_Click(object sender, RoutedEventArgs e)
        {
            DialogNoticeText.Text = "";
            if (!int.TryParse(PortBox.Text.Trim(), out int port) || port < 0 || port > 65535)
            {
                DialogNoticeText.Text = "Port must be 0 (auto) or 1..65535.";
                return;
            }
            if (!int.TryParse(ExpiryDaysBox.Text.Trim(), out int days) || days < 1 || days > 3650)
            {
                DialogNoticeText.Text = "Expiry days must be 1..3650.";
                return;
            }

            var scope = McpScope.None;
            if (DefWatchBox.IsChecked == true) scope |= McpScope.Watch;
            if (DefPlayBox.IsChecked == true) scope |= McpScope.Play;
            if (DefEditBox.IsChecked == true) scope |= McpScope.Edit;
            if (DefControlBox.IsChecked == true) scope |= McpScope.Control;
            if (scope == McpScope.None) scope = McpScope.Watch;

            prefs.McpPluginEnabled = McpPluginEnabledBox.IsChecked == true;
            prefs.McpStartOnLaunch = StartOnLaunchBox.IsChecked == true;
            prefs.McpPort = port;
            prefs.McpTokenExpiryDays = days;
            prefs.McpDefaultScopes = McpPermissions.ToScopeString(scope);

            var (ok, err) = await onApply(prefs);
            if (!ok)
            {
                DialogNoticeText.Text = err ?? "Could not apply MCP server settings.";
                return;
            }
            DialogResult = true;
            Close();
        }

        static void SafeCopy(string text)
        {
            try { Clipboard.SetText(text ?? ""); } catch { }
        }

        void CopyClaude_Click(object sender, RoutedEventArgs e) => SafeCopy(ClaudeSetupBox.Text);
        void CopyCodex_Click(object sender, RoutedEventArgs e) => SafeCopy(CodexSetupBox.Text);
        void CopyGemini_Click(object sender, RoutedEventArgs e) => SafeCopy(GeminiSetupBox.Text);
        void CopyBridge_Click(object sender, RoutedEventArgs e) => SafeCopy(BridgeSetupBox.Text);
    }
}
