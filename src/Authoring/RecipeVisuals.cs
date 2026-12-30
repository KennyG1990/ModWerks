using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsLive.Checks;

namespace VsLive.Authoring
{
    internal sealed record RecipeIngredientSummary(string Symbol, string Type, string Code, int Quantity);

    internal sealed record RecipeVisualSummary(
        string Family,
        bool IsArrayRoot,
        int ArrayCount,
        int Width,
        int Height,
        bool Shapeless,
        string[] GridRows,
        string[][ ] Layers,
        int Rows,
        int Cols,
        RecipeIngredientSummary[] Ingredients,
        string OutputCode,
        string OutputType,
        int OutputQuantity);

    /// <summary>
    /// Visual analyzer and pure grid/voxel mutation helpers for Vintage Story crafting recipes.
    /// </summary>
    internal static class RecipeVisualModel
    {
        public static RecipeVisualSummary AnalyzeRecipe(string relPath, JToken parsed)
        {
            bool isArr = parsed is JArray;
            int arrCount = parsed is JArray pa ? pa.Count : (parsed is JObject ? 1 : 0);
            var obj = parsed as JObject ?? (parsed is JArray a && a.Count > 0 ? a[0] as JObject : null);
            if (obj == null) return null;

            string normPath = (relPath ?? "").Replace('\\', '/').ToLowerInvariant();
            string family = normPath.Contains("/recipes/grid/") ? "grid"
                : normPath.Contains("/recipes/smithing/") ? "smithing"
                : normPath.Contains("/recipes/knapping/") ? "knapping"
                : normPath.Contains("/recipes/clayforming/") ? "clayforming"
                : normPath.Contains("/recipes/barrel/") ? "barrel"
                : normPath.Contains("/recipes/cooking/") ? "cooking"
                : normPath.Contains("/recipes/alloy/") ? "alloy"
                : AssetModel.GetIgnoreCase(obj, "ingredientPattern") != null ? "grid"
                : AssetModel.GetIgnoreCase(obj, "pattern") != null ? "smithing"
                : AssetModel.GetIgnoreCase(obj, "sealHours") != null ? "barrel"
                : AssetModel.GetIgnoreCase(obj, "cooksInto") != null ? "cooking"
                : "alloy";

            var ingredients = new List<RecipeIngredientSummary>();
            var ingTok = AssetModel.GetIgnoreCase(obj, "ingredients");
            if (AssetModel.GetIgnoreCase(obj, "ingredient") is JObject singleIng)
            {
                ingredients.Add(new RecipeIngredientSummary(
                    "#",
                    (string)AssetModel.GetIgnoreCase(singleIng, "type") ?? "item",
                    (string)AssetModel.GetIgnoreCase(singleIng, "code") ?? "",
                    (int?)AssetModel.GetIgnoreCase(singleIng, "quantity") ?? 1));
            }
            else if (ingTok is JObject ingMap)
            {
                foreach (var p in ingMap.Properties())
                {
                    if (p.Value is not JObject valObj) continue;
                    ingredients.Add(new RecipeIngredientSummary(
                        p.Name,
                        (string)AssetModel.GetIgnoreCase(valObj, "type") ?? "item",
                        (string)AssetModel.GetIgnoreCase(valObj, "code") ?? "",
                        (int?)AssetModel.GetIgnoreCase(valObj, "quantity") ?? 1));
                }
            }
            else if (ingTok is JArray ingArr)
            {
                for (int i = 0; i < ingArr.Count; i++)
                {
                    if (ingArr[i] is not JObject itemObj) continue;
                    var vsCode = (string)AssetModel.GetPath(itemObj, "validStacks.0.code");
                    var vsType = (string)AssetModel.GetPath(itemObj, "validStacks.0.type");
                    ingredients.Add(new RecipeIngredientSummary(
                        (i + 1).ToString(CultureInfo.InvariantCulture),
                        vsType ?? (string)AssetModel.GetIgnoreCase(itemObj, "type") ?? "item",
                        vsCode ?? (string)AssetModel.GetIgnoreCase(itemObj, "code") ?? "",
                        (int?)AssetModel.GetIgnoreCase(itemObj, "quantity") ?? (int?)AssetModel.GetIgnoreCase(itemObj, "minQuantity") ?? 1));
                }
            }

            int w = Math.Clamp((int?)AssetModel.GetIgnoreCase(obj, "width") ?? 2, 1, 3);
            int h = Math.Clamp((int?)AssetModel.GetIgnoreCase(obj, "height") ?? 1, 1, 3);
            bool shapeless = (bool?)AssetModel.GetIgnoreCase(obj, "shapeless") ?? false;
            var gridRows = Array.Empty<string>();
            if (family == "grid")
            {
                var pat = (string)AssetModel.GetIgnoreCase(obj, "ingredientPattern") ?? "";
                gridRows = NormalizeGridRows(pat, w, h);
            }

            var layers = Array.Empty<string[]>();
            int rows = 0, cols = 0;
            if (AssetModel.GetIgnoreCase(obj, "pattern") is JArray patArr && patArr.Count > 0)
            {
                var layerList = new List<string[]>();
                foreach (var lTok in patArr.OfType<JArray>())
                {
                    var rowArr = lTok.Select(r => (string)r ?? "").ToArray();
                    if (rowArr.Length > 0)
                    {
                        rows = Math.Max(rows, rowArr.Length);
                        cols = Math.Max(cols, rowArr.Max(r => r.Length));
                        layerList.Add(rowArr);
                    }
                }
                layers = layerList.ToArray();
            }

            var outObj = (AssetModel.GetIgnoreCase(obj, "output") ?? AssetModel.GetIgnoreCase(obj, "cooksInto")) as JObject;
            var outCode = (string)AssetModel.GetIgnoreCase(outObj, "code") ?? "";
            var outType = (string)AssetModel.GetIgnoreCase(outObj, "type") ?? "item";
            int outQty = (int?)AssetModel.GetIgnoreCase(outObj, "quantity") ?? 1;

            return new RecipeVisualSummary(family, isArr, arrCount, w, h, shapeless, gridRows, layers, rows, cols,
                ingredients.ToArray(), outCode, outType, outQty);
        }

