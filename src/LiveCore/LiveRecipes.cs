using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.Server;

namespace VsLive
{
    public static partial class LiveContent
    {
        internal enum SpecialistFamily
        {
            Smithing,
            Knapping,
            ClayForming,
            Barrel,
            Cooking,
            Alloy
        }

        internal sealed record SpecialistFamilyMeta(
            SpecialistFamily Family,
            string Name,
            string Folder,
            string RegistryKey,
            string TypeName,
            string ListField,
            string RegisterMethod,
            bool HasRecipeId);

        static readonly SpecialistFamilyMeta[] SpecialistFamilies =
        {
            new(SpecialistFamily.Smithing, "smithing", "recipes/smithing/", "smithingrecipes", "Vintagestory.GameContent.SmithingRecipe", "SmithingRecipes", "RegisterSmithingRecipe", true),
            new(SpecialistFamily.Knapping, "knapping", "recipes/knapping/", "knappingrecipes", "Vintagestory.GameContent.KnappingRecipe", "KnappingRecipes", "RegisterKnappingRecipe", true),
            new(SpecialistFamily.ClayForming, "clayforming", "recipes/clayforming/", "clayformingrecipes", "Vintagestory.GameContent.ClayFormingRecipe", "ClayFormingRecipes", "RegisterClayFormingRecipe", true),
            new(SpecialistFamily.Barrel, "barrel", "recipes/barrel/", "barrelrecipes", "Vintagestory.GameContent.BarrelRecipe", "BarrelRecipes", "RegisterBarrelRecipe", false),
            new(SpecialistFamily.Cooking, "cooking", "recipes/cooking/", "cookingrecipes", "Vintagestory.GameContent.CookingRecipe", "CookingRecipes", "RegisterCookingRecipe", false),
            new(SpecialistFamily.Alloy, "alloy", "recipes/alloy/", "alloyrecipes", "Vintagestory.GameContent.AlloyRecipe", "MetalAlloys", "RegisterMetalAlloy", false),
        };

        internal static SpecialistFamilyMeta MetaOf(SpecialistFamily f) => SpecialistFamilies[(int)f];

        internal static bool IsSpecialistRecipe(AssetLocation loc) =>
            loc != null && TryGetSpecialistFamily(loc, out _);

        internal static bool TryGetSpecialistFamily(AssetLocation loc, out SpecialistFamily family)
        {
            if (loc?.Path != null && loc.Path.EndsWith(".json", StringComparison.Ordinal))
            {
                foreach (var m in SpecialistFamilies)
                {
                    if (loc.Path.StartsWith(m.Folder, StringComparison.Ordinal))
                    {
                        family = m.Family;
                        return true;
                    }
                }
            }
            family = default;
            return false;
        }

        internal static bool TryParseSpecialistFamily(string name, out SpecialistFamily family)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                foreach (var m in SpecialistFamilies)
                {
                    if (string.Equals(m.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        family = m.Family;
                        return true;
                    }
                }
            }
            family = default;
            return false;
        }

        // ------------------------------------------------------------ reflection over VSSurvivalMod

        static class SR
        {
            static Assembly bound;
            internal static readonly Type[] RecipeTypes = new Type[SpecialistFamilies.Length];
            internal static readonly FieldInfo[] ListFields = new FieldInfo[SpecialistFamilies.Length];
            internal static readonly MethodInfo[] RegisterMethods = new MethodInfo[SpecialistFamilies.Length];

            internal static Type RecipeLoaderType, RecipeRegistrySystemType;
            internal static MethodInfo LoadRecipeMethod, LoadCookingMethod;
            internal static FieldInfo RegistryApiField;

            internal static FieldInfo SmithCodeField;
            internal static PropertyInfo BarrelOutputProp, BarrelSealHoursProp, BarrelCodeProp, BarrelIngredientsProp;
            internal static MethodInfo BarrelMatchesMethod;
            internal static FieldInfo BarrelIngConsumeQtyField;

            internal static FieldInfo CookCodeField, CookIngredientsField, CookEnabledField, CookShapeField,
                CookPerishableField, CookCooksIntoField, CookIsFoodField;
            internal static FieldInfo CookIngCodeField, CookIngMinField, CookIngMaxField, CookIngPortionField, CookIngValidStacksField;
            internal static FieldInfo CookStackCookedField;
            internal static MethodInfo CookResolveMethod, CookMatchesMethod;

            internal static FieldInfo AlloyIngredientsField, AlloyOutputField, AlloyEnabledField;
            internal static FieldInfo AlloyIngMinRatioField, AlloyIngMaxRatioField;
            internal static MethodInfo AlloyResolveMethod, AlloyMatchesMethod;

            internal static Type BeAnvilType, BeClayFormType, BeKnappingType, BeBarrelType, BeFirepitType,
                BeMealType, BeCookedContainerType, BlockCookingContainerType;
            internal static FieldInfo AnvilSelectedIdField, AnvilWorkItemField, AnvilReturnCancelField;
            internal static FieldInfo ClaySelectedIdField, ClaySelectedRecipeField, ClayWorkItemField, ClayBaseMatField;
            internal static MethodInfo ClayRegenMeshMethod;
            internal static FieldInfo KnapSelectedIdField;
            internal static FieldInfo BarrelSealedField, BarrelCurrentRecipeField, BarrelCurrentOutSizeField;
            internal static MethodInfo BarrelFindMatchingMethod;
            internal static FieldInfo FirepitCookTimeField, FirepitInventoryField;
            internal static MethodInfo ContainerGetCookingStacksMethod;
            internal static PropertyInfo MealRecipeCodeProp, CookedRecipeCodeProp;

            internal static Type HandbookSystemType, GuiHandbookType, HandbookPageType, MealPageType, ItemPageType, HistoryElemType;
            internal static FieldInfo HandbookDialogField, HandbookPageNumberField, DialogAllPagesField, DialogPageNumMapField, DialogHistoryField,
                MealPageRecipeField, MealPageIsPieField, MealPageCachedNutritionField, MealPageCachedIngredientsField, ItemPageStackField, HistoryPageField,
                BarrelCurrentMeshField;
            internal static PropertyInfo HandbookPageCodeProp, HandbookPageVisibleProp;
            internal static MethodInfo HandbookPageDisposeMethod, DialogReloadPageMethod, DialogFilterItemsMethod, HandbookCacheMealMethod;
            internal static ConstructorInfo MealPageCtor;

            internal static Assembly SurvivalAssembly() =>
                AppDomain.CurrentDomain.GetAssemblies().LastOrDefault(a => a.GetName().Name == "VSSurvivalMod");

            internal static bool EnsureBound(Assembly asm = null)
            {
                asm ??= SurvivalAssembly();
                if (asm == null) return false;
                if (ReferenceEquals(bound, asm)) return true;

                RecipeLoaderType = EngineAccess.TypeIn(asm, "Vintagestory.ServerMods.RecipeLoader");
                RecipeRegistrySystemType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.RecipeRegistrySystem");
                LoadRecipeMethod = EngineAccess.Method(RecipeLoaderType, "LoadRecipe");
                LoadCookingMethod = EngineAccess.Method(RecipeRegistrySystemType, "loadRecipe");
                RegistryApiField = EngineAccess.Field(RecipeRegistrySystemType, "api");

                foreach (var m in SpecialistFamilies)
                {
                    int i = (int)m.Family;
                    RecipeTypes[i] = EngineAccess.TypeIn(asm, m.TypeName);
                    ListFields[i] = EngineAccess.Field(RecipeRegistrySystemType, m.ListField);
                    RegisterMethods[i] = EngineAccess.Method(RecipeRegistrySystemType, m.RegisterMethod);
                }

                SmithCodeField = EngineAccess.Field(RecipeTypes[(int)SpecialistFamily.Smithing], "Code");

                var barrel = RecipeTypes[(int)SpecialistFamily.Barrel];
                BarrelOutputProp = EngineAccess.Property(barrel, "Output");
                BarrelSealHoursProp = EngineAccess.Property(barrel, "SealHours");
                BarrelCodeProp = EngineAccess.Property(barrel, "Code");
                BarrelIngredientsProp = EngineAccess.Property(barrel, "Ingredients");
                BarrelMatchesMethod = EngineAccess.Method(barrel, "Matches", new[] { typeof(ItemSlot[]), typeof(int).MakeByRefType() });
                BarrelIngConsumeQtyField = EngineAccess.Field(EngineAccess.TypeIn(asm, "Vintagestory.GameContent.BarrelRecipeIngredient"), "ConsumeQuantity");

                var cook = RecipeTypes[(int)SpecialistFamily.Cooking];
                CookCodeField = EngineAccess.Field(cook, "Code");
                CookIngredientsField = EngineAccess.Field(cook, "Ingredients");
                CookEnabledField = EngineAccess.Field(cook, "Enabled");
                CookShapeField = EngineAccess.Field(cook, "Shape");
                CookPerishableField = EngineAccess.Field(cook, "PerishableProps");
                CookCooksIntoField = EngineAccess.Field(cook, "CooksInto");
                CookIsFoodField = EngineAccess.Field(cook, "IsFood");
                CookResolveMethod = EngineAccess.Method(cook, "Resolve", new[] { typeof(IServerWorldAccessor), typeof(string) });
                CookMatchesMethod = EngineAccess.Method(cook, "Matches", new[] { typeof(ItemStack[]) });

                var cookIng = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.CookingRecipeIngredient");
                CookIngCodeField = EngineAccess.Field(cookIng, "Code");
                CookIngMinField = EngineAccess.Field(cookIng, "MinQuantity");
                CookIngMaxField = EngineAccess.Field(cookIng, "MaxQuantity");
                CookIngPortionField = EngineAccess.Field(cookIng, "PortionSizeLitres");
                CookIngValidStacksField = EngineAccess.Field(cookIng, "ValidStacks");
                CookStackCookedField = EngineAccess.Field(EngineAccess.TypeIn(asm, "Vintagestory.GameContent.CookingRecipeStack"), "CookedStack");

                var alloy = RecipeTypes[(int)SpecialistFamily.Alloy];
                AlloyIngredientsField = EngineAccess.Field(alloy, "Ingredients");
                AlloyOutputField = EngineAccess.Field(alloy, "Output");
                AlloyEnabledField = EngineAccess.Field(alloy, "Enabled");
                AlloyResolveMethod = EngineAccess.Method(alloy, "Resolve", new[] { typeof(IServerWorldAccessor), typeof(string) });
                AlloyMatchesMethod = EngineAccess.Method(alloy, "Matches", new[] { typeof(ItemStack[]), typeof(bool) });
                var alloyIng = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.MetalAlloyIngredient");
                AlloyIngMinRatioField = EngineAccess.Field(alloyIng, "MinRatio");
                AlloyIngMaxRatioField = EngineAccess.Field(alloyIng, "MaxRatio");

                BeAnvilType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.BlockEntityAnvil");
                AnvilSelectedIdField = EngineAccess.Field(BeAnvilType, "SelectedRecipeId");
                AnvilWorkItemField = EngineAccess.Field(BeAnvilType, "workItemStack");
                AnvilReturnCancelField = EngineAccess.Field(BeAnvilType, "returnOnCancelStack");

                BeClayFormType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.BlockEntityClayForm");
                ClaySelectedIdField = EngineAccess.Field(BeClayFormType, "selectedRecipeId");
                ClaySelectedRecipeField = EngineAccess.Field(BeClayFormType, "selectedRecipe");
                ClayWorkItemField = EngineAccess.Field(BeClayFormType, "workItemStack");
                ClayBaseMatField = EngineAccess.Field(BeClayFormType, "baseMaterial");
                ClayRegenMeshMethod = EngineAccess.Method(BeClayFormType, "RegenMeshForNextLayer");

                BeKnappingType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.BlockEntityKnappingSurface");
                KnapSelectedIdField = EngineAccess.Field(BeKnappingType, "selectedRecipeId");

                BeBarrelType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.BlockEntityBarrel");
                BarrelSealedField = EngineAccess.Field(BeBarrelType, "Sealed");
                BarrelCurrentRecipeField = EngineAccess.Field(BeBarrelType, "CurrentRecipe");
                BarrelCurrentOutSizeField = EngineAccess.Field(BeBarrelType, "CurrentOutSize");
                BarrelCurrentMeshField = EngineAccess.Field(BeBarrelType, "currentMesh");
                BarrelFindMatchingMethod = EngineAccess.Method(BeBarrelType, "FindMatchingRecipe", Type.EmptyTypes);

                BeFirepitType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.BlockEntityFirepit");
                FirepitCookTimeField = EngineAccess.Field(BeFirepitType, "inputStackCookingTime");
                FirepitInventoryField = EngineAccess.Field(BeFirepitType, "inventory");

                BlockCookingContainerType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.BlockCookingContainer");
                ContainerGetCookingStacksMethod = EngineAccess.Method(BlockCookingContainerType, "GetCookingStacks");

                BeMealType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.BlockEntityMeal");
                MealRecipeCodeProp = EngineAccess.Property(BeMealType, "RecipeCode");
                BeCookedContainerType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.BlockEntityCookedContainer");
                CookedRecipeCodeProp = EngineAccess.Property(BeCookedContainerType, "RecipeCode");

                HandbookSystemType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.ModSystemSurvivalHandbook");
                GuiHandbookType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.GuiDialogHandbook");
                HandbookPageType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.GuiHandbookPage");
                MealPageType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.GuiHandbookMealRecipePage");
                ItemPageType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.GuiHandbookItemStackPage");
                HistoryElemType = EngineAccess.TypeIn(asm, "Vintagestory.GameContent.BrowseHistoryElement");
                HandbookDialogField = EngineAccess.Field(HandbookSystemType, "dialog");
                HandbookPageNumberField = EngineAccess.Field(HandbookPageType, "PageNumber");
                HandbookPageCodeProp = EngineAccess.Property(HandbookPageType, "PageCode");
                HandbookPageVisibleProp = EngineAccess.Property(HandbookPageType, "Visible");
                HandbookPageDisposeMethod = EngineAccess.Method(HandbookPageType, "Dispose");
                HandbookCacheMealMethod = EngineAccess.Method(HandbookSystemType, "CreateCachedMealRecipeStacks");
                DialogAllPagesField = EngineAccess.Field(GuiHandbookType, "allHandbookPages");
                DialogPageNumMapField = EngineAccess.Field(GuiHandbookType, "pageNumberByPageCode");
                DialogHistoryField = EngineAccess.Field(GuiHandbookType, "browseHistory");
                DialogReloadPageMethod = EngineAccess.Method(GuiHandbookType, "ReloadPage");
                DialogFilterItemsMethod = EngineAccess.Method(GuiHandbookType, "FilterItems");
                MealPageRecipeField = EngineAccess.Field(MealPageType, "Recipe");
                MealPageIsPieField = EngineAccess.Field(MealPageType, "isPie");
                MealPageCachedNutritionField = EngineAccess.Field(MealPageType, "cachedNutritionFacts");
                MealPageCachedIngredientsField = EngineAccess.Field(MealPageType, "cachedIngredientStacks");
                ItemPageStackField = EngineAccess.Field(ItemPageType, "Stack");
                HistoryPageField = EngineAccess.Field(HistoryElemType, "Page");
                MealPageCtor = EngineAccess.Constructor(MealPageType, new[] { typeof(ICoreClientAPI), cook, typeof(int), typeof(bool) });

                bound = asm;
                return true;
            }

