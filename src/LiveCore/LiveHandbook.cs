using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace VsLive
{
    public static partial class LiveContent
    {
        // The engine lazily caches translations per locale. A read in another
        // language can already have warmed its cache, even if the UI never switched.
        static void RefreshTranslations(ICoreClientAPI api, List<AssetChange> changes, bool rollback = false)
        {
            var locales = new HashSet<string>(StringComparer.Ordinal);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var change in changes.Where(c => IsJson(c.Loc, "lang/")))
            {
                string path = change.Loc.Path;
                string locale = path[(path.LastIndexOf('/') + 1)..^5];
                if (locale.StartsWith("worldconfig-", StringComparison.Ordinal)) locale = locale["worldconfig-".Length..];
                if (!Lang.AvailableLanguages.ContainsKey(locale)) continue;
                locales.Add(locale);
                if (locale != Lang.CurrentLocale && locale != Lang.DefaultLocale) continue;
                foreach (byte[] data in new[] { change.Old, change.New })
                {
                    if (data == null) continue;
                    try
                    {
                        foreach (var field in JObject.Parse(Encoding.UTF8.GetString(data).TrimStart('\uFEFF')).Properties())
                            keys.Add(field.Name.Contains(':') ? field.Name : change.Loc.Domain + ":" + field.Name);
                    }
                    catch (Newtonsoft.Json.JsonException) when (rollback && ReferenceEquals(data, change.New))
                    {
                        // Rolled-back batch may carry unvalidated malformed JSON in New.
                    }
                }
            }
            foreach (string locale in locales) Lang.LoadLanguage(api.Logger, api.Assets, locale);
            if (keys.Count > 0 && EngineAccess.Has("Live handbook")) RefreshGuides(api, keys);
        }

        internal static bool NeedsHandbookRefresh(List<AssetChange> changes) =>
            EngineAccess.Has("Live handbook") && changes != null && changes.Any(c =>
                IsJson(c.Loc, "lang/") || IsJson(c.Loc, "blocktypes/") ||
                IsJson(c.Loc, "itemtypes/") || IsSpecialistRecipe(c.Loc) || IsPatchFile(c.Loc));

        static bool IsHandbookLoading(ICoreClientAPI api)
        {
            var system = api?.ModLoader.GetModSystem("Vintagestory.GameContent.ModSystemSurvivalHandbook");
            if (system == null || EngineAccess.Field(system.GetType(), "dialog")?.GetValue(system) is not GuiDialog book) return false;
            return EngineAccess.Field(book.GetType(), "loadingPagesAsync")?.GetValue(book) is true;
        }

        internal static async Task<int> WaitForHandbookReadyAsync(
            Func<Task<bool>> isLoading, Func<bool> stillValid, int timeoutMs = 30_000, int pollMs = 100)
        {
            if (!stillValid()) throw new InvalidOperationException("The world changed while waiting for the handbook index.");
            if (!await isLoading()) return 0;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                await Task.Delay(pollMs);
                if (!stillValid()) throw new InvalidOperationException("The world changed while waiting for the handbook index.");
                if (!await isLoading()) return (int)watch.ElapsedMilliseconds;
            }
            throw new InvalidOperationException("Handbook index is loading. Compile again once it is ready.");
        }

        internal static async Task WaitForHandbookReady(List<AssetChange> changes, object serverWorld, object clientWorld, int timeoutMs = 30_000, bool forceWait = false)
        {
            if (!forceWait && !NeedsHandbookRefresh(changes)) return;
            int probeWaitMs = forceWait ? Math.Max(8000, Math.Min(timeoutMs, 60_000)) : 8000;
            int waited = await WaitForHandbookReadyAsync(
                () => GameAccess.OnClient(IsHandbookLoading, probeWaitMs),
                () => GameAccess.InWorld && ReferenceEquals(GameAccess.ServerWorld, serverWorld) && ReferenceEquals(GameAccess.ClientWorld, clientWorld),
                timeoutMs);
            if (waited > 0) LiveCore.Log($"waited {waited} ms for handbook index before content apply");
        }

        sealed class Guide
        {
            public string PageCode { get; set; }
            public string Title { get; set; }
            public string Text { get; set; }
        }

        // GuiHandbookTextPage.Init replaces the key with the rendered text.
        // Recover the key from the asset and refresh the same page object so native
        // history and the index keep their references. Never reload all game configs.
        static void RefreshGuides(ICoreClientAPI api, HashSet<string> keys)
        {
            bool Changed(string key) => key != null && keys.Contains(key.Contains(':') ? key : "game:" + key);
            var affected = api.Assets.GetMany<Guide>(api.Logger, "config/handbook").Values
                .Where(g => !string.IsNullOrEmpty(g?.PageCode) && (Changed(g.Title) || Changed(g.Text)))
                .GroupBy(g => g.PageCode).Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single());
            if (affected.Count == 0) return;
            var system = api.ModLoader.GetModSystem("Vintagestory.GameContent.ModSystemSurvivalHandbook");
            if (system == null || EngineAccess.Field(system.GetType(), "dialog")?.GetValue(system) is not GuiDialog book) return;
            var type = book.GetType();
            if (IsHandbookLoading(api))
                throw new InvalidOperationException("Handbook index is loading. Compile again once it is ready.");

            var pages = (IList)EngineAccess.Field(type, "allHandbookPages").GetValue(book);
            var history = (IEnumerable)EngineAccess.Field(type, "browseHistory").GetValue(book);
            object current = history.Cast<object>().FirstOrDefault();
            object visible = current == null ? null : EngineAccess.Field(current.GetType(), "Page").GetValue(current);
            bool refreshDetail = false, refreshList = false;
            foreach (var page in pages)
            {
                var pageType = page.GetType();
                if (pageType.FullName != "Vintagestory.GameContent.GuiHandbookTextPage" ||
                    EngineAccess.Field(pageType, "pageCode").GetValue(page) is not string code ||
                    !affected.TryGetValue(code, out var original)) continue;
                EngineAccess.Method(pageType, "Dispose").Invoke(page, null);
                EngineAccess.Field(pageType, "Text").SetValue(page, original.Text ?? "");
                EngineAccess.Method(pageType, "Init").Invoke(page, new object[] { api });
                refreshDetail |= ReferenceEquals(page, visible);
                refreshList = true;
            }
            if (book.IsOpened() && refreshDetail) EngineAccess.Method(type, "ReloadPage").Invoke(book, null);
            else if (book.IsOpened() && visible == null && refreshList) EngineAccess.Method(type, "FilterItems").Invoke(book, null);
        }
    }
}
