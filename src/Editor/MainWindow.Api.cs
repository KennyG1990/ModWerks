using System.Text.Json.Nodes;

namespace VsLive.Editor
{
    // Which part of the window answers each request of the editor API (EditorApi.IHost).
    public partial class MainWindow
    {
        object EditorApi.IHost.GetMcpState() =>
            Agents.GetMcpState();
        Task<object> EditorApi.IHost.SetMcpPlugin(JsonNode body) =>
            Agents.SetMcpPlugin(body);
        object EditorApi.IHost.GetMcpPending() =>
            Agents.GetMcpPending();
        object EditorApi.IHost.ApproveMcpPending(JsonNode body) =>
            Agents.ApproveMcpPending(body);
        object EditorApi.IHost.DenyMcpPending(JsonNode body) =>
            Agents.DenyMcpPending(body);
        object EditorApi.IHost.RevokeMcpAgent(JsonNode body) =>
            Agents.RevokeMcpAgent(body);
        object EditorApi.IHost.GetMcpActivity(int max) =>
            Agents.GetMcpActivity(max);

        object EditorApi.IHost.BrowseContent(string source, string kind, string query, int limit) =>
            Browser.BrowseContent(source, kind, query, limit);
        object EditorApi.IHost.CopyVanillaAsset(JsonNode body) =>
            Browser.CopyVanillaAsset(body);
        object EditorApi.IHost.DuplicateAsset(JsonNode body) =>
            Browser.DuplicateAsset(body);
        object EditorApi.IHost.AssetUses(string path) => Renames.Uses(path);
        object EditorApi.IHost.RenameAsset(JsonNode body) => Renames.Rename(body);
        object EditorApi.IHost.DeleteAsset(JsonNode body) =>
            Browser.DeleteAsset(body);
        object EditorApi.IHost.GetAssetVariants(string relPath) =>
            Browser.GetAssetVariants(relPath);

        object EditorApi.IHost.GetCharacterConfig() =>
            Characters.GetCharacterConfig();
        object EditorApi.IHost.UpdateCharacterConfig(JsonNode body) =>
            Characters.UpdateCharacterConfig(body);
        Task<object> EditorApi.IHost.GetCharacterState() =>
            Characters.GetCharacterState();
        Task<object> EditorApi.IHost.SetCharacterClass(JsonNode body) =>
            Characters.SetCharacterClass(body);

        object EditorApi.IHost.GetCodeTemplates() =>
            Code.GetCodeTemplates();
        Task<object> EditorApi.IHost.CreateCodeFile(JsonNode body) =>
            Code.CreateCodeFile(body);
        Task<object> EditorApi.IHost.GetDebugStatus() =>
            Code.GetDebugStatus();
        Task<object> EditorApi.IHost.AttachDebugger(JsonNode body) =>
            Code.AttachDebugger(body);
        object EditorApi.IHost.GetPreferences() =>
            Code.GetPreferences();
        object EditorApi.IHost.UpdatePreferences(JsonNode body) =>
            Code.UpdatePreferences(body);
        object EditorApi.IHost.OpenCode(JsonNode body) =>
            Code.OpenCode(body);
        Task<object> EditorApi.IHost.SyncCodeProject() =>
            Code.SyncCodeProject();

        Task<object> EditorApi.IHost.CreateAsset(JsonNode body) =>
            Creating.CreateAsset(body);
        Task<object> EditorApi.IHost.ImportMedia(JsonNode body) =>
            Creating.ImportMedia(body);
        Task<object> EditorApi.IHost.ImportModel(JsonNode body) =>
            Creating.ImportModel(body);

        object EditorApi.IHost.GetCreatureAi(string relPath) =>
            Creatures.GetCreatureAi(relPath);
        object EditorApi.IHost.EditCreatureAi(JsonNode body) =>
            Creatures.EditCreatureAi(body);
        Task<object> EditorApi.IHost.RespawnEntity(JsonNode body) =>
            Creatures.RespawnEntity(body);

        Task<object> EditorApi.IHost.TriggerCompile(System.Text.Json.Nodes.JsonNode body) =>
            Edits.TriggerCompile(body);

        Task<object> EditorApi.IHost.CreateMod(JsonNode body) =>
            Files.CreateMod(body);
        Task<object> EditorApi.IHost.OpenMod(string folder) =>
            Files.OpenMod(folder);

        Task<object> EditorApi.IHost.Play(string world, string playStyle, string join, string password, string[] addModPaths, bool? loadOpenMod) =>
            Game.Play(world, playStyle, join, password, addModPaths, loadOpenMod);
        Task<object> EditorApi.IHost.Stop() =>
            Game.Stop();
        Task<object> EditorApi.IHost.GetViewport() =>
            Game.GetViewport();
        Task<object> EditorApi.IHost.SetViewport(System.Text.Json.Nodes.JsonNode body) =>
            Game.SetViewport(body);
        Task<object> EditorApi.IHost.GetDebugOverlay() =>
            Game.GetDebugOverlay();
        Task<object> EditorApi.IHost.SetDebugOverlay(System.Text.Json.Nodes.JsonNode body) =>
            Game.SetDebugOverlay(body);
        Task<object> EditorApi.IHost.MeasureCost(System.Text.Json.Nodes.JsonNode body) =>
            Cost.Measure(body);
        Task<object> EditorApi.IHost.PopOut(bool popOut) =>
            Game.PopOut(popOut);