            internal static object System(ICoreAPI api)
            {
                EnsureBound();
                return RecipeRegistrySystemType == null ? null : api?.ModLoader?.GetModSystem(RecipeRegistrySystemType.FullName);
            }

            internal static IList LiveList(ICoreAPI api, GameMain world, SpecialistFamily f)
            {
                int i = (int)f;
                var sys = System(api) ?? throw new InvalidOperationException("RecipeRegistrySystem is unavailable.");
                var sysList = (IList)ListFields[i].GetValue(sys);
                var reg = world.GetRecipeRegistry(MetaOf(f).RegistryKey);
                var regList = (IList)EngineAccess.Field(reg.GetType(), "Recipes").GetValue(reg);
                if (!ReferenceEquals(sysList, regList))
                    throw new InvalidOperationException($"Registry list instance mismatch for {MetaOf(f).Name}.");
                return sysList;
            }

            internal static IList CreateTempList(SpecialistFamily f) =>
                (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(RecipeTypes[(int)f]));

            internal static RecipeRegistryBase CreateRegistry(SpecialistFamily f, IList list = null)
            {
                var regType = typeof(RecipeRegistryGeneric<>).MakeGenericType(RecipeTypes[(int)f]);
                return (RecipeRegistryBase)(list == null ? Activator.CreateInstance(regType) : Activator.CreateInstance(regType, list));
            }
        }

        // ------------------------------------------------------------ per-world provenance ledger

        internal sealed class RecipeEntry
        {
            public object Recipe;
            public string Owner;
            public SpecialistFamily Family;
            public AssetLocation SourceFile;
            public string Identity;
            public int RecipeId;
            public int VariantOrdinal;
            public string SmithCode;

            public RecipeEntry CloneWith(object recipe) => new()
            {
                Recipe = recipe,
                Owner = Owner,
                Family = Family,
                SourceFile = SourceFile,
                Identity = Identity,
                RecipeId = RecipeId,
                VariantOrdinal = VariantOrdinal,
                SmithCode = SmithCode
            };
        }

        internal sealed class FamilyState
        {
            public readonly List<RecipeEntry> Entries = new();
            public readonly List<RecipeEntry> StartupBaseline = new();
            public readonly Dictionary<(string Owner, AssetLocation SourceFile, string Identity, int Ordinal), int> RetiredIds = new();
            public int HighWaterId;
            public bool Bootstrapped;
        }

        internal sealed class WorldRecipeLedger
        {
            public readonly FamilyState[] Families = Enumerable.Range(0, SpecialistFamilies.Length).Select(_ => new FamilyState()).ToArray();
        }

        static readonly ConditionalWeakTable<object, WorldRecipeLedger> ledgers = new();
        static WorldRecipeLedger LedgerOf(object world) => world == null ? null : ledgers.GetOrCreateValue(world);

        // ------------------------------------------------------------ read-only startup provenance hooks

        static readonly object patchLock = new();
        static readonly HashSet<Assembly> patchedAssemblies = new();
        [ThreadStatic] static AssetLocation activeRecipeFile;
        static readonly ConditionalWeakTable<object, AssetLocation> alloyResolvedFile = new();

        internal static void InstallSpecialistRecipeHooks(Harmony harmony, Assembly asm = null)
        {
            if (harmony == null || !EngineAccess.Has("Live recipes")) return;
            asm ??= SR.SurvivalAssembly();
            if (asm == null) return;
            lock (patchLock)
            {
                if (!patchedAssemblies.Add(asm)) return;
                SR.EnsureBound(asm);
                harmony.Patch(SR.LoadRecipeMethod,
                    prefix: new HarmonyMethod(typeof(LiveContent), nameof(BeforeLoadRecipe)),
                    finalizer: new HarmonyMethod(typeof(LiveContent), nameof(AfterLoadRecipe)));
                harmony.Patch(SR.LoadCookingMethod,
                    prefix: new HarmonyMethod(typeof(LiveContent), nameof(BeforeLoadCooking)),
                    finalizer: new HarmonyMethod(typeof(LiveContent), nameof(AfterLoadCooking)));
                harmony.Patch(SR.AlloyResolveMethod,
                    postfix: new HarmonyMethod(typeof(LiveContent), nameof(AfterAlloyResolve)));
                foreach (var m in SpecialistFamilies)
                {
                    var postfix = m.Family switch
                    {
                        SpecialistFamily.Smithing => nameof(AfterRegSmithing),
                        SpecialistFamily.Knapping => nameof(AfterRegKnapping),
                        SpecialistFamily.ClayForming => nameof(AfterRegClayForming),
                        SpecialistFamily.Barrel => nameof(AfterRegBarrel),
                        SpecialistFamily.Cooking => nameof(AfterRegCooking),
                        _ => nameof(AfterRegAlloy)
                    };
                    harmony.Patch(SR.RegisterMethods[(int)m.Family], postfix: new HarmonyMethod(typeof(LiveContent), postfix));
                }
            }
        }

        static void BeforeLoadRecipe(AssetLocation assetLocation, out AssetLocation __state)
        {
            __state = activeRecipeFile;
            activeRecipeFile = assetLocation;
        }

        static void AfterLoadRecipe(AssetLocation __state) => activeRecipeFile = __state;

        static void BeforeLoadCooking(AssetLocation loc, out AssetLocation __state)
        {
            __state = activeRecipeFile;
            activeRecipeFile = loc;
        }

        static void AfterLoadCooking(AssetLocation __state) => activeRecipeFile = __state;

        static void AfterAlloyResolve(object __instance, string sourceForErrorLogging)
        {
            const string prefix = "alloy recipe ";
            if (__instance != null && sourceForErrorLogging != null && sourceForErrorLogging.StartsWith(prefix, StringComparison.Ordinal))
            {
                var loc = new AssetLocation(sourceForErrorLogging[prefix.Length..].Trim());
                alloyResolvedFile.AddOrUpdate(__instance, loc);
            }
        }

        static void AfterRegSmithing(object __instance, object recipe) => RecordStartup(__instance, SpecialistFamily.Smithing, recipe);
        static void AfterRegKnapping(object __instance, object recipe) => RecordStartup(__instance, SpecialistFamily.Knapping, recipe);
        static void AfterRegClayForming(object __instance, object recipe) => RecordStartup(__instance, SpecialistFamily.ClayForming, recipe);
        static void AfterRegBarrel(object __instance, object recipe) => RecordStartup(__instance, SpecialistFamily.Barrel, recipe);
        static void AfterRegCooking(object __instance, object recipe) => RecordStartup(__instance, SpecialistFamily.Cooking, recipe);
        static void AfterRegAlloy(object __instance, object alloy) => RecordStartup(__instance, SpecialistFamily.Alloy, alloy);

        static void RecordStartup(object sys, SpecialistFamily family, object recipe)
        {
            if (sys == null || recipe == null) return;
            if (SR.RegistryApiField?.GetValue(sys) is not ICoreServerAPI sapi) return;
            var world = sapi.World;
            var sourceFile = activeRecipeFile;
            if (sourceFile == null && family == SpecialistFamily.Alloy) alloyResolvedFile.TryGetValue(recipe, out sourceFile);
            string owner = sourceFile == null ? "<code-registered>" : ResolveAssetOwner(sapi, sourceFile);
            var ledger = LedgerOf(world);
            var fs = ledger.Families[(int)family];
            int id = MetaOf(family).HasRecipeId ? ((RecipeBase)recipe).RecipeId : 0;
            string smithCode = family == SpecialistFamily.Smithing ? (SR.SmithCodeField.GetValue(recipe) as AssetLocation)?.ToString() : null;
            string identity = IdentityOf(family, recipe, smithCode);
            int ordinal = fs.Entries.Count(e => string.Equals(e.Owner, owner, StringComparison.OrdinalIgnoreCase) &&
                Equals(e.SourceFile, sourceFile) && e.Identity == identity);
            var entry = new RecipeEntry
            {
                Recipe = recipe,
                Owner = owner,
                Family = family,
                SourceFile = sourceFile,
                Identity = identity,
                RecipeId = id,
                VariantOrdinal = ordinal,
                SmithCode = smithCode
            };
            fs.Entries.Add(entry);
            fs.StartupBaseline.Add(entry);
            if (id > fs.HighWaterId) fs.HighWaterId = id;
            fs.Bootstrapped = true;
        }

