using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VsLive.Checks;

namespace VsLive
{
    public sealed partial class LiveMod
    {
        internal sealed record PendingFiles(string[] Code, string[] Content, bool Rebuild);
        internal sealed record CompileStep(string Result, string Detail, IReadOnlyList<string> Errors,
            int? Generation = null, string Build = null, string[] Files = null,
            string Server = "not run", string Client = "not run");
        internal sealed record ModCompile(string Mod, bool InWorld, string Result, List<string> Doctor,
            CompileStep Code, CompileStep Content, PendingFiles Pending);
        internal sealed record CompileReport(bool Ok, long Ms, bool ApplyOnSave, List<ModCompile> Mods);

        const int SaveDelayMs = 600;
        internal static readonly SemaphoreSlim compileGate = new(1, 1);
        static readonly JsonSerializerOptions compileJson = new(JsonSerializerDefaults.Web);
        static volatile bool applyOnSave = Environment.GetEnvironmentVariable("VSLIVE_APPLY_ON_SAVE") != "0";
        static volatile bool compiling;
        public static bool ApplyOnSave { get => applyOnSave; set => applyOnSave = value; }

        long saveDue;
        volatile PendingFiles pendingCache;
        internal volatile ModCompile LastCompile;
        volatile AssetFile[] stagedBatch = Array.Empty<AssetFile>();
        volatile HashSet<string> partialAssets = new(StringComparer.OrdinalIgnoreCase);
        volatile WorldConfigFile stagedWorldConfig;
        volatile bool partialWorldConfig;
        readonly LiveContent.ApplyState contentState = new();

        sealed record AssetFile(string Path, string SrcPath, AssetChange Change);
        sealed record WorldConfigFile(string Path, string SrcPath, byte[] Old, byte[] New);

        internal static object CompileStatus() => new
        {
            applyOnSave = ApplyOnSave,
            recoveryBlocked = JoinRecovery.Blocked,
            featuresOff = EngineAccess.Report?.Missing.Any(m => !m.Core) == true ? EngineAccess.Report.Sentences().Where(s => s.EndsWith("This feature is off.")) : null,
            compiling,
            inWorld = GameAccess.InWorld,
            mods = All.Select(m => new { mod = m.Name, inWorld = m.InWorld, result = m.LastCompile?.Result ?? "up to date", pending = m.Pending() }).ToList(),
        };

        internal static async Task<CompileReport> CompileAsync(string name)
        {
            await compileGate.WaitAsync();
            try
            {
                if (!GameAccess.InWorld) throw new ApiError(409, "no world is open");
                var targets = string.IsNullOrWhiteSpace(name)
                    ? All.Where(m => m.InWorld).ToList()
                    : new List<LiveMod> { Get(name) ?? throw new ApiError(404, $"no open mod named {name}") };
                return await CompileMods(targets, automatic: false);
            }
            finally { compileGate.Release(); }
        }

        async Task ApplyOnSaveAsync()
        {
            try
            {
                if (!ApplyOnSave || !InWorld) return;
                // Stop holds this gate until it commits or rolls back. A provisional
                // Stop must not consume the watcher's only notification for a save.
                await compileGate.WaitAsync();
                try
                {
                    if (!ApplyOnSave || !InWorld || ModHost.Stopping) return;
                    lock (gate)
                    {
                        if (saveDue == 0 || debounce == null) return;
                        var remaining = saveDue - Environment.TickCount64;
                        if (remaining > 0)
                        {
                            debounce.Change(remaining, Timeout.Infinite);
                            return;
                        }
                    }
                    if (!GameAccess.InWorld)
                    {
                        QueueApplyOnSave(); // The engine starts watching as the world loads.
                        return;
                    }
                    await CompileMods(new[] { this }, automatic: true);
                }
                finally { compileGate.Release(); }
            }
            catch (Exception e) { Failures.Add($"Apply on save failed in {Name}", e); }
        }

