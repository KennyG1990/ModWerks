using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsLive.Checks;
using SysJsonNode = System.Text.Json.Nodes.JsonNode;

namespace VsLive.Authoring
{
    internal sealed record CreatureSpawnReport(
        bool HasClimate,
        bool HasWorldgen,
        bool HasRuntime,
        string Summary,
        string[] Warnings);

    /// <summary>
    /// Summarizes creature spawnConditions and flags invalid climate/light/chance ranges before live apply.
    /// </summary>
    internal static class CreatureSpawnAnalyzer
    {
        public static CreatureSpawnReport Analyze(JObject creatureRoot)
        {
            var sc = AssetModel.GetPath(creatureRoot, "server.spawnConditions") as JObject;
            if (sc == null || !sc.HasValues)
                return new CreatureSpawnReport(false, false, false, "Spawn rules: none configured (manual spawn only)", Array.Empty<string>());

            var climate = AssetModel.GetIgnoreCase(sc, "climate") as JObject;
            var worldgen = AssetModel.GetIgnoreCase(sc, "worldgen") as JObject;
            var runtime = AssetModel.GetIgnoreCase(sc, "runtime") as JObject;

            bool hasClimate = climate != null && climate.HasValues;
            bool hasWorldgen = worldgen != null && worldgen.HasValues;
            bool hasRuntime = runtime != null && runtime.HasValues;

            var summaryParts = new List<string>();
            var warnings = new List<string>();

            static double? Num(JToken tok)
            {
                if (tok == null || tok.Type == JTokenType.Null) return null;
                if (tok is JValue jv && double.TryParse(Convert.ToString(jv.Value, CultureInfo.InvariantCulture),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    return d;
                return null;
            }

            void CheckMinMax(JObject scope, string minKey, string maxKey, string label, double? loBound = null, double? hiBound = null)
            {
                if (scope == null) return;
                var minV = Num(AssetModel.GetIgnoreCase(scope, minKey));
                var maxV = Num(AssetModel.GetIgnoreCase(scope, maxKey));
                if (minV.HasValue && (!double.IsFinite(minV.Value) || (loBound.HasValue && minV < loBound) || (hiBound.HasValue && minV > hiBound)))
                    warnings.Add($"{label} {minKey}={minV.Value} outside valid range.");
                if (maxV.HasValue && (!double.IsFinite(maxV.Value) || (loBound.HasValue && maxV < loBound) || (hiBound.HasValue && maxV > hiBound)))
                    warnings.Add($"{label} {maxKey}={maxV.Value} outside valid range.");
                if (minV.HasValue && maxV.HasValue && minV.Value > maxV.Value)
                    warnings.Add($"{label} inverted range: {minKey} ({minV.Value}) > {maxKey} ({maxV.Value}).");
            }

            if (hasClimate)
            {
                CheckMinMax(climate, "minTemp", "maxTemp", "Climate");
                CheckMinMax(climate, "minRain", "maxRain", "Climate", 0.0, 1.0);
                CheckMinMax(climate, "minForest", "maxForest", "Climate", 0.0, 1.0);
                CheckMinMax(climate, "minY", "maxY", "Climate", 0.0, 2.0);
                var bits = new List<string>();
                var t0 = Num(AssetModel.GetIgnoreCase(climate, "minTemp"));
                var t1 = Num(AssetModel.GetIgnoreCase(climate, "maxTemp"));
                if (t0.HasValue || t1.HasValue) bits.Add($"temp {t0?.ToString("0.#", CultureInfo.InvariantCulture) ?? "-inf"}..{t1?.ToString("0.#", CultureInfo.InvariantCulture) ?? "+inf"}°C");
                var r0 = Num(AssetModel.GetIgnoreCase(climate, "minRain"));
                var r1 = Num(AssetModel.GetIgnoreCase(climate, "maxRain"));
                if (r0.HasValue || r1.HasValue) bits.Add($"rain {r0?.ToString("0.##", CultureInfo.InvariantCulture) ?? "0"}..{r1?.ToString("0.##", CultureInfo.InvariantCulture) ?? "1"}");
                var f0 = Num(AssetModel.GetIgnoreCase(climate, "minForest"));
                var f1 = Num(AssetModel.GetIgnoreCase(climate, "maxForest"));
                if (f0.HasValue || f1.HasValue) bits.Add($"forest {f0?.ToString("0.##", CultureInfo.InvariantCulture) ?? "0"}..{f1?.ToString("0.##", CultureInfo.InvariantCulture) ?? "1"}");
                summaryParts.Add("Climate: " + (bits.Count > 0 ? string.Join(", ", bits) : "configured"));
            }

            if (hasWorldgen)
            {
                var avg = Num(AssetModel.GetPath(worldgen, "triesPerChunk.avg"));
                if (avg.HasValue && (!double.IsFinite(avg.Value) || avg.Value < 0))
                    warnings.Add($"Worldgen triesPerChunk.avg ({avg.Value}) must be >= 0.");
                var wgGroup = (string)AssetModel.GetIgnoreCase(worldgen, "group");
                bool surf = AssetModel.GetIgnoreCase(worldgen, "tryOnlySurface")?.Value<bool>() == true;
                var bits = new List<string>();
                if (avg.HasValue) bits.Add($"{avg.Value:0.###}/chunk");
                if (!string.IsNullOrEmpty(wgGroup)) bits.Add(wgGroup);
                if (surf) bits.Add("surface");
                summaryParts.Add("Worldgen: " + (bits.Count > 0 ? string.Join(", ", bits) : "configured"));
            }

            if (hasRuntime)
            {
                var rtGroup = (string)AssetModel.GetIgnoreCase(runtime, "group");
                var chance = Num(AssetModel.GetIgnoreCase(runtime, "chance"));
                var maxQty = Num(AssetModel.GetIgnoreCase(runtime, "maxQuantity"));
                if (string.IsNullOrWhiteSpace(rtGroup))
                    warnings.Add("Runtime spawnConditions has settings without 'group' (passive/neutral/hostile).");
                if (chance.HasValue && (!double.IsFinite(chance.Value) || chance.Value < 0 || chance.Value > 1))
                    warnings.Add($"Runtime chance ({chance.Value}) should be in [0, 1].");
                if (maxQty.HasValue && (!double.IsFinite(maxQty.Value) || maxQty.Value < 0))
                    warnings.Add($"Runtime maxQuantity ({maxQty.Value}) must be >= 0.");
                CheckMinMax(runtime, "minLightLevel", "maxLightLevel", "Runtime", 0, 32);

                var bits = new List<string>();
                if (!string.IsNullOrWhiteSpace(rtGroup)) bits.Add(rtGroup);
                if (chance.HasValue) bits.Add($"chance {chance.Value:0.####}");
                if (maxQty.HasValue) bits.Add($"max {maxQty.Value:0}");
                var l0 = Num(AssetModel.GetIgnoreCase(runtime, "minLightLevel"));
                var l1 = Num(AssetModel.GetIgnoreCase(runtime, "maxLightLevel"));
                if (l0.HasValue || l1.HasValue) bits.Add($"light {l0?.ToString("0", CultureInfo.InvariantCulture) ?? "0"}..{l1?.ToString("0", CultureInfo.InvariantCulture) ?? "32"}");
                summaryParts.Add("Runtime: " + (bits.Count > 0 ? string.Join(", ", bits) : "configured"));
            }

            string summary = summaryParts.Count > 0
                ? string.Join(" · ", summaryParts)
                : "Spawn rules: empty";
            return new CreatureSpawnReport(hasClimate, hasWorldgen, hasRuntime, summary, warnings.ToArray());
        }
    }
}
