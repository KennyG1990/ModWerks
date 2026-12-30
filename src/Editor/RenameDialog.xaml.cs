using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VsLive.Authoring;

namespace VsLive.Editor
{
    /// <summary>One place that names the asset, as the window shows it.</summary>
    public sealed record UseRow(string Place, string Text, string Note, Brush Color, string File, int Line)
    {
        public string Said => $"{Place} {Text} {Note}";
    }

    /// <summary>What uses an asset, and its new name with everything that changes along (RENAME-1).</summary>
    public partial class RenameDialog : Window
    {
        readonly MainWindow main;
        readonly string path;
        readonly DispatcherTimer typing;
        RenamePlan plan;

        internal RenameDialog(MainWindow main, string path)
        {
            InitializeComponent();
            (this.main, this.path, Owner) = (main, path, main);
            if (main.paths.Headless) Native.ConfigureHeadlessWindow(this);
            typing = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => { typing.Stop(); Look(); }, Dispatcher);
            typing.Stop();
            var uses = main.Renames.Find(path);
            WhatText.Text = $"{uses.Code}";
            WhereText.Text = $"{uses.Kind} in {uses.Path}" + (uses.Codes.Length > 1 ? $", {uses.Codes.Length - 1} variants" : "");
            NameBox.Text = uses.Code[(uses.Code.IndexOf(':') + 1)..];
            NameBox.SelectAll();
            Loaded += (_, _) => NameBox.Focus();
            Show(uses);
        }

        void Show(AssetUses uses)
        {
            int others = uses.Uses.Count(u => u.Elsewhere != null), certain = uses.Uses.Count(u => u.Certain && u.Elsewhere == null), look = uses.Uses.Count - others - certain;
            Say(uses.Uses.Count == 0 ? "Nothing in this mod names it. It can go or change its name without harm."
                : $"{certain} place{(certain == 1 ? "" : "s")} use{(certain == 1 ? "s" : "")} it" + (look > 0 ? $", and {look} may mean it" : "") + (others > 0 ? $". {others} more in other open mods" : "") + ".", "Text");
            UsesList.ItemsSource = uses.Uses.Select(u => Row(u, u.Elsewhere != null ? "another mod" : u.Certain ? u.Why ?? "" : "look: " + u.Why)).ToArray();
            if (uses.Unread.Count > 0) Say($"Some files could not be read, so this may not be all: {string.Join("; ", uses.Unread)}", "Bad");
        }

        UseRow Row(AssetUse u, string note) => new($"{(u.Elsewhere == null ? "" : Path.GetFileName(u.Elsewhere) + ": ")}{u.Path}:{u.Line}", u.Text, note,
            Paint(u.Certain && u.Elsewhere == null ? "Dim" : "Accent"), Path.Combine(u.Elsewhere ?? main.paths.ModDir, u.Path), u.Line);

        Brush Paint(string name) => (Brush)FindResource(name);

        void Say(string text, string color) => (SaysText.Text, SaysText.Foreground) = (text, Paint(color));

        void Name_Changed(object sender, TextChangedEventArgs e)
        {
            RenameButton.IsEnabled = false;
            plan = null;
            if (!IsLoaded) return;
            typing.Stop();
            typing.Start();
        }

        /// <summary>What the name in the box would change.</summary>
        void Look()
        {
            try
            {
                plan = main.Renames.Plan(path, NameBox.Text);
                var files = plan.Changes.Select(c => c.Path).Distinct().Count();
                Say($"{plan.Changes.Count} change{(plan.Changes.Count == 1 ? "" : "s")} in {files} file{(files == 1 ? "" : "s")}" +
                    (plan.NewPath != plan.Path ? $", and the file becomes {Path.GetFileName(plan.NewPath)}" : "") +
                    (plan.RemapLines.Length > 0 ? ". Worlds that have it change over too" : "") +
                    (plan.Look.Count > 0 ? $". {plan.Look.Count} place{(plan.Look.Count == 1 ? "" : "s")} at the top may mean it and stay{(plan.Look.Count == 1 ? "s" : "")} as {(plan.Look.Count == 1 ? "it is" : "they are")}: look at them yourself" : "") + ".", "Text");
                UsesList.ItemsSource = plan.Look.Select(u => Row(u, "look: " + (u.Why ?? "in another mod")))
                    .Concat(plan.Changes.Select(c => new UseRow($"{c.Path}:{c.Line}  {c.Setting}", $"{c.Before}  →  {c.After}", "", Paint("Dim"), Path.Combine(main.paths.ModDir, c.Path), c.Line))).ToArray();
                RenameButton.IsEnabled = true;
            }
            catch (Exception e) when (RenamePanel.Expected(e))
            {
                plan = null;
                RenameButton.IsEnabled = false;
                Say(e.Message, "Bad");
            }
        }

        void Rename_Click(object sender, RoutedEventArgs e)
        {
            if (plan == null) return;
            try
            {
                main.Renames.Do(plan);
                DialogResult = true;
            }
            catch (Exception ex) when (RenamePanel.Expected(ex)) { Say(ex.Message, "Bad"); }
        }

        void Uses_DoubleClick(object sender, MouseButtonEventArgs e) => OpenSelected();

        void Uses_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || UsesList.SelectedItem == null) return;
            e.Handled = true;
            OpenSelected();
        }

        void OpenSelected()
        {
            if (UsesList.SelectedItem is UseRow row && File.Exists(row.File)) main.Code.SafeOpenInCodeFromUi(row.File, row.Line);
        }
    }
}
