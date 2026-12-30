using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.Common;

namespace VsLive
{
    public static partial class LiveContent
    {
        /// <summary>Thrown when a JSON patch targets an asset family without a live handler.</summary>
        internal sealed class UnsupportedPatchTargetException : InvalidOperationException
        {
            public UnsupportedPatchTargetException(string message) : base(message) { }
        }

        static readonly object PatchHookGate = new();
        static bool jsonPatchHooksInstalled;
        static readonly ConditionalWeakTable<object, PatchWorldState> PatchStates = new();

        static readonly string[] SupportedPatchTargetFolders =
        {
            "blocktypes/",
            "itemtypes/",
            "entities/",
            "config/",
            "recipes/grid/",
            "recipes/smithing/",
            "recipes/knapping/",
            "recipes/clayforming/",
            "recipes/barrel/",
            "recipes/cooking/",
            "recipes/alloy/",
            "lang/",
            "shapes/",
            "worldgen/",
        };

        /// <summary>Reflection bindings over VSEssentials ModJsonPatchLoader and Tavis JsonPatch without compile-time refs.</summary>
        static class JP
        {
            static bool bound;
            public static Type LoaderType, JsonPatchType, JsonPatchArrayType, OperationType, PatchDocumentType, PathNotFoundType;
            public static MethodInfo ApplyPatchesMethod, ProcessSinglePatchMethod, CreateOperationMethod, PatchDocumentApplyTo, JsonUtilToObjectMethod, MemberwiseCloneMethod;
            public static ConstructorInfo PatchDocumentCtor;
            public static FieldInfo LoaderApiField;
            public static System.Func<object, object> GetEnabled, GetSide, GetFile, GetOp, GetPath, GetCondition, GetDependsOn, GetCondWhen, GetCondIsValue, GetCondUseValue, GetDepModId, GetDepInvert;
            public static Action<object, object> SetValue;

            static MemberInfo Member(Type t, string name)
            {
                return EngineAccess.FieldOrProperty(t, name)
                    ?? throw new MissingMemberException(t.FullName, name);
            }

            static System.Func<object, object> MakeGetter(Type t, string name)
            {
                var m = Member(t, name);
                return m switch
                {
                    FieldInfo fi => obj => fi.GetValue(obj),
                    PropertyInfo pi => obj => pi.GetValue(obj),
                    _ => throw new MissingMemberException(t.FullName, name)
                };
            }

            static Action<object, object> MakeSetter(Type t, string name)
            {
                var m = Member(t, name);
                return m switch
                {
                    FieldInfo fi => (obj, val) => fi.SetValue(obj, val),
                    PropertyInfo pi => (obj, val) => pi.SetValue(obj, val),
                    _ => throw new MissingMemberException(t.FullName, name)
                };
            }

            public static void EnsureBound(Assembly vsEssentials = null)
            {
                if (bound) return;
                var asm = vsEssentials ?? AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "VSEssentials");
                if (asm == null) throw new InvalidOperationException("VSEssentials assembly is not loaded.");

                LoaderType = EngineAccess.TypeIn(asm, "Vintagestory.ServerMods.NoObf.ModJsonPatchLoader")
                    ?? throw new MissingMemberException("VSEssentials", "ModJsonPatchLoader");
                JsonPatchType = EngineAccess.TypeIn(asm, "Vintagestory.ServerMods.NoObf.JsonPatch")
                    ?? throw new MissingMemberException("VSEssentials", "JsonPatch");
                JsonPatchArrayType = JsonPatchType.MakeArrayType();

                LoaderApiField = EngineAccess.Field(LoaderType, "api")
                    ?? throw new MissingMemberException(LoaderType.FullName, "api");
                ApplyPatchesMethod = EngineAccess.Method(LoaderType, "ApplyPatches", new[] { typeof(string) })
                    ?? throw new MissingMemberException(LoaderType.FullName, "ApplyPatches");
                ProcessSinglePatchMethod = EngineAccess.Method(LoaderType, "ProcessSinglePatch")
                    ?? throw new MissingMemberException(LoaderType.FullName, "ProcessSinglePatch");
                CreateOperationMethod = EngineAccess.Method(LoaderType, "CreateOperation")
                    ?? throw new MissingMemberException(LoaderType.FullName, "CreateOperation");

                OperationType = CreateOperationMethod.ReturnType;
                var tavisAsm = OperationType.Assembly;
                PatchDocumentType = EngineAccess.TypeIn(tavisAsm, "Tavis.PatchDocument")
                    ?? throw new MissingMemberException("Tavis", "PatchDocument");
                PathNotFoundType = EngineAccess.TypeIn(tavisAsm, "Tavis.PathNotFoundException")
                    ?? throw new MissingMemberException("Tavis", "PathNotFoundException");
                PatchDocumentCtor = EngineAccess.Constructor(PatchDocumentType, new[] { OperationType.MakeArrayType() })
                    ?? throw new MissingMethodException(PatchDocumentType.FullName, ".ctor(Operation[])");
                PatchDocumentApplyTo = EngineAccess.Method(PatchDocumentType, "ApplyTo", new[] { typeof(JToken) })
                    ?? throw new MissingMethodException(PatchDocumentType.FullName, "ApplyTo(JToken)");

                JsonUtilToObjectMethod = EngineAccess.Methods(typeof(JsonUtil), "ToObject")
                    .First(m => m.IsGenericMethodDefinition &&
                        m.GetParameters() is { Length: 3 } ps &&
                        ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(string))
                    .MakeGenericMethod(JsonPatchArrayType);
                MemberwiseCloneMethod = EngineAccess.Method(typeof(object), "MemberwiseClone")
                    ?? throw new MissingMethodException("System.Object", "MemberwiseClone");

                GetEnabled = MakeGetter(JsonPatchType, "Enabled");
                GetSide = MakeGetter(JsonPatchType, "Side");
                GetFile = MakeGetter(JsonPatchType, "File");
                GetOp = MakeGetter(JsonPatchType, "Op");
                GetPath = MakeGetter(JsonPatchType, "Path");
                GetCondition = MakeGetter(JsonPatchType, "Condition");
                GetDependsOn = MakeGetter(JsonPatchType, "DependsOn");
                SetValue = MakeSetter(JsonPatchType, "Value");

