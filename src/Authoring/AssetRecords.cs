using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsLive.Checks;
using SysJsonObject = System.Text.Json.Nodes.JsonObject;
using SysJsonArray = System.Text.Json.Nodes.JsonArray;
using SysJsonNode = System.Text.Json.Nodes.JsonNode;

namespace VsLive.Authoring
{
    internal sealed record ModProjectInfo(
        string ModDir,
        string ModId,
        string Name,
        string Version,
        string Type,
        string Side,
        string Description);

    internal sealed record AssetListEntry(string Path, string Kind, string Name);

    internal sealed record AssetField(
        string Key,
        string Label,
        string Type,
        string Value,
        string Group = "Common",
        string[] Choices = null,
        string Help = null);

    internal sealed record AssetMediaInfo(
        string Format,
        string AssetRef,
        long SizeBytes,
        int? Width = null,
        int? Height = null,
        int? SampleRate = null,
        int? Channels = null,
        int? ElementCount = null,
        int? AnimationCount = null,
        string Summary = null);

    internal sealed record InspectedAsset(
        string Path,
        string FullPath,
        string Kind,
        string ModId,
        string RawText,
        AssetField[] Fields,
        List<string> Findings,
        bool CanUndo,
        bool CanRedo,
        int UndoCount,
        int RedoCount,
        AssetMediaInfo Media = null,
        string PreviewCode = null,
        VariantExpansion Variants = null);

    internal sealed record EngineSchemaSnapshot(
        string[] BlockClasses,
        string[] ItemClasses,
        string[] EntityClasses,
        string[] BlockBehaviors,
        string[] CollectibleBehaviors,
        string[] EntityBehaviors,
        string[] BlockEntityClasses,
        string[] AiTasks,
        string[] BlockMaterials,
        string[] DrawTypes,
        string[] FoodCategories,
        string[] Tools)
    {
        static string[] ReadArr(SysJsonNode node, string key) =>
            node?[key] is SysJsonArray arr
                ? arr.Select(x => x?.ToString()).Where(s => !string.IsNullOrEmpty(s)).ToArray()
                : Array.Empty<string>();

        public static EngineSchemaSnapshot FromJson(SysJsonNode node)
        {
            if (node is not SysJsonObject obj) return null;
            var snap = new EngineSchemaSnapshot(
                ReadArr(obj, "blockClasses"),
                ReadArr(obj, "itemClasses"),
                ReadArr(obj, "entityClasses"),
                ReadArr(obj, "blockBehaviors"),
                ReadArr(obj, "collectibleBehaviors"),
                ReadArr(obj, "entityBehaviors"),
                ReadArr(obj, "blockEntityClasses"),
                ReadArr(obj, "aiTasks"),
                ReadArr(obj, "blockMaterials"),
                ReadArr(obj, "drawTypes"),
                ReadArr(obj, "foodCategories"),
                ReadArr(obj, "tools"));
            return snap.BlockMaterials.Length == 0 && snap.EntityClasses.Length == 0 ? null : snap;
        }

        public static object OfflineFallback() => new
        {
            blockClasses = Array.Empty<string>(),
            itemClasses = Array.Empty<string>(),
            entityClasses = new[] { "EntityAgent", "EntityHumanoid" },
            blockBehaviors = Array.Empty<string>(),
            collectibleBehaviors = Array.Empty<string>(),
            entityBehaviors = Array.Empty<string>(),
            blockEntityClasses = Array.Empty<string>(),
            aiTasks = Array.Empty<string>(),
            blockMaterials = new[] { "Stone", "Wood", "Soil", "Metal", "Glass", "Cloth", "Ceramic", "Plant", "Other" },
            drawTypes = new[] { "Cube", "JSON", "Empty", "SurfaceLayer", "Cross", "Liquid" },
            foodCategories = new[] { "Fruit", "Vegetable", "Grain", "Protein", "Dairy" },
            tools = new[] { "pickaxe", "axe", "shovel", "sword", "knife", "hammer", "saw", "chisel", "shears", "hoe", "scythe" },
            matches = Array.Empty<string>()
        };
    }
}
