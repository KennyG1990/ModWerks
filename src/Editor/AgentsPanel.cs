using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using VsLive.Mcp;

namespace VsLive.Editor
{
    /// <summary>Agents connected to the editor: the MCP server, who asks to connect, and what they did.</summary>
    internal sealed class AgentsPanel(MainWindow main)
    {
        // In memory only. Nothing outside gets into an editor the user opened, except through MCP and an approval.
        internal readonly string editorSecret = VsLive.Checks.ApiSecret.TakeOrCreate(VsLive.Checks.ApiSecret.EditorVariable);
        // Tests answer approvals over HTTP, and only for an approvals file of their own.
        internal readonly bool testApprovals = Environment.GetEnvironmentVariable("VSLIVE_TEST_APPROVALS") == "1" && !McpAuthStore.IsUserStore(McpAuthStore.ResolveAgentsPath());

        McpAuthStore mcpStore;
        McpServerHost mcpHost;
        VsLive.Mcp.Tools mcpTools;
        readonly Dictionary<string, AgentApprovalDialog> openApprovalDialogs = new(StringComparer.Ordinal);
        bool mcpShuttingDown;

        int EffectiveMcpPort() => main.Code.prefs?.EffectiveMcpPort(main.paths.ApiPort) ?? (main.paths.ApiPort + 2);

        internal object McpStateSummary()
        {
            int port = EffectiveMcpPort();
            bool enabled = main.Code.prefs?.McpPluginEnabled ?? true;
            bool running = mcpHost?.IsRunning == true;
            return new
            {
                pluginEnabled = enabled,
                startOnLaunch = main.Code.prefs?.McpStartOnLaunch ?? true,
                running,
                port = running ? mcpHost.Port : port,
                url = $"http://127.0.0.1:{(running ? mcpHost.Port : port)}/mcp",
                activeAgents = mcpStore?.ActiveAgentCount() ?? 0,
                pendingCount = mcpStore?.ListPending().Count ?? 0,
                lastError = mcpHost?.LastError,
            };
        }

        internal void InitializeMcpPlugin()
        {
            mcpStore = new McpAuthStore();
            mcpTools = new VsLive.Mcp.Tools(main.paths.ApiPort, () => GameClient.activeGameSecret, () => editorSecret);
            mcpHost = new McpServerHost(
                mcpStore,
                mcpTools,
                () => Math.Clamp(main.Code.prefs?.McpTokenExpiryDays ?? 30, 1, 3650),
                () =>
                {
                    var s = McpPermissions.ParseScopes(main.Code.prefs?.McpDefaultScopes);
                    return s == McpScope.None ? McpScope.All : s;
                });

            mcpStore.Changed += () => main.Dispatcher.BeginInvoke(() => { if (!mcpShuttingDown) RefreshAgentsUi(); });
            mcpStore.ApprovalRequested += req => main.Dispatcher.BeginInvoke(() => ShowApprovalDialog(req));

            RefreshAgentsUi();

            if ((main.Code.prefs?.McpPluginEnabled ?? true) && (main.Code.prefs?.McpStartOnLaunch ?? true))
                _ = ApplyMcpPluginSettingsAsync(main.Code.prefs, save: false);
        }

        async Task<(bool ok, string err)> ApplyMcpPluginSettingsAsync(EditorPreferences nextPrefs, bool save = true)
        {
            if (mcpShuttingDown) return (false, "Editor is closing.");

            if (save)
            {
                IdeService.SavePreferences(nextPrefs, main.Code.detectedIdes);
                main.Code.prefs = nextPrefs.Clone();
            }

            bool shouldRun = nextPrefs.McpPluginEnabled;
            int targetPort = nextPrefs.EffectiveMcpPort(main.paths.ApiPort);

            bool ok = true;
            string err = null;
            if (shouldRun)
            {
                (ok, err) = await mcpHost.StartAsync(targetPort);
                if (!ok)
                {
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "MCP server failed to start", "Bad", err);
                    main.SetStatus($"MCP port {targetPort} failed: {err}", "Bad");
                }
            }
            else
            {
                await mcpHost.StopAsync();
            }

            RefreshAgentsUi();
            return (ok, err);
        }