                var condType = MemberType(Member(JsonPatchType, "Condition"));
                GetCondWhen = MakeGetter(condType, "When");
                GetCondIsValue = MakeGetter(condType, "IsValue");
                GetCondUseValue = MakeGetter(condType, "useValue");

                var depType = MemberType(Member(JsonPatchType, "DependsOn")).GetElementType()
                    ?? throw new InvalidOperationException("JsonPatch.DependsOn is not an array.");
                GetDepModId = MakeGetter(depType, "modid");
                GetDepInvert = MakeGetter(depType, "invert");

                bound = true;
            }

            static IEnumerable<Type> SafeTypes(Assembly a)
            {
                try { return a.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null); }
                catch { return Array.Empty<Type>(); }
            }

            static Type MemberType(MemberInfo m) => m switch
            {
                FieldInfo fi => fi.FieldType,
                PropertyInfo pi => pi.PropertyType,
                _ => throw new InvalidOperationException($"Unsupported member {m}")
            };

            public static ICoreAPI GetApi(object loader) => (ICoreAPI)LoaderApiField.GetValue(loader);

            public static Array DeserializePatches(AssetLocation loc, byte[] bytes)
            {
                string text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
                try
                {
                    return (Array)JsonUtilToObjectMethod.Invoke(null, new object[] { text, loc.Domain, null });
                }
                catch (TargetInvocationException tie) when (tie.InnerException != null)
                {
                    throw new Failures.FileError(loc.ToString(), tie.InnerException);
                }
            }

            public static object ClonePatch(object patch) => MemberwiseCloneMethod.Invoke(patch, null);

            public static object CreateOperation(object loader, object patch, AssetLocation source, int index, ref int errorCount)
            {
                var args = new object[] { patch, source, index, errorCount };
                try
                {
                    var op = CreateOperationMethod.Invoke(loader, args);
                    errorCount = (int)args[3];
                    return op;
                }
                catch (TargetInvocationException tie) when (tie.InnerException != null)
                {
                    throw tie.InnerException;
                }
            }

