using System.Windows;
using System.Windows.Controls;

namespace VsLive.Editor
{
    public partial class PreferencesDialog : Window
    {
        readonly EditorPreferences basePrefs;
        readonly IReadOnlyList<IdeInfo> ides;
        readonly Func<EditorPreferences, (bool ok, string error)> testAction;
        internal EditorPreferences ResultPreferences { get; private set; }

        internal PreferencesDialog(
            EditorPreferences current,
            IReadOnlyList<IdeInfo> detectedIdes,
            Func<EditorPreferences, (bool ok, string error)> onTest)
        {
            InitializeComponent();
            if (Environment.GetEnvironmentVariable("VSLIVE_HEADLESS") == "1")
                Native.ConfigureHeadlessWindow(this);
            basePrefs = current.Clone();
            ides = detectedIdes;
            testAction = onTest;

            foreach (var ide in ides)
            {
                var suffix = ide.Id == "custom" ? "" : (ide.Installed ? " (Installed)" : " (Not found)");
                IdeCombo.Items.Add(new ComboBoxItem { Tag = ide.Id, Content = ide.Name + suffix });
            }

            CustomProgramBox.Text = current.CustomProgram ?? "";
            CustomArgsBox.Text = string.IsNullOrWhiteSpace(current.CustomArguments)
                ? IdeService.DefaultCustomArgs
                : current.CustomArguments;
            AutoCsprojBox.IsChecked = current.AutoGenerateProjectFile;
            ModelCreatorPathBox.Text = current.ModelCreatorPath ?? "";
            DebuggerPathBox.Text = current.DebuggerPath ?? "";
            ModelCreatorArgsBox.Text = string.IsNullOrWhiteSpace(current.ModelCreatorArguments) ? "\"{file}\"" : current.ModelCreatorArguments;
            var detectedVsmc = IdeService.DetectModelCreator();
            ModelCreatorStatusText.Text = string.IsNullOrEmpty(detectedVsmc)
                ? "Auto-detect: not found (browse to vsmc.exe or vsmc.jar if installed)."
                : $"Auto-detected: {detectedVsmc}";

            for (int i = 0; i < IdeCombo.Items.Count; i++)
            {
                if (IdeCombo.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag as string, current.SelectedIdeId, StringComparison.OrdinalIgnoreCase))
                {
                    IdeCombo.SelectedIndex = i;
                    break;
                }
            }
            if (IdeCombo.SelectedIndex < 0 && IdeCombo.Items.Count > 0)
                IdeCombo.SelectedIndex = 0;

            UpdateDetails();
        }

        void IdeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateDetails();

        void UpdateDetails()
        {
            PrefErrorText.Visibility = Visibility.Collapsed;
            var id = (IdeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "custom";
            var ide = ides.FirstOrDefault(i => i.Id == id) ?? ides.Last();
            bool isCustom = ide.Id == "custom";
            CustomPanel.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
            IdePathText.Text = isCustom
                ? "Custom executable + argument template."
                : (ide.Installed ? $"Detected: {ide.Executable}   Args: {ide.ArgumentsTemplate}" : "Not detected on this computer.");
        }

        void BrowseProgram_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select code editor executable",
                Filter = "Programs (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|All files (*.*)|*.*",
            };
            if (dlg.ShowDialog(this) == true)
                CustomProgramBox.Text = dlg.FileName;
        }

        void BrowseModelCreator_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select VS Model Creator executable",
                Filter = "Model Creator (*.exe;*.jar;*.cmd;*.bat)|*.exe;*.jar;*.cmd;*.bat|All files (*.*)|*.*",
            };
            if (dlg.ShowDialog(this) == true)
                ModelCreatorPathBox.Text = dlg.FileName;
        }

        void BrowseDebugger_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Select netcoredbg.exe", Filter = "netcoredbg.exe|netcoredbg.exe|Programs (*.exe)|*.exe" };
            if (dlg.ShowDialog(this) == true)
                DebuggerPathBox.Text = dlg.FileName;
        }

        EditorPreferences BuildCandidate()
        {
            var next = basePrefs.Clone();
            next.SelectedIdeId = (IdeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "custom";
            next.CustomProgram = IdeService.TrimOuterQuotes(CustomProgramBox.Text);
            next.CustomArguments = string.IsNullOrWhiteSpace(CustomArgsBox.Text) ? IdeService.DefaultCustomArgs : CustomArgsBox.Text.Trim();
            next.AutoGenerateProjectFile = AutoCsprojBox.IsChecked == true;
            next.ModelCreatorPath = IdeService.TrimOuterQuotes(ModelCreatorPathBox.Text);
            next.DebuggerPath = IdeService.TrimOuterQuotes(DebuggerPathBox.Text);
            next.ModelCreatorArguments = string.IsNullOrWhiteSpace(ModelCreatorArgsBox.Text) ? "\"{file}\"" : ModelCreatorArgsBox.Text.Trim();
            return next;
        }

        void Test_Click(object sender, RoutedEventArgs e)
        {
            PrefErrorText.Visibility = Visibility.Collapsed;
            var cand = BuildCandidate();
            if (cand.SelectedIdeId == "custom" && string.IsNullOrWhiteSpace(cand.CustomProgram))
            {
                ShowError("Enter a program path before testing Custom.");
                return;
            }
            var (ok, err) = testAction(cand);
            if (!ok) ShowError(err ?? "Could not launch IDE.");
        }

        void Save_Click(object sender, RoutedEventArgs e)
        {
            PrefErrorText.Visibility = Visibility.Collapsed;
            var cand = BuildCandidate();
            var info = ides.FirstOrDefault(i => i.Id == cand.SelectedIdeId);
            if (cand.SelectedIdeId == "custom" && string.IsNullOrWhiteSpace(cand.CustomProgram))
            {
                ShowError("Custom code editor requires a non-empty program path.");
                return;
            }
            if (info != null && info.Id != "custom" && !info.Installed)
            {
                ShowError($"{info.Name} was not detected on this computer. Pick an installed IDE or Custom.");
                return;
            }
            ResultPreferences = cand;
            DialogResult = true;
        }

        void ShowError(string msg)
        {
            PrefErrorText.Text = msg;
            PrefErrorText.Visibility = Visibility.Visible;
        }
    }
}