        static bool SamePath(string a, string b) =>
            !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
            string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

        internal static string ResolveAssetOwner(ICoreAPI api, AssetLocation loc)
        {
            var am = (AssetManager)api.Assets;
            if (!am.Assets.TryGetValue(loc, out var raw) || raw is not Asset { Origin: { } origin })
                return "<unknown:" + loc.Domain + ">";
            return ResolveOriginOwner(api, loc, origin);
        }

        internal static string ResolveOriginOwner(ICoreAPI api, AssetLocation loc, IAssetOrigin origin)
        {
            if (origin == null) return "<unknown:" + loc.Domain + ">";
            if (origin is GameOrigin) return "game";
            if (origin is PathOrigin po) return po.Domain;
            string originPath = origin.OriginPath;
            foreach (var mc in ((ModLoader)api.ModLoader).Mods.OfType<ModContainer>())
            {
                if (mc.FolderPath != null && SamePath(originPath, Path.Combine(mc.FolderPath, "assets")) && mc.Info?.ModID != null)
                    return mc.Info.ModID;
            }
            foreach (var r in WorldMods.Members)
            {
                if (r.Id != null && SamePath(originPath, Path.Combine(ModHost.StagedOf(r.Name), "assets")))
                    return r.Id;
            }
            return loc.Domain;
        }

        // ------------------------------------------------------------ identity & normalization

        internal static string IdentityOf(SpecialistFamily f, object recipe, string smithCode = null)
        {
            switch (f)
            {
                case SpecialistFamily.Smithing:
                {
                    var code = smithCode ?? (SR.SmithCodeField.GetValue(recipe) as AssetLocation)?.ToString();
                    if (!string.IsNullOrWhiteSpace(code)) return "smith:" + code.ToLowerInvariant();
                    var lv = (LayeredVoxelRecipe)recipe;
                    return $"voxel:{lv.Name}|{lv.Ingredient?.Code}|{lv.Output?.Code}".ToLowerInvariant();
                }
                case SpecialistFamily.Knapping:
                case SpecialistFamily.ClayForming:
                {
                    var lv = (LayeredVoxelRecipe)recipe;
                    return $"voxel:{lv.Name}|{lv.Ingredient?.Code}|{lv.Output?.Code}".ToLowerInvariant();
                }
                case SpecialistFamily.Barrel:
                    return "barrel:" + ((string)SR.BarrelCodeProp.GetValue(recipe) ?? "");
                case SpecialistFamily.Cooking:
                    return "cooking:" + ((string)SR.CookCodeField.GetValue(recipe) ?? "");
                case SpecialistFamily.Alloy:
                {
                    var output = (JsonItemStack)SR.AlloyOutputField.GetValue(recipe);
                    var ings = ((Array)SR.AlloyIngredientsField.GetValue(recipe)).Cast<JsonItemStack>()
                        .Select(i => $"{i.Type}:{i.Code}:{SR.AlloyIngMinRatioField.GetValue(i)}:{SR.AlloyIngMaxRatioField.GetValue(i)}")
                        .OrderBy(s => s, StringComparer.Ordinal);
                    return $"alloy:{output?.Code}*{output?.StackSize}|{string.Join(",", ings)}".ToLowerInvariant();
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(f));
            }
        }

