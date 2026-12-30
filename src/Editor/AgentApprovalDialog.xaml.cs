using System.Windows;
using VsLive.Mcp;

namespace VsLive.Editor
{
    public partial class AgentApprovalDialog : Window
    {
        readonly PendingApproval request;
        readonly McpAuthStore store;
        readonly int expiryDays;
        bool decided;

        internal AgentApprovalDialog(PendingApproval pending, McpAuthStore store, McpScope defaultScopes, int expiryDays)
        {
            InitializeComponent();
            if (Environment.GetEnvironmentVariable("VSLIVE_HEADLESS") == "1")
                Native.ConfigureHeadlessWindow(this);

            request = pending;
            this.store = store;
            this.expiryDays = expiryDays;

            HeadlineText.Text = $"{pending.AgentName} wants to connect";
            var kindLabel = pending.RequestKind == "bridge" ? "Stdio bridge" : "OAuth 2.1";
            var localTime = pending.RequestedAtUtc.ToLocalTime().ToString("HH:mm:ss");
            MetaText.Text = $"{kindLabel} · Requested at {localTime}" +
                (string.IsNullOrWhiteSpace(pending.RedirectUri) ? "" : $" · Callback: {pending.RedirectUri}");
            VerificationCodeText.Text = pending.VerificationCode ?? "";

            var initial = pending.RequestedScope == McpScope.None ? defaultScopes : pending.RequestedScope;
            WatchCheck.IsChecked = (initial & McpScope.Watch) != 0;
            PlayCheck.IsChecked = (initial & McpScope.Play) != 0;
            EditCheck.IsChecked = (initial & McpScope.Edit) != 0;
            ControlCheck.IsChecked = (initial & McpScope.Control) != 0;

            ExpiryNoteText.Text = $"Remembered for {expiryDays} days unless revoked in Plugins or Agents.";
        }

        public string RequestId => request.Id;

        public void CloseBecauseResolved()
        {
            decided = true;
            Close();
        }

        McpScope SelectedScopes()
        {
            var scope = McpScope.None;
            if (WatchCheck.IsChecked == true) scope |= McpScope.Watch;
            if (PlayCheck.IsChecked == true) scope |= McpScope.Play;
            if (EditCheck.IsChecked == true) scope |= McpScope.Edit;
            if (ControlCheck.IsChecked == true) scope |= McpScope.Control;
            return scope;
        }

        void Allow_Click(object sender, RoutedEventArgs e)
        {
            var chosen = SelectedScopes();
            if (chosen == McpScope.None)
            {
                MessageBox.Show(this, "Select at least one permission (Watch, Play, Edit, or Control), or click Deny.", "Approve Agent Connection", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            decided = true;
            store.ResolvePending(request.Id, approved: true, chosen, expiryDays, null, out _);
            Close();
        }

        void Deny_Click(object sender, RoutedEventArgs e)
        {
            decided = true;
            store.ResolvePending(request.Id, approved: false, McpScope.None, expiryDays, "User clicked Deny.", out _);
            Close();
        }

        protected override void OnClosed(EventArgs e)
        {
            if (!decided)
                store.ResolvePending(request.Id, approved: false, McpScope.None, expiryDays, "Approval window closed.", out _);
            base.OnClosed(e);
        }
    }
}