        static List<LiveMod> SortByDependencies(IEnumerable<LiveMod> mods)
        {
            var ordered = mods.ToList();
            var result = new List<LiveMod>(ordered.Count);
            var visiting = new HashSet<LiveMod>();
            var visited = new HashSet<LiveMod>();

            void Visit(LiveMod m)
            {
                if (!visited.Add(m)) return;
                visiting.Add(m);
                foreach (var depId in m.DeclaredDependencyIds())
                {
                    var dep = ordered.FirstOrDefault(x => !ReferenceEquals(x, m) && !visiting.Contains(x) &&
                        (string.Equals(x.ModId, depId, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(x.Name, depId, StringComparison.OrdinalIgnoreCase)));
                    if (dep != null) Visit(dep);
                }
                visiting.Remove(m);
                result.Add(m);
            }

            foreach (var m in ordered) Visit(m);
            return result;
        }

        static async Task<CompileReport> CompileMods(IEnumerable<LiveMod> mods, bool automatic)
        {
            ModHost.CheckRunning();
            JoinRecovery.Check();
            compiling = true;
            try
            {
                var timer = Stopwatch.StartNew();
                var results = new List<ModCompile>();
                foreach (var mod in SortByDependencies(mods)) results.Add(await mod.CompileOne());
                var report = new CompileReport(results.Count > 0 && results.All(r => r.Result is "applied" or "up to date"
                    && !r.Pending.Rebuild && r.Pending.Code.Length + r.Pending.Content.Length == 0),
                    timer.ElapsedMilliseconds, ApplyOnSave, results);
                if (!automatic || results.Any(r => r.Result != "up to date" || r.Doctor.Count != 0 || r.Code.Detail != null))
                    Log("COMPILED " + JsonSerializer.Serialize(report, compileJson));
                return report;
            }
            finally { compiling = false; }
        }

        async Task<ModCompile> CompileOne()
        {
            var doctor = new List<string>();
            var code = new CompileStep("not run", null, Array.Empty<string>());
            var content = code;
            ModCompile Report(string result)
            {
                if (partialAssets.Count != 0 || partialWorldConfig) result = "partial";
                return LastCompile = new(Name, InWorld, result, doctor, code, content, Pending(refresh: true));
            }

            if (!InWorld || !GameAccess.InWorld)
            {
                code = content = code with { Result = "waiting" };
                return Report("waiting");
            }

            // A manual compile consumes the scheduled save too. Later saves get their own timer.
            lock (gate)
            {
                saveDue = 0;
                debounce?.Change(Timeout.Infinite, Timeout.Infinite);
            }
            Dictionary<string, string> sources;
            AssetFile[] assets;
            WorldConfigFile wc;
            bool restored = false;
            try
            {
                // check live saves and explicit batches with the same rules as Open and Play.
                var findings = ModDoctor.Check(srcDir);
                doctor.AddRange(findings.Select(f => f.ToString()));
                if (findings.Any(f => f.Severity == Severity.Error)) return Report("refused");
                sources = CodeChanges();
                if (OtherKindNow() is { } otherKind)
                {
                    doctor.Add(otherKind);
                    return Report("refused");
                }
                // Exact undo needs no compiler delta. Report the recovery once,
                // even on auto-save, without erasing past failures or claiming that
                // pending assets applied. Other mods own their own diagnostics.
                if (sources.Count == 0 && Errors.Count != 0 && current != null && !rebuildUnfinished &&
                    loaded?.ManifestModule.ModuleVersionId == baselineMvid)
                {
                    Outcome("Source matches the running code. Previous code errors cleared.");
                    restored = true;
                }
                // Capture the content before a slow rebuild. Saves during the rebuild belong to the next batch.
                assets = ContentChanges();
                wc = WorldConfigChange();
                if (wc is { New: not null } && ModDoctor.WorldConfigProblem(wc.New, srcDir) is string wcProblem)
                {
                    doctor.Add($"error VSL011 worldconfig.json: {wcProblem} (lesson {ModDoctor.WorldConfigIssue})");
                    return Report("refused");
                }
                // A writer may have changed the mesh since the folder check. Validate what we will actually stage.
                foreach (var file in assets)
                {
                    if (file.Change is { New: not null } config && config.Loc.Path.StartsWith("config/") &&
                        config.Loc.Path.EndsWith(".json"))
                    {
                        try
                        {
                            var json = new System.Text.UTF8Encoding(false, true).GetString(config.New).TrimStart('\uFEFF');
                            Newtonsoft.Json.Linq.JToken.Parse(json);
                        }
                        catch (Exception e) when (e is Newtonsoft.Json.JsonException or System.Text.DecoderFallbackException)
                        {
                            doctor.Add($"Invalid config {RelativeAsset(file.Path)}: {e.Message}");
                            return Report("refused");
                        }
                    }
                    if (file.Change is { New: not null } change && LiveContent.IsObjShape(change.Loc) &&
                        ModDoctor.ObjProblem(change.New) is string problem)
                    {
                        doctor.Add($"error VSL004 {RelativeAsset(file.Path)}: {problem}");
                        return Report("refused");
                    }
                    if (file.Change is { New: not null } wgChange && LiveContent.IsWorldgenAsset(wgChange.Loc) &&
                        ModDoctor.WorldgenProblem($"assets/{wgChange.Loc.Domain}/{wgChange.Loc.Path}", wgChange.New, srcDir) is string wgProblem)
                    {
                        doctor.Add($"error VSL012 {RelativeAsset(file.Path)}: {wgProblem} (lesson {ModDoctor.WorldgenIssue})");
                        return Report("refused");
                    }
                }
                var unsupported = assets.Where(a => !Supported(a.Change)).Select(a => RelativeAsset(a.Path)).ToList();
                var unsupportedPatches = await LiveContent.FindUnsupportedPatchTargets(
                    assets.Select(a => a.Change).ToList(), GameAccess.ServerWorld);
                if (unsupportedPatches.Count > 0)
                {
                    var hitSet = unsupportedPatches.ToHashSet();
                    foreach (var a in assets.Where(a => hitSet.Contains(a.Change.Loc)))
                    {
                        var rel = RelativeAsset(a.Path);
                        if (!unsupported.Contains(rel, StringComparer.OrdinalIgnoreCase)) unsupported.Add(rel);
                    }
                }
                if (unsupported.Count != 0)
                {
                    var unsupportedArr = unsupported.ToArray();
                    content = new("unsupported", "No live handler. Changes stay on disk. Revert the listed edits to unblock this batch.",
                        unsupportedArr, Files: unsupportedArr);
                    return Report("unsupported");
                }
                // A paused single-player server cannot service the content queue.
                // Refuse before applying even the code portion of a mixed batch.
                if ((assets.Length > 0 || wc != null) && GameAccess.Client?.IsGamePaused == true)
                {
                    const string message = "Game paused. Resume play and retry Compile. Edits are still pending.";
                    var pendingFiles = assets.Select(f => RelativeAsset(f.Path)).ToList();
                    if (wc != null) pendingFiles.Add("worldconfig.json");
                    content = new("waiting", message, new[] { message }, Files: pendingFiles.ToArray());
                    return Report("waiting");
                }
            }
            catch (Exception e)
            {
                doctor.Add(e.GetBaseException().Message);
                return Report("refused");
            }
            try
            {
                var result = NoCode ? "no code" : ApplyCode(sources);
                code = NoCode ? new(result, null, Array.Empty<string>())
                    : new(result, result == "up to date" && !restored ? null : Outcome_,
                        result == "failed" ? Errors : Array.Empty<string>(), Gen, BuildOf(loaded));
                if (result == "failed") return Report("failed");
            }
            catch (Exception e)
            {
                lastMode = "failed";
                lastReasons = new[] { e.GetBaseException().Message };
                Failures.Add($"UPDATE FAILED in {Name}", e);
                Outcome("update failed", new[] { e.GetBaseException().Message });
                code = new("failed", Outcome_, Errors, Gen, BuildOf(loaded));
                return Report("failed");
            }

            var fileList = assets.Select(f => RelativeAsset(f.Path)).ToList();
            if (wc != null) fileList.Add("worldconfig.json");
            var files = fileList.ToArray();
            contentState.Server = contentState.Client = "not run";
            try
            {
                var detail = assets.Length == 0 && wc == null ? null : await ApplyContent(assets, wc);
                content = new(assets.Length == 0 && wc == null ? "up to date" : "applied", detail, Array.Empty<string>(),
                    Files: files, Server: contentState.Server, Client: contentState.Client);
            }
            catch (Exception e)
            {
                bool partial = partialAssets.Count != 0 || partialWorldConfig;
                if (e is LiveContent.UnsupportedPatchTargetException && !partial && SameCode())
                {
                    content = new("unsupported", e.Message, new[] { e.Message },
                        Files: files, Server: contentState.Server, Client: contentState.Client);
                    return Report("unsupported");
                }
                Failures.Add(partial ? $"content partially applied in {Name}" : $"content not applied in {Name}", e);
                content = new(partial ? "partial" : "failed",
                    $"Server {contentState.Server}, client {contentState.Client}. Fix and retry Compile.",
                    new[] { e.Message }, Files: files, Server: contentState.Server, Client: contentState.Client);
                return Report(partial || !SameCode() ? "partial" : "failed");
            }
            return Report(SameCode() && content.Result == "up to date" ? "up to date" : "applied");

            bool SameCode() => code.Result is "up to date" or "no code";
        }

        internal PendingFiles Pending(bool refresh = false)
        {
            // Avoid rereading large textures and meshes at every toolbar poll. Watchers invalidate the
            // snapshot on every save. A compile always reads the disk directly.
            // A build can wait for a busy file. A question about it is answered meanwhile, from the last time it was known.
            if (!Monitor.TryEnter(gate, refresh ? Timeout.Infinite : 2000)) return pendingCache ?? new(Array.Empty<string>(), Array.Empty<string>(), rebuildUnfinished);
            try
            {
                if (refresh) pendingCache = null;
                if (InWorld && pendingCache != null) return pendingCache;
                try
                {
                    var code = CodeChanges().Keys.Select(p => Relative(srcDir, p)).ToArray();
                    var contentList = ContentChanges().Select(f => RelativeAsset(f.Path)).ToList();
                    if (WorldConfigChange() != null) contentList.Add("worldconfig.json");
                    return pendingCache = new(code, contentList.ToArray(), rebuildUnfinished);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return new(Array.Empty<string>(), new[] { e.Message }, rebuildUnfinished);
                }
            }
            finally { Monitor.Exit(gate); }
        }

        Dictionary<string, string> CodeChanges()
        {
            var old = (NoCode ? null : current)?.SyntaxTrees.ToDictionary(t => t.FilePath, StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, Microsoft.CodeAnalysis.SyntaxTree>(StringComparer.OrdinalIgnoreCase);
            var changes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in SourceFiles())
            {
                var text = ReadText(path);
                if (!old.Remove(path, out var tree) || tree.GetText().ToString() != text) changes[path] = text;
            }
            foreach (var path in old.Keys) changes[path] = null;
            return changes;
        }

        bool Supported(AssetChange change)
        {
            var path = change.Loc.Path;
            if (path.StartsWith("config/"))
                return path.EndsWith(".json") && change.Loc.Domain != "game" &&
                    WorldMods.Members.Any(m => string.Equals(m.Src, srcDir, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(m.Id, change.Loc.Domain, StringComparison.OrdinalIgnoreCase));
            if (LiveContent.IsObjShape(change.Loc)) return true;
            if (LiveContent.IsShaderAsset(change.Loc)) return true;
            if (LiveContent.IsSoundAsset(change.Loc)) return true;
            if (LiveContent.IsSpecialistRecipe(change.Loc)) return true;
            if (LiveContent.IsPatchFile(change.Loc)) return true;
            if (LiveContent.IsWorldgenAsset(change.Loc)) return true;
            if (path.StartsWith("entities/")) return path.EndsWith(".json");
            if (path.StartsWith("textures/")) return path.EndsWith(".png");
            return path.EndsWith(".json") && (path.StartsWith("lang/") || path.StartsWith("blocktypes/")
                || path.StartsWith("itemtypes/") || path.StartsWith("shapes/") || path.StartsWith("recipes/grid/"));
        }

        AssetFile[] ContentChanges()
        {
            var src = Path.GetFullPath(Path.Combine(srcDir, "assets"));
            var dst = Path.GetFullPath(Path.Combine(outDir, "assets"));
            var sources = AssetPaths(src).ToDictionary(p => Path.GetFullPath(Path.Combine(dst, Path.GetRelativePath(src, p))),
                StringComparer.OrdinalIgnoreCase);
            var staged = stagedBatch.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
            var retry = partialAssets;
            var files = new List<AssetFile>();
            foreach (var target in sources.Keys.Concat(AssetPaths(dst)).Concat(staged.Keys).Concat(retry)
                         .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (AssetOf(dst, target) is not { } loc) continue;
                var old = staged.TryGetValue(target, out var file) ? file.Change.Old : ReadBytes(target);
                var next = sources.TryGetValue(target, out var path) ? ReadBytes(path) : null;
                if (old == null && next == null && !retry.Contains(target)) continue;
                if (old != null && next != null && old.AsSpan().SequenceEqual(next) && !retry.Contains(target)) continue;
                var srcPath = Path.GetFullPath(Path.Combine(src, Path.GetRelativePath(dst, target)));
                files.Add(new(target, srcPath, new(loc, old, next)));
            }
            return files.ToArray();
        }

        WorldConfigFile WorldConfigChange()
        {
            var src = Path.Combine(srcDir, "worldconfig.json");
            var dst = Path.Combine(outDir, "worldconfig.json");
            var old = stagedWorldConfig != null ? stagedWorldConfig.Old : ReadBytes(dst);
            var next = ReadBytes(src);
            if (!partialWorldConfig)
            {
                if (old == null && next == null) return null;
                if (old != null && next != null && old.AsSpan().SequenceEqual(next)) return null;
            }
            return new WorldConfigFile(dst, src, old, next);
        }

        async Task<string> ApplyContent(AssetFile[] assets, WorldConfigFile wc)
        {
            foreach (var file in assets)
            {
                var disk = ReadBytes(file.SrcPath);
                bool same = (file.Change.New == null && disk == null) ||
                    (file.Change.New != null && disk != null && file.Change.New.AsSpan().SequenceEqual(disk));
                if (!same)
                    throw new InvalidOperationException(
                        $"Stale saved input for {RelativeAsset(file.Path)}: file changed on disk before apply. Retry Compile.");
            }
            if (wc != null)
            {
                var disk = ReadBytes(wc.SrcPath);
                bool same = (wc.New == null && disk == null) ||
                    (wc.New != null && disk != null && wc.New.AsSpan().SequenceEqual(disk));
                if (!same)
                    throw new InvalidOperationException("Stale saved input for worldconfig.json: file changed on disk before apply. Retry Compile.");
            }
            stagedBatch = assets; // compare against the previous bytes until both sides succeed.
            stagedWorldConfig = wc;
            contentState.WorldConfigChanged = wc != null;
            contentState.WorldConfigBytes = wc?.New;
            contentState.Owner = WorldMods.Members
                .FirstOrDefault(m => string.Equals(m.Src, srcDir, StringComparison.OrdinalIgnoreCase))?.Id
                ?? WorldMods.Inspect(srcDir).ModID;
            try
            {
                var until = DateTime.UtcNow.AddSeconds(5);
                foreach (var file in assets) Stage(file.Path, file.Change.New, until);
                if (wc != null) Stage(wc.Path, wc.New, until);
                var details = await LiveContent.Apply(assets.Select(f => f.Change).ToList(), false, contentState);
                partialAssets = new(StringComparer.OrdinalIgnoreCase);
                partialWorldConfig = false;
                contentState.TypeCodes.Clear();
                contentState.PartialTargets.Clear();
                stagedBatch = Array.Empty<AssetFile>();
                stagedWorldConfig = null;
                contentState.WorldConfigChanged = false;
                contentState.WorldConfigBytes = null;
                return string.Join("; ", details);
            }
            catch
            {
                if (contentState.Partial)
                {
                    partialAssets = assets.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    partialWorldConfig = wc != null;
                }
                try
                {
                    var until = DateTime.UtcNow.AddSeconds(5);
                    foreach (var file in assets) Stage(file.Path, file.Change.Old, until);
                    if (wc != null) Stage(wc.Path, wc.Old, until);
                    stagedBatch = Array.Empty<AssetFile>();
                    stagedWorldConfig = null;
                    contentState.WorldConfigChanged = false;
                    contentState.WorldConfigBytes = null;
                    if (assets.Any(f => LiveContent.IsShaderAsset(f.Change.Loc)) && GameAccess.InWorld)
                        await LiveContent.RestoreShadersOnClient();
                    if (assets.Any(f => LiveContent.IsJson(f.Change.Loc, "lang/")) && GameAccess.InWorld &&
                        !string.Equals(contentState.Client, "not run", StringComparison.Ordinal))
                        await LiveContent.RestoreTranslationsOnClient(assets.Select(f => f.Change));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    partialAssets = assets.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    partialWorldConfig = wc != null;
                    stagedWorldConfig = null;
                    contentState.WorldConfigChanged = false;
                    contentState.WorldConfigBytes = null;
                    Log($"could not restore staged files for {Name}: {e.Message}");
                }
                catch (Exception e)
                {
                    partialAssets = assets.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    partialWorldConfig = wc != null;
                    stagedWorldConfig = null;
                    contentState.WorldConfigChanged = false;
                    contentState.WorldConfigBytes = null;
                    Log($"could not restore live shaders or translations for {Name}: {e.Message}");
                }
                throw;
            }
        }

        static IEnumerable<string> AssetPaths(string root) => Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(p => !p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            : Array.Empty<string>();

        static byte[] ReadBytes(string path)
        {
            try { return File.ReadAllBytes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        static void Stage(string path, byte[] bytes, DateTime until)
        {
            if (bytes == null) FileHolders.DeleteWhenFree(path, until);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                FileHolders.WriteWhenFree(path, bytes, until);
            }
        }

        string RelativeAsset(string staged) => Relative(Path.Combine(outDir, "assets"), staged);
        static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
    }
}
