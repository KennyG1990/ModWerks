using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Operations;
using VsLive.Checks;

namespace VsLive
{
    /// <summary>
    /// Owns one mod's compilation (Spike 1). The live core compiles the mod itself before the
    /// engine's mod loader runs, so it holds the exact baseline of the code the game loads.
    /// On every source save it compiles only the difference and applies it to the running
    /// assembly in place with the runtime's own update mechanism. The DLL is never reloaded.
    /// </summary>
    /// <summary>One file under the mod's assets that is new (<see cref="Old"/> null), changed, or deleted (<see cref="New"/> null).</summary>
    public sealed record AssetChange(Vintagestory.API.Common.AssetLocation Loc, byte[] Old, byte[] New)
    {
        public bool Added => Old == null;
        public bool Deleted => New == null;
        public bool IsPatchedTarget { get; init; }
        public bool Patched { get; init; }
        public string TargetOriginalOwner { get; init; }
    }

    /// <summary>
    /// One mod open in the editor's engine (Spike 1). The live core compiles the mod itself before the
    /// engine's mod loader reads it, so it holds the exact baseline of the code the game loads. On every source save
    /// it compiles only the difference and applies it to the running assembly in place; the DLL is never reloaded.
    /// Several mods can be in one world; each has its own compilation, staged copy and watchers. A mod's watchers run
    /// only while it is in the world, so editing a mod that is not changes nothing until it is opened again.
    /// </summary>
    public sealed partial class LiveMod
    {
        // ------------------------------------------------------------------ every mod

        static readonly object registry = new();
        static readonly Dictionary<string, LiveMod> mods = new(StringComparer.OrdinalIgnoreCase);
        static readonly CSharpParseOptions parseOptions = new(LanguageVersion.Latest);

        static void Log(string m) => LiveCore.Log(m);

        /// <summary>Every mod compiled by this engine, in the order they were opened.</summary>
        public static List<LiveMod> All { get { lock (registry) return mods.Values.OrderBy(m => m.openedAt).ToList(); } }

        /// <summary>The mod opened last; the editor's panel and the older status fields describe it.</summary>
        public static LiveMod Focus { get; private set; }

        public static LiveMod Get(string name) { lock (registry) return mods.GetValueOrDefault(name); }

        internal static void SelectSource(LiveMod mod) { lock (registry) Focus = mod; }

        // In-process reloads can reuse a previously loaded assembly. Never mistake that
        // assembly for a successful compile of a changed or broken source tree.
        internal void CheckStagedCode()
        {
            lock (gate)
            {
                if (OtherKindNow() is { } otherKind) throw new ApiError(409, otherKind);
                if (rebuildUnfinished || !Compiled || CodeChanges().Count != 0)
                    throw new ApiError(409, $"Apply or repair pending code in {Name} before reloading the world.");
            }
        }

        // What the agent API reports about live edits, for the mod opened last.
        public static string ModName => Focus?.Name;
        public static bool Bound => Focus?.IsBound ?? false;
        public static int Generation => Focus?.generation ?? 0;
        public static string LastOutcome => Focus?.Outcome_ ?? "no edits yet";
        public static IReadOnlyList<string> LastErrors => Focus?.Errors ?? Array.Empty<string>();
        public static DateTime LastOutcomeAt => Focus?.OutcomeAt ?? default;

        public static void Init()
        {
            var src = Environment.GetEnvironmentVariable("VSLIVE_MOD_SRC");
            var output = Environment.GetEnvironmentVariable("VSLIVE_MOD_OUT");
            var name = Environment.GetEnvironmentVariable("VSLIVE_MOD_ASM") ?? "LiveSpike";
            if (src == null || output == null) { Log("VSLIVE_MOD_SRC / VSLIVE_MOD_OUT not set; live mod off"); return; }
            Open(src, output, name);
        }

        /// <summary>
        /// Compiles a mod into its staged copy, or picks up one this engine compiled before: its assembly may still be
        /// loaded, so its compilation state is kept, and edits saved since are applied when it is back in a world.
        /// </summary>
        public static LiveMod Open(string src, string output, string name)
        {
            LiveMod mod;
            lock (registry)
            {
                if (!mods.TryGetValue(name, out mod)) mods[name] = mod = new LiveMod(name, output);
                if (mod.openedAt == default) mod.openedAt = DateTime.Now;
                Focus = mod;
            }
            lock (mod.gate)
            {
                mod.srcDir = src;
                mod.RefreshManifestMeta();
                bool was = mod.NoCode;
                mod.NoCode = Checks.ModDoctor.HasNoCode(src) == true;
                if (mod.NoCode) mod.Stage(first: !was);
                else if (mod.current == null) mod.Compile();
                else if (was || !mod.InWorld) mod.CopyAssets(DateTime.UtcNow.AddSeconds(5));
            }
            return mod;
        }

        /// <summary>The engine loaded a mod assembly (at world start, or when a mod joins the world).</summary>
        public static void OnAssemblyLoaded(Assembly asm)
        {
            var mod = Get(asm.GetName().Name);
            if (mod == null) return;
            mod.loaded = asm;
            var expected = asm == mod.pending ? mod.pendingMvid : mod.baselineMvid;
            Log($"live mod bound: {mod.Name} {BuildOf(asm)} loaded by the engine; matches our baseline: {asm.ManifestModule.ModuleVersionId == expected}");
        }

        /// <summary>
        /// The build the engine gets when it loads a mod's staged DLL: after a rebuild, the newest one. The first build is
        /// the file itself, so the engine loads it as usual. Loading the file again would give the first build, and a
        /// changed file of a loaded name ends in the engine's "Please restart the game".
        /// </summary>
        public static Assembly CurrentFor(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            var full = Path.GetFullPath(path);
            foreach (var mod in All)
            {
                if (!string.Equals(full, Path.GetFullPath(Path.Combine(mod.outDir, mod.Name + ".dll")), StringComparison.OrdinalIgnoreCase)) continue;
                return mod.pending ?? (mod.build > 0 ? mod.loaded : null);
            }
            return null;
        }

        /// <summary>"LiveSpike r2": the mod and build an assembly is (r0 the first build), or its name.</summary>
        public static string BuildOf(Assembly asm)
        {
            if (asm == null) return null;
            var context = AssemblyLoadContext.GetLoadContext(asm)?.Name;
            if (context != null && context.StartsWith(BuildContext)) return context[BuildContext.Length..];
            return Get(asm.GetName().Name) != null ? asm.GetName().Name + " r0" : asm.GetName().Name;
        }

        const string BuildContext = "vs-live ";

        /// <summary>Sets which mods are in the world: their watchers run, every other mod's stop.</summary>
        public static void SetInWorld(IEnumerable<LiveMod> inWorld)
        {
            var set = inWorld.ToHashSet();
            foreach (var mod in All)
            {
                if (set.Contains(mod)) mod.Watch();
                else mod.Unwatch();
            }
        }

        // ------------------------------------------------------------------ one mod

        public string Name { get; }
        public string ModId { get; private set; }
        public string SrcDir => srcDir;
        public string OutDir => outDir;
        /// <summary>A mod without code. It is what it was when it was opened, because the game decides that when it loads the mod.</summary>
        public bool NoCode { get; private set; }
        public bool Compiled => NoCode || current != null;
        /// <summary>The game plays it: it has its assembly, or, without code, its files.</summary>
        public bool IsBound => NoCode ? InWorld || LiveCore.IsJoinMode : loaded != null;
        public bool InWorld => watcher != null;
        public int Gen => generation;
        public int Build => build;
        public int BuildNumber => build;
        public string LastMode => lastMode;
        public IReadOnlyList<string> LastReasons => lastReasons;
        internal Assembly Loaded => loaded;
        public string ActiveDllPath => NoCode ? null : activeDllPath;
        public string ActivePdbPath => NoCode ? null : activePdbPath;
        public string Outcome_ { get; private set; } = "no edits yet";
        public IReadOnlyList<string> Errors { get; private set; } = Array.Empty<string>();
        public DateTime OutcomeAt { get; private set; }

        string srcDir;
        readonly string outDir;
        DateTime openedAt;
        volatile CSharpCompilation current;      // compilation that matches the code now running
        CSharpCompilation emitted;               // the one the running code was made from: a save of comments alone moves only current
        EmitBaseline baseline;
        Guid baselineMvid;
        int knownTypeCount;
        readonly HashSet<int> endedCallbacks = new();   // by their row in the running assembly
        Assembly loaded;
        bool retryJoin;
        volatile string lastMode = "initial";
        volatile string[] lastReasons = Array.Empty<string>();
        volatile string activeDllPath;
        volatile string activePdbPath;

        internal void RejectJoin()
        {
            lock (gate)
            {
                if (InWorld) throw new InvalidOperationException("The mod is already active.");
                retryJoin |= !NoCode || loaded != null;
                if (loaded != null) Retire(loaded);
                loaded = null;
                current = emitted = null;
                baseline = null;
                knownTypeCount = 0;
                endedCallbacks.Clear();
                pendingCache = null;
            }
        }
        Assembly pending;               // a rebuild's assembly while the engine takes it on
        Guid pendingMvid;
        int build;                      // 0: the first build; N: the Nth rebuild
        int attempt;
        readonly List<(string Name, WeakReference Context, WeakReference Assembly)> retired = new();
        int released;

        internal object Lifetime()
        {
            lock (retired)
            {
                released += retired.RemoveAll(r => !r.Context.IsAlive && !r.Assembly.IsAlive);
                return new { active = BuildOf(loaded), collectible = loaded?.IsCollectible, released,
                    awaitingCollection = retired.Select(r => r.Name).ToArray() };
            }
        }

