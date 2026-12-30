using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VsLive.Checks;

namespace VsLive.Editor
{
    internal sealed record ProblemItem(
        string Source,
        string Severity,
        string Code,
        string Mod,
        string File,
        int? Line,
        int? Column,
        string Message,
        string Fix,
        int? Lesson);

    /// <summary>The list of problems: what Mod Doctor and the compiler found.</summary>
    internal sealed class ProblemsPanel(MainWindow main)
    {
        static readonly Regex detailedDiagnostic = new(
            @"^(?<file>.+?)\((?<line>\d+),(?<column>\d+)\):\s*(?<sev>error|warning)\s*(?<code>[A-Za-z]+\d+)?\s*:\s*(?<msg>.*)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        internal readonly List<ProblemItem> compileProblems = new();
        readonly List<ProblemItem> doctorProblems = new();

        internal void ApplyDoctorFindings(IReadOnlyList<Finding> found)
        {
            lastCheck = found?.ToList() ?? new List<Finding>();
            doctorProblems.Clear();
            foreach (var f in lastCheck)
            {
                doctorProblems.Add(new ProblemItem(
                    "doctor",
                    f.Severity == Severity.Error ? "error" : "warning",
                    f.Rule,
                    main.paths.ModName,
                    f.File,
                    null,
                    null,
                    f.Message,
                    f.Fix,
                    f.Lesson));
            }
            RenderProblems();
        }

        internal void RefreshDoctorProblems()
        {
            if (!string.IsNullOrWhiteSpace(main.paths.ModDir) && Directory.Exists(main.paths.ModDir))
            {
                try
                {
                    ApplyDoctorFindings(ModDoctor.Check(main.paths.ModDir));
                    return;
                }
                catch (Exception ex)
                {
                    lastCheck = new List<Finding>();
                    doctorProblems.Clear();
                    doctorProblems.Add(new ProblemItem("doctor", "error", "VSL000", main.paths.ModName, "modinfo.json", null, null, ex.Message, "Verify mod directory.", null));
                    RenderProblems();
                    return;
                }
            }
            ApplyDoctorFindings(null);
        }

        void SyncCompileProblemsFromLogs()
        {
            if (main.Game.session != null && main.Game.liveTail != null)
                main.Game.ReadLogs();
        }

        internal void UpdateCompileProblems(JsonElement modsArray)
        {
            var updatedMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mod in modsArray.EnumerateArray())
            {
                if (mod.TryGetProperty("mod", out var mn) && !string.IsNullOrWhiteSpace(mn.GetString()))
                    updatedMods.Add(mn.GetString());
            }
            compileProblems.RemoveAll(p => string.IsNullOrWhiteSpace(p.Mod) || updatedMods.Contains(p.Mod));
            foreach (var mod in modsArray.EnumerateArray())
            {
                var modName = mod.TryGetProperty("mod", out var mn) ? mn.GetString() : main.paths.ModName;
                if (mod.TryGetProperty("code", out var codeStep) &&
                    codeStep.TryGetProperty("errors", out var codeErrors))
                {
                    foreach (var err in codeErrors.EnumerateArray())
                        AddParsedCompileProblem(modName, "compile", err.GetString());
                }
                if (mod.TryGetProperty("content", out var contentStep) &&
                    contentStep.TryGetProperty("errors", out var contentErrors))
                {
                    foreach (var err in contentErrors.EnumerateArray())
                        AddParsedCompileProblem(modName, "content", err.GetString());
                }
            }
            RenderProblems();
        }

        void AddParsedCompileProblem(string modName, string source, string rawError)
        {
            if (string.IsNullOrWhiteSpace(rawError)) return;
            var m = detailedDiagnostic.Match(rawError);
            if (m.Success)
            {
                compileProblems.Add(new ProblemItem(
                    source,
                    m.Groups["sev"].Value.ToLowerInvariant(),
                    m.Groups["code"].Success ? m.Groups["code"].Value : null,
                    modName,
                    m.Groups["file"].Value,
                    int.Parse(m.Groups["line"].Value),
                    int.Parse(m.Groups["column"].Value),
                    m.Groups["msg"].Value.Trim(),
                    null,
                    null));
                return;
            }
            var loc = LiveEdits.diagnosticLocation.Match(rawError);
            if (loc.Success)
            {
                compileProblems.Add(new ProblemItem(
                    source,
                    "error",
                    null,
                    modName,
                    loc.Groups["file"].Value,
                    int.Parse(loc.Groups["line"].Value),
                    int.Parse(loc.Groups["column"].Value),
                    rawError,
                    null,
                    null));
                return;
            }
            compileProblems.Add(new ProblemItem(source, "error", null, modName, null, null, null, rawError, null, null));
        }

        internal void ClearCompileProblems()
        {
            if (compileProblems.Count == 0) return;
            compileProblems.Clear();
            RenderProblems();
        }

        IReadOnlyList<ProblemItem> AllProblems() => compileProblems.Concat(doctorProblems).ToList();