        void ShowApprovalDialog(PendingApproval pending)
        {
            if (mcpShuttingDown || pending == null || pending.Status != "pending") return;

            RefreshAgentsUi();
            if (openApprovalDialogs.ContainsKey(pending.Id)) return;

            var defScopes = McpPermissions.ParseScopes(main.Code.prefs?.McpDefaultScopes);
            if (defScopes == McpScope.None) defScopes = McpScope.All;
            int expiryDays = Math.Clamp(main.Code.prefs?.McpTokenExpiryDays ?? 30, 1, 3650);

            var dlg = new AgentApprovalDialog(pending, mcpStore, defScopes, expiryDays);
            if (!main.paths.Headless && main.IsLoaded && main.IsVisible)
                dlg.Owner = main;

            openApprovalDialogs[pending.Id] = dlg;
            dlg.Closed += (_, _) => openApprovalDialogs.Remove(pending.Id);
            dlg.Show();
        }

        void CloseApprovalDialogIfOpen(string pendingId)
        {
            if (!string.IsNullOrEmpty(pendingId) && openApprovalDialogs.TryGetValue(pendingId, out var dlg))
            {
                openApprovalDialogs.Remove(pendingId);
                try { dlg.CloseBecauseResolved(); } catch { }
            }
        }

        internal void StopMcpOnClose()
        {
            mcpShuttingDown = true;
            foreach (var dlg in openApprovalDialogs.Values.ToList())
            {
                try { dlg.CloseBecauseResolved(); } catch { }
            }
            openApprovalDialogs.Clear();
            foreach (var p in mcpStore?.ListPending() ?? Array.Empty<PendingApproval>())
            {
                mcpStore.ExpirePending(p.Id, "Editor closing.");
            }
            var hostToStop = mcpHost;
            mcpHost = null;
            if (hostToStop != null)
            {
                _ = Task.Run(async () =>
                {
                    try { await hostToStop.StopAsync(); } catch { }
                    try { await hostToStop.DisposeAsync(); } catch { }
                });
            }
        }

        void RefreshAgentsUi()
        {
            if (mcpStore == null || main.McpStatusButton == null) return;

            var activePendingIds = mcpStore.ListPending().Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var staleId in openApprovalDialogs.Keys.Where(id => !activePendingIds.Contains(id)).ToList())
                CloseApprovalDialogIfOpen(staleId);

            bool enabled = main.Code.prefs?.McpPluginEnabled ?? true;
            bool running = mcpHost?.IsRunning == true;
            int port = running ? mcpHost.Port : EffectiveMcpPort();
            int activeCount = mcpStore.ActiveAgentCount();
            int pendingCount = mcpStore.ListPending().Count;
            string agentWord = activeCount == 1 ? "agent" : "agents";

            if (!enabled || !running)
            {
                main.McpStatusButton.Content = enabled && mcpHost?.LastError != null
                    ? "MCP: error"
                    : "MCP: off";
                main.McpStatusButton.Foreground = (Brush)main.FindResource(enabled && mcpHost?.LastError != null ? "Bad" : "Dim");
                main.McpStatusButton.ToolTip = enabled && mcpHost?.LastError != null
                    ? $"MCP Server error: {mcpHost.LastError}"
                    : "MCP Server plugin is off. Click to open the Agents tab.";
            }
            else
            {
                main.McpStatusButton.Content = pendingCount > 0
                    ? $"MCP: on, {activeCount} {agentWord} ({pendingCount} pending)"
                    : $"MCP: on, {activeCount} {agentWord}";
                main.McpStatusButton.Foreground = (Brush)main.FindResource("Good");
                main.McpStatusButton.ToolTip = $"Listening on http://127.0.0.1:{port}/mcp — click to open Agents tab.";
            }

            if (main.AgentsHeaderStatusText == null) return;

            main.AgentsHeaderStatusText.Text = running
                ? $"MCP: ON · http://127.0.0.1:{port}/mcp · {activeCount} active {agentWord}"
                : (enabled && mcpHost?.LastError != null
                    ? $"MCP: ERROR · {mcpHost.LastError}"
                    : "MCP: OFF · Built-in Agent Connection plugin disabled");
            main.AgentsHeaderStatusText.Foreground = (Brush)main.FindResource(running ? "Good" : (enabled && mcpHost?.LastError != null ? "Bad" : "Dim"));
            main.AgentsToggleButton.Content = enabled ? "Turn Off" : "Turn On";
            main.AgentsUrlBox.Text = $"http://127.0.0.1:{port}/mcp";