        void Retire(Assembly assembly)
        {
            var context = AssemblyLoadContext.GetLoadContext(assembly);
            // The engine owns r0. Only retire contexts created by this editor.
            if (context?.IsCollectible != true || !context.Name.StartsWith(BuildContext)) return;
            lock (retired) retired.Add((BuildOf(assembly), new(context), new(assembly)));
            context.Unload();
        }
        int generation;
        FileSystemWatcher watcher, directoryWatcher;
        Timer debounce;
        readonly object gate = new();

        LiveMod(string name, string output) { Name = name; outDir = output; }

        void Outcome(string text, IEnumerable<string> errors = null)
        {
            Outcome_ = text;
            Errors = errors?.ToList() ?? new List<string>();
            OutcomeAt = DateTime.Now;
        }

        /// <summary>
        /// Brings the staged copy in line with the mod and returns what changed under assets/. The staged copy is
        /// what the engine has loaded, so the old bytes of a changed or deleted file come from it.
        /// </summary>
        List<AssetChange> CopyAssets(DateTime until)
        {
            // Clear, then re-read manifest metadata so dependency compiles see current modinfo.json changes.
            RefreshManifestMeta();
            // modinfo.json and the assets folder travel with the mod unchanged. A file deleted from the mod is
            // deleted from the staged copy too; otherwise the engine keeps loading it.
            var changes = new List<AssetChange>();
            var stagedAssets = Path.GetFullPath(Path.Combine(outDir, "assets"));
            var staged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !IsIgnoredModPath(srcDir, f)))
            {
                var target = Path.GetFullPath(Path.Combine(outDir, Path.GetRelativePath(srcDir, file)));
                staged.Add(target);
                var bytes = File.ReadAllBytes(file);
                var old = File.Exists(target) ? FileHolders.Read(target) : null;
                if (old != null && old.AsSpan().SequenceEqual(bytes)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                FileHolders.WriteWhenFree(target, bytes, until);
                if (AssetOf(stagedAssets, target) is { } loc) changes.Add(new AssetChange(loc, old, bytes));
            }
            if (Directory.Exists(stagedAssets))
            {
                foreach (var file in Directory.GetFiles(stagedAssets, "*", SearchOption.AllDirectories))
                {
                    if (staged.Contains(Path.GetFullPath(file))) continue;
                    var old = FileHolders.Read(file);
                    FileHolders.DeleteWhenFree(file, until);
                    if (AssetOf(stagedAssets, file) is { } loc) changes.Add(new AssetChange(loc, old, null));
                }
            }
            foreach (var optional in new[] { "modicon.png", "worldconfig.json" })
            {
                var stagedOptional = Path.Combine(outDir, optional);
                if (File.Exists(stagedOptional) && !File.Exists(Path.Combine(srcDir, optional))) FileHolders.DeleteWhenFree(stagedOptional, until);
            }
            return changes;
        }

        /// <summary>assets/&lt;domain&gt;/&lt;path&gt; to the engine's asset location (lower case, as the engine keys them).</summary>
        internal static Vintagestory.API.Common.AssetLocation AssetOf(string assetsRoot, string file)
        {
            var rel = Path.GetRelativePath(assetsRoot, file).Replace('\\', '/');
            int slash = rel.IndexOf('/');
            if (rel.StartsWith("..") || slash <= 0) return null;
            return new Vintagestory.API.Common.AssetLocation(rel[..slash].ToLowerInvariant(), rel[(slash + 1)..].ToLowerInvariant());
        }

        /// <summary>A mod without code: its files are all there is.</summary>
        void Stage(bool first)
        {
            if (InWorld && !first) return;
            var until = DateTime.UtcNow.AddSeconds(BuildPatience);
            Directory.CreateDirectory(outDir);
            CopyAssets(until);
            // Of a time when it had code. The game leaves it out, but says so at every start. While this engine has that build
            // or has loaded the file, it stays: the code may come back, and nobody can delete a loaded file.
            if (current == null && !retryJoin)
                foreach (var old in new[] { ".dll", ".pdb" }.Select(ext => Path.Combine(outDir, Name + ext)).Where(File.Exists))
                    FileHolders.DeleteWhenFree(old, until);
            lastMode = "no code";
            lastReasons = Array.Empty<string>();
            if (!first) return;
            Outcome("no edits yet");
            Log($"{Name} has no code; its files are in {outDir}");
        }

        /// <summary>
        /// The game decides whether a mod has code when it loads the mod, so that cannot change under one that is played. What to
        /// do when its files say otherwise now, or null.
        /// </summary>
        internal string OtherKindNow() => Checks.ModDoctor.HasNoCode(srcDir) is not { } none || none == NoCode ? null
            : NoCode ? $"{Name} has code now, and is in this world as a mod without. Press Stop, then Play, and it is loaded with its code."
            : $"{Name} has no code any more, and is in this world as a mod with code. Press Stop, then Play, and it is loaded without.";

        void Compile()
        {
            Directory.CreateDirectory(outDir);
            var trees = SourceFiles().Select(p => Parse(p, ReadText(p))).ToList();
            current = CSharpCompilation.Create(Name, trees, References(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Debug, allowUnsafe: true));

            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var result = current.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            if (!result.Success) { LogDiagnostics("initial compile failed", result.Diagnostics); current = null; return; }

            // A build whose files did not all get written does not count. Otherwise the next try would find it done, and the
            // game would load whatever older code lies there.
            try { WriteBuild(pe.ToArray(), pdb.ToArray()); }
            catch { current = null; throw; }
        }

        internal static int BuildPatience = 30;   // seconds, for all files of a build together: Play gives the game 90 to show its window

        void WriteBuild(byte[] peBytes, byte[] pdbBytes)
        {
            var until = DateTime.UtcNow.AddSeconds(BuildPatience);
            if (retryJoin)
            {
                // A file of this name can already be cached by the engine. Leave that file alone.
                // CurrentFor redirects both loads to a fresh build, as it does for a structural edit.
                var n = ++attempt;
                var dir = Path.Combine(BuildsDir, "r" + n);
                Directory.CreateDirectory(dir);
                var dll = Path.Combine(dir, Name + ".dll");
                var pdbPath = Path.Combine(dir, Name + ".pdb");
                FileHolders.WriteWhenFree(dll, peBytes, until);
                FileHolders.WriteWhenFree(pdbPath, pdbBytes, until);
                var context = new AssemblyLoadContext(BuildContext + $"{Name} r{n}", isCollectible: true);
                try
                {
                    CopyAssets(until);
                    (baseline, baselineMvid, knownTypeCount) = BaselineOf(current, peBytes, pdbBytes);
                    endedCallbacks.Clear();
                    emitted = current;
                    loaded = context.LoadFromAssemblyPath(dll);
                    build = n;
                    activeDllPath = dll;
                    activePdbPath = pdbPath;
                    lastMode = "initial";
                    lastReasons = Array.Empty<string>();
                    retryJoin = false;
                }
                catch { context.Unload(); throw; }
                return;
            }
            var outDll = Path.Combine(outDir, Name + ".dll");
            var outPdb = Path.Combine(outDir, Name + ".pdb");
            // The engine of the last Play, or a virus scanner, can still have the old ones open.
            FileHolders.WriteWhenFree(outDll, peBytes, until);
            FileHolders.WriteWhenFree(outPdb, pdbBytes, until);
            CopyAssets(until);
            (baseline, baselineMvid, knownTypeCount) = BaselineOf(current, peBytes, pdbBytes);
            endedCallbacks.Clear();
            emitted = current;
            build = 0;
            activeDllPath = outDll;
            activePdbPath = outPdb;
            lastMode = "initial";
            lastReasons = Array.Empty<string>();
            try { if (Directory.Exists(BuildsDir)) Directory.Delete(BuildsDir, recursive: true); } catch (Exception) { }   // an earlier engine's

            Log($"compiled {Name} generation 0 ({peBytes.Length} bytes, mvid {baselineMvid}) into {outDir}");
        }

        /// <summary>The edit-and-continue baseline of a build: what later in-place edits are a difference from.</summary>
        static (EmitBaseline, Guid, int TypeCount) BaselineOf(CSharpCompilation compilation, byte[] peBytes, byte[] pdbBytes)
        {
            // Where each method's lambdas, closures and variables are, from the build's own debug file.
            var debug = MetadataReaderProvider.FromPortablePdbImage(ImmutableArray.Create(pdbBytes)).GetMetadataReader();
            ImmutableArray<byte> Debug(MethodDefinitionHandle method, Guid kind)
            {
                foreach (var h in debug.GetCustomDebugInformation(method))
                    if (debug.GetCustomDebugInformation(h) is var info && debug.GetGuid(info.Kind) == kind) return debug.GetBlobContent(info.Value);
                return default;
            }
            var peReader = new PEReader(ImmutableArray.Create(peBytes));
            var md = peReader.GetMetadataReader();
            var mvid = md.GetGuid(md.GetModuleDefinition().Mvid);
            int typeCount = md.TypeDefinitions.Count;
            var baseline = EmitBaseline.CreateInitialBaseline(
                compilation,
                ModuleMetadata.CreateFromImage(peBytes),
                h => EditAndContinueMethodDebugInformation.Create(Debug(h, SlotMap), Debug(h, LambdaMap), Debug(h, SuspensionMap)),
                h =>
                {
                    var def = md.GetMethodDefinition(h);
                    return def.RelativeVirtualAddress == 0 ? default : peReader.GetMethodBody(def.RelativeVirtualAddress).LocalSignature;
                },
                hasPortableDebugInformation: true);
            return (baseline, mvid, typeCount);
        }