        internal static bool IsFixedStartupOwner(string owner) =>
            string.Equals(owner, "game", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(owner, "creative", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(owner, "survival", StringComparison.OrdinalIgnoreCase) ||
            owner is "<code-registered>" or "<startup>";

        // ------------------------------------------------------------ packet transport for client mirror

        internal sealed class SpecialistFamilyPacket
        {
            public SpecialistFamily Family;
            public string Owner;
            public HashSet<AssetLocation> ReplacedFiles = new();
            public HashSet<AssetLocation> PatchedFiles = new();
            public List<RecipeEntry> Meta = new();
            public byte[] Data;
            public int Count;
            public List<(RecipeEntry Meta, int ServerIndex)> ServerApplied = new();
        }

        static void EnsureServerSeeded(ICoreServerAPI sapi, ServerMain server)
        {
            var ledger = LedgerOf(server);
            foreach (var m in SpecialistFamilies)
            {
                var fs = ledger.Families[(int)m.Family];
                var live = SR.LiveList(sapi, server, m.Family);
                if (!fs.Bootstrapped)
                {
                    for (int i = 0; i < live.Count; i++)
                    {
                        var r = live[i];
                        int id = m.HasRecipeId ? ((RecipeBase)r).RecipeId : 0;
                        string sc = m.Family == SpecialistFamily.Smithing ? (SR.SmithCodeField.GetValue(r) as AssetLocation)?.ToString() : null;
                        var entry = new RecipeEntry
                        {
                            Recipe = r,
                            Owner = "<startup>",
                            Family = m.Family,
                            SourceFile = null,
                            Identity = IdentityOf(m.Family, r, sc),
                            RecipeId = id,
                            SmithCode = sc
                        };
                        fs.Entries.Add(entry);
                        fs.StartupBaseline.Add(entry);
                        if (id > fs.HighWaterId) fs.HighWaterId = id;
                    }
                    fs.Bootstrapped = true;
                }
            }
        }

        static void EnsureClientBootstrapped(ClientMain game, WorldRecipeLedger serverLedger)
        {
            var clientLedger = LedgerOf(game);
            foreach (var m in SpecialistFamilies)
            {
                var cs = clientLedger.Families[(int)m.Family];
                if (cs.Bootstrapped) continue;
                var ss = serverLedger.Families[(int)m.Family];
                var clientList = SR.LiveList(game.Api, game, m.Family);
                if (clientList.Count < ss.StartupBaseline.Count)
                    throw new InvalidOperationException($"Client {m.Name} recipe baseline shorter than server ({clientList.Count} < {ss.StartupBaseline.Count}).");
                for (int i = 0; i < ss.StartupBaseline.Count; i++)
                {
                    var expected = ss.StartupBaseline[i];
                    var actual = clientList[i];
                    if (!ClientBaselineEntryMatches(m.Family, expected, actual))
                        throw new InvalidOperationException($"Client {m.Name} startup baseline differs at index {i} ({expected.Identity}).");
                    var entry = expected.CloneWith(actual);
                    cs.Entries.Add(entry);
                    cs.StartupBaseline.Add(entry);
                }
                cs.HighWaterId = ss.HighWaterId;
                cs.Bootstrapped = true;
            }
        }

        static bool ClientBaselineEntryMatches(SpecialistFamily f, RecipeEntry expected, object actual)
        {
            if (actual == null) return false;
            if (MetaOf(f).HasRecipeId)
            {
                var eb = (RecipeBase)expected.Recipe;
                var ab = (RecipeBase)actual;
                if (eb.RecipeId != ab.RecipeId || eb.Name != ab.Name ||
                    !Equals(eb.RecipeOutput?.ResolvedItemStack?.Collectible?.Code, ab.RecipeOutput?.ResolvedItemStack?.Collectible?.Code))
                    return false;
                return f != SpecialistFamily.Smithing ||
                    ((LayeredVoxelRecipe)eb).Ingredient?.Code == ((LayeredVoxelRecipe)ab).Ingredient?.Code;
            }
            if (f == SpecialistFamily.Barrel)
                return Equals(SR.BarrelCodeProp.GetValue(expected.Recipe), SR.BarrelCodeProp.GetValue(actual));
            if (f == SpecialistFamily.Cooking)
                return Equals(SR.CookCodeField.GetValue(expected.Recipe), SR.CookCodeField.GetValue(actual));
            var eo = (JsonItemStack)SR.AlloyOutputField.GetValue(expected.Recipe);
            var ao = (JsonItemStack)SR.AlloyOutputField.GetValue(actual);
            return Equals(eo?.Code, ao?.Code) && eo?.StackSize == ao?.StackSize &&
                ((Array)SR.AlloyIngredientsField.GetValue(expected.Recipe)).Length ==
                ((Array)SR.AlloyIngredientsField.GetValue(actual)).Length;
        }

        // ------------------------------------------------------------ parsing & validation

        static List<(RecipeEntry Meta, object Recipe)> ParseSpecialistFile(
            ICoreServerAPI sapi, SpecialistFamily f, string owner, AssetLocation loc, byte[] bytes)
        {
            try
            {
                var results = new List<(RecipeEntry Meta, object Recipe)>();
                var text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
                var token = JsonUtil.ToObject<JToken>(text, loc.Domain);
                if (token == null) throw new FormatException("Recipe file is empty or null.");
                var serializer = JsonUtil.CreateSerializerForDomain(loc.Domain);

                if (f == SpecialistFamily.Alloy)
                {
                    if (token is not JObject jo) throw new FormatException("Alloy recipe files must contain a JSON object.");
                    var recipe = jo.ToObject(SR.RecipeTypes[(int)f], serializer);
                    if (recipe == null) throw new FormatException("Alloy recipe could not be parsed.");
                    if ((bool)SR.AlloyEnabledField.GetValue(recipe))
                    {
                        ValidateAndResolveAlloy(sapi.World, loc, recipe);
                        results.Add((BuildMeta(f, owner, loc, recipe, results), recipe));
                    }
                    return results;
                }

                JObject[] objects = token switch
                {
                    JObject single => new[] { single },
                    JArray arr => arr.Select(el => el as JObject ?? throw new FormatException("Array recipe member must be a JSON object.")).ToArray(),
                    _ => throw new FormatException("Recipe file must contain a JSON object or non-empty JSON array.")
                };
                if (objects.Length == 0) throw new FormatException("Empty recipe list. Delete the file to remove its recipes.");

                if (f == SpecialistFamily.Cooking)
                {
                    foreach (var jo in objects)
                    {
                        var recipe = jo.ToObject(SR.RecipeTypes[(int)f], serializer);
                        if (recipe == null) throw new FormatException("Cooking recipe could not be parsed.");
                        if ((bool)SR.CookEnabledField.GetValue(recipe))
                        {
                            ValidateAndResolveCooking(sapi.World, loc, recipe);
                            results.Add((BuildMeta(f, owner, loc, recipe, results), recipe));
                        }
                    }
                    return results;
                }

                bool classExclusive = sapi.World.Config.GetBool("classExclusiveRecipes", true);
                var recipeType = SR.RecipeTypes[(int)f];
                var temp = SR.CreateTempList(f);
                Action<IRecipeBase> collect = r => temp.Add(r);

                foreach (var jo in objects)
                {
                    var recipe = (IRecipeBase)jo.ToObject(recipeType, serializer);
                    if (recipe == null) throw new FormatException("Recipe could not be parsed.");
                    if (!recipe.Enabled) continue;

                    if (recipe is LayeredVoxelRecipe lv) PreValidateVoxelRecipe(lv);
                    else if (f == SpecialistFamily.Barrel) PreValidateBarrelRecipe(recipe);

                    int before = temp.Count;
                    var args = new object[] { sapi, loc, recipe, classExclusive, collect, 0, 0 };
                    SR.LoadRecipeMethod.Invoke(null, args);
                    if (temp.Count == before || (int)args[6] != 0)
                        throw new FormatException($"A {MetaOf(f).Name} recipe did not resolve. Check its ingredients, output, and pattern.");

                    for (int i = before; i < temp.Count; i++)
                    {
                        var expanded = temp[i];
                        if (expanded is LayeredVoxelRecipe elv) PostValidateVoxelRecipe(elv);
                        else if (f == SpecialistFamily.Barrel) PostValidateBarrelRecipe(sapi.World, expanded);
                        results.Add((BuildMeta(f, owner, loc, expanded, results), expanded));
                    }
                }
                return results;
            }
            catch (Exception e) when (e is not Failures.FileError)
            {
                throw new Failures.FileError(loc.ToString(), e is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e);
            }
        }

        static RecipeEntry BuildMeta(SpecialistFamily f, string owner, AssetLocation loc, object recipe, List<(RecipeEntry Meta, object Recipe)> soFar)
        {
            string smithCode = f == SpecialistFamily.Smithing ? (SR.SmithCodeField.GetValue(recipe) as AssetLocation)?.ToString() : null;
            string identity = IdentityOf(f, recipe, smithCode);
            int ordinal = soFar.Count(x => x.Meta.Identity == identity);
            return new RecipeEntry
            {
                Recipe = recipe,
                Owner = owner,
                Family = f,
                SourceFile = loc,
                Identity = identity,
                VariantOrdinal = ordinal,
                SmithCode = smithCode
            };
        }

        static void PreValidateVoxelRecipe(LayeredVoxelRecipe lv)
        {
            if (lv.Pattern == null || lv.Pattern.Length == 0 || lv.Pattern.Length > lv.QuantityLayers)
                throw new FormatException($"Voxel pattern must have 1..{lv.QuantityLayers} layers.");
            int? h = null, w = null;
            foreach (var layer in lv.Pattern)
            {
                if (layer == null || layer.Length == 0 || layer.Length > 16)
                    throw new FormatException("Voxel pattern layer is empty or exceeds 16 rows.");
                h ??= layer.Length;
                if (layer.Length != h.Value) throw new FormatException("Voxel pattern layer heights must match.");
                foreach (var row in layer)
                {
                    if (string.IsNullOrEmpty(row) || row.Length > 16)
                        throw new FormatException("Voxel pattern row is empty or exceeds 16 columns.");
                    w ??= row.Length;
                    if (row.Length != w.Value) throw new FormatException("Voxel pattern row lengths must match.");
                }
            }
            if (lv.Ingredient == null || lv.Output == null)
                throw new FormatException("Voxel recipe requires ingredient and output.");
        }

        static void PostValidateVoxelRecipe(LayeredVoxelRecipe lv)
        {
            if (lv.Ingredient?.ResolvedItemStack?.Collectible == null || lv.Ingredient.ResolvedItemStack.Collectible.IsMissing)
                throw new FormatException($"Unresolved voxel ingredient '{lv.Ingredient?.Code}'.");
            if (lv.Output?.ResolvedItemstack?.Collectible == null || lv.Output.ResolvedItemstack.Collectible.IsMissing || lv.Output.StackSize <= 0)
                throw new FormatException($"Unresolved or invalid voxel output '{lv.Output?.Code}'.");
            if (lv.Voxels == null || !lv.Voxels.Cast<bool>().Any(v => v))
                throw new FormatException("Voxel pattern must fill at least one voxel.");
        }

        static void PreValidateBarrelRecipe(IRecipeBase recipe)
        {
            var code = SR.BarrelCodeProp.GetValue(recipe) as string;
            if (string.IsNullOrWhiteSpace(code))
                throw new FormatException("Barrel recipe requires a non-empty code.");
            var ings = SR.BarrelIngredientsProp.GetValue(recipe) as Array;
            var output = SR.BarrelOutputProp.GetValue(recipe) as JsonItemStack;
            if (ings == null || ings.Length == 0 || output == null)
                throw new FormatException($"Barrel recipe '{code}' requires ingredients and output.");
            double seal = (double)SR.BarrelSealHoursProp.GetValue(recipe);
            if (!double.IsFinite(seal) || seal < 0)
                throw new FormatException($"Barrel recipe '{code}' has invalid sealHours.");
        }

        static void PostValidateBarrelRecipe(IWorldAccessor world, object recipe)
        {
            var code = (string)SR.BarrelCodeProp.GetValue(recipe);
            var ings = (Array)SR.BarrelIngredientsProp.GetValue(recipe);
            foreach (CraftingRecipeIngredient ing in ings)
            {
                if (ing.ResolvedItemStack?.Collectible == null || ing.ResolvedItemStack.Collectible.IsMissing || ing.Quantity <= 0)
                    throw new FormatException($"Barrel recipe '{code}' has unresolved ingredient '{ing.Code}'.");
                if (SR.BarrelIngConsumeQtyField.GetValue(ing) is int consume && (consume < 0 || consume > ing.Quantity))
                    throw new FormatException($"Barrel recipe '{code}' has invalid ConsumeQuantity ({consume}) vs Quantity ({ing.Quantity}).");
            }
            var output = (JsonItemStack)SR.BarrelOutputProp.GetValue(recipe);
            if (output?.ResolvedItemstack?.Collectible == null || output.ResolvedItemstack.Collectible.IsMissing || output.StackSize <= 0)
                throw new FormatException($"Barrel recipe '{code}' has unresolved or invalid output '{output?.Code}'.");
        }

        static void ValidateAndResolveCooking(IServerWorldAccessor world, AssetLocation loc, object recipe)
        {
            var code = SR.CookCodeField.GetValue(recipe) as string;
            if (string.IsNullOrWhiteSpace(code))
                throw new FormatException("Cooking recipe requires a non-empty code.");
            var ings = SR.CookIngredientsField.GetValue(recipe) as Array;
            if (ings == null || ings.Length == 0)
                throw new FormatException($"Cooking recipe '{code}' requires at least one ingredient.");

            var perish = SR.CookPerishableField.GetValue(recipe) as TransitionableProperties;
            if (perish == null || perish.FreshHours == null || perish.TransitionHours == null ||
                !float.IsFinite(perish.TransitionRatio) || perish.TransitionedStack?.Code == null ||
                !perish.TransitionedStack.Resolve(world, $"cooking recipe {loc} transition") ||
                perish.TransitionedStack.ResolvedItemstack?.Collectible == null ||
                perish.TransitionedStack.ResolvedItemstack.Collectible.IsMissing)
                throw new FormatException($"Cooking recipe '{code}' has invalid or unresolved perishableProps/transitionedStack.");

            var preResolveCounts = new int[ings.Length];
            int idx = 0;
            foreach (var ing in ings)
            {
                if (ing == null) throw new FormatException($"Cooking recipe '{code}' has a null ingredient.");
                string ingCode = SR.CookIngCodeField.GetValue(ing) as string;
                int minQ = (int)SR.CookIngMinField.GetValue(ing);
                int maxQ = (int)SR.CookIngMaxField.GetValue(ing);
                float portion = (float)SR.CookIngPortionField.GetValue(ing);
                var validStacks = SR.CookIngValidStacksField.GetValue(ing) as Array;
                if (string.IsNullOrWhiteSpace(ingCode) || minQ < 0 || maxQ < minQ || maxQ <= 0 ||
                    !float.IsFinite(portion) || portion < 0 || validStacks == null || validStacks.Length == 0)
                    throw new FormatException($"Cooking recipe '{code}' ingredient '{ingCode}' has invalid quantities or empty validStacks.");
                preResolveCounts[idx++] = validStacks.Length;

                foreach (JsonItemStack vs in validStacks)
                {
                    if (vs?.Code == null)
                        throw new FormatException($"Cooking recipe '{code}' ingredient '{ingCode}' has a validStack without code.");
                    if (vs.Code.Path.Contains('*'))
                    {
                        if (!world.Collectibles.Any(c => c?.Code != null && WildcardUtil.Match(vs.Code, c.Code)))
                            throw new FormatException($"Cooking recipe '{code}' wildcard ingredient '{vs.Code}' matches no collectible.");
                    }
                    else
                    {
                        if (!vs.Resolve(world, $"cooking recipe {loc} ingredient") || vs.ResolvedItemstack?.Collectible == null || vs.ResolvedItemstack.Collectible.IsMissing)
                            throw new FormatException($"Cooking recipe '{code}' ingredient stack '{vs.Code}' does not resolve.");
                    }
                    var cooked = SR.CookStackCookedField.GetValue(vs) as JsonItemStack;
                    if (cooked != null && (!cooked.Resolve(world, $"cooking recipe {loc} cookedStack") || cooked.ResolvedItemstack?.Collectible == null))
                        throw new FormatException($"Cooking recipe '{code}' cookedStack '{cooked.Code}' does not resolve.");
                }
            }

            if (SR.CookCooksIntoField.GetValue(recipe) is JsonItemStack cooksInto)
            {
                if (cooksInto.Code == null || !cooksInto.Resolve(world, $"cooking recipe {loc} cooksInto") ||
                    cooksInto.ResolvedItemstack?.Collectible == null || cooksInto.ResolvedItemstack.Collectible.IsMissing || cooksInto.StackSize <= 0)
                    throw new FormatException($"Cooking recipe '{code}' cooksInto '{cooksInto.Code}' does not resolve or has invalid quantity.");
            }

            SR.CookResolveMethod.Invoke(recipe, new object[] { world, "cooking recipe " + loc });
            for (int k = 0; k < ings.Length; k++)
            {
                var after = SR.CookIngValidStacksField.GetValue(ings.GetValue(k)) as Array;
                if (after == null || after.Length != preResolveCounts[k])
                    throw new FormatException($"Cooking recipe '{code}' dropped unresolvable ingredient stack during resolve.");
            }
        }

        static void ValidateAndResolveAlloy(IServerWorldAccessor world, AssetLocation loc, object recipe)
        {
            var ings = SR.AlloyIngredientsField.GetValue(recipe) as Array;
            var output = SR.AlloyOutputField.GetValue(recipe) as JsonItemStack;
            if (ings == null || ings.Length == 0 || output?.Code == null)
                throw new FormatException("Alloy recipe requires ingredients and output.");

            var seen = new HashSet<(EnumItemClass, int)>();
            double minSum = 0, maxSum = 0;
            foreach (JsonItemStack ing in ings)
            {
                if (ing?.Code == null) throw new FormatException("Alloy ingredient requires code.");
                float minR = (float)SR.AlloyIngMinRatioField.GetValue(ing);
                float maxR = (float)SR.AlloyIngMaxRatioField.GetValue(ing);
                if (!float.IsFinite(minR) || !float.IsFinite(maxR) || minR < 0f || maxR > 1f || minR > maxR)
                    throw new FormatException($"Alloy ingredient '{ing.Code}' has invalid ratio range [{minR}, {maxR}].");
                if (!ing.Resolve(world, "alloy recipe " + loc) || ing.ResolvedItemstack?.Collectible == null || ing.ResolvedItemstack.Collectible.IsMissing)
                    throw new FormatException($"Alloy ingredient '{ing.Code}' does not resolve.");
                var key = (ing.ResolvedItemstack.Class, ing.ResolvedItemstack.Id);
                if (!seen.Add(key))
                    throw new FormatException($"Alloy recipe contains duplicate ingredient '{ing.Code}'.");
                minSum += minR;
                maxSum += maxR;
            }
            if (minSum > 1.0001 || maxSum < 0.9999)
                throw new FormatException($"Alloy ratios cannot sum to 100% (minSum={minSum:0.###}, maxSum={maxSum:0.###}).");
            if (!output.Resolve(world, "alloy recipe " + loc) || output.ResolvedItemstack?.Collectible == null || output.ResolvedItemstack.Collectible.IsMissing || output.StackSize <= 0)
                throw new FormatException($"Alloy output '{output.Code}' does not resolve or has invalid quantity.");
        }

        // ------------------------------------------------------------ conflicts, IDs, reopen order, round-trip

        static void CheckConflicts(
            SpecialistFamily f,
            IReadOnlyList<RecipeEntry> surviving,
            IReadOnlyList<(RecipeEntry Meta, object Recipe)> incoming)
        {
            if (f == SpecialistFamily.Barrel || f == SpecialistFamily.Cooking)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in surviving)
                {
                    string c = f == SpecialistFamily.Barrel ? (string)SR.BarrelCodeProp.GetValue(e.Recipe) : (string)SR.CookCodeField.GetValue(e.Recipe);
                    if (!string.IsNullOrEmpty(c)) seen.Add(c);
                }
                foreach (var (meta, recipe) in incoming)
                {
                    string c = f == SpecialistFamily.Barrel ? (string)SR.BarrelCodeProp.GetValue(recipe) : (string)SR.CookCodeField.GetValue(recipe);
                    if (!seen.Add(c))
                        throw new InvalidOperationException($"Duplicate {MetaOf(f).Name} recipe code '{c}' in {meta.SourceFile}.");
                }
                return;
            }

            if (f == SpecialistFamily.Smithing)
            {
                var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenFallback = new HashSet<string>(StringComparer.Ordinal);
                foreach (var e in surviving)
                {
                    if (!string.IsNullOrWhiteSpace(e.SmithCode)) seenCodes.Add(e.SmithCode);
                    else seenFallback.Add(e.Identity);
                }
                foreach (var (meta, _) in incoming)
                {
                    if (!string.IsNullOrWhiteSpace(meta.SmithCode))
                    {
                        if (!seenCodes.Add(meta.SmithCode))
                            throw new InvalidOperationException($"Duplicate smithing recipe code '{meta.SmithCode}' in {meta.SourceFile}.");
                    }
                    else if (!seenFallback.Add(meta.Identity))
                    {
                        throw new InvalidOperationException($"Duplicate smithing recipe identity '{meta.Identity}' in {meta.SourceFile}.");
                    }
                }
                return;
            }

            if (f is SpecialistFamily.Knapping or SpecialistFamily.ClayForming)
            {
                var seen = new HashSet<string>(surviving.Select(e => e.Identity), StringComparer.Ordinal);
                foreach (var (meta, _) in incoming)
                    if (!seen.Add(meta.Identity))
                        throw new InvalidOperationException($"Duplicate {MetaOf(f).Name} recipe identity '{meta.Identity}' in {meta.SourceFile}.");
                return;
            }

            if (f == SpecialistFamily.Alloy)
            {
                var all = surviving.Select(e => (Src: e.SourceFile?.ToString() ?? e.Owner, Recipe: e.Recipe))
                    .Concat(incoming.Select(x => (Src: x.Meta.SourceFile.ToString(), Recipe: x.Recipe))).ToList();
                for (int i = 0; i < surviving.Count + incoming.Count; i++)
                {
                    int startJ = Math.Max(i + 1, surviving.Count);
                    for (int j = startJ; j < all.Count; j++)
                    {
                        if (AlloysOverlap(all[i].Recipe, all[j].Recipe))
                            throw new InvalidOperationException($"Conflicting alloy ratios between {all[i].Src} and {all[j].Src}.");
                    }
                }
            }
        }