        internal object ProblemsSummaryObject()
        {
            var all = AllProblems();
            return new
            {
                total = all.Count,
                errors = all.Count(p => p.Severity == "error"),
                warnings = all.Count(p => p.Severity == "warning"),
                compileCount = compileProblems.Count,
                doctorCount = doctorProblems.Count,
            };
        }

        internal void RenderProblems()
        {
            var all = AllProblems();
            int errs = all.Count(p => p.Severity == "error");
            int warns = all.Count(p => p.Severity == "warning");

            if (main.ProblemsTab != null)
                main.ProblemsTab.Header = all.Count == 0 ? "Problems" : $"Problems ({all.Count})";

            if (main.ProblemsSummary != null)
            {
                if (all.Count == 0)
                {
                    main.ProblemsSummary.Text = "No problems";
                    main.ProblemsSummary.Foreground = (Brush)main.FindResource("Dim");
                }
                else
                {
                    main.ProblemsSummary.Text = $"{errs} error(s), {warns} warning(s) · double-click item to jump";
                    main.ProblemsSummary.Foreground = errs > 0 ? (Brush)main.FindResource("Bad") : Brushes.Goldenrod;
                }
            }

            if (main.ProblemsList == null) return;
            main.ProblemsList.Items.Clear();
            var ideName = main.Code.ActiveIde().Name;
            foreach (var p in all)
            {
                var tag = p.Severity == "error" ? "ERROR" : "WARN";
                var codePart = string.IsNullOrWhiteSpace(p.Code) ? p.Source : $"{p.Source} {p.Code}";
                var fileDisplay = string.IsNullOrWhiteSpace(p.File)
                    ? ""
                    : (p.Line.HasValue ? $"{Path.GetFileName(p.File)}({p.Line},{p.Column ?? 1})" : p.File);
                var text = string.IsNullOrEmpty(fileDisplay)
                    ? $"[{tag}] {codePart}: {p.Message}"
                    : $"[{tag}] {codePart} · {fileDisplay}: {p.Message}";
                if (!string.IsNullOrWhiteSpace(p.Fix)) text += $" — Fix: {p.Fix}";

                var row = new TextBlock
                {
                    Text = text,
                    Tag = p,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(2, 3, 2, 3),
                    Foreground = p.Severity == "error" ? (Brush)main.FindResource("Bad") : Brushes.Goldenrod,
                    ToolTip = string.IsNullOrWhiteSpace(p.File)
                        ? null
                        : (p.Line.HasValue || p.File.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                            ? $"Double-click to open in {ideName}"
                            : "Double-click to inspect asset"),
                };
                main.ProblemsList.Items.Add(row);
            }
        }

        internal void RefreshProblems_Click(object sender, RoutedEventArgs e)
        {
            SyncCompileProblemsFromLogs();
            RefreshDoctorProblems();
        }

        internal void ProblemsList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (ItemsControl.ContainerFromElement(main.ProblemsList, e.OriginalSource as DependencyObject) is not ListBoxItem)
                return;
            if (main.ProblemsList.SelectedItem is not TextBlock { Tag: ProblemItem item } || string.IsNullOrWhiteSpace(item.File))
                return;
            try
            {
                if (item.Line.HasValue || item.File.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    main.Code.OpenInCode(item.File, item.Line, item.Column, modHint: item.Mod);
                    return;
                }
                var baseDir = (!string.IsNullOrWhiteSpace(item.Mod) && main.Files.openModDirs.TryGetValue(item.Mod, out var hintedDir))
                    ? hintedDir
                    : main.paths.ModDir;
                var full = Path.IsPathRooted(item.File)
                    ? Path.GetFullPath(item.File)
                    : Path.GetFullPath(Path.Combine(baseDir, item.File));
                if (File.Exists(full) && AssetModel.IsSupportedAssetPath(full) &&
                    full.StartsWith(Path.GetFullPath(main.paths.ModDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    main.Inspector.LoadAssetIntoInspector(AssetModel.ForwardRel(main.paths.ModDir, full), focusTab: true);
                    return;
                }
                main.Code.OpenInCode(full, modHint: item.Mod);
            }
            catch (Exception ex)
            {
                main.SetStatus("Could not open problem target: " + ex.Message, "Bad");
            }
        }

        public object GetProblems()
        {
            SyncCompileProblemsFromLogs();
            RefreshDoctorProblems();
            var all = AllProblems();
            return new
            {
                ok = true,
                mod = main.paths.ModDir,
                total = all.Count,
                errors = all.Count(p => p.Severity == "error"),
                warnings = all.Count(p => p.Severity == "warning"),
                compileCount = compileProblems.Count,
                doctorCount = doctorProblems.Count,
                items = all.Select(p => new
                {
                    source = p.Source,
                    severity = p.Severity,
                    code = p.Code,
                    mod = p.Mod,
                    file = p.File,
                    line = p.Line,
                    column = p.Column,
                    message = p.Message,
                    fix = p.Fix,
                    lesson = p.Lesson,
                }).ToArray(),
            };
        }

        internal List<VsLive.Checks.Finding> lastCheck;
    }
}