        // The Portable PDB format's names for these three.
        static readonly Guid SlotMap = new("755F52A8-91C5-45BE-B4B8-209571E552BD"), LambdaMap = new("A643004C-0240-496F-A783-30D64F4979DE"),
            SuspensionMap = new("8B78CD68-2EDE-420B-980B-E15884B8AAA3");

        /// <summary>run/editor/builds/&lt;mod&gt;: each rebuild's DLL, beside the staged copy's root, never inside a mod root.</summary>
        string BuildsDir => Path.Combine(Environment.GetEnvironmentVariable("VSLIVE_RUN_DIR") ?? Path.GetDirectoryName(Path.GetDirectoryName(outDir)), "builds", Name.ToLowerInvariant());

        /// <summary>Starts this mod's watchers and queues edits saved while it was out of the world.</summary>
        void Watch()
        {
            lock (gate)
            {
                if (watcher != null || !Compiled) return;
                CopyAssets(DateTime.UtcNow.AddSeconds(5));
                StartWatcher();
                QueueApplyOnSave();
            }
        }

        void Unwatch()
        {
            lock (gate)
            {
                if (watcher == null) return;
                DisposeWatchers();
                Log($"{Name} is not in this world; its edits wait until it is");
            }
        }

        void DisposeWatchers()
        {
            watcher?.Dispose(); watcher = null;
            directoryWatcher?.Dispose(); directoryWatcher = null;
            debounce.Dispose(); debounce = null;
        }