        static bool AlloysOverlap(object a, object b)
        {
            static Dictionary<(EnumItemClass, int), (float Min, float Max)> Map(object alloy)
            {
                var dict = new Dictionary<(EnumItemClass, int), (float, float)>();
                foreach (JsonItemStack ing in (Array)SR.AlloyIngredientsField.GetValue(alloy))
                {
                    if (ing.ResolvedItemstack == null) continue;
                    dict[(ing.ResolvedItemstack.Class, ing.ResolvedItemstack.Id)] =
                        ((float)SR.AlloyIngMinRatioField.GetValue(ing), (float)SR.AlloyIngMaxRatioField.GetValue(ing));
                }
                return dict;
            }
            var ma = Map(a);
            var mb = Map(b);
            if (ma.Count == 0 || ma.Count != mb.Count) return false;
            double loSum = 0, hiSum = 0;
            foreach (var (k, ra) in ma)
            {
                if (!mb.TryGetValue(k, out var rb)) return false;
                float lo = Math.Max(ra.Min, rb.Min), hi = Math.Min(ra.Max, rb.Max);
                if (lo > hi + 1e-4f) return false;
                loSum += lo;
                hiSum += hi;
            }
            return loSum <= 1.0001 && hiSum >= 0.9999;
        }

        static HashSet<(string Owner, AssetLocation SourceFile, string Identity, int Ordinal)> AssignVoxelIds(
            FamilyState fs,
            IReadOnlyList<RecipeEntry> oldFileEntries,
            List<(RecipeEntry Meta, object Recipe)> incoming)
        {
            var matchedOld = new HashSet<RecipeEntry>(ReferenceEqualityComparer.Instance);
            var reclaimedKeys = new HashSet<(string Owner, AssetLocation SourceFile, string Identity, int Ordinal)>();
            int nextHigh = fs.HighWaterId;

            foreach (var (meta, recipe) in incoming)
            {
                var prev = oldFileEntries.FirstOrDefault(e =>
                    !matchedOld.Contains(e) && e.Identity == meta.Identity && e.VariantOrdinal == meta.VariantOrdinal)
                    ?? oldFileEntries.FirstOrDefault(e => !matchedOld.Contains(e) && e.Identity == meta.Identity);
                int id;
                if (prev != null)
                {
                    matchedOld.Add(prev);
                    id = prev.RecipeId;
                }
                else
                {
                    var key = (meta.Owner, meta.SourceFile, meta.Identity, meta.VariantOrdinal);
                    if (fs.RetiredIds.TryGetValue(key, out int reclaimed) && !reclaimedKeys.Contains(key))
                    {
                        id = reclaimed;
                        reclaimedKeys.Add(key);
                    }
                    else
                    {
                        id = ++nextHigh;
                    }
                }
                meta.RecipeId = id;
                ((RecipeBase)recipe).RecipeId = id;
            }
            return reclaimedKeys;
        }