        public static string[] NormalizeGridRows(string pattern, int width, int height)
        {
            width = Math.Clamp(width, 1, 3);
            height = Math.Clamp(height, 1, 3);
            var rawRows = (pattern ?? "")
                .Replace("\r\n", "\n")
                .Split(new[] { ',', '\n' }, StringSplitOptions.None)
                .ToList();
            var rows = new string[height];
            for (int r = 0; r < height; r++)
            {
                var src = r < rawRows.Count ? rawRows[r] : "";
                var chars = new char[width];
                for (int c = 0; c < width; c++)
                    chars[c] = c < src.Length ? src[c] : '_';
                rows[r] = new string(chars);
            }
            return rows;
        }

        public static string SetGridCell(string pattern, int width, int height, int row, int col, char symbol)
        {
            var rows = NormalizeGridRows(pattern, width, height);
            if (row >= 0 && row < rows.Length && col >= 0 && col < rows[row].Length)
            {
                var chars = rows[row].ToCharArray();
                chars[col] = symbol;
                rows[row] = new string(chars);
            }
            return string.Join(",", rows);
        }

        public static List<string[]> ParseVoxelText(string patternText)
        {
            var layers = new List<string[]>();
            var cur = new List<string>();
            foreach (var rawLine in (patternText ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line == "---")
                {
                    if (cur.Count > 0) { layers.Add(cur.ToArray()); cur.Clear(); }
                    continue;
                }
                cur.Add(line);
            }
            if (cur.Count > 0) layers.Add(cur.ToArray());
            return layers;
        }

        public static string FormatVoxelText(IReadOnlyList<string[]> layers) =>
            string.Join("\n---\n", layers.Select(l => string.Join("\n", l)));

        public static string ToggleVoxelCell(string patternText, int layer, int row, int col)
        {
            var layers = ParseVoxelText(patternText);
            if (layer >= 0 && layer < layers.Count && row >= 0 && row < layers[layer].Length)
            {
                var rStr = layers[layer][row];
                if (col >= 0 && col < rStr.Length)
                {
                    var chars = rStr.ToCharArray();
                    chars[col] = chars[col] == '#' ? '_' : '#';
                    layers[layer][row] = new string(chars);
                }
            }
            return FormatVoxelText(layers);
        }

        public static string AddVoxelLayer(string patternText, int defaultRows = 4, int defaultCols = 4)
        {
            var layers = ParseVoxelText(patternText);
            int rows = layers.Count > 0 ? layers[0].Length : defaultRows;
            int cols = layers.Count > 0 && layers[0].Length > 0 ? layers[0][0].Length : defaultCols;
            var emptyLayer = Enumerable.Range(0, rows).Select(_ => new string('_', cols)).ToArray();
            layers.Add(emptyLayer);
            return FormatVoxelText(layers);
        }

        public static string RemoveVoxelLayer(string patternText, int layerIndex)
        {
            var layers = ParseVoxelText(patternText);
            if (layers.Count > 1 && layerIndex >= 0 && layerIndex < layers.Count)
                layers.RemoveAt(layerIndex);
            return FormatVoxelText(layers);
        }
    }
}
