using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VsLive.Authoring
{
    /// <summary>Lets Blender turn a model into the game's own shape of boxes and bones (scripts/models/blender_to_vs.py).</summary>
    internal static class BlenderModel
    {
        internal const string Missing = "Creatures, and models made of boxes, are converted by Blender, and it is not on this computer. "
            + "Install Blender 5.0 (free, blender.org) and try again. If it lies in an unusual folder, set BLENDER_PATH to its blender.exe. "
            + "A block or an item from an .obj needs no Blender.";

        internal static string Find()
        {
            // Also as it was set a moment ago: a running program keeps the settings it was started with.
            foreach (var place in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
                if (Environment.GetEnvironmentVariable("BLENDER_PATH", place)?.Trim('"') is { Length: > 0 } asked && File.Exists(asked))
                    return asked;
            foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (Path.IsPathFullyQualified(folder) && File.Exists(Path.Combine(folder, "blender.exe")))
                    return Path.Combine(folder, "blender.exe");
            var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Blender Foundation");
            if (!Directory.Exists(home)) return null;
            return Directory.GetDirectories(home).Select(d => Path.Combine(d, "blender.exe")).Where(File.Exists)
                .OrderByDescending(f => Version.TryParse(Regex.Match(f, @"Blender (\d+\.\d+)").Groups[1].Value, out var v) ? v : new Version(0, 0)).FirstOrDefault();
        }

        internal sealed record Made(JsonElement Told, byte[] Shape, byte[] Picture);

        /// <summary>Nothing is written into the mod here: what Blender makes lies in a folder of its own until all of it is there.</summary>
        internal static async Task<Made> ConvertAsync(string editorRoot, string source, string modId, string kind,
            string name, double size, int texture, int resolution, bool floor, string motion, string turn, CancellationToken ct)
        {
            var script = Path.Combine(editorRoot, "scripts", "models", "blender_to_vs.py");
            if (!File.Exists(script)) throw new FileNotFoundException($"A file of the editor is missing: {script}. Unpack the editor again.");
            var blender = Find() ?? throw new InvalidOperationException(Missing);

            var work = Directory.CreateTempSubdirectory("vslive-model-").FullName;
            try
            {
                if (Path.GetExtension(source).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    var unpacked = Path.Combine(work, "model");
                    ZipFile.ExtractToDirectory(source, unpacked);       // refuses names that lead out of the folder
                    source = unpacked;
                }
                var summary = Path.Combine(work, "summary.json");
                var start = new ProcessStartInfo(blender)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = work,
                };
                foreach (var word in new[]
                {
                    "--background", "--factory-startup", "--disable-autoexec", "--python-exit-code", "1", "--python", script, "--", source, Path.Combine(work, "assets"), "--modid", modId, "--kind", kind,
                    "--name", name, "--size", size.ToString(CultureInfo.InvariantCulture), "--texture", texture.ToString(CultureInfo.InvariantCulture),
                    "--resolution", resolution.ToString(CultureInfo.InvariantCulture), "--summary", summary, "--turn", turn,
                }) start.ArgumentList.Add(word);
                if (floor) start.ArgumentList.Add("--floor");
                if (motion != "auto") { start.ArgumentList.Add("--motion"); start.ArgumentList.Add(motion); }

                using var process = Process.Start(start) ?? throw new InvalidOperationException("Blender did not start.");
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromMinutes(2));
                try
                {
                    var said = process.StandardOutput.ReadToEndAsync(limit.Token);
                    var wrong = process.StandardError.ReadToEndAsync(limit.Token);
                    await process.WaitForExitAsync(limit.Token);
                    if (process.ExitCode != 0 || !File.Exists(summary))
                        throw new InvalidOperationException("Blender could not convert the model: " + Reason(await wrong, await said, process.ExitCode));
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    ct.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("Blender took longer than two minutes for this model, so it was stopped. A model with fewer triangles is quicker.");
                }
                using var told = JsonDocument.Parse(await File.ReadAllTextAsync(summary, ct));
                return new Made(told.RootElement.Clone(), await File.ReadAllBytesAsync(told.RootElement.GetProperty("shapePath").GetString(), ct),
                    await File.ReadAllBytesAsync(told.RootElement.GetProperty("texturePath").GetString(), ct));
            }
            finally
            {
                try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        // The last line of a Python error says what is wrong. The lines above it are for whoever wrote the script, and the one
        // below it is Blender's own: it says only that a script failed.
        internal static string Reason(string wrong, string said, int code)
        {
            var last = (wrong + "\n" + said).Split('\n').Select(l => l.Trim())
                .LastOrDefault(l => Regex.IsMatch(l, @"^[A-Za-z_.]*(Error|Exception)\b.*") && !l.StartsWith("Error: script failed"));
            return last == null ? $"it ended with {code}." : Regex.Replace(last, @"^RuntimeError: (Error: )?", "");
        }
    }
}