        static void CheckReopenVoxelContinuity(
            ICoreServerAPI sapi,
            SpecialistFamily f,
            string editingOwner,
            HashSet<AssetLocation> touchedFiles,
            List<RecipeEntry> surviving,
            List<(RecipeEntry Meta, object Recipe)> incoming)
        {
            if (!MetaOf(f).HasRecipeId) return;

            var fixedCount = surviving.Count(e => IsFixedStartupOwner(e.Owner))
                + incoming.Count(x => IsFixedStartupOwner(x.Meta.Owner));
            var allExternal = surviving.Where(e => !IsFixedStartupOwner(e.Owner))
                .Concat(incoming.Where(x => !IsFixedStartupOwner(x.Meta.Owner)).Select(x => x.Meta)).ToList();
            if (allExternal.Count == 0) return;

            var modsSorted = ExternalModOrder(sapi, allExternal.Select(e => e.Owner).ToHashSet(StringComparer.OrdinalIgnoreCase));

            var byMod = allExternal.GroupBy(e => e.Owner, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            int predictedId = fixedCount;

            foreach (var modId in modsSorted)
            {
                if (!byMod.TryGetValue(modId, out var modEntries)) continue;
                var fileOrder = FolderOriginFileOrder(modId, MetaOf(f).Folder, touchedFiles,
                    modEntries.Where(e => e.SourceFile != null).Select(e => e.SourceFile));
                var grouped = modEntries.GroupBy(e => e.SourceFile).ToDictionary(g => g.Key, g => g.ToList());
                foreach (var srcFile in fileOrder)
                {
                    if (!grouped.TryGetValue(srcFile, out var entries)) continue;
                    foreach (var entry in entries)
                    {
                        predictedId++;
                        if (entry.RecipeId != predictedId)
                        {
                            throw new InvalidOperationException(
                                $"Cannot apply {MetaOf(f).Name} recipe edit: on world reopen, recipe '{entry.Identity}' " +
                                $"in '{entry.SourceFile}' would shift from RecipeId {entry.RecipeId} to {predictedId}. " +
                                $"Append new {MetaOf(f).Name} files after existing names or remove dependent edits before retrying.");
                        }
                    }
                }
            }
        }

        internal static List<string> ExternalModOrder(ICoreAPI api, HashSet<string> neededOwners)
        {
            var nodes = new Dictionary<string, (string FileName, List<string> Deps)>(StringComparer.OrdinalIgnoreCase);
            if (api?.ModLoader is ModLoader ml)
            {
                foreach (var mc in ml.Mods.OfType<ModContainer>())
                {
                    if (mc.Info?.ModID == null || IsFixedStartupOwner(mc.Info.ModID) || nodes.ContainsKey(mc.Info.ModID)) continue;
                    nodes[mc.Info.ModID] = (mc.FileName ?? mc.Info.ModID, mc.Info.Dependencies?.Select(d => d.ModID).ToList() ?? new List<string>());
                }
            }
            foreach (var r in WorldMods.Members)
            {
                if (string.IsNullOrEmpty(r.Id) || IsFixedStartupOwner(r.Id) || nodes.ContainsKey(r.Id)) continue;
                var deps = new List<string>();
                try
                {
                    string modInfoPath = Path.Combine(r.Src, "modinfo.json");
                    if (File.Exists(modInfoPath))
                    {
                        var mi = Newtonsoft.Json.JsonConvert.DeserializeObject<ModInfo>(File.ReadAllText(modInfoPath));
                        if (mi?.Dependencies != null) deps = mi.Dependencies.Select(d => d.ModID).ToList();
                    }
                }
                catch { }
                nodes[r.Id] = (r.Name, deps);
            }
            foreach (var o in neededOwners)
                if (!nodes.ContainsKey(o)) nodes[o] = (o, new List<string>());

            var remaining = nodes.Keys.OrderBy(k => nodes[k].FileName, StringComparer.OrdinalIgnoreCase).ToList();
            var ordered = new List<string>();
            while (remaining.Count > 0)
            {
                var batch = remaining.Where(k => nodes[k].Deps.All(d => IsFixedStartupOwner(d) || !remaining.Contains(d, StringComparer.OrdinalIgnoreCase))).ToList();
                if (batch.Count == 0) { ordered.AddRange(remaining); break; }
                ordered.AddRange(batch);
                foreach (var b in batch) remaining.Remove(b);
            }
            return ordered;
        }

        internal static List<AssetLocation> FolderOriginFileOrder(string modId, string familyFolder, HashSet<AssetLocation> _, IEnumerable<AssetLocation> entries)
        {
            var list = entries.Distinct().ToList();
            // Match FolderOrigin.ScanAssetFolderRecursive: domains sorted OrdinalIgnoreCase; within recipes/<family>/
            // subdirectories precede direct files at each directory level, each sorted OrdinalIgnoreCase.
            int Compare(AssetLocation a, AssetLocation b)
            {
                int dom = StringComparer.OrdinalIgnoreCase.Compare(a.Domain, b.Domain);
                if (dom != 0) return dom;
                var pa = a.Path.Split('/');
                var pb = b.Path.Split('/');
                int min = Math.Min(pa.Length, pb.Length);
                for (int i = 0; i < min; i++)
                {
                    bool aIsFile = i == pa.Length - 1;
                    bool bIsFile = i == pb.Length - 1;
                    if (aIsFile != bIsFile) return aIsFile ? 1 : -1;
                    int seg = StringComparer.OrdinalIgnoreCase.Compare(pa[i], pb[i]);
                    if (seg != 0) return seg;
                }
                return pa.Length.CompareTo(pb.Length);
            }
            list.Sort(Compare);
            return list;
        }

        static byte[] VerifyRoundTrip(IWorldAccessor world, SpecialistFamily f, List<(RecipeEntry Meta, object Recipe)> incoming)
        {
            var list = SR.CreateTempList(f);
            foreach (var (_, r) in incoming) list.Add(r);
            var regOut = SR.CreateRegistry(f, list);
            regOut.ToBytes(world, out byte[] data, out int count);
            if (count != list.Count)
                throw new InvalidOperationException($"Codec count mismatch for {MetaOf(f).Name}: wrote {count}, expected {list.Count}.");
            if (count == 0) return data;

            var regIn = SR.CreateRegistry(f);
            regIn.FromBytes(world, count, data);
            var decoded = (IList)EngineAccess.Field(regIn.GetType(), "Recipes").GetValue(regIn);
            if (decoded.Count != list.Count)
                throw new InvalidOperationException($"Decoded count mismatch for {MetaOf(f).Name}: {decoded.Count} != {list.Count}.");

            for (int i = 0; i < list.Count; i++)
            {
                var orig = list[i];
                var copy = decoded[i];
                if (copy == null || ReferenceEquals(orig, copy))
                    throw new InvalidOperationException($"Codec did not instantiate copy for {MetaOf(f).Name}[{i}].");
                CompareDecodedRecipe(f, orig, copy);
            }
            return data;
        }

        static void CompareDecodedRecipe(SpecialistFamily f, object orig, object copy)
        {
            void AssertSameStack(ItemStack a, ItemStack b, string what)
            {
                if (a?.Collectible == null || b?.Collectible == null ||
                    !ReferenceEquals(a.Collectible, b.Collectible) || a.StackSize != b.StackSize)
                    throw new InvalidOperationException($"{MetaOf(f).Name} packet mismatch on {what}.");
            }
            if (MetaOf(f).HasRecipeId)
            {
                var lo = (LayeredVoxelRecipe)orig;
                var lc = (LayeredVoxelRecipe)copy;
                if (lo.RecipeId != lc.RecipeId || !Equals(lo.Name, lc.Name))
                    throw new InvalidOperationException($"{MetaOf(f).Name} packet changed RecipeId or Name.");
                AssertSameStack(lo.Ingredient?.ResolvedItemStack, lc.Ingredient?.ResolvedItemStack, "ingredient");
                AssertSameStack(lo.Output?.ResolvedItemstack, lc.Output?.ResolvedItemstack, "output");
                if (!lo.Voxels.Cast<bool>().SequenceEqual(lc.Voxels.Cast<bool>()))
                    throw new InvalidOperationException($"{MetaOf(f).Name} packet changed Voxels.");
                return;
            }
            if (f == SpecialistFamily.Barrel)
            {
                if (!Equals(SR.BarrelCodeProp.GetValue(orig), SR.BarrelCodeProp.GetValue(copy)) ||
                    !Equals(SR.BarrelSealHoursProp.GetValue(orig), SR.BarrelSealHoursProp.GetValue(copy)))
                    throw new InvalidOperationException("Barrel packet changed Code or SealHours.");
                AssertSameStack(((JsonItemStack)SR.BarrelOutputProp.GetValue(orig)).ResolvedItemstack,
                    ((JsonItemStack)SR.BarrelOutputProp.GetValue(copy)).ResolvedItemstack, "barrel output");
                var oi = (Array)SR.BarrelIngredientsProp.GetValue(orig);
                var ci = (Array)SR.BarrelIngredientsProp.GetValue(copy);
                if (oi.Length != ci.Length) throw new InvalidOperationException("Barrel packet changed ingredient count.");
                for (int i = 0; i < oi.Length; i++)
                    AssertSameStack(((CraftingRecipeIngredient)oi.GetValue(i)).ResolvedItemStack,
                        ((CraftingRecipeIngredient)ci.GetValue(i)).ResolvedItemStack, $"barrel ingredient {i}");
                return;
            }
            if (f == SpecialistFamily.Cooking)
            {
                if (!Equals(SR.CookCodeField.GetValue(orig), SR.CookCodeField.GetValue(copy)) ||
                    !Equals(SR.CookIsFoodField.GetValue(orig), SR.CookIsFoodField.GetValue(copy)))
                    throw new InvalidOperationException("Cooking packet changed Code or IsFood.");
                var oShape = (CompositeShape)SR.CookShapeField.GetValue(orig);
                var cShape = (CompositeShape)SR.CookShapeField.GetValue(copy);
                if (!Equals(oShape?.Base, cShape?.Base))
                    throw new InvalidOperationException("Cooking packet changed Shape.");
                var oPerish = (TransitionableProperties)SR.CookPerishableField.GetValue(orig);
                var cPerish = (TransitionableProperties)SR.CookPerishableField.GetValue(copy);
                if ((oPerish == null) != (cPerish == null) || (oPerish != null && (
                    oPerish.Type != cPerish.Type ||
                    oPerish.FreshHours?.avg != cPerish.FreshHours?.avg ||
                    oPerish.TransitionHours?.avg != cPerish.TransitionHours?.avg ||
                    oPerish.TransitionRatio != cPerish.TransitionRatio ||
                    !Equals(oPerish.TransitionedStack?.Code, cPerish.TransitionedStack?.Code) ||
                    oPerish.TransitionedStack?.StackSize != cPerish.TransitionedStack?.StackSize)))
                    throw new InvalidOperationException("Cooking packet changed PerishableProps.");
                if (SR.CookCooksIntoField.GetValue(orig) is JsonItemStack oInto)
                {
                    var cInto = SR.CookCooksIntoField.GetValue(copy) as JsonItemStack;
                    AssertSameStack(oInto.ResolvedItemstack, cInto?.ResolvedItemstack, "cooksInto");
                }
                else if (SR.CookCooksIntoField.GetValue(copy) != null)
                {
                    throw new InvalidOperationException("Cooking packet added unexpected cooksInto.");
                }
                var oi = (Array)SR.CookIngredientsField.GetValue(orig);
                var ci = (Array)SR.CookIngredientsField.GetValue(copy);
                if (oi.Length != ci.Length) throw new InvalidOperationException("Cooking packet changed ingredient count.");
                for (int i = 0; i < oi.Length; i++)
                {
                    var oIng = oi.GetValue(i);
                    var cIng = ci.GetValue(i);
                    if (!Equals(SR.CookIngCodeField.GetValue(oIng), SR.CookIngCodeField.GetValue(cIng)) ||
                        !Equals(SR.CookIngMinField.GetValue(oIng), SR.CookIngMinField.GetValue(cIng)) ||
                        !Equals(SR.CookIngMaxField.GetValue(oIng), SR.CookIngMaxField.GetValue(cIng)) ||
                        !Equals(SR.CookIngPortionField.GetValue(oIng), SR.CookIngPortionField.GetValue(cIng)))
                        throw new InvalidOperationException($"Cooking packet changed ingredient {i} properties.");
                    var ovs = (Array)SR.CookIngValidStacksField.GetValue(oIng);
                    var cvs = (Array)SR.CookIngValidStacksField.GetValue(cIng);
                    if (ovs.Length != cvs.Length)
                        throw new InvalidOperationException($"Cooking packet changed validStacks length on ingredient {i}.");
                    for (int j = 0; j < ovs.Length; j++)
                    {
                        var os = (JsonItemStack)ovs.GetValue(j);
                        var cs = (JsonItemStack)cvs.GetValue(j);
                        if (!Equals(os.Code, cs.Code) || os.StackSize != cs.StackSize)
                            throw new InvalidOperationException($"Cooking packet changed validStack {i}[{j}] code or quantity.");
                        if (os.Code?.Path.Contains('*') == false)
                            AssertSameStack(os.ResolvedItemstack, cs.ResolvedItemstack, $"cooking validStack {i}[{j}]");
                    }
                }
                return;
            }
            AssertSameStack(((JsonItemStack)SR.AlloyOutputField.GetValue(orig)).ResolvedItemstack,
                ((JsonItemStack)SR.AlloyOutputField.GetValue(copy)).ResolvedItemstack, "alloy output");
            var oa = (Array)SR.AlloyIngredientsField.GetValue(orig);
            var ca = (Array)SR.AlloyIngredientsField.GetValue(copy);
            if (oa.Length != ca.Length) throw new InvalidOperationException("Alloy packet changed ingredient count.");
            for (int i = 0; i < oa.Length; i++)
            {
                var ois = (JsonItemStack)oa.GetValue(i);
                var cis = (JsonItemStack)ca.GetValue(i);
                AssertSameStack(ois.ResolvedItemstack, cis.ResolvedItemstack, $"alloy ingredient {i}");
                if (!Equals(SR.AlloyIngMinRatioField.GetValue(ois), SR.AlloyIngMinRatioField.GetValue(cis)) ||
                    !Equals(SR.AlloyIngMaxRatioField.GetValue(ois), SR.AlloyIngMaxRatioField.GetValue(cis)))
                    throw new InvalidOperationException($"Alloy packet changed ratios on ingredient {i}.");
            }
        }

        // ------------------------------------------------------------ server & client publication

        internal static void CheckSpecialistOwnership(
            ICoreServerAPI sapi, ServerMain server, List<AssetChange> changes, ApplyState state)
        {
            var specialist = changes.Where(c => IsSpecialistRecipe(c.Loc)).ToList();
            if (specialist.Count == 0) return;
            SR.EnsureBound();
            EnsureServerSeeded(sapi, server);
            var ledger = LedgerOf(server);
            var am = (AssetManager)sapi.Assets;
            string actorOwner = state.Owner;
            foreach (var grp in specialist.GroupBy(c => { TryGetSpecialistFamily(c.Loc, out var f); return f; }))
            {
                var fs = ledger.Families[(int)grp.Key];
                var directFiles = grp.Where(c => !c.IsPatchedTarget).Select(c => c.Loc).ToHashSet();
                if (directFiles.Count == 0) continue;
                string batchOwner = actorOwner ?? ResolveAssetOwner(sapi, grp.First(c => !c.IsPatchedTarget).Loc);
                foreach (var old in fs.Entries.Where(e => e.SourceFile != null && directFiles.Contains(e.SourceFile)))
                {
                    if (!string.Equals(old.Owner, batchOwner, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            $"Cannot edit {old.SourceFile}: owned by mod '{old.Owner}', not '{batchOwner}'.");
                }
                foreach (var c in grp.Where(c => !c.IsPatchedTarget))
                {
                    if (am.Assets.ContainsKey(c.Loc))
                    {
                        string assetOwner = ResolveAssetOwner(sapi, c.Loc);
                        if (!assetOwner.StartsWith("<unknown:", StringComparison.Ordinal) &&
                            !string.Equals(assetOwner, batchOwner, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException(
                                $"Cannot edit {c.Loc}: owned by mod '{assetOwner}', not '{batchOwner}'.");
                    }
                }
            }
        }

        static void ApplySpecialistRecipesServer(
            ICoreServerAPI sapi, ServerMain server, List<AssetChange> changes, Sent sent, ApplyState state)
        {
            var grouped = changes.Where(c => IsSpecialistRecipe(c.Loc))
                .GroupBy(c => { TryGetSpecialistFamily(c.Loc, out var f); return f; })
                .OrderBy(g => (int)g.Key).ToList();
            if (grouped.Count == 0) return;

            SR.EnsureBound();
            EnsureServerSeeded(sapi, server);
            var serverLedger = LedgerOf(server);

            string actorOwner = state.Owner;
            var plans = new List<(SpecialistFamily Family, FamilyState State, HashSet<AssetLocation> Files,
                List<RecipeEntry> OldFileEntries, List<RecipeEntry> Surviving, List<(RecipeEntry Meta, object Recipe)> Incoming,
                HashSet<(string Owner, AssetLocation SourceFile, string Identity, int Ordinal)> ReclaimedKeys,
                byte[] Data, int Count, string PacketOwner)>();
            var patchedByFamily = new Dictionary<SpecialistFamily, HashSet<AssetLocation>>();

            // Phase 1: parse, resolve, check ownership/conflicts/IDs/reopen order into temp lists before touching any state.
            foreach (var grp in grouped)
            {
                var f = grp.Key;
                var fs = serverLedger.Families[(int)f];
                var files = grp.Select(c => c.Loc).ToHashSet();
                var patchedFiles = grp.Where(c => c.IsPatchedTarget).Select(c => c.Loc).ToHashSet();
                var oldEntries = fs.Entries.Where(e => e.SourceFile != null && files.Contains(e.SourceFile)).ToList();
                var surviving = fs.Entries.Where(e => e.SourceFile == null || !files.Contains(e.SourceFile)).ToList();
                string batchOwner = actorOwner ?? ResolveAssetOwner(sapi, grp.First().Loc);

                foreach (var old in oldEntries)
                {
                    if (!patchedFiles.Contains(old.SourceFile) &&
                        !string.Equals(old.Owner, batchOwner, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            $"Cannot edit {old.SourceFile}: owned by mod '{old.Owner}', not '{batchOwner}'.");
                }

                var incoming = new List<(RecipeEntry Meta, object Recipe)>();
                var orderedChanges = grp.Where(c => !c.Deleted).ToList();
                var orderMap = FolderOriginFileOrder(batchOwner, MetaOf(f).Folder, files, orderedChanges.Select(c => c.Loc))
                    .Select((loc, idx) => (loc, idx)).ToDictionary(x => x.loc, x => x.idx);
                foreach (var c in orderedChanges.OrderBy(c => orderMap.GetValueOrDefault(c.Loc, int.MaxValue)))
                {
                    string fileOwner = c.IsPatchedTarget
                        ? (c.TargetOriginalOwner ?? ResolveAssetOwner(sapi, c.Loc))
                        : (actorOwner ?? ResolveAssetOwner(sapi, c.Loc));
                    incoming.AddRange(ParseSpecialistFile(sapi, f, fileOwner, c.Loc, c.New));
                }

                CheckConflicts(f, surviving, incoming);
                HashSet<(string, AssetLocation, string, int)> reclaimed = null;
                if (MetaOf(f).HasRecipeId)
                {
                    reclaimed = AssignVoxelIds(fs, oldEntries, incoming);
                    CheckReopenVoxelContinuity(sapi, f, batchOwner, files, surviving, incoming);
                }

                byte[] data = VerifyRoundTrip(sapi.World, f, incoming);
                patchedByFamily[f] = patchedFiles;
                plans.Add((f, fs, files, oldEntries, surviving, incoming, reclaimed, data, incoming.Count, batchOwner));
            }

            // Phase 2: prove unfinished work continuity across loaded world + persisted unloaded chunks/offline players.
            var stationPlan = PlanStationUpdates(sapi, server, plans);

            // Phase 3: snapshot for exact rollback on downstream server/client failure, then mutate in place.
            var rollbacks = new List<Action>();
            foreach (var plan in plans)
            {
                var f = plan.Family;
                var fs = plan.State;
                var live = SR.LiveList(sapi, server, f);
                var listBefore = live.Cast<object>().ToList();
                var entriesBefore = fs.Entries.ToList();
                var retiredBefore = new Dictionary<(string, AssetLocation, string, int), int>(fs.RetiredIds);
                int highBefore = fs.HighWaterId;

                var pkt = new SpecialistFamilyPacket
                {
                    Family = f,
                    Owner = plan.PacketOwner,
                    ReplacedFiles = plan.Files,
                    PatchedFiles = patchedByFamily.GetValueOrDefault(f) ?? new HashSet<AssetLocation>(),
                    Data = plan.Data,
                    Count = plan.Count,
                    Meta = plan.Incoming.Select(x => x.Meta.CloneWith(null)).ToList()
                };

                rollbacks.Add(() =>
                {
                    live.Clear();
                    foreach (var item in listBefore) live.Add(item);
                    fs.Entries.Clear();
                    fs.Entries.AddRange(entriesBefore);
                    fs.RetiredIds.Clear();
                    foreach (var kv in retiredBefore) fs.RetiredIds[kv.Key] = kv.Value;
                    fs.HighWaterId = highBefore;
                });

                state.Server = "partial";
                if (plan.ReclaimedKeys != null)
                    foreach (var key in plan.ReclaimedKeys) fs.RetiredIds.Remove(key);
                ApplyInPlaceListMutation(live, fs, plan.OldFileEntries, plan.Incoming, MetaOf(f).HasRecipeId, pkt);
                sent.SpecialistPackets.Add(pkt);
                sent.Lines.Add($"{MetaOf(f).Name}: {plan.Incoming.Count} in, {plan.OldFileEntries.Count} out");
            }

            var stationRollback = ApplyServerStationUpdates(sapi, stationPlan, sent);
            if (stationRollback != null) rollbacks.Add(stationRollback);
            RecipeBase.CollectiblePreSearchResultsCache.Clear();

            sent.SpecialistRollback = () =>
            {
                for (int i = rollbacks.Count - 1; i >= 0; i--) rollbacks[i]();
                RecipeBase.CollectiblePreSearchResultsCache.Clear();
            };
        }

        static void ApplyInPlaceListMutation(
            IList live,
            FamilyState fs,
            List<RecipeEntry> oldEntries,
            List<(RecipeEntry Meta, object Recipe)> incoming,
            bool hasRecipeId,
            SpecialistFamilyPacket pkt)
        {
            var matchedOld = new HashSet<RecipeEntry>(ReferenceEqualityComparer.Instance);
            var matchedIncoming = new HashSet<int>();

            // Replace matching identities at their existing index to preserve list slot stability.
            for (int i = 0; i < incoming.Count; i++)
            {
                var (meta, recipe) = incoming[i];
                var prev = oldEntries.FirstOrDefault(e =>
                    !matchedOld.Contains(e) && e.Identity == meta.Identity && e.VariantOrdinal == meta.VariantOrdinal)
                    ?? oldEntries.FirstOrDefault(e => !matchedOld.Contains(e) && e.Identity == meta.Identity);
                if (prev == null) continue;
                int idx = IndexOfReference(live, prev.Recipe);
                if (idx < 0) throw new InvalidOperationException($"Missing live recipe reference for {prev.Identity}.");
                matchedOld.Add(prev);
                matchedIncoming.Add(i);
                live[idx] = recipe;
                fs.Entries.Remove(prev);
                meta.Recipe = recipe;
                fs.Entries.Add(meta);
                pkt?.ServerApplied.Add((meta.CloneWith(null), idx));
            }

            // Retire removed old entries without renumbering unrelated entries.
            foreach (var old in oldEntries)
            {
                if (matchedOld.Contains(old)) continue;
                int idx = IndexOfReference(live, old.Recipe);
                if (idx >= 0) live.RemoveAt(idx);
                fs.Entries.Remove(old);
                if (hasRecipeId && old.RecipeId > 0)
                    fs.RetiredIds[(old.Owner, old.SourceFile, old.Identity, old.VariantOrdinal)] = old.RecipeId;
            }

            // Append newly added entries cleanly at the end of the original list.
            for (int i = 0; i < incoming.Count; i++)
            {
                if (matchedIncoming.Contains(i)) continue;
                var (meta, recipe) = incoming[i];
                int idx = live.Add(recipe);
                meta.Recipe = recipe;
                fs.Entries.Add(meta);
                if (hasRecipeId && meta.RecipeId > fs.HighWaterId) fs.HighWaterId = meta.RecipeId;
                pkt?.ServerApplied.Add((meta.CloneWith(null), idx));
            }
        }

        static int IndexOfReference(IList list, object target)
        {
            for (int i = 0; i < list.Count; i++)
                if (ReferenceEquals(list[i], target)) return i;
            return -1;
        }

        static void ApplySpecialistRecipesClient(
            ICoreClientAPI capi, ClientMain game, Sent sent, List<Action> undo)
        {
            if (sent.SpecialistPackets.Count == 0) return;
            SR.EnsureBound();
            if (GameAccess.ServerWorld is ServerMain sm)
                EnsureClientBootstrapped(game, LedgerOf(sm));

            // Decode ALL packets into temporary lists first before mutating any client state.
            var decoded = new List<(SpecialistFamilyPacket Packet, List<(RecipeEntry Meta, object Recipe)> Items)>();
            foreach (var pkt in sent.SpecialistPackets)
            {
                var items = new List<(RecipeEntry, object)>();
                if (pkt.Count > 0)
                {
                    var reg = SR.CreateRegistry(pkt.Family);
                    reg.FromBytes(game, pkt.Count, pkt.Data);
                    var list = (IList)EngineAccess.Field(reg.GetType(), "Recipes").GetValue(reg);
                    if (list.Count != pkt.Meta.Count)
                        throw new InvalidOperationException($"Client decode count mismatch for {MetaOf(pkt.Family).Name}.");
                    for (int i = 0; i < list.Count; i++)
                    {
                        var r = list[i];
                        if (pkt.Family == SpecialistFamily.Cooking &&
                            SR.CookPerishableField.GetValue(r) is TransitionableProperties tp)
                            tp.TransitionedStack?.Resolve(game, "cooking recipe packet transition");
                        var meta = pkt.Meta[i].CloneWith(r);
                        items.Add((meta, r));
                    }
                }
                decoded.Add((pkt, items));
            }

            var clientLedger = LedgerOf(game);
            var touchedCooking = new HashSet<string>(StringComparer.Ordinal);
            var removedCooking = new HashSet<string>(StringComparer.Ordinal);
            var activeCooking = new Dictionary<string, object>(StringComparer.Ordinal);

            foreach (var (pkt, items) in decoded)
            {
                var f = pkt.Family;
                var fs = clientLedger.Families[(int)f];
                var live = SR.LiveList(capi, game, f);
                var listBefore = live.Cast<object>().ToList();
                var entriesBefore = fs.Entries.ToList();
                var retiredBefore = new Dictionary<(string, AssetLocation, string, int), int>(fs.RetiredIds);
                int highBefore = fs.HighWaterId;

                var oldFileEntries = fs.Entries.Where(e =>
                    e.SourceFile != null && pkt.ReplacedFiles.Contains(e.SourceFile) &&
                    (pkt.PatchedFiles.Contains(e.SourceFile) || string.Equals(e.Owner, pkt.Owner, StringComparison.OrdinalIgnoreCase))).ToList();

                if (f == SpecialistFamily.Cooking)
                {
                    foreach (var old in oldFileEntries)
                        if (SR.CookCodeField.GetValue(old.Recipe) is string c) removedCooking.Add(c);
                    foreach (var (_, r) in items)
                        if (SR.CookCodeField.GetValue(r) is string c)
                        {
                            removedCooking.Remove(c);
                            touchedCooking.Add(c);
                            activeCooking[c] = r;
                        }
                }

                undo.Add(() =>
                {
                    live.Clear();
                    foreach (var item in listBefore) live.Add(item);
                    fs.Entries.Clear();
                    fs.Entries.AddRange(entriesBefore);
                    fs.RetiredIds.Clear();
                    foreach (var kv in retiredBefore) fs.RetiredIds[kv.Key] = kv.Value;
                    fs.HighWaterId = highBefore;
                    RecipeBase.CollectiblePreSearchResultsCache.Clear();
                });

                foreach (var key in fs.RetiredIds.Keys.Where(k => items.Any(it =>
                    it.Meta.Owner == k.Owner && Equals(it.Meta.SourceFile, k.SourceFile) &&
                    it.Meta.Identity == k.Identity && it.Meta.VariantOrdinal == k.Ordinal)).ToList())
                    fs.RetiredIds.Remove(key);
                ApplyInPlaceListMutation(live, fs, oldFileEntries, items, MetaOf(f).HasRecipeId, null);
            }

            ApplyClientStationUpdates(capi, sent, undo);
            RecipeBase.CollectiblePreSearchResultsCache.Clear();

            if (touchedCooking.Count > 0 || removedCooking.Count > 0)
            {
                var handbookUndo = RefreshHandbookCookingPages(capi, touchedCooking, removedCooking, activeCooking);
                if (handbookUndo != null) undo.Add(handbookUndo);
            }
        }

        // ------------------------------------------------------------ survival handbook meal pages & stack caches

        static Action RefreshHandbookCookingPages(
            ICoreClientAPI capi,
            HashSet<string> touchedCodes,
            HashSet<string> removedCodes,
            Dictionary<string, object> activeRecipes)
        {
            foreach (var code in touchedCodes.Concat(removedCodes))
                ObjectCacheUtil.Delete(capi, "valstacksbying-" + code);

            var sys = capi.ModLoader.GetModSystem(SR.HandbookSystemType.FullName);
            if (sys == null || SR.HandbookDialogField.GetValue(sys) is not GuiDialog book) return null;

            var pages = SR.DialogAllPagesField.GetValue(book) as IList;
            var pageMap = SR.DialogPageNumMapField.GetValue(book) as Dictionary<string, int>;
            var history = SR.DialogHistoryField.GetValue(book);
            if (pages == null || pageMap == null) return null;

            bool hasAllStacks = ObjectCacheUtil.TryGet<ItemStack[]>(capi, "handbookallstacks") != null;
            var removedPages = new List<(int Index, object Page)>();
            var replacedPages = new List<(int Index, object OldPage, object NewPage)>();
            var addedPages = new List<object>();

            for (int i = pages.Count - 1; i >= 0; i--)
            {
                var page = pages[i];
                if (!SR.MealPageType.IsInstanceOfType(page)) continue;
                var isPie = (bool)SR.MealPageIsPieField.GetValue(page);
                if (isPie) continue;
                var rec = SR.MealPageRecipeField.GetValue(page);
                var code = SR.CookCodeField.GetValue(rec) as string;
                if (code == null) continue;

                if (removedCodes.Contains(code))
                {
                    removedPages.Add((i, page));
                    pages.RemoveAt(i);
                }
                else if (activeRecipes.TryGetValue(code, out var nextRec))
                {
                    if (SR.CookCooksIntoField.GetValue(nextRec) != null)
                    {
                        removedPages.Add((i, page));
                        pages.RemoveAt(i);
                    }
                    else
                    {
                        var fresh = SR.MealPageCtor.Invoke(new object[] { capi, nextRec, 4, false });
                        SR.HandbookPageVisibleProp.SetValue(fresh, true);
                        pages[i] = fresh;
                        if (hasAllStacks) SR.HandbookCacheMealMethod.Invoke(sys, new[] { nextRec });
                        replacedPages.Add((i, page, fresh));
                    }
                    activeRecipes.Remove(code);
                }
            }

            foreach (var (code, rec) in activeRecipes)
            {
                if (SR.CookCooksIntoField.GetValue(rec) != null) continue;
                var page = SR.MealPageCtor.Invoke(new object[] { capi, rec, 4, false });
                SR.HandbookPageVisibleProp.SetValue(page, true);
                if (hasAllStacks) SR.HandbookCacheMealMethod.Invoke(sys, new[] { rec });
                pages.Add(page);
                addedPages.Add(page);
            }

            RebuildHandbookPageIndex(pages, pageMap);

            object visiblePage = null;
            bool refreshDetail = false;
            var historySwaps = new List<(object Elem, object OldPage)>();
            if (history is IEnumerable seq)
            {
                var stackType = history.GetType();
                var elems = seq.Cast<object>().ToList();
                if (elems.Count > 0) visiblePage = SR.HistoryPageField.GetValue(elems[0]);
                if (elems.Any(e => removedPages.Any(rp => ReferenceEquals(rp.Page, SR.HistoryPageField.GetValue(e)))))
                {
                    stackType.GetMethod("Clear").Invoke(history, null); // .NET's own Stack
                }
                else
                {
                    foreach (var elem in elems)
                    {
                        var hp = SR.HistoryPageField.GetValue(elem);
                        var match = replacedPages.FirstOrDefault(rp => ReferenceEquals(rp.OldPage, hp));
                        if (match.NewPage != null)
                        {
                            historySwaps.Add((elem, hp));
                            SR.HistoryPageField.SetValue(elem, match.NewPage);
                            if (ReferenceEquals(hp, visiblePage)) refreshDetail = true;
                        }
                    }
                }
            }

            if (book.IsOpened())
            {
                if (refreshDetail) SR.DialogReloadPageMethod.Invoke(book, null);
                else SR.DialogFilterItemsMethod.Invoke(book, null);
            }

            return () =>
            {
                foreach (var p in addedPages) pages.Remove(p);
                foreach (var (idx, oldP, _) in replacedPages)
                    if (idx < pages.Count) pages[idx] = oldP;
                foreach (var (idx, oldP) in removedPages.OrderBy(x => x.Index))
                    pages.Insert(Math.Min(idx, pages.Count), oldP);
                foreach (var (elem, oldP) in historySwaps) SR.HistoryPageField.SetValue(elem, oldP);
                RebuildHandbookPageIndex(pages, pageMap);
            };
        }

        static void RebuildHandbookPageIndex(IList pages, Dictionary<string, int> pageMap)
        {
            pageMap.Clear();
            for (int i = 0; i < pages.Count; i++)
            {
                var page = pages[i];
                if (page != null && SR.HandbookPageType.IsInstanceOfType(page) &&
                    SR.HandbookPageCodeProp.GetValue(page) is string pageCode)
                {
                    pageMap[pageCode] = i;
                    SR.HandbookPageNumberField.SetValue(page, i);
                }
            }
        }

        // ------------------------------------------------------------ repoint stacks & references

        static void RepointSpecialistRecipes(GameMain world, Action<ItemStack> fix)
        {
            if (!SR.EnsureBound()) return;
            var api = ((IWorldAccessor)world).Api;
            foreach (var m in SpecialistFamilies)
            {
                IList list;
                try { list = SR.LiveList(api, world, m.Family); }
                catch (Exception) { continue; }
                VisitSpecialistListStacks(m.Family, list, fix);
            }
            RecipeBase.CollectiblePreSearchResultsCache.Clear();
        }

        static void VisitSpecialistListStacks(SpecialistFamily f, IList list, Action<ItemStack> visit)
        {
            foreach (var r in list)
            {
                if (r == null) continue;
                if (r is RecipeBase rb)
                {
                    visit(rb.RecipeOutput?.ResolvedItemStack);
                    if (rb.RecipeIngredients != null)
                        foreach (var ing in rb.RecipeIngredients)
                        {
                            visit(ing?.ResolvedItemStack);
                            visit(ing?.ReturnedStack?.ResolvedItemStack);
                        }
                }
                else if (f == SpecialistFamily.Cooking)
                {
                    if (SR.CookCooksIntoField.GetValue(r) is JsonItemStack ci) visit(ci.ResolvedItemstack);
                    if (SR.CookPerishableField.GetValue(r) is TransitionableProperties tp) visit(tp.TransitionedStack?.ResolvedItemstack);
                    if (SR.CookIngredientsField.GetValue(r) is Array ings)
                    {
                        foreach (var ing in ings)
                        {
                            if (ing != null && SR.CookIngValidStacksField.GetValue(ing) is Array vsArr)
                            {
                                foreach (JsonItemStack vs in vsArr)
                                {
                                    visit(vs?.ResolvedItemstack);
                                    if (vs != null && SR.CookStackCookedField.GetValue(vs) is JsonItemStack cooked)
                                        visit(cooked.ResolvedItemstack);
                                }
                            }
                        }
                    }
                }
                else if (f == SpecialistFamily.Alloy)
                {
                    if (SR.AlloyOutputField.GetValue(r) is JsonItemStack o) visit(o.ResolvedItemstack);
                    if (SR.AlloyIngredientsField.GetValue(r) is Array ings)
                        foreach (JsonItemStack ing in ings) visit(ing?.ResolvedItemstack);
                }
            }
        }

        static void RepointHandbookStacks(ICoreClientAPI capi, HashSet<int> blockIds, HashSet<int> itemIds)
        {
            if (blockIds.Count + itemIds.Count == 0 || !SR.EnsureBound()) return;
            var fix = RebindStacks(capi.World, blockIds, itemIds);
            if (ObjectCacheUtil.TryGet<ItemStack[]>(capi, "handbookallstacks") is { } allStacks)
                foreach (var st in allStacks) fix(st);
            ObjectCacheUtil.Delete(capi, "handbookpierecipes");
            foreach (var k in capi.ObjectCache.Keys.Where(k => k.StartsWith("valstacksbying-", StringComparison.Ordinal)).ToList())
                capi.ObjectCache.Remove(k);

            var sys = capi.ModLoader.GetModSystem(SR.HandbookSystemType.FullName);
            if (sys == null || SR.HandbookDialogField.GetValue(sys) is not GuiDialog book) return;
            if (SR.DialogAllPagesField.GetValue(book) is not IList pages) return;
            foreach (var page in pages)
            {
                if (SR.ItemPageType.IsInstanceOfType(page))
                    fix(SR.ItemPageStackField.GetValue(page) as ItemStack);
                else if (SR.MealPageType.IsInstanceOfType(page))
                {
                    SR.MealPageCachedNutritionField?.SetValue(page, null);
                    if (SR.MealPageCachedIngredientsField?.GetValue(page) is IDictionary dict) dict.Clear();
                }
            }
        }

        // ------------------------------------------------------------ AgentApi inspection (/recipes?family=...)

        internal static object SummarizeSpecialistRecipes(ICoreAPI api, string familyName, string fileFilter, string ownerFilter)
        {
            if (!TryParseSpecialistFamily(familyName, out var f))
                throw new ApiError(400, $"unknown recipe family '{familyName}'; expected smithing, knapping, clayforming, barrel, cooking, or alloy");
            if (!SR.EnsureBound()) throw new ApiError(500, "RecipeRegistrySystem is not loaded yet.");
            var world = (GameMain)api.World;
            if (api is ICoreClientAPI && GameAccess.ServerWorld is ServerMain sm)
                EnsureClientBootstrapped(game: (ClientMain)api.World, LedgerOf(sm));
            else if (api is ICoreServerAPI sapi)
                EnsureServerSeeded(sapi, (ServerMain)api.World);
            var live = SR.LiveList(api, world, f);
            var fs = LedgerOf(world).Families[(int)f];
            var byObj = fs.Entries.ToDictionary(e => e.Recipe, e => e, ReferenceEqualityComparer.Instance);

            var items = new List<object>();
            foreach (var r in live)
            {
                byObj.TryGetValue(r, out var meta);
                string sourceFile = meta?.SourceFile?.ToString();
                string owner = meta?.Owner;
                if (!string.IsNullOrEmpty(fileFilter) && !string.Equals(sourceFile, fileFilter, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(ownerFilter) && !string.Equals(owner, ownerFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                ItemStack outStack = null;
                string code = null, name = null;
                int recipeId = 0;
                if (r is RecipeBase rb)
                {
                    recipeId = rb.RecipeId;
                    name = rb.Name?.ToString();
                    outStack = rb.RecipeOutput?.ResolvedItemStack;
                    code = f == SpecialistFamily.Smithing
                        ? meta?.SmithCode ?? (SR.SmithCodeField.GetValue(r) as AssetLocation)?.ToString()
                        : f == SpecialistFamily.Barrel ? SR.BarrelCodeProp.GetValue(r) as string : null;
                }
                else if (f == SpecialistFamily.Cooking)
                {
                    code = SR.CookCodeField.GetValue(r) as string;
                    outStack = (SR.CookCooksIntoField.GetValue(r) as JsonItemStack)?.ResolvedItemstack;
                }
                else if (f == SpecialistFamily.Alloy)
                {
                    outStack = (SR.AlloyOutputField.GetValue(r) as JsonItemStack)?.ResolvedItemstack;
                }

                items.Add(new
                {
                    recipeId,
                    code,
                    name,
                    smithCode = meta?.SmithCode,
                    owner,
                    sourceFile,
                    output = outStack?.Collectible?.Code?.ToString(),
                    outputQty = outStack?.StackSize ?? 0
                });
            }
            return new { family = MetaOf(f).Name, total = live.Count, matches = items.Count, recipes = items };
        }
    }
}