            RenderAgentsPending();
            RenderAgentsConnected();
            RenderAgentsActivity();
        }

        void RenderAgentsPending()
        {
            if (main.AgentsPendingList == null || main.AgentsPendingSection == null) return;
            main.AgentsPendingList.Children.Clear();
            var list = mcpStore.ListPending();
            main.AgentsPendingSection.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var p in list)
            {
                var card = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C)),
                    BorderBrush = (Brush)main.FindResource("Accent"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8),
                    Margin = new Thickness(0, 0, 0, 6),
                };
                var dp = new DockPanel();
                var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var captured = p;
                var allowBtn = new Button { Content = "Allow", Padding = new Thickness(8, 2, 8, 2), Background = new SolidColorBrush(Color.FromRgb(0x2F, 0x6B, 0x3A)) };
                allowBtn.Click += (_, _) =>
                {
                    var granted = captured.RequestedScope == McpScope.None ? McpScope.All : captured.RequestedScope;
                    mcpStore.ResolvePending(captured.Id, approved: true, granted, main.Code.prefs?.McpTokenExpiryDays ?? 30, null, out _);
                    CloseApprovalDialogIfOpen(captured.Id);
                };
                var denyBtn = new Button { Content = "Deny", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0) };
                denyBtn.Click += (_, _) =>
                {
                    mcpStore.ResolvePending(captured.Id, approved: false, McpScope.None, main.Code.prefs?.McpTokenExpiryDays ?? 30, "Denied from Agents tab.", out _);
                    CloseApprovalDialogIfOpen(captured.Id);
                };
                btns.Children.Add(allowBtn);
                btns.Children.Add(denyBtn);
                DockPanel.SetDock(btns, Dock.Right);
                dp.Children.Add(btns);

                var info = new StackPanel();
                info.Children.Add(new TextBlock
                {
                    Text = $"{p.AgentName} ({p.RequestKind}) · Code: {p.VerificationCode}",
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)main.FindResource("Text"),
                });
                info.Children.Add(new TextBlock
                {
                    Text = $"Requested [{McpPermissions.ToScopeString(p.RequestedScope)}] at {p.RequestedAtUtc.ToLocalTime():HH:mm:ss}",
                    Foreground = (Brush)main.FindResource("Dim"),
                    FontSize = 11,
                });
                dp.Children.Add(info);
                card.Child = dp;
                main.AgentsPendingList.Children.Add(card);
            }
        }

        void RenderAgentsConnected()
        {
            if (main.AgentsConnectedList == null) return;
            main.AgentsConnectedList.Children.Clear();
            var list = mcpStore.ListAgents(includeInactive: true);
            if (list.Count == 0)
            {
                main.AgentsConnectedList.Children.Add(new TextBlock
                {
                    Text = "No agents have connected yet. Click Plugins… to copy setup instructions for Claude Code, Codex, or Gemini.",
                    Foreground = (Brush)main.FindResource("Dim"),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                });
                return;
            }

            foreach (var ag in list)
            {
                var row = new Border
                {
                    BorderBrush = (Brush)main.FindResource("Line"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 4, 0, 4),
                };
                var dp = new DockPanel();
                if (ag.IsActive)
                {
                    var captured = ag;
                    var revokeBtn = new Button
                    {
                        Content = "Revoke",
                        Padding = new Thickness(8, 2, 8, 2),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(6, 0, 0, 0),
                    };
                    AutomationProperties.SetName(revokeBtn, $"Revoke {ag.AgentName}");
                    revokeBtn.Click += (_, _) => mcpStore.RevokeAgent(captured.AgentId);
                    DockPanel.SetDock(revokeBtn, Dock.Right);
                    dp.Children.Add(revokeBtn);
                }

                var info = new StackPanel();
                var status = ag.Revoked ? "Revoked" : (ag.IsActive ? "Active" : "Expired");
                info.Children.Add(new TextBlock
                {
                    Text = $"{ag.AgentName} ({ag.ClientType}) · [{McpPermissions.ToScopeString(ag.Scopes)}] · {status}",
                    Foreground = (Brush)main.FindResource(ag.IsActive ? "Text" : "Dim"),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12,
                });
                var lastUsed = ag.LastUsedAtUtc.HasValue ? ag.LastUsedAtUtc.Value.ToLocalTime().ToString("g") : "never";
                info.Children.Add(new TextBlock
                {
                    Text = $"Connected: {ag.ApprovedAtUtc.ToLocalTime():g} · Last acted: {lastUsed} · Expires: {ag.ExpiresAtUtc.ToLocalTime():d}",
                    Foreground = (Brush)main.FindResource("Dim"),
                    FontSize = 11,
                });
                dp.Children.Add(info);
                row.Child = dp;
                main.AgentsConnectedList.Children.Add(row);
            }
        }

        void RenderAgentsActivity()
        {
            if (main.AgentsActivityBox == null) return;
            var entries = mcpStore.ListActivity(40);
            if (entries.Count == 0)
            {
                main.AgentsActivityBox.Text = "No tool calls yet.";
                return;
            }
            main.AgentsActivityBox.Text = string.Join("\n", entries.Select(e =>
                $"{e.AtUtc.ToLocalTime():HH:mm:ss}  [{(e.Allowed ? (e.Succeeded ? "OK" : "ERR") : "DENY")}]  {e.AgentName}  {e.ToolName} (req:{e.RequiredScope}, {e.DurationMs}ms)  {e.Reason}"));
        }

        internal void Plugins_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new PluginsDialog(
                main.Code.prefs,
                main.paths.ApiPort,
                mcpStore,
                async next => await ApplyMcpPluginSettingsAsync(next, save: true),
                RefreshAgentsUi);
            if (!main.paths.Headless && main.IsLoaded && main.IsVisible)
                dlg.Owner = main;
            dlg.ShowDialog();
        }

        internal async void AgentsToggle_Click(object sender, RoutedEventArgs e)
        {
            var next = main.Code.prefs.Clone();
            next.McpPluginEnabled = !next.McpPluginEnabled;
            await ApplyMcpPluginSettingsAsync(next, save: true);
        }

        internal void McpStatus_Click(object sender, RoutedEventArgs e)
        {
            if (main.LogTabs != null && main.AgentsTab != null)
            {
                main.LogTabs.SelectedItem = main.AgentsTab;
            }
        }

        internal void AgentsCopyUrl_Click(object sender, RoutedEventArgs e)
        {
            try { Clipboard.SetText(main.AgentsUrlBox?.Text ?? ""); } catch { }
        }

        // ---------------------------------------------------------------- EditorApi MCP endpoints

        public object GetMcpState() =>
            mcpStore.StateSnapshot(EffectiveMcpPort(), main.Code.prefs.McpPluginEnabled, mcpHost?.IsRunning == true);

        public async Task<object> SetMcpPlugin(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object expected.");
            var next = main.Code.prefs.Clone();

            if (obj["enabled"] is JsonValue ev && ev.TryGetValue(out bool eb))
                next.McpPluginEnabled = eb;
            else if (obj["pluginEnabled"] is JsonValue pev && pev.TryGetValue(out bool peb))
                next.McpPluginEnabled = peb;

            if (obj["startOnLaunch"] is JsonValue sv && sv.TryGetValue(out bool sb))
                next.McpStartOnLaunch = sb;
            else if (obj["start_on_launch"] is JsonValue sv2 && sv2.TryGetValue(out bool sb2))
                next.McpStartOnLaunch = sb2;

            if (obj["port"] is JsonValue pv && pv.TryGetValue(out int p))
            {
                if (p is < 0 or > 65535) throw new ArgumentException("port must be 0..65535.");
                next.McpPort = p;
            }

            if (obj["expiryDays"] is JsonValue dv && dv.TryGetValue(out int d))
            {
                if (d is < 1 or > 3650) throw new ArgumentException("expiryDays must be 1..3650.");
                next.McpTokenExpiryDays = d;
            }

            if (obj["defaultScopes"] is JsonArray sa)
                next.McpDefaultScopes = McpPermissions.ToScopeString(McpPermissions.ParseScopes(sa.Select(x => (string)x)));
            else if (obj["defaultScopes"] is JsonValue ds && ds.TryGetValue(out string dss))
                next.McpDefaultScopes = McpPermissions.ToScopeString(McpPermissions.ParseScopes(dss));

            var (ok, err) = await ApplyMcpPluginSettingsAsync(next, save: true);
            if (!ok) throw new InvalidOperationException(err ?? "Could not start MCP server.");
            return ((EditorApi.IHost)main).GetMcpState();
        }

        public object GetMcpPending() => mcpStore.ListPending().Select(p => new
        {
            id = p.Id,
            kind = p.RequestKind,
            clientId = p.ClientId,
            agentName = p.AgentName,
            requestedScopes = McpPermissions.ToNames(p.RequestedScope),
            verificationCode = p.VerificationCode,
            requestedAtUtc = p.RequestedAtUtc,
        }).ToArray();

        public object ApproveMcpPending(JsonNode body)
        {
            var obj = body as JsonObject;
            var target = ResolveTargetPending(obj);

            McpScope scopes;
            if (obj?["scopes"] is JsonArray arr)
                scopes = McpPermissions.ParseScopes(arr.Select(n => (string)n));
            else if (obj?["scope"] is JsonValue sv && sv.TryGetValue(out string ss))
                scopes = McpPermissions.ParseScopes(ss);
            else
                scopes = target.RequestedScope;

            if (scopes == McpScope.None)
                throw new ArgumentException("At least one valid scope (watch, play, edit, control) is required.");

            int days = main.Code.prefs?.McpTokenExpiryDays ?? 30;
            if (obj?["expiryDays"] is JsonValue dv && dv.TryGetValue(out int d))
                days = Math.Clamp(d, 1, 3650);

            if (!mcpStore.ResolvePending(target.Id, approved: true, scopes, days, null, out var err))
                throw new InvalidOperationException(err);

            CloseApprovalDialogIfOpen(target.Id);
            return new
            {
                ok = true,
                id = target.Id,
                approved = true,
                agentName = target.AgentName,
                scopes = McpPermissions.ToNames(scopes),
            };
        }

        public object DenyMcpPending(JsonNode body)
        {
            var obj = body as JsonObject;
            var target = ResolveTargetPending(obj);
            var reason = (string)obj?["reason"] ?? "Denied via editor.";

            if (!mcpStore.ResolvePending(target.Id, approved: false, McpScope.None, main.Code.prefs?.McpTokenExpiryDays ?? 30, reason, out var err))
                throw new InvalidOperationException(err);

            CloseApprovalDialogIfOpen(target.Id);
            return new
            {
                ok = true,
                id = target.Id,
                approved = false,
                agentName = target.AgentName,
            };
        }

        public object RevokeMcpAgent(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object expected.");
            var id = (string)obj["agentId"] ?? (string)obj["agent_id"] ?? (string)obj["clientId"] ?? (string)obj["client_id"]
                ?? throw new ArgumentException("agentId is required.");
            bool revoked = mcpStore.RevokeAgent(id);
            return new { ok = revoked, revoked, agentId = id };
        }

        public object GetMcpActivity(int max) => mcpStore.ListActivity(max).Select(e => new
        {
            id = e.Id,
            atUtc = e.AtUtc,
            agentId = e.AgentId,
            agentName = e.AgentName,
            tool = e.ToolName,
            requiredScope = e.RequiredScope,
            grantedScopes = e.GrantedScopes,
            allowed = e.Allowed,
            succeeded = e.Succeeded,
            reason = e.Reason,
            durationMs = e.DurationMs,
        }).ToArray();

        PendingApproval ResolveTargetPending(JsonObject obj)
        {
            var all = mcpStore.ListPending();
            if (all.Count == 0) throw new KeyNotFoundException("No pending MCP approval requests.");

            var id = (string)obj?["id"];
            var code = (string)obj?["verificationCode"] ?? (string)obj?["verification_code"];
            PendingApproval match = null;
            if (!string.IsNullOrWhiteSpace(id))
                match = all.FirstOrDefault(p => string.Equals(p.Id, id.Trim(), StringComparison.Ordinal));
            else if (!string.IsNullOrWhiteSpace(code))
                match = all.FirstOrDefault(p => string.Equals(p.VerificationCode, code.Trim(), StringComparison.OrdinalIgnoreCase));
            else if (all.Count == 1)
                match = all[0];
            else
                throw new ArgumentException("Multiple pending requests exist; specify id or verificationCode.");

            return match ?? throw new KeyNotFoundException("Pending MCP approval request not found.");
        }
    }
}