            public static void ApplyOp(object op, JToken token)
            {
                var arr = Array.CreateInstance(OperationType, 1);
                arr.SetValue(op, 0);
                var doc = PatchDocumentCtor.Invoke(new object[] { arr });
                try
                {
                    PatchDocumentApplyTo.Invoke(doc, new object[] { token });
                }
                catch (TargetInvocationException tie) when (tie.InnerException != null)
                {
                    throw tie.InnerException;
                }
            }
        }

        sealed record CleanBase(string Owner, byte[] Bytes);
        sealed record EffectiveState(byte[] Bytes, bool Patched);
        sealed record PatchFileEntry(string Owner, byte[] RawBytes, object[] Patches, int StartupOrder, bool HasDependsOn);

        sealed class PatchWorldState
        {
            public bool Seeded;
            public readonly Dictionary<AssetLocation, CleanBase> CleanBases = new();
            public readonly Dictionary<AssetLocation, PatchFileEntry> PatchFiles = new();
            public readonly Dictionary<AssetLocation, EffectiveState> Targets = new();
            public readonly Dictionary<AssetLocation, HashSet<AssetLocation>> PatchTargets = new();
            public readonly Dictionary<AssetLocation, (string Owner, byte[] RawBytes, int Order)> PendingStartupRaw = new();
            public int NextStartupOrder;
        }

        internal sealed class PatchPlan
        {
            public static PatchPlan PassThrough(List<AssetChange> changes) => new(changes, () => { }, () => { });
            public readonly List<AssetChange> EffectiveChanges;
            public readonly Action Commit;
            public readonly Action Rollback;

            public PatchPlan(List<AssetChange> effectiveChanges, Action commit, Action rollback)
            {
                EffectiveChanges = effectiveChanges;
                Commit = commit;
                Rollback = rollback;
            }
        }

        internal static bool IsPatchFile(AssetLocation loc) =>
            loc != null && IsJson(loc, "patches/");

        internal static bool IsSupportedPatchTarget(AssetLocation loc) =>
            loc != null && (IsJson(loc, "blocktypes/") || IsJson(loc, "itemtypes/") ||
                IsJson(loc, "entities/") || IsJson(loc, "config/") ||
                IsJson(loc, "recipes/grid/") || IsSpecialistRecipe(loc) ||
                IsJson(loc, "lang/") || IsJson(loc, "shapes/") || IsWorldgenAsset(loc));

        static readonly HashSet<string> NonJsonPatchExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".obj", ".gltf", ".glb", ".png", ".ogg", ".wav", ".fsh", ".vsh", ".glsl", ".txt", ".cs", ".dll"
        };

        internal static bool IsSupportedPatchPattern(AssetLocation fileLoc)
        {
            if (fileLoc == null || string.IsNullOrEmpty(fileLoc.Path)) return false;
            string p = fileLoc.Path;
            if (p.EndsWith('*'))
            {
                string trimmed = p.TrimEnd('*');
                if (SupportedPatchTargetFolders.Any(f => trimmed.StartsWith(f, StringComparison.OrdinalIgnoreCase)))
                    return true;
                // Broad prefix patterns ("*", "recipes/*") may match only supported subfolders at runtime.
                return trimmed.Length == 0 ||
                    SupportedPatchTargetFolders.Any(f => f.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase));
            }
            string ext = Path.GetExtension(p);
            if (!string.IsNullOrEmpty(ext) && NonJsonPatchExtensions.Contains(ext))
                return false;
            return IsSupportedPatchTarget(fileLoc.Clone().WithPathAppendixOnce(".json"));
        }

        static bool CategoryBelongsToSide(ICoreAPI api, AssetLocation loc)
        {
            var cat = AssetCategory.FromCode(loc?.FirstPathPart());
            return cat == null || (cat.SideType & api.Side) != 0;
        }

        static PatchWorldState StateOf(IWorldAccessor world) => PatchStates.GetOrCreateValue(world);

        /// <summary>Hooks VSEssentials ModJsonPatchLoader startup execution once so clean bases and startup patches are captured.</summary>
        internal static void InstallJsonPatchHooks(Harmony harmony, Assembly vsEssentials = null)
        {
            if (harmony == null) return;
            lock (PatchHookGate)
            {
                if (jsonPatchHooksInstalled || !EngineAccess.Has("Live patches")) return;
                var asm = vsEssentials ?? AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "VSEssentials");
                if (asm == null) return;
                JP.EnsureBound(asm);
                harmony.Patch(JP.ApplyPatchesMethod,
                    prefix: new HarmonyMethod(typeof(LiveContent), nameof(BeforeStartupApplyPatches)),
                    postfix: new HarmonyMethod(typeof(LiveContent), nameof(AfterStartupApplyPatches)));
                harmony.Patch(JP.ProcessSinglePatchMethod,
                    prefix: new HarmonyMethod(typeof(LiveContent), nameof(BeforeProcessSinglePatch)));
                jsonPatchHooksInstalled = true;
            }
        }

        static void BeforeStartupApplyPatches(object __instance, object[] __args)
        {
            if (__args.Length > 0 && __args[0] is string partial && partial != null) return;
            var api = JP.GetApi(__instance);
            if (api?.World == null) return;
            var state = StateOf(api.World);
            state.CleanBases.Clear();
            state.PatchFiles.Clear();
            state.Targets.Clear();
            state.PatchTargets.Clear();
            state.PendingStartupRaw.Clear();
            state.NextStartupOrder = 0;

            var am = (AssetManager)api.Assets;
            foreach (var asset in api.Assets.GetMany("patches/", null, true))
            {
                if (asset?.Data == null) continue;
                string owner = ResolveOriginOwner(api, asset.Location,
                    (asset as Asset)?.Origin ?? (am.Assets.TryGetValue(asset.Location, out var cur) ? cur.Origin : null));
                state.PendingStartupRaw[asset.Location] = (owner, (byte[])asset.Data.Clone(), state.NextStartupOrder++);
            }
        }

        static void BeforeProcessSinglePatch(object __instance, object[] __args)
        {
            if (__args.Length < 3 || __args[0] is not AssetLocation rawLoc) return;
            var targetLoc = rawLoc.Clone().WithPathAppendixOnce(".json");
            var source = __args[2] as AssetLocation;
            var api = JP.GetApi(__instance);
            if (api?.World == null || api.Assets is not AssetManager am) return;
            var state = StateOf(api.World);

            if (source != null)
            {
                if (!state.PatchTargets.TryGetValue(source, out var set))
                    state.PatchTargets[source] = set = new HashSet<AssetLocation>();
                set.Add(targetLoc);
            }

            if (state.CleanBases.ContainsKey(targetLoc)) return;
            if (!am.Assets.TryGetValue(targetLoc, out var raw) || raw.IsPatched) return;
            var loaded = raw.Data != null ? raw : am.TryGet(targetLoc);
            if (loaded?.Data == null || loaded.IsPatched) return;
            state.CleanBases[targetLoc] = new CleanBase(ResolveOriginOwner(api, targetLoc, loaded.Origin), (byte[])loaded.Data.Clone());
        }

        static void AfterStartupApplyPatches(object __instance, object[] __args)
        {
            if (__args.Length > 0 && __args[0] is string partial && partial != null) return;
            var api = JP.GetApi(__instance);
            if (api?.World == null || api.Assets is not AssetManager am) return;
            var state = StateOf(api.World);

            foreach (var (loc, raw) in state.PendingStartupRaw)
            {
                try
                {
                    var arr = JP.DeserializePatches(loc, raw.RawBytes);
                    var items = arr == null ? Array.Empty<object>() : arr.Cast<object>().ToArray();
                    bool hasDeps = items.Any(p => p != null && ((Array)JP.GetDependsOn(p))?.Length > 0);
                    int fixedOrder = IsFixedStartupOwner(raw.Owner) ? raw.Order : -1;
                    state.PatchFiles[loc] = new PatchFileEntry(raw.Owner, raw.RawBytes, items, fixedOrder, hasDeps);
                }
                catch (Exception ex)
                {
                    LiveCore.Log($"patches: skipped startup snapshot parse for {loc}: {(ex.InnerException ?? ex).Message}");
                }
            }
            state.PendingStartupRaw.Clear();

            foreach (var loc in state.CleanBases.Keys)
            {
                if (am.Assets.TryGetValue(loc, out var asset) && asset.Data != null)
                    state.Targets[loc] = new EffectiveState((byte[])asset.Data.Clone(), asset.IsPatched);
            }
            state.Seeded = true;
        }

        /// <summary>
        /// Checks patch files prior to code compilation so unsupported targets abort cleanly without applying code.
        /// </summary>
        internal static async System.Threading.Tasks.Task<List<AssetLocation>> FindUnsupportedPatchTargets(
            List<AssetChange> changes, object serverWorld)
        {
            var patchChanges = changes.Where(c => !c.Deleted && IsPatchFile(c.Loc)).ToList();
            if (patchChanges.Count == 0) return new List<AssetLocation>();
            JP.EnsureBound();

            var parsedFiles = new List<(AssetLocation Loc, object[] Entries)>();
            bool needsServerWildcardScan = false;
            var badFiles = new HashSet<AssetLocation>();

            foreach (var c in patchChanges)
            {
                Array arr;
                try { arr = JP.DeserializePatches(c.Loc, c.New); }
                catch { continue; } // Syntax errors fail cleanly in the normal content phase.
                if (arr == null) continue;
                var entries = arr.Cast<object>().ToArray();
                parsedFiles.Add((c.Loc, entries));
                foreach (var p in entries)
                {
                    if (p == null || !(bool)JP.GetEnabled(p)) continue;
                    var file = (AssetLocation)JP.GetFile(p);
                    if (file == null) continue;
                    if (!IsSupportedPatchPattern(file))
                    {
                        badFiles.Add(c.Loc);
                        break;
                    }
                    if (file.Path.EndsWith('*') &&
                        !SupportedPatchTargetFolders.Any(f => file.Path.TrimEnd('*').StartsWith(f, StringComparison.OrdinalIgnoreCase)))
                        needsServerWildcardScan = true;
                }
            }

            if (needsServerWildcardScan && serverWorld != null && GameAccess.ServerWorld == serverWorld)
            {
                var nonDeletedDirect = changes.Where(c => !c.Deleted && !IsPatchFile(c.Loc)).Select(c => c.Loc).ToList();
                var deletedDirect = changes.Where(c => c.Deleted && !IsPatchFile(c.Loc)).Select(c => c.Loc).ToHashSet();
                var extraBad = await GameAccess.OnServer(sapi =>
                {
                    var hits = new HashSet<AssetLocation>();
                    var keys = ((AssetManager)sapi.Assets).Assets.Keys
                        .Where(k => !deletedDirect.Contains(k))
                        .Concat(nonDeletedDirect).Distinct().ToList();
                    foreach (var (loc, entries) in parsedFiles)
                    {
                        foreach (var p in entries)
                        {
                            if (p == null || !(bool)JP.GetEnabled(p)) continue;
                            var file = (AssetLocation)JP.GetFile(p);
                            if (file == null || !file.Path.EndsWith('*')) continue;
                            string prefix = file.Path.TrimEnd('*');
                            if (keys.Any(k => k.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                                k.BeginsWith(file.Domain, prefix) && !IsSupportedPatchTarget(k)))
                            {
                                hits.Add(loc);
                                break;
                            }
                        }
                    }
                    return hits;
                }, 8000);
                badFiles.UnionWith(extraBad);
            }

            return badFiles.ToList();
        }

        internal static PatchPlan PlanPatches(ICoreAPI api, List<AssetChange> changes, ApplyState state)
        {
            if (api?.World == null) return PatchPlan.PassThrough(changes);
            var am = (AssetManager)api.Assets;
            var ps = StateOf(api.World);

            bool hasPatchEdit = changes.Any(c => IsPatchFile(c.Loc));
            bool hasDirectJsonEdit = changes.Any(c => !IsPatchFile(c.Loc) && !c.Deleted &&
                (IsSupportedPatchTarget(c.Loc) || ps.CleanBases.ContainsKey(c.Loc)));
            bool hasSidePartial = state.PartialTargets.Any(t => CategoryBelongsToSide(api, t));
            if (!state.ModSetChanged && !hasPatchEdit && !hasDirectJsonEdit && !hasSidePartial &&
                !changes.Any(c => !IsPatchFile(c.Loc) && c.Deleted && ps.Targets.ContainsKey(c.Loc)))
                return PatchPlan.PassThrough(changes);

            if (!EngineAccess.Has("Live patches"))
            {
                // Files no patch touches still apply. A patched file without its patches would show the wrong result.
                if (hasPatchEdit || changes.Any(c => am.TryGet(c.Loc, false)?.IsPatched == true)) EngineAccess.Require("Live patches");
                return PatchPlan.PassThrough(changes);
            }
            JP.EnsureBound();

            string actorOwner = state.Owner;

            var overlayPatches = new Dictionary<AssetLocation, PatchFileEntry>(ps.PatchFiles);
            var overlayClean = new Dictionary<AssetLocation, CleanBase>(ps.CleanBases);
            var overlayDeleted = new HashSet<AssetLocation>();
            var directByLoc = new Dictionary<AssetLocation, AssetChange>();
            var dirtyTargets = new HashSet<AssetLocation>();
            foreach (var pt in state.PartialTargets)
                if (CategoryBelongsToSide(api, pt)) dirtyTargets.Add(pt);
            var newOrChangedPatchFiles = new HashSet<AssetLocation>();
            int nextStartupOrder = ps.NextStartupOrder;

            // 1. Apply non-patch direct target updates and deletions to ephemeral clean-base view.
            foreach (var c in changes)
            {
                if (IsPatchFile(c.Loc)) continue;
                if (!CategoryBelongsToSide(api, c.Loc)) continue;
                directByLoc[c.Loc] = c;
                if ((ps.CleanBases.ContainsKey(c.Loc) || ps.Targets.ContainsKey(c.Loc)) &&
                    !string.IsNullOrEmpty(actorOwner) && am.Assets.TryGetValue(c.Loc, out var existingAsset))
                {
                    string existingOwner = ResolveOriginOwner(api, c.Loc, existingAsset.Origin);
                    if (!existingOwner.StartsWith("<unknown:", StringComparison.Ordinal) &&
                        !string.Equals(existingOwner, actorOwner, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            $"Mod '{actorOwner}', target '{c.Loc}': owned by mod '{existingOwner}', not '{actorOwner}'.");
                }
                if (c.Deleted)
                {
                    overlayClean.Remove(c.Loc);
                    overlayDeleted.Add(c.Loc);
                    if (ps.Targets.ContainsKey(c.Loc)) dirtyTargets.Add(c.Loc);
                    continue;
                }
                if (IsSupportedPatchTarget(c.Loc) || ps.CleanBases.ContainsKey(c.Loc))
                {
                    string cleanOwner = am.Assets.TryGetValue(c.Loc, out var existing)
                        ? ResolveOriginOwner(api, c.Loc, existing.Origin)
                        : (actorOwner ?? c.Loc.Domain);
                    overlayClean[c.Loc] = new CleanBase(cleanOwner, c.New);
                    dirtyTargets.Add(c.Loc);
                }
            }

            // Collect candidate target universe once for wildcard matching across live + incoming assets.
            var candidateKeys = am.Assets.Keys
                .Where(k => !overlayDeleted.Contains(k) && CategoryBelongsToSide(api, k))
                .Concat(overlayClean.Keys)
                .Distinct()
                .ToList();

            // 2. Apply incoming patch file additions, edits, and deletions to ephemeral patch view.
            foreach (var c in changes)
            {
                if (!IsPatchFile(c.Loc)) continue;
                newOrChangedPatchFiles.Add(c.Loc);
                string fileOwner = actorOwner ?? ResolveAssetOwner(api, c.Loc);

                if (ps.PatchFiles.TryGetValue(c.Loc, out var oldEntry) && !string.IsNullOrEmpty(oldEntry.Owner))
                {
                    if (!string.Equals(oldEntry.Owner, fileOwner, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            $"Mod '{fileOwner}', patch file '{c.Loc}': owned by mod '{oldEntry.Owner}', not '{fileOwner}'.");
                }
                else if (am.Assets.TryGetValue(c.Loc, out var existingAsset))
                {
                    string existingOwner = ResolveOriginOwner(api, c.Loc, existingAsset.Origin);
                    if (!existingOwner.StartsWith("<unknown:", StringComparison.Ordinal) &&
                        !string.Equals(existingOwner, fileOwner, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            $"Mod '{fileOwner}', patch file '{c.Loc}': owned by mod '{existingOwner}', not '{fileOwner}'.");
                }

                if (ps.PatchTargets.TryGetValue(c.Loc, out var prevTouched))
                    dirtyTargets.UnionWith(prevTouched);
                if (oldEntry != null)
                {
                    foreach (var t in ps.Targets.Keys)
                        if (PatchFileMatchesTarget(oldEntry, t)) dirtyTargets.Add(t);
                }

                if (c.Deleted)
                {
                    overlayPatches.Remove(c.Loc);
                    continue;
                }

                var arr = JP.DeserializePatches(c.Loc, c.New);
                if (arr == null)
                    throw new InvalidOperationException(
                        $"Mod '{fileOwner}', patch file '{c.Loc}': did not parse into a JSON patch array.");
                var entries = arr.Cast<object>().ToArray();
                for (int idx = 0; idx < entries.Length; idx++)
                {
                    var p = entries[idx];
                    if (p == null || !(bool)JP.GetEnabled(p)) continue;
                    string opName = JP.GetOp(p)?.ToString() ?? "?";
                    var file = (AssetLocation)JP.GetFile(p)
                        ?? throw new InvalidOperationException(
                            $"Mod '{fileOwner}', patch file '{c.Loc}', operation #{idx} ({opName}): missing target 'file'.");
                    if (!IsSupportedPatchPattern(file))
                        throw new UnsupportedPatchTargetException(
                            $"Mod '{fileOwner}', patch file '{c.Loc}', operation #{idx} ({opName}), target '{file}': has no live handler.");
                }

                bool hasDeps = entries.Any(p => p != null && ((Array)JP.GetDependsOn(p))?.Length > 0);
                int startupOrder = ps.PatchFiles.TryGetValue(c.Loc, out var prevPf) && prevPf.StartupOrder >= 0
                    ? prevPf.StartupOrder
                    : (IsFixedStartupOwner(fileOwner) ? nextStartupOrder++ : -1);
                var pf = new PatchFileEntry(fileOwner, c.New, entries, startupOrder, hasDeps);
                overlayPatches[c.Loc] = pf;

                foreach (var matched in ExpandPatchFileMatches(pf, candidateKeys))
                    dirtyTargets.Add(matched);
            }

            // 3. Re-evaluate unchanged patches triggered by ModSetChanged or matching direct target edits.
            if (state.ModSetChanged || dirtyTargets.Count > 0)
            {
                foreach (var (patchLoc, pf) in overlayPatches)
                {
                    bool triggerByMod = state.ModSetChanged &&
                        (pf.HasDependsOn || string.Equals(pf.Owner, actorOwner, StringComparison.OrdinalIgnoreCase));
                    if (triggerByMod)
                    {
                        if (ps.PatchTargets.TryGetValue(patchLoc, out var prevTouched))
                            dirtyTargets.UnionWith(prevTouched);
                        foreach (var matched in ExpandPatchFileMatches(pf, candidateKeys))
                            dirtyTargets.Add(matched);
                    }
                    else
                    {
                        foreach (var dc in directByLoc.Values)
                        {
                            if (!dc.Deleted && PatchFileMatchesTarget(pf, dc.Loc))
                                dirtyTargets.Add(dc.Loc);
                        }
                    }
                }
            }

            dirtyTargets.ExceptWith(overlayDeleted);
            if (dirtyTargets.Count == 0 && newOrChangedPatchFiles.Count == 0 && !state.ModSetChanged)
                return PatchPlan.PassThrough(changes);

            // Validate concrete targets of changed or mod-triggered external patch files so missing targets are never silently skipped.
            foreach (var (patchLoc, pf) in overlayPatches)
            {
                bool checkMissing = newOrChangedPatchFiles.Contains(patchLoc) ||
                    (pf.StartupOrder < 0 && ((state.ModSetChanged &&
                        (pf.HasDependsOn || string.Equals(pf.Owner, actorOwner, StringComparison.OrdinalIgnoreCase))) ||
                        overlayDeleted.Any(d => PatchFileMatchesTarget(pf, d))));
                if (!checkMissing) continue;

                for (int idx = 0; idx < pf.Patches.Length; idx++)
                {
                    var patch = pf.Patches[idx];
                    if (patch == null || !(bool)JP.GetEnabled(patch)) continue;
                    var patFile = (AssetLocation)JP.GetFile(patch);
                    if (patFile == null || patFile.Path.EndsWith('*')) continue;
                    var targetLoc = patFile.Clone().WithPathAppendixOnce(".json");
                    if (!SideAllowsPatch(api, patch, targetLoc)) continue;
                    if (!DependsOnAllowsPatch(api, patch)) continue;
                    if (!TryPrepareCondition(api, patch, out _)) continue;
                    if (!CategoryBelongsToSide(api, targetLoc)) continue;
                    if (!overlayClean.ContainsKey(targetLoc) && (!am.Assets.ContainsKey(targetLoc) || overlayDeleted.Contains(targetLoc)))
                    {
                        string opName = JP.GetOp(patch)?.ToString() ?? "?";
                        throw new InvalidOperationException(
                            $"Mod '{pf.Owner}', patch file '{patchLoc}', operation #{idx} ({opName}), target '{targetLoc}': target file not found.");
                    }
                }
            }

            // 4. Verify all affected targets are supported, owner-consistent, and resolve missing unpatched CleanBases.
            foreach (var targetLoc in dirtyTargets.ToList())
            {
                if (!CategoryBelongsToSide(api, targetLoc))
                {
                    dirtyTargets.Remove(targetLoc);
                    continue;
                }
                if (!IsSupportedPatchTarget(targetLoc))
                {
                    if (overlayPatches.Values.Any(pf => PatchFileMatchesTarget(pf, targetLoc)))
                        throw new UnsupportedPatchTargetException(
                            $"Cannot apply JSON patch targeting '{targetLoc}': no live handler for this asset type.");
                    dirtyTargets.Remove(targetLoc);
                    continue;
                }
                if (!directByLoc.ContainsKey(targetLoc) && overlayClean.TryGetValue(targetLoc, out var prevClean) &&
                    am.Assets.TryGetValue(targetLoc, out var liveAsset))
                {
                    string liveOwner = ResolveOriginOwner(api, targetLoc, liveAsset.Origin);
                    if (!liveOwner.StartsWith("<unknown:", StringComparison.Ordinal) &&
                        !string.Equals(liveOwner, prevClean.Owner, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            $"Mod '{actorOwner}', target '{targetLoc}': owner changed from '{prevClean.Owner}' to '{liveOwner}'.");
                }
                if (!overlayClean.ContainsKey(targetLoc))
                {
                    if (!am.Assets.TryGetValue(targetLoc, out var cur)) continue; // Concrete target handled above.
                    if (cur.IsPatched)
                        throw new InvalidOperationException(
                            $"Cannot recompute patched asset {targetLoc}: missing unpatched clean base.");
                    var loaded = cur.Data != null ? cur : am.TryGet(targetLoc);
                    if (loaded?.Data == null) continue;
                    overlayClean[targetLoc] = new CleanBase(ResolveOriginOwner(api, targetLoc, loaded.Origin), (byte[])loaded.Data.Clone());
                }
            }

            if (dirtyTargets.Count == 0 && newOrChangedPatchFiles.Count == 0)
                return PatchPlan.PassThrough(changes);

            // 5. Order all patch files identically to stock + reopen dependency/folder order.
            var orderedPatches = OrderPatchFiles(api, overlayPatches);
            object loader = api.ModLoader?.GetModSystem(JP.LoaderType.FullName);

            var updatedTargets = new Dictionary<AssetLocation, EffectiveState>();
            var updatedPatchTargets = new Dictionary<AssetLocation, HashSet<AssetLocation>>();
            var computedByLoc = new Dictionary<AssetLocation, AssetChange>();

            foreach (var patchLoc in newOrChangedPatchFiles)
                updatedPatchTargets[patchLoc] = new HashSet<AssetLocation>();

            // 6. Recompute each dirty target cleanly from its unpatched CleanBase.
            foreach (var targetLoc in dirtyTargets.OrderBy(l => l.Domain, StringComparer.Ordinal).ThenBy(l => l.Path, StringComparer.Ordinal))
            {
                if (!overlayClean.TryGetValue(targetLoc, out var clean)) continue;

                JToken token = null;
                int appliedCount = 0;

                foreach (var (patchLoc, pf) in orderedPatches)
                {
                    if (!PatchFileMatchesTarget(pf, targetLoc)) continue;
                    if (!updatedPatchTargets.TryGetValue(patchLoc, out var touched))
                        updatedPatchTargets[patchLoc] = touched = new HashSet<AssetLocation>();
                    touched.Add(targetLoc);

                    for (int idx = 0; idx < pf.Patches.Length; idx++)
                    {
                        var patch = pf.Patches[idx];
                        if (patch == null || !(bool)JP.GetEnabled(patch)) continue;
                        var patFile = (AssetLocation)JP.GetFile(patch);
                        if (!PatternMatchesTarget(patFile, targetLoc)) continue;

                        if (!SideAllowsPatch(api, patch, targetLoc)) continue;
                        if (!DependsOnAllowsPatch(api, patch)) continue;
                        if (!TryPrepareCondition(api, patch, out var patchToRun)) continue;
                        string opName = JP.GetOp(patchToRun)?.ToString() ?? "?";
                        string pathStr = (string)JP.GetPath(patchToRun) ?? "?";
                        if (loader == null)
                            throw new InvalidOperationException(
                                $"Mod '{pf.Owner}', patch file '{patchLoc}', operation #{idx} ({opName}), target '{targetLoc}': ModJsonPatchLoader system is unavailable.");

                        token ??= ParseJsonToken(clean.Bytes, targetLoc);
                        int errorCount = 0;
                        object op;
                        try
                        {
                            op = JP.CreateOperation(loader, patchToRun, patchLoc, idx, ref errorCount);
                        }
                        catch (Exception ex)
                        {
                            throw new InvalidOperationException(
                                $"Mod '{pf.Owner}', patch file '{patchLoc}', operation #{idx} ({opName}), target '{targetLoc}': {ex.Message}",
                                ex);
                        }
                        if (op == null || errorCount > 0)
                            throw new InvalidOperationException(
                                $"Mod '{pf.Owner}', patch file '{patchLoc}', operation #{idx} ({opName}), target '{targetLoc}': invalid JSON patch operation on '{pathStr}'.");

                        try
                        {
                            JP.ApplyOp(op, token);
                            appliedCount++;
                        }
                        catch (Exception ex) when (JP.PathNotFoundType.IsInstanceOfType(ex))
                        {
                            bool fixedDormant = pf.StartupOrder >= 0 && !newOrChangedPatchFiles.Contains(patchLoc);
                            if (fixedDormant)
                            {
                                api.Logger?.Warning($"Live JSON patch #{idx} ({opName}) in {patchLoc}: target path '{pathStr}' not found in {targetLoc}.");
                                continue;
                            }
                            throw new InvalidOperationException(
                                $"Mod '{pf.Owner}', patch file '{patchLoc}', operation #{idx} ({opName}), target '{targetLoc}': path '{pathStr}' not found ({ex.Message}).",
                                ex);
                        }
                        catch (Exception ex)
                        {
                            throw new InvalidOperationException(
                                $"Mod '{pf.Owner}', patch file '{patchLoc}', operation #{idx} ({opName}), target '{targetLoc}': {ex.Message}",
                                ex);
                        }
                    }
                }

                byte[] newBytes;
                bool newPatched;
                if (appliedCount > 0)
                {
                    newBytes = SerializeJToken(token);
                    newPatched = true;
                }
                else
                {
                    newBytes = clean.Bytes;
                    newPatched = false;
                }

                byte[] oldBytes;
                bool oldPatched;
                if (ps.Targets.TryGetValue(targetLoc, out var prevEff))
                {
                    oldBytes = prevEff.Bytes;
                    oldPatched = prevEff.Patched;
                }
                else if (directByLoc.TryGetValue(targetLoc, out var direct))
                {
                    oldBytes = direct.Old;
                    oldPatched = false;
                }
                else if (am.Assets.TryGetValue(targetLoc, out var curAsset))
                {
                    oldBytes = curAsset.Data ?? clean.Bytes;
                    oldPatched = curAsset.IsPatched;
                }
                else
                {
                    oldBytes = null;
                    oldPatched = false;
                }

                updatedTargets[targetLoc] = new EffectiveState(newBytes, newPatched);

                bool bytesSame = oldBytes != null && newBytes != null && oldBytes.AsSpan().SequenceEqual(newBytes);
                bool directChanged = directByLoc.ContainsKey(targetLoc);
                if (!bytesSame || oldPatched != newPatched || (directChanged && !newPatched && !oldPatched) ||
                    state.PartialTargets.Contains(targetLoc))
                {
                    bool crossOwner = !string.Equals(clean.Owner, actorOwner, StringComparison.OrdinalIgnoreCase);
                    bool patchedTarget = !directChanged || crossOwner;
                    computedByLoc[targetLoc] = new AssetChange(targetLoc, oldBytes, newBytes)
                    {
                        IsPatchedTarget = patchedTarget,
                        Patched = newPatched,
                        TargetOriginalOwner = oldBytes == null ? null : clean.Owner
                    };
                }
            }

            // Merge incoming changes with recomputed target changes without losing non-target changes or patch files.
            var finalChanges = new List<AssetChange>();
            var handled = new HashSet<AssetLocation>();
            foreach (var c in changes)
            {
                if (!IsPatchFile(c.Loc) && dirtyTargets.Contains(c.Loc))
                {
                    handled.Add(c.Loc);
                    if (c.Deleted)
                        finalChanges.Add(c);
                    else if (computedByLoc.TryGetValue(c.Loc, out var replacement))
                        finalChanges.Add(replacement);
                    continue;
                }
                finalChanges.Add(c);
            }
            foreach (var (loc, synth) in computedByLoc.OrderBy(kv => kv.Key.Domain, StringComparer.Ordinal).ThenBy(kv => kv.Key.Path, StringComparer.Ordinal))
            {
                if (!handled.Contains(loc)) finalChanges.Add(synth);
            }

            // Build reversible state commit/rollback closures over affected keys only.
            var snapshotClean = new Dictionary<AssetLocation, (bool Had, CleanBase Val)>();
            foreach (var k in overlayClean.Keys.Where(k => !ps.CleanBases.TryGetValue(k, out var cur) || !ReferenceEquals(cur, overlayClean[k])))
                snapshotClean[k] = ps.CleanBases.TryGetValue(k, out var prev) ? (true, prev) : default;
            foreach (var k in overlayDeleted.Where(ps.CleanBases.ContainsKey))
                snapshotClean[k] = (true, ps.CleanBases[k]);

            var snapshotPatchFiles = new Dictionary<AssetLocation, (bool Had, PatchFileEntry Val)>();
            foreach (var k in newOrChangedPatchFiles)
                snapshotPatchFiles[k] = ps.PatchFiles.TryGetValue(k, out var prev) ? (true, prev) : default;

            var snapshotTargets = new Dictionary<AssetLocation, (bool Had, EffectiveState Val)>();
            foreach (var k in updatedTargets.Keys.Concat(overlayDeleted.Where(ps.Targets.ContainsKey)))
                snapshotTargets[k] = ps.Targets.TryGetValue(k, out var prev) ? (true, prev) : default;

            var snapshotPatchTargets = new Dictionary<AssetLocation, (bool Had, HashSet<AssetLocation> Val)>();
            foreach (var k in updatedPatchTargets.Keys)
                snapshotPatchTargets[k] = ps.PatchTargets.TryGetValue(k, out var prev) ? (true, new HashSet<AssetLocation>(prev)) : default;

            int nextOrderBefore = ps.NextStartupOrder;

            void Commit()
            {
                ps.NextStartupOrder = nextStartupOrder;
                foreach (var (k, v) in overlayClean) ps.CleanBases[k] = v;
                foreach (var k in overlayDeleted)
                {
                    ps.CleanBases.Remove(k);
                    ps.Targets.Remove(k);
                }
                foreach (var k in newOrChangedPatchFiles)
                {
                    if (overlayPatches.TryGetValue(k, out var pf)) ps.PatchFiles[k] = pf;
                    else ps.PatchFiles.Remove(k);
                }
                foreach (var (k, eff) in updatedTargets) ps.Targets[k] = eff;
                foreach (var (k, set) in updatedPatchTargets)
                {
                    if (!overlayPatches.ContainsKey(k)) { ps.PatchTargets.Remove(k); continue; }
                    if (!ps.PatchTargets.TryGetValue(k, out var cur)) ps.PatchTargets[k] = cur = new HashSet<AssetLocation>();
                    cur.ExceptWith(dirtyTargets);
                    cur.ExceptWith(overlayDeleted);
                    cur.UnionWith(set);
                }
            }

            void Rollback()
            {
                ps.NextStartupOrder = nextOrderBefore;
                foreach (var (k, prev) in snapshotClean)
                {
                    if (prev.Had) ps.CleanBases[k] = prev.Val;
                    else ps.CleanBases.Remove(k);
                }
                foreach (var (k, prev) in snapshotPatchFiles)
                {
                    if (prev.Had) ps.PatchFiles[k] = prev.Val;
                    else ps.PatchFiles.Remove(k);
                }
                foreach (var (k, prev) in snapshotTargets)
                {
                    if (prev.Had) ps.Targets[k] = prev.Val;
                    else ps.Targets.Remove(k);
                }
                foreach (var (k, prev) in snapshotPatchTargets)
                {
                    if (prev.Had) ps.PatchTargets[k] = prev.Val;
                    else ps.PatchTargets.Remove(k);
                }
            }

            return new PatchPlan(finalChanges, Commit, Rollback);
        }

        static List<(AssetLocation Loc, PatchFileEntry Entry)> OrderPatchFiles(
            ICoreAPI api, Dictionary<AssetLocation, PatchFileEntry> patchFiles)
        {
            var result = new List<(AssetLocation, PatchFileEntry)>();
            var fixedFiles = patchFiles.Where(kv => kv.Value.StartupOrder >= 0)
                .OrderBy(kv => kv.Value.StartupOrder);
            foreach (var kv in fixedFiles) result.Add((kv.Key, kv.Value));

            var external = patchFiles.Where(kv => kv.Value.StartupOrder < 0).ToList();
            if (external.Count == 0) return result;

            var owners = external.Select(kv => kv.Value.Owner).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var orderedMods = ExternalModOrder(api, owners);
            var byMod = external.GroupBy(kv => kv.Value.Owner, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToDictionary(kv => kv.Key, kv => kv.Value), StringComparer.OrdinalIgnoreCase);

            foreach (var modId in orderedMods)
            {
                if (!byMod.TryGetValue(modId, out var files)) continue;
                var orderedLocs = FolderOriginFileOrder(modId, "patches/", null, files.Keys);
                foreach (var loc in orderedLocs) result.Add((loc, files[loc]));
            }
            return result;
        }

        static IEnumerable<AssetLocation> ExpandPatchFileMatches(PatchFileEntry pf, IEnumerable<AssetLocation> keys)
        {
            var matches = new HashSet<AssetLocation>();
            var list = keys as IList<AssetLocation> ?? keys.ToList();
            foreach (var p in pf.Patches)
            {
                if (p == null) continue;
                var file = (AssetLocation)JP.GetFile(p);
                if (file == null) continue;
                foreach (var k in list)
                    if (PatternMatchesTarget(file, k)) matches.Add(k);
            }
            return matches;
        }

        static bool PatchFileMatchesTarget(PatchFileEntry pf, AssetLocation targetLoc)
        {
            foreach (var p in pf.Patches)
            {
                if (p == null) continue;
                var file = (AssetLocation)JP.GetFile(p);
                if (file != null && PatternMatchesTarget(file, targetLoc)) return true;
            }
            return false;
        }

        static bool PatternMatchesTarget(AssetLocation pattern, AssetLocation targetLoc)
        {
            if (pattern == null || targetLoc == null) return false;
            if (pattern.Path.EndsWith('*'))
                return targetLoc.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                    targetLoc.BeginsWith(pattern.Domain, pattern.Path.TrimEnd('*'));
            return pattern.Clone().WithPathAppendixOnce(".json").Equals(targetLoc);
        }

        static bool SideAllowsPatch(ICoreAPI api, object patch, AssetLocation targetLoc)
        {
            var side = (EnumAppSide?)JP.GetSide(patch);
            var cat = AssetCategory.FromCode(targetLoc.FirstPathPart());
            int effectiveSide = (int)(side ?? cat?.SideType ?? EnumAppSide.Universal);
            return effectiveSide == 3 || side == api.Side;
        }

        static bool DependsOnAllowsPatch(ICoreAPI api, object patch)
        {
            if (JP.GetDependsOn(patch) is not Array deps || deps.Length == 0) return true;
            foreach (var dep in deps)
            {
                if (dep == null) continue;
                string modId = (string)JP.GetDepModId(dep);
                bool invert = (bool)JP.GetDepInvert(dep);
                bool enabled = !string.IsNullOrEmpty(modId) && api.ModLoader.IsModEnabled(modId);
                if (enabled == invert) return false;
            }
            return true;
        }

        static bool TryPrepareCondition(ICoreAPI api, object patch, out object prepared)
        {
            prepared = patch;
            var cond = JP.GetCondition(patch);
            if (cond == null) return true;
            var cfg = api.World?.Config;
            string when = (string)JP.GetCondWhen(cond);
            IAttribute attr = cfg == null || string.IsNullOrEmpty(when) ? null : cfg[when];
            if (attr == null) return false;
            if ((bool)JP.GetCondUseValue(cond))
            {
                prepared = JP.ClonePatch(patch);
                JP.SetValue(prepared, new JsonObject(JToken.Parse(attr.ToJsonToken())));
                return true;
            }
            string expected = (string)JP.GetCondIsValue(cond) ?? "";
            string actual = attr.GetValue()?.ToString() ?? "";
            return string.Equals(expected, actual, StringComparison.InvariantCultureIgnoreCase);
        }

        static JToken ParseJsonToken(byte[] bytes, AssetLocation loc)
        {
            try
            {
                return JToken.Parse(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
            }
            catch (Exception ex)
            {
                throw new Failures.FileError(loc.ToString(), ex);
            }
        }

        static byte[] SerializeJToken(JToken token)
        {
            var sb = new StringBuilder();
            using (var sw = new StringWriter(sb))
            using (var jw = new JsonTextWriter(sw))
                token.WriteTo(jw);
            return Encoding.UTF8.GetBytes(sb.ToString());
        }
    }
}