        void StartWatcher()
        {
            // Windows can report one directory move for a whole tree of code.
            // Watch from the mod root so swapping assets/ cannot strand a listener
            // on the old directory. Both feeds share the same code-first batch.
            Directory.CreateDirectory(Path.Combine(srcDir, "assets"));
            static bool Input(string name)
            {
                if (string.IsNullOrEmpty(name)) return true;
                foreach (var seg in name.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
                    if (seg.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                        seg.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                        seg.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                        seg.Equals(".vs", StringComparison.OrdinalIgnoreCase) ||
                        seg.Equals(".vscode", StringComparison.OrdinalIgnoreCase) ||
                        seg.Equals(".idea", StringComparison.OrdinalIgnoreCase))
                        return false;
                if (name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".user", StringComparison.OrdinalIgnoreCase))
                    return false;
                return name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "worldconfig.json", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("assets" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }

            void Kick(object sender, EventArgs _) => QueueApplyOnSave(sender);
            void FileChanged(object sender, FileSystemEventArgs change)
            {
                if (Input(change.Name) || change is RenamedEventArgs rename && Input(rename.OldName))
                    Kick(sender, change);
            }

            debounce = new Timer(state => { _ = ApplyOnSaveAsync(); }, null, Timeout.Infinite, Timeout.Infinite);
            try
            {
                watcher = new FileSystemWatcher(srcDir)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                };
                watcher.Changed += FileChanged;
                watcher.Created += FileChanged;
                watcher.Deleted += FileChanged;
                watcher.Renamed += FileChanged;
                watcher.Error += Kick;
                // Separate directory notifications from files so unrelated writes
                // and deletes outside assets/ cannot restart the save delay.
                directoryWatcher = new FileSystemWatcher(srcDir)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.DirectoryName,
                };
                directoryWatcher.Created += Kick;
                directoryWatcher.Deleted += Kick;
                directoryWatcher.Renamed += Kick;
                directoryWatcher.Error += Kick;
                directoryWatcher.EnableRaisingEvents = true;
                watcher.EnableRaisingEvents = true;
            }
            catch
            {
                DisposeWatchers();
                throw;
            }
            Log($"watching {srcDir} for code and asset edits");
        }

        void QueueApplyOnSave(object sender = null)
        {
            lock (gate)
            {
                // Ignore late callbacks from a previous world membership.
                if (sender != null && sender != watcher && sender != directoryWatcher) return;
                pendingCache = null;
                Volatile.Write(ref saveDue, Environment.TickCount64 + SaveDelayMs);
                debounce?.Change(SaveDelayMs, Timeout.Infinite);
            }
        }

        /// <summary>
        /// The compiler throws on some edits instead of refusing them: two lambdas of one shape removed in one save.
        /// Not part of ApplyCode, because Harmony cannot patch a method with "catch ... when", and that one is patched.
        /// </summary>
        static EmitDifferenceResult Difference(System.Func<EmitDifferenceResult> emit, out string threw)
        {
            threw = null;
            try { return emit(); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException or NullReferenceException or KeyNotFoundException)
            {
                threw = e.GetType().Name;
                return null;
            }
        }

        string ApplyCode(Dictionary<string, string> sources)
        {
            if (sources.Count == 0 && !rebuildUnfinished)
            {
                lastMode = "up-to-date";
                lastReasons = Array.Empty<string>();
                return "up to date";
            }
            if (!IsBound) throw new InvalidOperationException("The engine has not loaded this mod's assembly.");

            RefreshManifestMeta();
            var next = current.WithReferences(References());
            var trees = current.SyntaxTrees.ToDictionary(t => t.FilePath, StringComparer.OrdinalIgnoreCase);
            foreach (var (path, text) in sources)
            {
                trees.TryGetValue(path, out var oldTree);
                if (text == null) next = next.RemoveSyntaxTrees(oldTree);
                else if (oldTree == null) next = next.AddSyntaxTrees(Parse(path, text));
                else next = next.ReplaceSyntaxTree(oldTree, Parse(path, text));
            }

            var errors = next.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (errors.Count > 0)
            {
                lastMode = "failed";
                lastReasons = new[] { "compilation error" };
                LogDiagnostics("edit does not compile; old code keeps running", errors);
                return "failed";
            }

            var added = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var reasons = Classify(current, next, loaded.IsCollectible);
            var edits = ComputeEdits(emitted, next, added, out var lost, out var ending);
            reasons.AddRange(lost);
            if (sources.Values.Contains(null)) reasons.Add("a source file was deleted");
            if (rebuildUnfinished) reasons.Insert(0, "the last rebuild did not finish");
            if (edits.Count == 0 && reasons.Count == 0)
            {
                lock (gate) { current = next; pendingCache = null; }
                lastMode = "up-to-date";
                lastReasons = Array.Empty<string>();
                Outcome("source saved; no code edits found");
                return "applied";
            }
            if (reasons.Count == 0)
            {
                using var mdDelta = new MemoryStream();
                using var ilDelta = new MemoryStream();
                using var pdbDelta = new MemoryStream();
                var diff = Difference(() => next.EmitDifference(baseline, edits, s => added.Contains(s), mdDelta, ilDelta, pdbDelta), out var threw);
                if (diff == null) reasons.Add($"the compiler could not make the in-place update ({threw})");
                else if (!diff.Success)
                    reasons.Add("the in-place update did not emit: " + diff.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error)?.GetMessage());
                else
                {
                    var mdBytes = mdDelta.ToArray();
                    var deltaCheck = InspectDeltaForUnsafeEdits(mdBytes, knownTypeCount);
                    var ended = EndedCallbacks(loaded.ManifestModule, mdBytes, ilDelta.ToArray(), endedCallbacks);
                    if (ended.GroupBy(e => e.Method).FirstOrDefault(g => g.Count() > ending.GetValueOrDefault(g.Key)) is { } unforeseen)
                    {
                        reasons.Add($"a callback made in {unforeseen.Key} would stop working, and the game may still call it");
                    }
                    else if (deltaCheck.Unsafe && loaded.IsCollectible)
                    {
                        reasons.Add($"it adds a lambda or a static field to a class of a rebuilt mod, which .NET 10 cannot take in place ({deltaCheck.Detail})");
                    }
                    else
                    {
                        try { System.Reflection.Metadata.MetadataUpdater.ApplyUpdate(loaded, mdBytes, ilDelta.ToArray(), pdbDelta.ToArray()); }
                        catch (Exception e)
                        {
                            var dbgPrefix = System.Diagnostics.Debugger.IsAttached
                                ? "debugger attached; runtime refused the in-place update: "
                                : "the runtime refused the in-place update: ";
                            reasons.Add(dbgPrefix + e.Message);
                        }
                        if (reasons.Count == 0)
                        {
                            lastMode = "in-place";
                            lastReasons = Array.Empty<string>();
                            foreach (var e in ended) endedCallbacks.Add(e.Row);
                            Applied(next, diff.Baseline, edits, deltaCheck.NextKnownTypeCount);
                            _ = LeftOutCreatures.TryAgain();
                            return "applied";
                        }
                    }
                }
            }
            return Rebuild(next, reasons) ? "rebuilt" : "failed";
        }

        // in an unloadable (collectible) load context, which every rebuild is in, .NET 10.0.16
        // MetadataUpdater.ApplyUpdate silently succeeds when a delta adds a non-literal static field to an existing
        // TypeDef (Roslyn's <>c cached lambda fields included), then crashes with AccessViolationException on first
        // use. The first build is in the game's own context, where the same delta is fine.
        internal static unsafe (bool Unsafe, int NextKnownTypeCount, string Detail) InspectDeltaForUnsafeEdits(byte[] mdBytes, int knownTypeCount)
        {
            if (mdBytes == null || mdBytes.Length == 0) return (false, knownTypeCount, null);
            fixed (byte* ptr = mdBytes)
            {
                var mr = new MetadataReader(ptr, mdBytes.Length);
                var encLog = mr.GetEditAndContinueLogEntries().ToList();
                var encMap = mr.GetEditAndContinueMapEntries().ToList();

                int maxTypeRow = knownTypeCount;
                var deltaFieldAttrs = new Dictionary<int, FieldAttributes>();
                int fi = 0;
                foreach (var fh in mr.FieldDefinitions)
                    deltaFieldAttrs[++fi] = mr.GetFieldDefinition(fh).Attributes;

                var mappedFieldAttrs = new Dictionary<int, FieldAttributes>();
                int fDeltaIdx = 0;
                foreach (var mh in encMap)
                {
                    if (mh.Kind == HandleKind.TypeDefinition)
                    {
                        int r = MetadataTokens.GetRowNumber(mh);
                        if (r > maxTypeRow) maxTypeRow = r;
                    }
                    else if (mh.Kind == HandleKind.FieldDefinition)
                    {
                        fDeltaIdx++;
                        if (deltaFieldAttrs.TryGetValue(fDeltaIdx, out var attrs))
                            mappedFieldAttrs[MetadataTokens.GetRowNumber(mh)] = attrs;
                    }
                }

                var hits = new List<string>();
                for (int i = 0; i < encLog.Count; i++)
                {
                    var entry = encLog[i];
                    if (entry.Operation != EditAndContinueOperation.AddField || entry.Handle.Kind != HandleKind.TypeDefinition)
                        continue;
                    int tRow = MetadataTokens.GetRowNumber(entry.Handle);
                    if (tRow > knownTypeCount) continue;
                    bool isUnsafe = true;
                    int fRow = -1;
                    if (i + 1 < encLog.Count &&
                        encLog[i + 1].Operation == EditAndContinueOperation.Default &&
                        encLog[i + 1].Handle.Kind == HandleKind.FieldDefinition)
                    {
                        fRow = MetadataTokens.GetRowNumber(encLog[i + 1].Handle);
                        if (mappedFieldAttrs.TryGetValue(fRow, out var fa))
                            isUnsafe = (fa & FieldAttributes.Static) != 0 && (fa & FieldAttributes.Literal) == 0;
                    }
                    if (isUnsafe) hits.Add($"TypeDef#{tRow}+Field#{fRow}");
                }
                return (hits.Count > 0, maxTypeRow, hits.Count > 0 ? string.Join(", ", hits) : null);
            }
        }

        /// <summary>
        /// The callbacks this update ends, as the compiler itself decided: it gives each a body that only throws
        /// HotReloadException. <see cref="EditMap"/> foresees them from the source. One it did not foresee is a rebuild,
        /// not a timer of the game that throws later.
        /// </summary>
        static List<(string Method, int Row)> EndedCallbacks(Module running, byte[] metadata, byte[] il, HashSet<int> known)
        {
            using var provider = MetadataReaderProvider.FromMetadataImage(System.Collections.Immutable.ImmutableArray.Create(metadata));
            var mr = provider.GetMetadataReader();
            var rows = mr.GetEditAndContinueMapEntries().Where(h => h.Kind == HandleKind.MethodDefinition).Select(h => MetadataTokens.GetRowNumber(h)).ToList();
            var ended = new List<(string, int)>();
            int i = 0;
            foreach (var handle in mr.MethodDefinitions)
            {
                var method = mr.GetMethodDefinition(handle);
                int row = rows[i++];
                if (known.Contains(row) || method.RelativeVirtualAddress <= 0) continue;
                string name;
                try { name = running.ResolveMethod(MetadataTokens.GetToken(MetadataTokens.MethodDefinitionHandle(row))).Name; }
                catch (ArgumentException) { continue; }   // one this update adds
                // "<Tick>b__3_0" is a lambda of Tick, "<Tick>g__Next|3_1" a local function.
                var made = System.Text.RegularExpressions.Regex.Match(name, @"^<(.+)>[bg]__");
                if (!made.Success) continue;
                // ldstr message, ldc code, newobj HotReloadException, throw
                int at = method.RelativeVirtualAddress;
                bool tiny = (il[at] & 3) == 2;
                int size = tiny ? il[at] >> 2 : BitConverter.ToInt32(il, at + 4);
                var body = il.AsSpan(at + (tiny ? 1 : 12), size);
                if (size is >= 12 and <= 16 && body[0] == 0x72 && body[^1] == 0x7A && body[^6] == 0x73) ended.Add((made.Groups[1].Value, row));
            }
            return ended;
        }

        void Applied(CSharpCompilation next, EmitBaseline nextBaseline, List<SemanticEdit> edits, int nextKnownTypeCount)
        {
            generation++;
            baseline = nextBaseline;
            emitted = next;
            knownTypeCount = nextKnownTypeCount;
            lock (gate) { current = next; pendingCache = null; }
            var summary = string.Join("; ", edits.Where(e => e.OldSymbol == null || !SameCode(e.OldSymbol, e.NewSymbol)).Select(e => $"{e.Kind} {(e.NewSymbol ?? e.OldSymbol).ToDisplayString()}"));
            Log($"APPLIED generation {generation} live in {Name}: " + summary);
            Outcome($"applied generation {generation}: {summary}");
        }

        volatile bool rebuildUnfinished;

        /// <summary>
        /// Builds the whole mod again, loads the build beside the running one, and moves the mod onto it.
        /// Before the move nothing in the game changes: a build that does not compile or load is reported and the old
        /// code keeps running.
        /// </summary>
        bool Rebuild(CSharpCompilation next, List<string> reasons)
        {
            var why = string.Join("; ", reasons);
            Log($"rebuilding {Name}: {why}");
            if (!GameAccess.InWorld) { Outcome("not rebuilt: no world is open", new[] { why }); return false; }
            var old = loaded;
            var refusal = ModSwap.Refusal(old, srcDir).GetAwaiter().GetResult();
            if (refusal != null)
            {
                var fullRefusal = System.Diagnostics.Debugger.IsAttached
                    ? $"{refusal} (a .NET debugger is attached)"
                    : refusal;
                lastMode = "failed";
                lastReasons = new[] { fullRefusal };
                Outcome("not rebuilt; old code keeps running", new[] { fullRefusal });
                Failures.Add($"UPDATE FAILED in {Name} (old code keeps running)", $"this change needs a rebuild ({why}), and the rebuild is refused: {fullRefusal}", null, null);
                return false;
            }

            int n = ++attempt;
            var dir = Path.Combine(BuildsDir, "r" + n);
            Directory.CreateDirectory(dir);
            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var result = next.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            if (!result.Success)
            {
                lastMode = "failed";
                lastReasons = new[] { "rebuild did not compile" };
                LogDiagnostics("rebuild did not compile; old code keeps running", result.Diagnostics);
                return false;
            }
            var peBytes = pe.ToArray();
            var pdbBytes = pdb.ToArray();
            var dll = Path.Combine(dir, Name + ".dll");
            var pdbPath = Path.Combine(dir, Name + ".pdb");
            var until = DateTime.UtcNow.AddSeconds(10);
            FileHolders.WriteWhenFree(dll, peBytes, until);
            FileHolders.WriteWhenFree(pdbPath, pdbBytes, until);
            // Its own load context: the game's assemblies come from the default one, this build's name is its own.
            var (nextBaseline, nextMvid, nextTypeCount) = BaselineOf(next, peBytes, pdbBytes);
            var context = new AssemblyLoadContext(BuildContext + $"{Name} r{n}", isCollectible: true);
            Assembly asm;
            try { asm = context.LoadFromAssemblyPath(dll); }
            catch { context.Unload(); throw; }
            pendingMvid = nextMvid;
            pending = asm;
            List<string> moved;
            try { moved = ModSwap.Swap(this, old).GetAwaiter().GetResult(); }
            catch (Exception e)
            {
                // Keep the successful compilation and its assembly available until both sides agree.
                pending = old;
                pendingMvid = old.ManifestModule.ModuleVersionId;
                try
                {
                    ModSwap.Swap(this, asm, restoring: old).GetAwaiter().GetResult();
                    loaded = old;
                    Retire(asm);
                    lastMode = "failed";
                    lastReasons = new[] { e.Message };
                    Failures.Add($"UPDATE FAILED in {Name}: restored {BuildOf(old)}", e);
                    Outcome($"rebuild failed, restored {BuildOf(old)}", new[] { e.Message });
                }
                catch (Exception recovery)
                {
                    lock (gate) { rebuildUnfinished = true; pendingCache = null; }
                    lastMode = "failed";
                    lastReasons = new[] { e.Message, recovery.Message };
                    Failures.Add($"UPDATE FAILED in {Name}: recovery incomplete", new AggregateException(e, recovery));
                    Outcome("rebuild and recovery failed", new[] { e.Message, recovery.Message });
                }
                return false;
            }
            finally { pending = null; }

            loaded = asm;
            build = n;
            activeDllPath = dll;
            activePdbPath = pdbPath;
            lastMode = "rebuild-fallback";
            lastReasons = reasons.ToArray();
            Retire(old);
            lock (gate) { rebuildUnfinished = false; current = next; pendingCache = null; }
            (baseline, baselineMvid, knownTypeCount) = (nextBaseline, nextMvid, nextTypeCount);
            endedCallbacks.Clear();
            emitted = next;
            generation++;
            Log($"REBUILT generation {generation} live in {Name} (build r{n}): {why}; " + string.Join("; ", moved));
            Outcome($"rebuilt generation {generation} (build r{n}): {why}");
            return true;
        }

        // ------------------------------------------------------------------ what a save needs

        // Methods the engine calls once, when a system starts or a type or object is made: an edit to them applies in
        // place but changes nothing in the world, so it is rebuilt.
        static readonly HashSet<string> SystemStartup = new() { "StartPre", "Start", "StartServerSide", "StartClientSide", "AssetsLoaded", "AssetsFinalize", "ShouldLoad", "ExecuteOrder" };
        static readonly HashSet<string> ObjectStartup = new() { "OnLoaded", "Initialize", "CreateBehaviors", "AfterInitialized", "SetDefaultValues", "AfterInitialize" };
        static readonly string[] MadeOnce = { "Vintagestory.API.Common.CollectibleObject", "Vintagestory.API.Common.BlockEntity", "Vintagestory.API.Common.Entities.Entity",
                                              "Vintagestory.API.Common.Entities.EntityBehavior", "Vintagestory.API.Common.BlockBehavior", "Vintagestory.API.Common.CollectibleBehavior",
                                              "Vintagestory.API.Common.BlockEntityBehavior", "Vintagestory.API.Common.AiTaskBase", "Vintagestory.API.Common.IAiTask" };

        static readonly HashSet<string> HarmonyMethodNames = new() { "Prefix", "Postfix", "Transpiler", "Finalizer", "Prepare", "Cleanup", "TargetMethod", "TargetMethods" };
        static readonly HashSet<string> HarmonyRunOnceAttrs = new()
        {
            "HarmonyLib.HarmonyTranspiler", "HarmonyLib.HarmonyPrepare", "HarmonyLib.HarmonyCleanup",
            "HarmonyLib.HarmonyTargetMethod", "HarmonyLib.HarmonyTargetMethods", "HarmonyLib.HarmonyReversePatch"
        };
        static readonly HashSet<string> HarmonyRunOnceNames = new() { "Transpiler", "Prepare", "Cleanup", "TargetMethod", "TargetMethods" };

        sealed record ManualHarmony(HashSet<IMethodSymbol> All, HashSet<IMethodSymbol> RunOnce);

        static bool HasHarmonyAttr(ISymbol s) =>
            s.GetAttributes().Any(a => a.AttributeClass?.ContainingNamespace?.ToDisplayString() == "HarmonyLib");

        static bool HasMethodHarmonyAttr(ISymbol m) =>
            HasHarmonyAttr(m) || (m is IMethodSymbol ms && ms.Parameters.Any(HasHarmonyAttr));

        static bool IsHarmonyPatchType(INamedTypeSymbol t) =>
            HasHarmonyAttr(t) || t.GetMembers().Any(m => !m.IsImplicitlyDeclared && HasMethodHarmonyAttr(m));

        static bool IsHarmonyPatchMethod(INamedTypeSymbol t, ISymbol m, ManualHarmony manual) =>
            m is IMethodSymbol ms && (HasMethodHarmonyAttr(ms) || (IsHarmonyPatchType(t) && HarmonyMethodNames.Contains(ms.Name)) || manual.All.Contains(ms));

        static bool IsHarmonyRunOnceMethod(INamedTypeSymbol t, IMethodSymbol m, ManualHarmony manual) =>
            m.GetAttributes().Any(a => HarmonyRunOnceAttrs.Contains(a.AttributeClass?.ToDisplayString()))
            || (IsHarmonyPatchType(t) && HarmonyRunOnceNames.Contains(m.Name))
            || manual.RunOnce.Contains(m);

        static bool HarmonyParamsChanged(IMethodSymbol om, IMethodSymbol nm) =>
            om.Parameters.Length != nm.Parameters.Length
            || om.Parameters.Zip(nm.Parameters).Any(p =>
                !string.Equals(p.First.Name, p.Second.Name, StringComparison.Ordinal)
                || HarmonyAttrKey(p.First) != HarmonyAttrKey(p.Second));

        static bool IsTranspilerReturnType(ITypeSymbol ret) =>
            ret is INamedTypeSymbol { ConstructedFrom.SpecialType: SpecialType.System_Collections_Generic_IEnumerable_T, TypeArguments.Length: 1 } nr
            && nr.TypeArguments[0].ToDisplayString() == "HarmonyLib.CodeInstruction";

        static ManualHarmony ScanManualHarmony(CSharpCompilation c)
        {
            var all = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var runOnce = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var locals = new Dictionary<ILocalSymbol, List<IMethodSymbol>>(SymbolEqualityComparer.Default);

            void Record(IMethodSymbol m, bool isRunOnce)
            {
                if (m == null || !SymbolEqualityComparer.Default.Equals(m.ContainingAssembly, c.Assembly)) return;
                all.Add(m);
                if (isRunOnce || IsTranspilerReturnType(m.ReturnType)) runOnce.Add(m);
            }

            static void AddTypeNameTargets(ImmutableArray<IArgumentOperation> args, List<IMethodSymbol> found, IOperation instance = null)
            {
                INamedTypeSymbol targetType = instance?.DescendantsAndSelf().OfType<ITypeOfOperation>().FirstOrDefault()?.TypeOperand as INamedTypeSymbol;
                string methodName = null;
                foreach (var arg in args)
                {
                    targetType ??= arg.Value.DescendantsAndSelf().OfType<ITypeOfOperation>().FirstOrDefault()?.TypeOperand as INamedTypeSymbol;
                    if (methodName == null)
                    {
                        var cv = arg.Value.DescendantsAndSelf().Select(o => o.ConstantValue).FirstOrDefault(x => x.HasValue && x.Value is string);
                        if (cv.HasValue) methodName = cv.Value as string;
                    }
                }
                if (targetType != null && !string.IsNullOrEmpty(methodName))
                    found.AddRange(targetType.GetMembers(methodName).OfType<IMethodSymbol>());
            }

            List<IMethodSymbol> ExtractTargets(IOperation root)
            {
                var found = new List<IMethodSymbol>();
                if (root == null) return found;
                foreach (var op in root.DescendantsAndSelf())
                {
                    if (op is ILocalReferenceOperation lr && locals.TryGetValue(lr.Local, out var mapped))
                        found.AddRange(mapped);
                    else if (op is IMethodReferenceOperation mr) found.Add(mr.Method);
                    else if (op is IObjectCreationOperation oc && oc.Type?.ToDisplayString() == "HarmonyLib.HarmonyMethod")
                        AddTypeNameTargets(oc.Arguments, found);
                    else if (op is IInvocationOperation iv && iv.TargetMethod.ContainingType?.ToDisplayString() is "System.Type" or "HarmonyLib.AccessTools"
                             && iv.TargetMethod.Name is "GetMethod" or "Method" or "DeclaredMethod")
                        AddTypeNameTargets(iv.Arguments, found, iv.Instance);
                }
                return found;
            }

            void CacheLocal(IOperation op, List<IMethodSymbol> targets)
            {
                var clean = targets.Distinct(SymbolEqualityComparer.Default).Cast<IMethodSymbol>().ToList();
                if (clean.Count == 0) return;
                if (op.Parent is IVariableInitializerOperation { Parent: IVariableDeclaratorOperation vd })
                    locals[vd.Symbol] = clean;
                else if (op.Parent is IAssignmentOperation { Target: ILocalReferenceOperation al })
                    locals[al.Local] = clean;
            }

            foreach (var tree in c.SyntaxTrees)
            {
                SemanticModel sm = null;
                foreach (var node in tree.GetRoot().DescendantNodes())
                {
                    if (node is BaseObjectCreationExpressionSyntax oc)
                    {
                        sm ??= c.GetSemanticModel(tree);
                        if (sm.GetTypeInfo(oc).Type?.ToDisplayString() != "HarmonyLib.HarmonyMethod") continue;
                        if (sm.GetOperation(oc) is not IObjectCreationOperation op) continue;
                        var targets = ExtractTargets(op);
                        foreach (var t in targets) Record(t, false);
                        CacheLocal(op, targets);
                    }
                    else if (node is InvocationExpressionSyntax inv)
                    {
                        sm ??= c.GetSemanticModel(tree);
                        if (sm.GetSymbolInfo(inv).Symbol is not IMethodSymbol im) continue;
                        var owner = im.ContainingType?.ToDisplayString();
                        if (owner is "System.Type" or "HarmonyLib.AccessTools" && im.Name is "GetMethod" or "Method" or "DeclaredMethod")
                        {
                            if (sm.GetOperation(inv) is IInvocationOperation mio)
                            {
                                var reflected = new List<IMethodSymbol>();
                                AddTypeNameTargets(mio.Arguments, reflected, mio.Instance);
                                CacheLocal(mio, reflected);
                            }
                            continue;
                        }
                        if (owner is not ("HarmonyLib.Harmony" or "HarmonyLib.PatchProcessor")) continue;
                        if (sm.GetOperation(inv) is not IInvocationOperation iop) continue;
                        foreach (var arg in iop.Arguments)
                        {
                            var pName = arg.Parameter?.Name;
                            if (pName == "original") continue;
                            bool isPatchArg = owner == "HarmonyLib.Harmony"
                                ? (im.Name == "Patch" && pName is "prefix" or "postfix" or "transpiler" or "finalizer" or "ilmanipulator")
                                  || (im.Name == "ReversePatch" && pName is "standin" or "transpiler")
                                : im.Name is "AddPrefix" or "AddPostfix" or "AddTranspiler" or "AddFinalizer" or "AddILManipulator";
                            if (!isPatchArg) continue;
                            bool isRunOnce = im.Name is "ReversePatch" or "AddTranspiler" or "AddILManipulator"
                                || pName is "transpiler" or "ilmanipulator" or "standin";
                            foreach (var t in ExtractTargets(arg.Value)) Record(t, isRunOnce);
                        }
                    }
                }
            }
            return new ManualHarmony(all, runOnce);
        }

        static string FormatTypedConstant(TypedConstant c) =>
            c.IsNull ? "null"
            : c.Kind == TypedConstantKind.Array ? "[" + string.Join(",", c.Values.Select(FormatTypedConstant)) + "]"
            : c.Kind == TypedConstantKind.Type && c.Value is ITypeSymbol ts ? "typeof(" + ts.ToDisplayString() + ")"
            : c.Kind == TypedConstantKind.Enum ? $"{c.Type?.ToDisplayString()}:{c.Value}"
            : (c.Value?.ToString() ?? "null");

        static string AttrKey(ISymbol s, Func<AttributeData, bool> predicate) => string.Join(";",
            s.GetAttributes()
                .Where(predicate)
                .Select(a => $"{a.AttributeClass.ToDisplayString()}({string.Join(",", a.ConstructorArguments.Select(FormatTypedConstant))}|{string.Join(",", a.NamedArguments.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + FormatTypedConstant(kv.Value)))})")
                .OrderBy(x => x, StringComparer.Ordinal));

        static string HarmonyAttrKey(ISymbol s) =>
            AttrKey(s, a => a.AttributeClass?.ContainingNamespace?.ToDisplayString() == "HarmonyLib");

        static string SerializationAttrKey(ISymbol s) =>
            AttrKey(s, a => a.AttributeClass?.ToDisplayString() is
                "ProtoBuf.ProtoContractAttribute" or "ProtoBuf.ProtoMemberAttribute" or "Newtonsoft.Json.JsonPropertyAttribute");

        static string EnumMembersKey(INamedTypeSymbol t) => string.Join(",",
            t.GetMembers().OfType<IFieldSymbol>()
                .Where(f => f.HasConstantValue)
                .Select(f => $"{f.Name}={f.ConstantValue}"));

        static string StructLayoutKey(INamedTypeSymbol t) =>
            $"{t.IsReadOnly}|{t.IsRefLikeType}|{t.IsRecord}|{AttrKey(t, a => a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.StructLayoutAttribute")}|" +
            string.Join(";", t.GetMembers().OfType<IFieldSymbol>()
                .Where(f => !f.IsStatic && !f.IsConst)
                .Select(f => $"{f.Name}:{Show(f.Type)}:{f.IsReadOnly}:{AttrKey(f, a => a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.FieldOffsetAttribute")}"));

        /// <summary>Why a save cannot be applied in place, or nothing: the reasons the log and the outcome give.</summary>
        static List<string> Classify(CSharpCompilation oldC, CSharpCompilation newC, bool collectible)
        {
            var reasons = new List<string>();
            var oldManual = ScanManualHarmony(oldC);
            var newManual = ScanManualHarmony(newC);
            var oldTypes = SourceTypes(oldC).ToDictionary(MetadataName);
            foreach (var nt in SourceTypes(newC))
            {
                if (!oldTypes.TryGetValue(MetadataName(nt), out var ot))
                {
                    if (Derives(nt, "Vintagestory.API.Common.ModSystem")) reasons.Add($"new mod system {nt.Name}");
                    if (IsHarmonyPatchType(nt) || nt.GetMembers().OfType<IMethodSymbol>().Any(newManual.All.Contains))
                        reasons.Add($"new Harmony patch type {nt.Name}");
                    continue;
                }
                if (ot.TypeKind != nt.TypeKind) reasons.Add($"{nt.Name} changed from {ot.TypeKind} to {nt.TypeKind}".ToLowerInvariant());
                if (Show(ot.BaseType) != Show(nt.BaseType)) reasons.Add($"{nt.Name}'s base type changed ({Show(ot.BaseType)} → {Show(nt.BaseType)})");
                if (!ot.Interfaces.Select(Show).OrderBy(x => x).SequenceEqual(nt.Interfaces.Select(Show).OrderBy(x => x))) reasons.Add($"{nt.Name}'s interfaces changed");
                if (ot.Arity != nt.Arity || ot.IsAbstract != nt.IsAbstract || ot.IsSealed != nt.IsSealed || ot.IsStatic != nt.IsStatic)
                    reasons.Add($"{nt.Name} changed whether it is abstract, sealed, static or generic");
                if (ot.IsRecord != nt.IsRecord)
                    reasons.Add($"{nt.Name} changed record kind");
                if (ot.TypeKind == TypeKind.Struct && nt.TypeKind == TypeKind.Struct && StructLayoutKey(ot) != StructLayoutKey(nt))
                    reasons.Add($"struct {nt.Name} layout changed");
                var oldStaticFields = ot.GetMembers().OfType<IFieldSymbol>()
                    .Where(f => f.IsStatic && !f.IsConst)
                    .Select(f => f.Name)
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var nf in nt.GetMembers().OfType<IFieldSymbol>().Where(f => f.IsStatic && !f.IsConst))
                    if (collectible && !oldStaticFields.Contains(nf.Name))
                        reasons.Add($"{nt.Name} gained the static field {(nf.AssociatedSymbol ?? nf).Name}, which .NET 10 cannot add in place to a rebuilt mod");
                if (ot.TypeKind == TypeKind.Enum && nt.TypeKind == TypeKind.Enum && EnumMembersKey(ot) != EnumMembersKey(nt))
                    reasons.Add($"enum {nt.Name} members changed");
                if (HarmonyAttrKey(ot) != HarmonyAttrKey(nt))
                    reasons.Add($"{nt.Name}'s Harmony attributes changed");
                if (SerializationAttrKey(ot) != SerializationAttrKey(nt))
                    reasons.Add($"{nt.Name} serialization attributes changed");

                foreach (var parameter in KeptParameters(newC, nt).Except(KeptParameters(oldC, ot)))
                    reasons.Add($"{nt.Name} now keeps its constructor's {parameter} (the objects in the world are made already, and do not have it)");

                foreach (var om in ot.GetMembers())
                {
                    if (om.IsImplicitlyDeclared || om is INamedTypeSymbol || om is IMethodSymbol { AssociatedSymbol: not null }) continue;
                    var id = om.GetDocumentationCommentId();
                    var nm = nt.GetMembers(om.Name).FirstOrDefault(m => m.GetDocumentationCommentId() == id);
                    if (nm == null)
                    {
                        if (om.IsOverride || om.IsVirtual || om.IsAbstract || Implements(om))
                            reasons.Add($"{nt.Name}.{om.Name} was removed, and it overrides or implements one (the old one would keep running)");
                        else if (IsHarmonyPatchMethod(ot, om, oldManual))
                            reasons.Add($"Harmony patch method {nt.Name}.{om.Name} was removed (the old patch would keep running)");
                        continue;
                    }
                    if (HarmonyAttrKey(om) != HarmonyAttrKey(nm))
                        reasons.Add($"{nt.Name}.{nm.Name}'s Harmony attributes changed");
                    if (SerializationAttrKey(om) != SerializationAttrKey(nm))
                        reasons.Add($"{nt.Name}.{nm.Name} serialization attributes changed");
                    switch (om)
                    {
                        case IFieldSymbol of when nm is IFieldSymbol nf:
                            if (Show(of.Type) != Show(nf.Type) || of.IsStatic != nf.IsStatic || of.IsConst != nf.IsConst)
                                reasons.Add($"field {nt.Name}.{of.Name} changed its type or kind");
                            else if (of.IsConst && !Equals(of.ConstantValue, nf.ConstantValue))
                                reasons.Add($"constant {nt.Name}.{of.Name} changed (code that uses it holds the old value)");
                            else if (!SameCode(of, nf) && (HasInitializer(of) || HasInitializer(nf)))
                                reasons.Add($"the initial value of {nt.Name}.{of.Name} changed (the objects in the world are made already)");
                            break;
                        case IPropertySymbol op when nm is IPropertySymbol np:
                            if (Show(op.Type) != Show(np.Type) || op.IsStatic != np.IsStatic || op.IsVirtual != np.IsVirtual || op.IsOverride != np.IsOverride || op.IsAbstract != np.IsAbstract)
                                reasons.Add($"property {nt.Name}.{op.Name} changed its type or kind");
                            else if (InitialValue(op) != InitialValue(np))
                                reasons.Add($"the initial value of {nt.Name}.{op.Name} changed (the objects in the world are made already)");
                            break;
                        case IMethodSymbol omm when nm is IMethodSymbol nmm:
                            if (Show(omm.ReturnType) != Show(nmm.ReturnType) || omm.IsStatic != nmm.IsStatic || omm.IsVirtual != nmm.IsVirtual
                                || omm.IsOverride != nmm.IsOverride || omm.IsAbstract != nmm.IsAbstract || omm.Arity != nmm.Arity)
                                reasons.Add($"{nt.Name}.{omm.Name}'s signature changed");
                            else if ((IsHarmonyPatchMethod(ot, omm, oldManual) || IsHarmonyPatchMethod(nt, nmm, newManual)) && HarmonyParamsChanged(omm, nmm))
                                reasons.Add($"{nt.Name}.{nmm.Name}'s Harmony parameter bindings changed");
                            else if (!SameCode(omm, nmm) && RunsOnce(nt, nmm))
                                reasons.Add($"{nt.Name}.{(nmm.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor ? "its constructor" : nmm.Name)} changed, and it has already run");
                            else if (!SameCode(omm, nmm) && IsHarmonyRunOnceMethod(nt, nmm, newManual))
                                reasons.Add($"{nt.Name}.{nmm.Name} changed, and Harmony runs it when patching");
                            break;
                    }
                }
                foreach (var nm in nt.GetMembers())
                {
                    if (nm.IsImplicitlyDeclared || nm is INamedTypeSymbol || nm is IMethodSymbol { AssociatedSymbol: not null }) continue;
                    var id = nm.GetDocumentationCommentId();
                    if (ot.GetMembers(nm.Name).Any(m => m.GetDocumentationCommentId() == id)) continue;
                    if (nm.IsOverride || nm.IsVirtual || nm.IsAbstract) reasons.Add($"{nt.Name} gained {(nm.IsOverride ? "an override" : "a virtual member")} {nm.Name}");
                    else if (nm is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator or MethodKind.Conversion } or IPropertySymbol { IsIndexer: true }
                        || nm is IMethodSymbol { Name: "Add" or "GetEnumerator" or "Deconstruct" or "GetAwaiter" or "Dispose" } && !ot.GetMembers(nm.Name).IsEmpty)
                        reasons.Add($"{nt.Name} gained {nm.Name}, which code can use without naming it");
                    else if (nm is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor }) reasons.Add($"{nt.Name} gained a constructor (the objects in the world are made already)");
                    else if (nm is IFieldSymbol { IsStatic: false } && nt.IsValueType) reasons.Add($"struct {nt.Name} gained a field");
                    else if (nm is IFieldSymbol { IsConst: false } nf && HasInitializer(nf) || InitialValue(nm) != null)
                        reasons.Add($"{nt.Name} gained {nm.Name} with an initial value (the objects in the world are made already, and would not have it)");
                    if (IsHarmonyPatchMethod(nt, nm, newManual)) reasons.Add($"{nt.Name} gained Harmony patch method {nm.Name}");
                }
            }
            var newNames = SourceTypes(newC).Select(MetadataName).ToHashSet();
            foreach (var (name, ot) in oldTypes)
                if (!newNames.Contains(name) && Derives(ot, "Vintagestory.API.Common.ModSystem")) reasons.Add($"mod system {ot.Name} was removed (it would keep running)");
                else if (!newNames.Contains(name) && Derives(ot, "Vintagestory.API.Common.Entities.EntityBehavior")) reasons.Add($"entity behavior {ot.Name} was removed (it would keep running)");
                else if (!newNames.Contains(name) && (IsHarmonyPatchType(ot) || ot.GetMembers().OfType<IMethodSymbol>().Any(oldManual.All.Contains)))
                    reasons.Add($"Harmony patch type {ot.Name} was removed (its patches would keep running)");
            return reasons.Distinct().ToList();
        }

        static string Show(ITypeSymbol t) => t?.ToDisplayString() ?? "none";

        static bool Derives(INamedTypeSymbol t, string baseName)
        {
            for (var b = t.BaseType; b != null; b = b.BaseType)
                if (b.ToDisplayString() == baseName) return true;
            foreach (var i in t.AllInterfaces)
                if (i.ToDisplayString() == baseName) return true;
            return false;
        }

        static bool RunsOnce(INamedTypeSymbol type, IMethodSymbol m) =>
            m.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor
            || SystemStartup.Contains(m.Name) && Derives(type, "Vintagestory.API.Common.ModSystem")
            || ObjectStartup.Contains(m.Name) && MadeOnce.Any(b => Derives(type, b));

        static bool Implements(ISymbol member) =>
            member.ContainingType.AllInterfaces.SelectMany(i => i.GetMembers())
                  .Any(im => SymbolEqualityComparer.Default.Equals(member.ContainingType.FindImplementationForInterfaceMember(im), member));

        static bool HasInitializer(IFieldSymbol f) =>
            f.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax { Initializer: not null });

        /// <summary>What an auto-property starts as, or null.</summary>
        static string InitialValue(ISymbol s) => s.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<PropertyDeclarationSyntax>()
            .Select(p => p.Initializer?.Value.NormalizeWhitespace().ToString()).FirstOrDefault(v => v != null);

        /// <summary>
        /// Method-level diff: changed bodies become Update edits, new types and members become Inserts. A method whose
        /// lines only moved is updated too when the compiler finds its lambdas by their place, but only along with a real
        /// edit. <paramref name="lost"/>: callbacks the game may still hold that the new code cannot serve.
        /// </summary>
        /// <param name="ending">How many callbacks of each method end with this edit, by the name the compiler gives the method.</param>
        static List<SemanticEdit> ComputeEdits(CSharpCompilation oldC, CSharpCompilation newC, HashSet<ISymbol> added, out List<string> lost, out Dictionary<string, int> ending)
        {
            var edits = new List<SemanticEdit>();
            var moved = new List<SemanticEdit>();
            var broken = new List<string>();
            var ends = ending = new Dictionary<string, int>();
            var rebound = Rebinding(oldC, newC);
            void Update(ISymbol oldMember, ISymbol newMember, params (IMethodSymbol Old, IMethodSymbol New)[] methods)
            {
                var a = BodySyntax(oldMember);
                var b = BodySyntax(newMember);
                bool changed = !SameCode(newMember, oldMember), other = !changed && a != null && b != null && rebound(a, b);
                if (newMember is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor })
                {
                    // It has run already, so a change is a rebuild, and Classify says so. Updating one only because its
                    // lines moved would end the callbacks in the initial values of fields, which the compiler puts into it.
                    if (other) broken.Add($"{newMember.ContainingType.Name}'s constructor now calls something else, and it has already run");
                    if (changed) edits.Add(new SemanticEdit(SemanticEditKind.Update, oldMember, newMember));
                    return;
                }
                if (other && RunsOnce(newMember.ContainingType, newMember as IMethodSymbol ?? ((IPropertySymbol)newMember).GetMethod ?? ((IPropertySymbol)newMember).SetMethod))
                    broken.Add($"{newMember.ContainingType.Name}.{newMember.Name} now calls something else, and it has already run");
                changed |= other;
                bool needs = a != null && b != null && (EditMap.Needs(a) || EditMap.Needs(b));
                if (!changed && !(needs && EditMap.Moved(a, b))) return;
                var (map, gone, count) = needs ? EditMap.Of(oldC, newC, a, b) : (null, Array.Empty<string>(), 0);
                broken.AddRange(gone.Select(g => $"{newMember.ContainingType.Name}.{newMember.Name}: {g}, and the game may still call it"));
                foreach (var (o, n) in methods)
                {
                    if (o == null || n == null) continue;
                    (changed ? edits : moved).Add(new SemanticEdit(SemanticEditKind.Update, o, n, map));
                    ends[n.MetadataName] = ends.GetValueOrDefault(n.MetadataName) + count;
                }
            }
            foreach (var newType in SourceTypes(newC))
            {
                var oldType = oldC.GetTypeByMetadataName(MetadataName(newType));
                if (oldType == null)
                {
                    edits.Add(new SemanticEdit(SemanticEditKind.Insert, null, newType));
                    added.Add(newType);
                    continue;
                }
                foreach (var newMember in newType.GetMembers())
                {
                    if (newMember.IsImplicitlyDeclared || newMember is INamedTypeSymbol) continue;
                    if (newMember is IMethodSymbol { AssociatedSymbol: not null }) continue; // accessors follow their property or event
                    var id = newMember.GetDocumentationCommentId();
                    var oldMember = oldType.GetMembers(newMember.Name).FirstOrDefault(m => m.GetDocumentationCommentId() == id);
                    if (oldMember == null)
                    {
                        edits.Add(new SemanticEdit(SemanticEditKind.Insert, null, newMember));
                        added.Add(newMember);
                    }
                    else if (newMember is IMethodSymbol method)
                        Update(oldMember, newMember, ((IMethodSymbol)oldMember, method));
                    else if (newMember is IPropertySymbol prop && oldMember is IPropertySymbol oldProp)
                        Update(oldMember, newMember, (oldProp.GetMethod, prop.GetMethod), (oldProp.SetMethod, prop.SetMethod));
                    else if (newMember is IEventSymbol { AddMethod.IsImplicitlyDeclared: false } raised && oldMember is IEventSymbol { AddMethod.IsImplicitlyDeclared: false } oldRaised)
                        Update(oldMember, newMember, (oldRaised.AddMethod, raised.AddMethod), (oldRaised.RemoveMethod, raised.RemoveMethod));
                    if (oldMember != null && newMember is IFieldSymbol or IPropertySymbol && InitialSyntax(oldMember) is { } was && InitialSyntax(newMember) is { } now && rebound(was, now))
                        broken.Add($"the initial value of {newType.Name}.{newMember.Name} now comes from something else (the objects in the world are made already)");
                }
            }
            lost = broken;
            if (edits.Count > 0) edits.AddRange(moved);
            return edits;
        }

        static SyntaxNode InitialSyntax(ISymbol s) => s.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).Select(n => n switch
        {
            VariableDeclaratorSyntax v => (SyntaxNode)v.Initializer,
            PropertyDeclarationSyntax p => p.Initializer,
            _ => null,
        }).FirstOrDefault(n => n != null);

        /// <summary>
        /// Tells whether code that did not change calls something else now, because of an edit elsewhere: a better overload,
        /// another default value, another using. The compiler decided that when it compiled the caller, so the caller has
        /// to be compiled again. Only code that names something the edit touched is looked at.
        /// </summary>
        static Func<SyntaxNode, SyntaxNode, bool> Rebinding(CSharpCompilation oldC, CSharpCompilation newC)
        {
            static HashSet<string> Declared(CSharpCompilation c) => SourceTypes(c).SelectMany(t => t.GetMembers().Where(m => !m.IsImplicitlyDeclared).Append(t))
                .Select(m => m.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat) + (m is IMethodSymbol f ? string.Concat(f.Parameters.Select(p => p.HasExplicitDefaultValue ? "|" + (p.ExplicitDefaultValue ?? "null") : "|")) : "") + "\n" + m.Name)
                .ToHashSet();
            var touched = Declared(oldC);
            touched.SymmetricExceptWith(Declared(newC));
            var names = touched.Select(t => t[(t.IndexOf('\n') + 1)..]).ToHashSet();

            static string Usings(SyntaxTree tree) => tree == null ? "" : string.Join("\n", tree.GetRoot().DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                .OfType<UsingDirectiveSyntax>().Select(u => u.NormalizeWhitespace().ToString()).OrderBy(u => u, StringComparer.Ordinal));
            static string Global(CSharpCompilation c) => string.Join("\n", c.SyntaxTrees.Select(Usings).SelectMany(u => u.Split('\n')).Where(u => u.StartsWith("global ", StringComparison.Ordinal)).Order());
            bool all = Global(oldC) != Global(newC);
            var files = new Dictionary<SyntaxTree, bool>();
            return (a, b) =>
            {
                if (!files.TryGetValue(b.SyntaxTree, out var other)) files[b.SyntaxTree] = other = all || a.SyntaxTree != b.SyntaxTree && Usings(a.SyntaxTree) != Usings(b.SyntaxTree);
                return (other || names.Count > 0) && EditMap.Rebound(oldC, newC, a, b, name => other || names.Contains(name));
            };
        }

        /// <summary>The declaration with the code in it; a partial method has another without.</summary>
        static SyntaxNode BodySyntax(ISymbol member) =>
            ((member as IMethodSymbol)?.PartialImplementationPart ?? member).DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();

        static IEnumerable<INamedTypeSymbol> SourceTypes(Compilation c)
        {
            var stack = new Stack<INamespaceOrTypeSymbol>();
            stack.Push(c.Assembly.GlobalNamespace);
            while (stack.Count > 0)
            {
                foreach (var member in stack.Pop().GetMembers())
                {
                    if (member is INamespaceSymbol ns) stack.Push(ns);
                    else if (member is INamedTypeSymbol t && t.Locations.Any(l => l.IsInSource))
                    {
                        yield return t;
                        stack.Push(t);
                    }
                }
            }
        }

        static string MetadataName(INamedTypeSymbol t) =>
            t.ContainingType != null ? MetadataName(t.ContainingType) + "+" + t.MetadataName
            : t.ContainingNamespace.IsGlobalNamespace ? t.MetadataName
            : t.ContainingNamespace.ToDisplayString() + "." + t.MetadataName;

        /// <summary>
        /// The same code, whatever its whitespace, line endings and comments: a file saved with other line endings is
        /// not an edit (a save that only changed CRLF to LF was taken for changed startup code and rebuilt).
        /// </summary>
        static bool SameCode(ISymbol a, ISymbol b)
        {
            // The declaration of class Lamp(int level) : Light(level) is the whole class; its constructor is only that first line.
            static IEnumerable<SyntaxNode> Code(ISymbol s) => s.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).SelectMany(n =>
                s is IMethodSymbol && n is TypeDeclarationSyntax t ? new SyntaxNode[] { t.ParameterList, t.BaseList }.Where(p => p != null) : new[] { n });
            var x = Code(a).ToList();
            var y = Code(b).ToList();
            return x.Count == y.Count && x.Zip(y).All(p => SyntaxFactory.AreEquivalent(p.First, p.Second, topLevel: false));
        }

        /// <summary>
        /// The parameters of class Lamp(int level) that its methods use. Each is a hidden field, filled when the object is
        /// made, so one a method starts to use is empty in the objects that exist.
        /// </summary>
        static HashSet<string> KeptParameters(CSharpCompilation c, INamedTypeSymbol type)
        {
            var kept = new HashSet<string>();
            if (type.IsRecord) return kept;   // there they are properties
            foreach (var t in type.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<TypeDeclarationSyntax>())
            {
                if (!type.InstanceConstructors.Any(m => m.Parameters.Length > 0 && m.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax))) return kept;
                var model = c.GetSemanticModel(t.SyntaxTree);
                foreach (var name in t.Members.Where(m => m is not (BaseTypeDeclarationSyntax or FieldDeclarationSyntax))
                    .SelectMany(m => m.DescendantNodes(n => !(n is EqualsValueClauseSyntax && n.Parent is PropertyDeclarationSyntax))).OfType<IdentifierNameSyntax>())
                    if (model.GetSymbolInfo(name).Symbol is IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor } made } p
                        && made.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax)) kept.Add(p.Name);
            }
            return kept;
        }

        static string SyntaxText(ISymbol s) =>
            string.Join("\n", s.DeclaringSyntaxReferences.Select(r => r.GetSyntax().ToFullString()));

        static bool IsIgnoredModPath(string rootDir, string fullPath)
        {
            var rel = Path.GetRelativePath(rootDir, fullPath).Replace('\\', '/');
            foreach (var seg in rel.Split('/', StringSplitOptions.RemoveEmptyEntries))
                if (seg.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    seg.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    seg.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                    seg.Equals(".vs", StringComparison.OrdinalIgnoreCase) ||
                    seg.Equals(".vscode", StringComparison.OrdinalIgnoreCase) ||
                    seg.Equals(".idea", StringComparison.OrdinalIgnoreCase))
                    return true;
            var ext = Path.GetExtension(fullPath);
            return ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".user", StringComparison.OrdinalIgnoreCase);
        }

        IEnumerable<string> SourceFiles() =>
            Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories)
                .Where(p => !IsIgnoredModPath(srcDir, p))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

        static SyntaxTree Parse(string path, string text) =>
            CSharpSyntaxTree.ParseText(text, parseOptions, path, System.Text.Encoding.UTF8);

        // Editors save in several steps; retry briefly while the file is locked.
        static string ReadText(string path)
        {
            for (int i = 0; ; i++)
            {
                try { return File.ReadAllText(path); }
                catch (IOException) when (i < 10) { Thread.Sleep(50); }
            }
        }

        void RefreshManifestMeta()
        {
            if (string.IsNullOrWhiteSpace(srcDir)) return;
            var path = Path.Combine(srcDir, "modinfo.json");
            if (!File.Exists(path)) return;
            try
            {
                var obj = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path));
                var id = obj.GetValue("modid", StringComparison.OrdinalIgnoreCase)?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(id)) ModId = id;
            }
            catch { }
        }

        internal IReadOnlyList<string> DeclaredDependencyIds()
        {
            if (string.IsNullOrWhiteSpace(srcDir)) return Array.Empty<string>();
            var path = Path.Combine(srcDir, "modinfo.json");
            if (!File.Exists(path)) return Array.Empty<string>();
            try
            {
                var obj = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path));
                if (obj.GetValue("dependencies", StringComparison.OrdinalIgnoreCase) is not Newtonsoft.Json.Linq.JObject deps)
                    return Array.Empty<string>();
                var list = new List<string>();
                foreach (var prop in deps.Properties())
                {
                    var key = prop.Name?.Trim();
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    if (key.Equals("game", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("survival", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("creative", StringComparison.OrdinalIgnoreCase))
                        continue;
                    list.Add(key);
                }
                return list;
            }
            catch { return Array.Empty<string>(); }
        }

        List<MetadataReference> References()
        {
            var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Concat(new[]
                {
                    Path.Combine(LiveCore.GameDir, "VintagestoryAPI.dll"),
                    Path.Combine(LiveCore.GameDir, "VintagestoryLib.dll"),
                })
                // Built-in game mods supply the engine pathfinder, outfits, and creative tools. Never glob third-party mods.
                .Append(Path.Combine(LiveCore.GameDir, "Mods", "VSEssentials.dll"))
                .Append(Path.Combine(LiveCore.GameDir, "Mods", "VSSurvivalMod.dll"))
                .Append(Path.Combine(LiveCore.GameDir, "Mods", "VSCreativeMod.dll"))
                .Concat(Directory.GetFiles(Path.Combine(LiveCore.GameDir, "Lib"), "*.dll"))
                .ToList();

            var depIds = DeclaredDependencyIds();
            if (depIds.Count > 0)
            {
                var peers = All;
                foreach (var depId in depIds)
                {
                    var peer = peers.FirstOrDefault(m => !ReferenceEquals(m, this) &&
                        (string.Equals(m.ModId, depId, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(m.Name, depId, StringComparison.OrdinalIgnoreCase)));
                    if (peer is { NoCode: false })
                    {
                        var dll = !string.IsNullOrWhiteSpace(peer.ActiveDllPath) && File.Exists(peer.ActiveDllPath)
                            ? peer.ActiveDllPath
                            : (!string.IsNullOrWhiteSpace(peer.OutDir) ? Path.Combine(peer.OutDir, peer.Name + ".dll") : null);
                        if (!string.IsNullOrWhiteSpace(dll) && File.Exists(dll))
                        {
                            paths.Add(dll);
                            continue;
                        }
                    }
                    if (GameAccess.ServerWorld is Vintagestory.API.Common.IWorldAccessor world &&
                        world.Api?.ModLoader?.GetMod(depId) is Vintagestory.Common.ModContainer mc &&
                        mc.Assembly != null && !string.IsNullOrWhiteSpace(mc.Assembly.Location) && File.Exists(mc.Assembly.Location))
                    {
                        paths.Add(mc.Assembly.Location);
                    }
                }
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var refs = new List<MetadataReference>();
            foreach (var p in paths)
            {
                if (!File.Exists(p) || !seen.Add(Path.GetFileNameWithoutExtension(p)) || !IsManaged(p)) continue;
                refs.Add(MetadataReference.CreateFromFile(p));
            }
            return refs;
        }

        static bool IsManaged(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                using var pe = new PEReader(fs);
                return pe.HasMetadata;
            }
            catch { return false; }
        }

        void LogDiagnostics(string title, IEnumerable<Diagnostic> diags)
        {
            var errors = diags.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToList();
            Outcome(title, errors);
            Failures.Add($"{title} ({Name})", errors.FirstOrDefault() ?? "no error text", null, errors.Count > 1 ? string.Join(Environment.NewLine, errors.Skip(1)) : null);
        }
    }
}