        object EditorApi.IHost.ListAssets() =>
            Inspector.ListAssets();
        object EditorApi.IHost.InspectAsset(string relPath) =>
            Inspector.InspectAsset(relPath);
        object EditorApi.IHost.EditAsset(JsonNode body) =>
            Inspector.EditAsset(body);
        object EditorApi.IHost.AssetHistory(string action, string relPath) =>
            Inspector.AssetHistory(action, relPath);
        Task<object> EditorApi.IHost.PreviewAsset(JsonNode body) =>
            Inspector.PreviewAsset(body);
        Task<object> EditorApi.IHost.EngineSchema(string kind, string filter, string domain, int limit) =>
            Inspector.EngineSchema(kind, filter, domain, limit);

        Task<object> EditorApi.IHost.ListSounds(string domain, string filter, int limit) =>
            Media.ListSounds(domain, filter, limit);
        Task<object> EditorApi.IHost.PlaySound(JsonNode body) =>
            Media.PlaySound(body);
        Task<object> EditorApi.IHost.SpawnParticles(JsonNode body) =>
            Media.SpawnParticles(body);
        Task<object> EditorApi.IHost.ListShaders(string domain, string filter) =>
            Media.ListShaders(domain, filter);

        Task<object> EditorApi.IHost.Place(string code) =>
            Outline.Place(code);
        Task<object> EditorApi.IHost.Select(JsonNode body) =>
            Outline.Select(body);
        Task<object> EditorApi.IHost.Focus(JsonNode body) =>
            Outline.Focus(body);
        Task<object> EditorApi.IHost.TeleportSelected(JsonNode body) =>
            Outline.TeleportSelected(body);
        object EditorApi.IHost.OpenSelectedAsset() =>
            Outline.OpenSelectedAsset();
        Task<object> EditorApi.IHost.RemoveSelectedEntity() =>
            Outline.RemoveSelectedEntity();
        Task<object> EditorApi.IHost.Inspect(long? id) =>
            Outline.Inspect(id);

        object EditorApi.IHost.PreviewPatch(string relPath) =>
            Patches.PreviewPatch(relPath);

        object EditorApi.IHost.GetProblems() =>
            Problems.GetProblems();

        object EditorApi.IHost.GetManifest() =>
            Release.GetManifest();
        object EditorApi.IHost.EditManifest(JsonNode body) =>
            Release.EditManifest(body);
        Task<object> EditorApi.IHost.ShipPreflight(JsonNode body) =>
            Release.ShipPreflight(body);
        object EditorApi.IHost.ListPackages(string modId) =>
            Release.ListPackages(modId);
        Task<object> EditorApi.IHost.VerifyPackage(JsonNode body) =>
            Release.VerifyPackage(body);
        object EditorApi.IHost.BuildReleaseBundle(JsonNode body) =>
            Release.BuildReleaseBundle(body);
        Task<object> EditorApi.IHost.PublishRelease(JsonNode body) =>
            Release.PublishRelease(body);

        object EditorApi.IHost.GetShapeTree(string path) =>
            Shapes.GetShapeTree(path);
        object EditorApi.IHost.EditShapeTree(JsonNode body) =>
            Shapes.EditShapeTree(body);
        object EditorApi.IHost.OpenInModelCreator(JsonNode body) =>
            Shapes.OpenInModelCreator(body);

        object EditorApi.IHost.GetTranslations(string locale, bool missingOnly, string query) =>
            Translations.GetTranslations(locale, missingOnly, query);
        object EditorApi.IHost.SetTranslations(JsonNode body) =>
            Translations.SetTranslations(body);

        object EditorApi.IHost.DriveUi(JsonNode body) =>
            Ui.DriveUi(body);

        object EditorApi.IHost.GetWorldConfig() =>
            World.GetWorldConfig();
        object EditorApi.IHost.EditWorldConfig(JsonNode body) =>
            World.EditWorldConfig(body);
        Task<object> EditorApi.IHost.WorldGenInfo(string domain, string filter) =>
            World.WorldGenInfo(domain, filter);
        Task<object> EditorApi.IHost.WorldRegen(JsonNode body) =>
            World.WorldRegen(body);
        Task<object> EditorApi.IHost.WorldScan(JsonNode body, string cx, string cz, string radius, string codes, string structureFilter) =>
            World.WorldScan(body, cx, cz, radius, codes, structureFilter);
        Task<object> EditorApi.IHost.WorldSettingsGet(string mod, string filter) =>
            World.WorldSettingsGet(mod, filter);
        Task<object> EditorApi.IHost.WorldSettingsSet(JsonNode body) =>
            World.WorldSettingsSet(body);
        Task<object> EditorApi.IHost.WorldEnvironmentGet() =>
            World.WorldEnvironmentGet();
        Task<object> EditorApi.IHost.WorldEnvironmentSet(JsonNode body) =>
            World.WorldEnvironmentSet(body);
    }
}
