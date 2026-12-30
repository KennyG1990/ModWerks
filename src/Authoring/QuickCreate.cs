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
    internal static class QuickCreate
    {
        /// <summary>
        /// Where a new mod goes when nobody says so: beside the open mod, but never into a folder of an editor. Whoever
        /// deletes an old version of the editor would delete their mods with it.
        /// </summary>
        /// <param name="homes">Where it goes instead, the first that is a folder on this computer: the documents, then the user's own folder.</param>
        public static string ParentForNewMod(string openMod, params string[] homes)
        {
            string beside = string.IsNullOrWhiteSpace(openMod) ? null : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(openMod)));
            if (beside != null && !InAnEditor(beside)) return beside;
            if (homes.Length == 0)
                homes = new[] { Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
            string home = homes.FirstOrDefault(h => !string.IsNullOrWhiteSpace(h) && Path.IsPathFullyQualified(h) && !MovedMods.OnNetwork(h))
                ?? throw new InvalidOperationException("There is no documents folder on this computer. Name the folder for the new mod.");
            return Path.Combine(home, "Vintage Story mods");
        }

        static bool InAnEditor(string folder)
        {
            if (MovedMods.OnNetwork(folder)) return true;   // not a place for a mod either: the editor plays none from there
            for (var at = FileHolders.RealFolder(folder); at != null; at = Path.GetDirectoryName(at))
                if (File.Exists(Path.Combine(at, "bin", "VsLive.Editor.exe"))) return true;
            return false;
        }

        public static ModProjectInfo CreateMod(
            string parentDir,
            string folder,
            string modId,
            string name,
            string version,
            string type,
            string side,
            string description)
        {
            if (string.IsNullOrWhiteSpace(parentDir))
                throw new ArgumentException("Parent folder is required.");
            AssetModel.ValidateNewFolder(folder);
            AssetModel.ValidateNewModId(modId);
            version = string.IsNullOrWhiteSpace(version) ? "0.0.1" : version.Trim();
            AssetModel.ValidateSemVer(version);
            name = string.IsNullOrWhiteSpace(name) ? folder : name.Trim();
            type = string.IsNullOrWhiteSpace(type) ? "code" : type.Trim().ToLowerInvariant();
            if (type is not ("code" or "content"))
                throw new ArgumentException($"Unsupported mod type '{type}' for Quick Create; use 'code', or 'content' for a mod without C#.");

            side = string.IsNullOrWhiteSpace(side) ? "Universal" : side.Trim();
            if (side is not ("Universal" or "Server" or "Client"))
                throw new ArgumentException("Side must be Universal, Server, or Client.");
            if (type == "content" && side != "Universal")
                throw new ArgumentException($"A mod without code is on both sides, whatever its side says. Leave out the side, or use type 'code' for a mod of the {side.ToLowerInvariant()} alone.");

            var parentFull = Path.GetFullPath(parentDir);
            Directory.CreateDirectory(parentFull);
            var modDir = Path.Combine(parentFull, folder);
            if (Directory.Exists(modDir))
                throw new InvalidOperationException($"Folder already exists: {modDir}");

            var safeNs = ToPascalIdentifier(folder);
            if (string.IsNullOrEmpty(safeNs)) safeNs = "LiveModSample";

            Directory.CreateDirectory(modDir);
            var modinfo = new JObject
            {
                ["type"] = type,
                ["modid"] = modId,
                ["name"] = name,
                ["version"] = version,
                ["side"] = side,
                ["description"] = description ?? "",
                ["dependencies"] = new JObject { ["game"] = "1.22.0" }
            };
            File.WriteAllText(Path.Combine(modDir, "modinfo.json"), modinfo.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
            WriteDefaultIcon(Path.Combine(modDir, "modicon.png"));

            var cs = $$"""
using Vintagestory.API.Common;

namespace {{safeNs}}
{
    public class {{safeNs}}ModSystem : ModSystem
    {
    }
}
""";
            if (type == "code") File.WriteAllText(Path.Combine(modDir, safeNs + "ModSystem.cs"), cs.Replace("\r\n", "\n"), new UTF8Encoding(false));

            var langDir = Path.Combine(modDir, "assets", modId, "lang");
            Directory.CreateDirectory(langDir);
            var tab = new JObject { ["tabname-" + modId] = name };
            File.WriteAllText(Path.Combine(langDir, "en.json"), tab.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(langDir, "fr.json"), tab.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));

            var findings = ModDoctor.Check(modDir);
            var errors = findings.Where(f => f.Severity == Severity.Error).ToList();
            if (errors.Count > 0)
                throw new InvalidOperationException("ModDoctor reported errors in newly created mod: " + string.Join("; ", errors));

            return AssetModel.ReadProjectInfo(modDir);
        }

        public static (string RelPath, string FullPath, string FullCode, List<string> Findings) CreateAsset(string modDir, string kind, SysJsonObject spec, string gameDir = null, string dataPath = null)
        {
            var project = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("Open a valid mod with modinfo.json before creating an asset.");

            kind = (kind ?? "").Trim().ToLowerInvariant();
            if (kind == "code")
            {
                var tplId = Str(spec, "template") ?? "modsystem";
                var clsName = Str(spec, "class_name") ?? Str(spec, "className");
                var regCode = Str(spec, "registration_code") ?? Str(spec, "registrationCode") ?? Str(spec, "code");
                var ns = Str(spec, "namespace");
                var folder = Str(spec, "folder");
                bool autoReg = Bool(spec, "auto_register", Bool(spec, "autoRegister", true));
                bool overwriteCode = Bool(spec, "overwrite", false);
                var created = CodeTemplateService.CreateCodeFile(modDir, tplId, clsName, regCode, ns, folder, autoReg, overwriteCode, gameDir);
                return (created.RelPath, created.FullPath, created.RegisteredCode, created.Findings);
            }
            if (kind == "worldconfig")
            {
                var (_, fullPathWc, wcCode, wcState) = WorldConfigService.UpsertAttribute(modDir, spec, null);
                return ("worldconfig.json", fullPathWc, $"{project.ModId}:{wcCode}", wcState.Findings.ToList());
            }

            string code = Str(spec, "code");
            AssetModel.ValidateCode(code);
            AssetRename.CheckNew(modDir, project.ModId, kind, code, dataPath);
            string displayName = Str(spec, "display_name") ?? Str(spec, "name") ?? HumanName(code);
            string modId = project.ModId;
            string fullCode = $"{modId}:{code}";

            string relPath;
            bool allowExistingFile = false;
            JToken payload;
            var pendingLang = new List<(string Locale, string Key, string Value)>();
            JObject existingArrayAppendEntry = null;

            switch (kind)
            {
                case "block":
                {
                    relPath = $"assets/{modId}/blocktypes/{code}.json";
                    var rawTex = Str(spec, "texture");
                    var texture = string.IsNullOrEmpty(rawTex) ? "game:block/stone/brick/granite1" : rawTex;
                    var rawMat = Str(spec, "blockmaterial");
                    var material = string.IsNullOrEmpty(rawMat) ? "Stone" : rawMat;
                    double resistance = Dbl(spec, "resistance", 2.0);
                    int[] hsv = IntTriple(spec, "lightHsv");
                    int absorb = spec.ContainsKey("lightAbsorption") ? Int(spec, "lightAbsorption", 99) : (hsv != null ? 0 : 99);

                    var obj = new JObject
                    {
                        ["code"] = code,
                        ["drawtype"] = Str(spec, "drawtype") ?? "Cube",
                        ["blockmaterial"] = material,
                        ["resistance"] = resistance,
                        ["lightAbsorption"] = absorb,
                    };
                    if (hsv != null)
                        obj["lightHsv"] = new JArray(hsv[0], hsv[1], hsv[2]);
                    var placeSound = Str(spec, "placeSound");
                    if (!string.IsNullOrEmpty(placeSound))
                        obj["sounds"] = new JObject { ["place"] = placeSound };
                    obj["textures"] = new JObject { ["all"] = new JObject { ["base"] = texture } };
                    obj["creativeinventory"] = new JObject
                    {
                        ["general"] = new JArray("*"),
                        [modId] = new JArray("*")
                    };
                    payload = obj;
                    pendingLang.Add(("en", "block-" + code, displayName));
                    pendingLang.Add(("fr", "block-" + code, displayName));
                    break;
                }
                case "item":
                {
                    relPath = $"assets/{modId}/itemtypes/{code}.json";
                    double satiety = Dbl(spec, "satiety", 0);
                    bool isFood = Bool(spec, "isFood") || satiety > 0;
                    string foodCategory = Str(spec, "foodcategory") ?? "Fruit";
                    string tool = Str(spec, "tool");
                    int maxStack = Int(spec, "maxstacksize", isFood ? 32 : (!string.IsNullOrEmpty(tool) ? 1 : 64));
                    var rawTex = Str(spec, "texture");
                    string texture = !string.IsNullOrEmpty(rawTex) ? rawTex : (isFood ? "game:item/food/fruit/pear" : "game:item/resource/ironbloom");

                    var obj = new JObject
                    {
                        ["code"] = code,
                        ["maxstacksize"] = maxStack,
                        ["texture"] = new JObject { ["base"] = texture },
                        ["creativeinventory"] = new JObject
                        {
                            ["general"] = new JArray("*"),
                            ["items"] = new JArray("*"),
                            [modId] = new JArray("*")
                        }
                    };
                    if (!string.IsNullOrWhiteSpace(tool))
                    {
                        obj["tool"] = tool;
                        obj["tooltier"] = Int(spec, "tooltier", 2);
                        obj["durability"] = Int(spec, "durability", 200);
                        obj["attackpower"] = Dbl(spec, "attackpower", 2.5);
                    }
                    else if (spec.ContainsKey("durability") && Int(spec, "durability", 0) > 0)
                    {
                        obj["durability"] = Int(spec, "durability", 100);
                    }
                    if (isFood)
                    {
                        obj["nutritionProps"] = new JObject
                        {
                            ["foodcategory"] = foodCategory,
                            ["satiety"] = satiety > 0 ? satiety : 150
                        };
                        obj["transitionableProps"] = new JArray(new JObject
                        {
                            ["type"] = "Perish",
                            ["freshHours"] = new JObject { ["avg"] = 48 },
                            ["transitionHours"] = new JObject { ["avg"] = 24 },
                            ["transitionRatio"] = 1,
                            ["transitionedStack"] = new JObject { ["type"] = "item", ["code"] = "game:rot" }
                        });
                    }
                    payload = obj;
                    string desc = Str(spec, "description") ?? $"{displayName} created with ModWerks Quick Create.";
                    pendingLang.Add(("en", "item-" + code, displayName));
                    pendingLang.Add(("fr", "item-" + code, displayName));
                    pendingLang.Add(("en", "itemdesc-" + code, desc));
                    pendingLang.Add(("fr", "itemdesc-" + code, desc));
                    break;
                }
                case "recipe":
                {
                    string family = (Str(spec, "family") ?? "grid").Trim().ToLowerInvariant();
                    var rawOut = Str(spec, "outputCode");
                    string outCode = string.IsNullOrEmpty(rawOut)
                        ? (family == "alloy" ? "game:ingot-electrum" : "game:stick")
                        : rawOut;
                    string outType = Str(spec, "outputType") ?? (family == "alloy" && string.IsNullOrEmpty(rawOut) ? "item" : InferCollectibleType(modDir, modId, outCode, gameDir));
                    int outQty = Math.Max(1, Int(spec, "outputQuantity", 1));
                    var outStack = new JObject { ["type"] = outType, ["code"] = outCode, ["quantity"] = outQty };
                    var rawIng = Str(spec, "ingredientCode");
                    string ingCode = string.IsNullOrEmpty(rawIng) ? null : rawIng;
                    string ingType = Str(spec, "ingredientType") ?? (ingCode != null ? InferCollectibleType(modDir, modId, ingCode, gameDir) : "item");
                    JToken CustomPattern(JToken fallback) =>
                        spec != null && spec.TryGetPropertyValue("pattern", out var pn) && pn != null
                            ? AssetModel.CoerceFieldValue("pattern", null, pn)
                            : fallback;

                    switch (family)
                    {
                        case "grid":
                            relPath = $"assets/{modId}/recipes/grid/{code}.json";
                            payload = new JObject
                            {
                                ["ingredientPattern"] = Str(spec, "ingredientPattern") ?? "AA",
                                ["width"] = Int(spec, "width", 2),
                                ["height"] = Int(spec, "height", 1),
                                ["shapeless"] = spec.ContainsKey("shapeless") ? Bool(spec, "shapeless") : true,
                                ["ingredients"] = new JObject
                                {
                                    ["A"] = new JObject { ["type"] = ingType, ["code"] = ingCode ?? "game:stick", ["quantity"] = 1 }
                                },
                                ["output"] = outStack
                            };
                            break;
                        case "smithing":
                            relPath = $"assets/{modId}/recipes/smithing/{code}.json";
                            payload = new JObject
                            {
                                ["code"] = fullCode,
                                ["name"] = fullCode,
                                ["ingredient"] = new JObject { ["type"] = ingType, ["code"] = ingCode ?? "game:ingot-copper", ["quantity"] = 1 },
                                ["pattern"] = CustomPattern(new JArray { new JArray("####", "####", "####", "####") }),
                                ["output"] = outStack
                            };
                            break;
                        case "knapping":
                            relPath = $"assets/{modId}/recipes/knapping/{code}.json";
                            payload = new JObject
                            {
                                ["name"] = fullCode,
                                ["ingredient"] = new JObject { ["type"] = ingType, ["code"] = ingCode ?? "game:flint", ["quantity"] = 1 },
                                ["pattern"] = CustomPattern(new JArray { new JArray("_#_", "###", "_#_") }),
                                ["output"] = outStack
                            };
                            break;
                        case "clayforming":
                            relPath = $"assets/{modId}/recipes/clayforming/{code}.json";
                            payload = new JObject
                            {
                                ["name"] = fullCode,
                                ["ingredient"] = new JObject { ["type"] = ingType, ["code"] = ingCode ?? "game:clay-blue", ["quantity"] = 1 },
                                ["pattern"] = CustomPattern(new JArray { new JArray("###", "###", "###") }),
                                ["output"] = outStack
                            };
                            break;
                        case "barrel":
                            relPath = $"assets/{modId}/recipes/barrel/{code}.json";
                            payload = new JObject
                            {
                                ["code"] = $"{modId}-{code}",
                                ["sealHours"] = Math.Max(1, Int(spec, "sealHours", 2)),
                                ["ingredients"] = new JArray(new JObject { ["type"] = ingType, ["code"] = ingCode ?? "game:flaxfibers", ["quantity"] = 2 }),
                                ["output"] = outStack
                            };
                            break;
                        case "cooking":
                            relPath = $"assets/{modId}/recipes/cooking/{code}.json";
                            payload = new JObject
                            {
                                ["code"] = $"{modId}-{code}",
                                ["isFood"] = false,
                                ["perishableProps"] = new JObject
                                {
                                    ["type"] = "None",
                                    ["transitionedStack"] = new JObject { ["type"] = outType, ["code"] = outCode }
                                },
                                ["shape"] = new JObject { ["base"] = "game:block/food/meal/liquid" },
                                ["ingredients"] = new JArray(new JObject
                                {
                                    ["code"] = "base",
                                    ["minQuantity"] = 1,
                                    ["maxQuantity"] = 1,
                                    ["validStacks"] = new JArray(new JObject { ["type"] = ingType, ["code"] = ingCode ?? "game:beeswax", ["quantity"] = 1 })
                                }),
                                ["cooksInto"] = outStack
                            };
                            break;
                        case "alloy":
                            relPath = $"assets/{modId}/recipes/alloy/{code}.json";
                            payload = new JObject
                            {
                                ["ingredients"] = new JArray(
                                    new JObject { ["type"] = "item", ["code"] = "game:ingot-silver", ["minratio"] = 0.30, ["maxratio"] = 0.35 },
                                    new JObject { ["type"] = "item", ["code"] = "game:ingot-gold", ["minratio"] = 0.65, ["maxratio"] = 0.70 }),
                                ["output"] = outStack
                            };
                            break;
                        default:
                            throw new ArgumentException($"Unsupported recipe family '{family}'. Choose grid, smithing, knapping, clayforming, barrel, cooking, or alloy.");
                    }
                    break;
                }
                case "creature":
                {
                    relPath = $"assets/{modId}/entities/{code}.json";
                    double maxHealth = Math.Max(1, Dbl(spec, "maxHealth", Dbl(spec, "maxhealth", 8)));
                    double moveSpeed = Math.Max(0.001, Dbl(spec, "movespeed", 0.012));
                    payload = new JObject
                    {
                        ["code"] = code,
                        ["class"] = "EntityAgent",
                        ["tags"] = new JArray("animal", "habitat-land"),
                        ["weight"] = Dbl(spec, "weight", 15),
                        ["collisionBoxSize"] = new JObject { ["x"] = 0.5, ["y"] = 0.6 },
                        ["selectionBoxSize"] = new JObject { ["x"] = 0.6, ["y"] = 0.7 },
                        ["deadHitboxSize"] = new JObject { ["x"] = 0.5, ["y"] = 0.25 },
                        ["eyeHeight"] = Dbl(spec, "eyeHeight", 0.5),
                        ["drops"] = new JArray(),
                        ["client"] = new JObject
                        {
                            ["renderer"] = "Shape",
                            ["shape"] = new JObject { ["base"] = Str(spec, "shape") ?? "game:entity/animal/bird/chicken/chicken-hen" },
                            ["textures"] = new JObject
                            {
                                ["hen"] = new JObject { ["base"] = Str(spec, "texture") ?? "game:entity/animal/bird/chicken/hen1" }
                            },
                            ["behaviors"] = new JArray(
                                new JObject { ["code"] = "repulseagents" },
                                new JObject { ["code"] = "controlledphysics", ["stepHeight"] = 1.1251 },
                                new JObject { ["code"] = "floatupwhenstuck", ["onlyWhenDead"] = true },
                                new JObject { ["code"] = "interpolateposition" })
                        },
                        ["server"] = new JObject
                        {
                            ["behaviors"] = new JArray(
                                new JObject { ["code"] = "repulseagents" },
                                new JObject { ["code"] = "controlledphysics", ["stepHeight"] = 1.1251 },
                                new JObject { ["code"] = "health", ["currenthealth"] = maxHealth, ["maxhealth"] = maxHealth },
                                new JObject { ["code"] = "emotionstates", ["states"] = new JArray() },
                                new JObject
                                {
                                    ["code"] = "taskai",
                                    ["aitasks"] = new JArray(new JObject
                                    {
                                        ["code"] = "wander",
                                        ["priority"] = 1.0,
                                        ["movespeed"] = moveSpeed,
                                        ["wanderChance"] = 0.02,
                                        ["maxHeight"] = 7
                                    })
                                })
                        }
                    };
                    pendingLang.Add(("en", "item-creature-" + code, displayName));
                    pendingLang.Add(("fr", "item-creature-" + code, displayName));
                    break;
                }
                case "patch":
                {
                    relPath = $"assets/{modId}/patches/{code}.json";
                    string op = Str(spec, "op") ?? "replace";
                    string targetPath = Str(spec, "path") ?? "/resistance";
                    string targetFile = Str(spec, "file") ?? "game:blocktypes/paperlantern.json";
                    string side = Str(spec, "side") ?? "Server";
                    JToken val = spec.ContainsKey("value")
                        ? AssetModel.CoerceFieldValue(targetPath, null, spec["value"])
                        : new JValue(1.5);
                    payload = new JArray(new JObject
                    {
                        ["op"] = op,
                        ["path"] = targetPath,
                        ["value"] = val,
                        ["file"] = targetFile,
                        ["side"] = side
                    });
                    break;
                }
                case "handbook":
                {
                    relPath = $"assets/{modId}/config/handbook/{code}.json";
                    var rawTitle = Str(spec, "title");
                    string titleText = string.IsNullOrEmpty(rawTitle) ? displayName : rawTitle;
                    var rawText = Str(spec, "text");
                    string bodyText = string.IsNullOrEmpty(rawText) ? $"Handbook guide for {displayName}." : rawText;
                    payload = new JObject
                    {
                        ["pageCode"] = $"{modId}-{code}",
                        ["title"] = $"{modId}:{code}-title",
                        ["text"] = $"{modId}:{code}-text"
                    };
                    pendingLang.Add(("en", $"{code}-title", titleText));
                    pendingLang.Add(("fr", $"{code}-title", titleText));
                    pendingLang.Add(("en", $"{code}-text", bodyText));
                    pendingLang.Add(("fr", $"{code}-text", bodyText));
                    break;
                }
                case "worldgen":
                {
                    string sub = (Str(spec, "subtype") ?? "blockpatch").Trim().ToLowerInvariant();
                    var rawWgBlock = Str(spec, "blockCode") ?? Str(spec, "block_code");
                    string blockCode = string.IsNullOrEmpty(rawWgBlock)
                        ? (sub == "deposit" || sub == "structure" ? "game:cobblestone-granite" : sub == "terrain" ? "game:soil-medium-normal" : "game:flower-horsetail-free")
                        : rawWgBlock;
                    if (sub == "structure")
                        return WorldgenAuthoringService.CreateStructure(modDir, modId, code, blockCode, displayName);
                    if (sub == "terrain")
                        return WorldgenAuthoringService.CreateTerrainPatch(modDir, modId, code,
                            Str(spec, "targetKind") ?? Str(spec, "target_kind") ?? Str(spec, "target") ?? "blocklayers", blockCode);
                    if (sub == "deposit")
                    {
                        relPath = $"assets/{modId}/worldgen/deposits/{code}.json";
                        double tries = Dbl(spec, "triesPerChunk", Dbl(spec, "tries_per_chunk", 4));
                        double radAvg = Dbl(spec, "radius", 5);
                        double thkAvg = Dbl(spec, "thickness", 2);
                        string inBlock = Str(spec, "inblock") ?? "game:rock-*";
                        payload = new JArray(new JObject
                        {
                            ["code"] = $"{modId}-{code}",
                            ["triesPerChunk"] = tries,
                            ["generator"] = Str(spec, "generator") ?? "disc-followsurface",
                            ["withOreMap"] = Bool(spec, "withOreMap", false),
                            ["attributes"] = new JObject
                            {
                                ["inblock"] = new JObject { ["code"] = inBlock, ["name"] = "rock" },
                                ["placeblock"] = new JObject { ["code"] = blockCode },
                                ["radius"] = new JObject { ["dist"] = "uniform", ["avg"] = radAvg, ["var"] = 2 },
                                ["yPosRel"] = new JObject { ["dist"] = "uniform", ["avg"] = Dbl(spec, "yPosRel", 0.65), ["var"] = 0.2 },
                                ["thickness"] = new JObject { ["dist"] = "uniform", ["avg"] = thkAvg, ["var"] = 1 }
                            }
                        });
                    }
                    else
                    {
                        relPath = $"assets/{modId}/worldgen/blockpatches/{code}.json";
                        payload = new JArray(new JObject
                        {
                            ["blockCodes"] = new JArray(blockCode),
                            ["minTemp"] = Int(spec, "minTemp", -30),
                            ["maxTemp"] = Int(spec, "maxTemp", 40),
                            ["minRain"] = Dbl(spec, "minRain", 0.0),
                            ["maxRain"] = Dbl(spec, "maxRain", 1.0),
                            ["placement"] = Str(spec, "placement") ?? "OnSurface",
                            ["quantity"] = new JObject { ["dist"] = "uniform", ["avg"] = Dbl(spec, "quantity", 5), ["var"] = 2 },
                            ["offsetX"] = new JObject { ["dist"] = "gaussian", ["avg"] = 0, ["var"] = 3 },
                            ["offsetZ"] = new JObject { ["dist"] = "gaussian", ["avg"] = 0, ["var"] = 3 },
                            ["chance"] = Dbl(spec, "chance", 1.0)
                        });
                    }
                    break;
                }
                case "trait":
                {
                    relPath = $"assets/{modId}/config/traits.json";
                    allowExistingFile = true;
                    var trType = (Str(spec, "type") ?? "positive").Trim().ToLowerInvariant();
                    if (trType is not ("positive" or "negative" or "mixed"))
                        throw new ArgumentException($"Unsupported trait type '{trType}'. Use positive, negative, or mixed.");
                    var attrsObj = new JObject();
                    if (spec != null && spec.TryGetPropertyValue("attributes", out var attrNode) && attrNode != null)
                    {
                        if (attrNode is SysJsonObject so)
                        {
                            foreach (var kv in so)
                            {
                                if (kv.Value != null && double.TryParse(kv.Value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) && double.IsFinite(dv))
                                    attrsObj[kv.Key] = dv;
                                else
                                    throw new ArgumentException($"Trait attribute '{kv.Key}' must be numeric.");
                            }
                        }
                        else
                        {
                            foreach (var kv in CharacterConfigService.ParseAttributesInline(attrNode.ToString()))
                                attrsObj[kv.Key] = kv.Value;
                        }
                    }
                    else
                    {
                        attrsObj["walkspeed"] = 0.1;
                    }
                    if (attrsObj.Count == 0)
                        throw new ArgumentException("Trait requires at least one numeric attribute.");

                    var existingArr = LoadJsonArrayForAppend(modDir, relPath);
                    if (existingArr.OfType<JObject>().Any(o => string.Equals(((string)AssetModel.GetIgnoreCase(o, "code") ?? "").Trim(), code, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException($"Trait '{code}' already exists in {relPath}.");
                    var newTraitObj = new JObject
                    {
                        ["code"] = code,
                        ["type"] = trType,
                        ["attributes"] = attrsObj
                    };
                    existingArrayAppendEntry = newTraitObj;
                    payload = new JArray(newTraitObj);
                    string color = trType switch { "negative" => "#ff8484", "mixed" => "#ffe084", _ => "#84ff84" };
                    string formatted = $"<font color=\"{color}\">• {displayName} </font>";
                    pendingLang.Add(("en", "game:trait-" + code, formatted));
                    pendingLang.Add(("fr", "game:trait-" + code, formatted));
                    break;
                }
                case "characterclass":
                {
                    relPath = $"assets/{modId}/config/characterclasses.json";
                    allowExistingFile = true;
                    bool enabled = spec == null || !spec.ContainsKey("enabled") || Bool(spec, "enabled");
                    var traitList = new JArray();
                    if (spec != null && spec.TryGetPropertyValue("traits", out var trNode) && trNode != null)
                    {
                        if (trNode is SysJsonArray ta)
                        {
                            foreach (var x in ta)
                                if (!string.IsNullOrWhiteSpace(x?.ToString())) traitList.Add(x.ToString().Trim());
                        }
                        else
                        {
                            foreach (var tc in CharacterConfigService.ParseCodeList(trNode.ToString()))
                                traitList.Add(tc);
                        }
                    }
                    var existingConfig = CharacterConfigService.Load(modDir, gameDir);
                    var validTraits = new HashSet<string>(existingConfig.VanillaTraitCodes, StringComparer.Ordinal);
                    foreach (var t in existingConfig.Traits) validTraits.Add(t.Code);
                    if (enabled && validTraits.Count > 0)
                    {
                        foreach (var tc in traitList.Select(t => t.ToString()))
                            if (!validTraits.Contains(tc))
                                throw new ArgumentException($"Character class '{code}' references unknown trait '{tc}'. Create the trait first or use a vanilla trait.");
                    }

                    var gearArr = new JArray();
                    if (spec != null && spec.TryGetPropertyValue("gear", out var gNode) && gNode != null)
                    {
                        if (gNode is SysJsonArray ga)
                        {
                            foreach (var gi in ga)
                            {
                                if (gi is SysJsonObject go)
                                {
                                    var gc = Str(go, "code");
                                    if (!string.IsNullOrEmpty(gc))
                                    {
                                        var gearObj = JToken.Parse(go.ToJsonString(), AssetModel.RelaxedJson) as JObject ?? new JObject();
                                        if (AssetModel.GetIgnoreCase(gearObj, "type") == null)
                                            gearObj["type"] = "item";
                                        gearObj["code"] = gc;
                                        gearArr.Add(gearObj);
                                    }
                                }
                                else if (gi != null && !string.IsNullOrWhiteSpace(gi.ToString()))
                                {
                                    foreach (var ge in CharacterConfigService.ParseGearInline(gi.ToString()))
                                        gearArr.Add(new JObject { ["type"] = ge.Type, ["code"] = ge.Code });
                                }
                            }
                        }
                        else
                        {
                            foreach (var ge in CharacterConfigService.ParseGearInline(gNode.ToString()))
                                gearArr.Add(new JObject { ["type"] = ge.Type, ["code"] = ge.Code });
                        }
                    }
                    if (gearArr.Count == 0)
                    {
                        foreach (var ge in CharacterConfigService.DefaultGear())
                            gearArr.Add(new JObject { ["type"] = ge.Type, ["code"] = ge.Code });
                    }

                    var existingClasses = LoadJsonArrayForAppend(modDir, relPath);
                    if (existingClasses.OfType<JObject>().Any(o => string.Equals(((string)AssetModel.GetIgnoreCase(o, "code") ?? "").Trim(), code, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException($"Character class '{code}' already exists in {relPath}.");
                    var newClassObj = new JObject
                    {
                        ["enabled"] = enabled,
                        ["code"] = code,
                        ["traits"] = traitList,
                        ["gear"] = gearArr
                    };
                    existingArrayAppendEntry = newClassObj;
                    payload = new JArray(newClassObj);
                    string desc = Str(spec, "description") ?? $"Custom player class {displayName}.";
                    pendingLang.Add(("en", "game:characterclass-" + code, displayName));
                    pendingLang.Add(("fr", "game:characterclass-" + code, displayName));
                    pendingLang.Add(("en", "game:characterdesc-" + code, desc));
                    pendingLang.Add(("fr", "game:characterdesc-" + code, desc));
                    break;
                }
                case "shape":
                {
                    var sub = (Str(spec, "subtype") ?? "block").Trim().ToLowerInvariant();
                    if (sub is not ("block" or "item" or "entity"))
                        throw new ArgumentException($"Unsupported shape subtype '{sub}'. Use block, item, or entity.");
                    relPath = $"assets/{modId}/shapes/{sub}/{code}.json";
                    fullCode = $"{modId}:{sub}/{code}";
                    var rawTex = Str(spec, "texture");
                    string texture = string.IsNullOrEmpty(rawTex) ? "game:block/stone/brick/granite1" : rawTex;
                    double[] fromVec = spec != null && spec.TryGetPropertyValue("from", out var fn) && fn != null
                        ? ShapeTreeService.ParseVec3String(fn.ToString(), "from")
                        : null;
                    double[] toVec = spec != null && spec.TryGetPropertyValue("to", out var tn) && tn != null
                        ? ShapeTreeService.ParseVec3String(tn.ToString(), "to")
                        : null;
                    int tw = Math.Clamp(Int(spec, "textureWidth", 16), 1, 2048);
                    int th = Math.Clamp(Int(spec, "textureHeight", 16), 1, 2048);
                    payload = ShapeTreeService.BuildDefaultShapeObject(displayName, texture, fromVec, toVec, tw, th);
                    break;
                }
                default:
                    throw new ArgumentException($"Unsupported Quick Create kind '{kind}'. Use block, item, recipe, creature, patch, handbook, worldgen, worldconfig, trait, characterclass, shape, or code.");
            }

            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            bool existingFile = File.Exists(fullPath);
            if (!allowExistingFile && existingFile)
                throw new InvalidOperationException($"Asset already exists: {relPath}");
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
            string content;
            if (existingArrayAppendEntry != null && existingFile)
            {
                content = CommentPreservingJson.AppendRootArrayElement(File.ReadAllText(fullPath, Encoding.UTF8), existingArrayAppendEntry);
            }
            else
            {
                content = $"// Created with ModWerks Quick Create ({kind})\n" + payload.ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n";
            }
            AssetUndoHistory.WriteAtomic(fullPath, new UTF8Encoding(false).GetBytes(content));
            foreach (var (locale, langKey, langVal) in pendingLang)
                CommentPreservingJson.WriteLangEntry(modDir, modId, locale, langKey, langVal);

            var findings = ModDoctor.Check(modDir).Select(f => f.ToString()).ToList();
            return (AssetModel.ForwardRel(modDir, fullPath), fullPath, fullCode, findings);
        }

        public static (string RelPath, string FullPath, string AssetRef, AssetMediaInfo Media, List<string> Findings) ImportMedia(
            string modDir, string kind, string sourcePath, string targetPath, bool overwrite, AssetUndoHistory history)
        {
            var project = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("Open a valid mod with modinfo.json before importing media.");
            if (string.IsNullOrWhiteSpace(sourcePath))
                throw new ArgumentException("Source file path is required.");
            var sourceFull = Path.GetFullPath(sourcePath.Trim());
            if (!File.Exists(sourceFull))
                throw new FileNotFoundException($"Source media file not found: {sourceFull}", sourceFull);

            var fi = new FileInfo(sourceFull);
            if (fi.Length <= 0 || fi.Length > 32 * 1024 * 1024)
                throw new ArgumentException("Source media file must be between 1 byte and 32 MB.");

            kind = (kind ?? "").Trim().ToLowerInvariant();
            var bytes = File.ReadAllBytes(sourceFull);
            var srcExt = Path.GetExtension(sourceFull).ToLowerInvariant();
            var srcStem = SanitizeMediaStem(Path.GetFileNameWithoutExtension(sourceFull));

            string NormalizeSubpath(string sub, string defaultDir, string requiredExt)
            {
                var raw = string.IsNullOrWhiteSpace(sub) ? $"{defaultDir}/{srcStem}{requiredExt}" : sub.Trim().Replace('\\', '/').TrimStart('/');
                if (Path.HasExtension(raw))
                {
                    if (!raw.EndsWith(requiredExt, StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException($"Target subpath '{raw}' must use extension '{requiredExt}'.");
                    return raw;
                }
                return raw + requiredExt;
            }

            string relPath;
            switch (kind)
            {
                case "texture":
                    if (srcExt != ".png")
                        throw new ArgumentException("Texture imports require a .png file.");
                    AssetModel.ReadPngDimensions(bytes);
                    relPath = $"assets/{project.ModId}/textures/{NormalizeSubpath(targetPath, "block", ".png")}";
                    break;
                case "icon":
                    if (srcExt != ".png")
                        throw new ArgumentException("Mod icon imports require a .png file.");
                    AssetModel.ReadPngDimensions(bytes);
                    relPath = "modicon.png";
                    break;
                case "sound":
                    if (srcExt != ".ogg")
                        throw new ArgumentException("Sound imports require an .ogg file.");
                    AssetModel.ReadOggInfo(bytes);
                    relPath = $"assets/{project.ModId}/sounds/{NormalizeSubpath(targetPath, "block", ".ogg")}";
                    break;
                case "shape":
                    if (srcExt is not (".json" or ".obj" or ".gltf" or ".glb"))
                        throw new ArgumentException("Shape imports require a .json, .obj, .gltf, or .glb file.");
                    if (srcExt is ".json" or ".gltf")
                        JToken.Parse(CommentPreservingJson.StripUtf8Bom(Encoding.UTF8.GetString(bytes)), AssetModel.RelaxedJson);
                    else if (srcExt == ".obj")
                    {
                        if (ModDoctor.ObjProblem(bytes) is string objErr)
                            throw new ArgumentException($"Invalid OBJ shape: {objErr}");
                    }
                    else if (bytes.Length < 12 || bytes[0] != (byte)'g' || bytes[1] != (byte)'l' || bytes[2] != (byte)'T' || bytes[3] != (byte)'F')
                        throw new ArgumentException("File is not a valid binary .glb glTF shape.");
                    relPath = $"assets/{project.ModId}/shapes/{NormalizeSubpath(targetPath, "block", srcExt)}";
                    break;
                case "shader":
                    if (srcExt is not (".vsh" or ".fsh" or ".gsh"))
                        throw new ArgumentException("Shader imports require a .vsh, .fsh or .gsh file.");
                    var code = System.Text.RegularExpressions.Regex.Replace(Encoding.UTF8.GetString(bytes), @"//[^\n]*|/\*.*?\*/", " ", System.Text.RegularExpressions.RegexOptions.Singleline);
                    if (!System.Text.RegularExpressions.Regex.IsMatch(code, @"\bvoid\s+main\s*\("))
                        throw new ArgumentException($"{Path.GetFileName(sourceFull)} has no main function, so the game cannot compile it as a shader.");
                    // The game finds a shader by its name under shaders/, with the folder in front of it if it is in one.
                    relPath = $"assets/{project.ModId}/shaders/{NormalizeSubpath(targetPath, "", srcExt).TrimStart('/')}";
                    break;
                default:
                    throw new ArgumentException("Unsupported media kind. Use texture, icon, shape, sound, or shader.");
            }

            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            if (!overwrite && File.Exists(fullPath))
                throw new InvalidOperationException($"Media asset already exists: {relPath}. Set overwrite=true to replace it.");

            if (File.Exists(fullPath))
                history?.RecordEdit(fullPath, File.ReadAllBytes(fullPath), bytes);
            AssetUndoHistory.WriteAtomic(fullPath, bytes);

            var normRel = AssetModel.ForwardRel(modDir, fullPath);
            var inspected = AssetModel.InspectAsset(modDir, normRel, history);
            return (normRel, fullPath, inspected.Media?.AssetRef ?? normRel, inspected.Media, inspected.Findings);
        }

        static string SanitizeMediaStem(string raw)
        {
            var clean = new string((raw ?? "asset").ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
            return string.IsNullOrEmpty(clean) ? "asset" : clean;
        }

        internal static string InferCollectibleType(string modDir, string defaultDomain, string code, string gameDir = null)
        {
            if (string.IsNullOrWhiteSpace(code)) return "item";
            var clean = code.Trim();
            var idx = clean.IndexOf(':');
            string domain = idx > 0 ? clean[..idx].Trim().ToLowerInvariant() : defaultDomain;
            string shortName = (idx >= 0 ? clean[(idx + 1)..] : clean).Trim();
            if (string.IsNullOrEmpty(shortName) || string.IsNullOrEmpty(domain) ||
                domain.Contains("..", StringComparison.Ordinal) || shortName.Contains("..", StringComparison.Ordinal))
                return "item";

            var stems = new List<string> { shortName };
            int dash = shortName.LastIndexOf('-');
            while (dash > 0)
            {
                stems.Add(shortName[..dash]);
                dash = shortName.LastIndexOf('-', dash - 1);
            }

            static bool HasMatchInFolder(string folder, IReadOnlyList<string> candidates)
            {
                if (!Directory.Exists(folder)) return false;
                foreach (var stem in candidates)
                {
                    if (File.Exists(Path.Combine(folder, stem + ".json"))) return true;
                    if (Directory.EnumerateFiles(folder, stem + ".json", SearchOption.AllDirectories).Any()) return true;
                }
                return false;
            }

            if (!string.IsNullOrWhiteSpace(modDir))
            {
                if (HasMatchInFolder(Path.Combine(modDir, "assets", domain, "blocktypes"), stems)) return "block";
                if (HasMatchInFolder(Path.Combine(modDir, "assets", domain, "itemtypes"), stems)) return "item";
            }

            if (!string.IsNullOrWhiteSpace(gameDir))
            {
                var assetsRoot = Path.Combine(Path.GetFullPath(gameDir), "assets");
                var roots = domain == "game" ? new[] { "survival", "game", "creative" } : new[] { domain };
                foreach (var r in roots)
                {
                    if (HasMatchInFolder(Path.Combine(assetsRoot, r, "blocktypes"), stems)) return "block";
                    if (HasMatchInFolder(Path.Combine(assetsRoot, r, "itemtypes"), stems)) return "item";
                }
            }
            return "item";
        }

        static void WriteDefaultIcon(string path)
        {
            const int w = 128, h = 128;
            var pixels = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    bool border = x < 8 || x >= w - 8 || y < 8 || y >= h - 8;
                    bool diamond = Math.Abs(x - 64) + Math.Abs(y - 64) < 34;
                    int idx = (y * w + x) * 4;
                    if (diamond)
                    {
                        pixels[idx + 0] = 74;  // B
                        pixels[idx + 1] = 185; // G
                        pixels[idx + 2] = 235; // R (warm gold)
                        pixels[idx + 3] = 255;
                    }
                    else if (border)
                    {
                        pixels[idx + 0] = 95;
                        pixels[idx + 1] = 115;
                        pixels[idx + 2] = 140;
                        pixels[idx + 3] = 255;
                    }
                    else
                    {
                        pixels[idx + 0] = 48;
                        pixels[idx + 1] = 42;
                        pixels[idx + 2] = 36;
                        pixels[idx + 3] = 255;
                    }
                }
            }
            File.WriteAllBytes(path, Png.Write(w, h, pixels));
        }

        static string ToPascalIdentifier(string raw)
        {
            var sb = new StringBuilder();
            bool upper = true;
            foreach (char c in raw ?? "")
            {
                if (!char.IsLetterOrDigit(c)) { upper = true; continue; }
                sb.Append(upper ? char.ToUpperInvariant(c) : c);
                upper = false;
            }
            if (sb.Length > 0 && char.IsDigit(sb[0])) sb.Insert(0, 'M');
            return sb.ToString();
        }

        static JArray LoadJsonArrayForAppend(string modDir, string relPath)
        {
            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            if (!File.Exists(fullPath))
                return new JArray();
            var parsed = JToken.Parse(CommentPreservingJson.StripUtf8Bom(File.ReadAllText(fullPath, Encoding.UTF8)), AssetModel.RelaxedJson);
            return parsed as JArray ?? throw new InvalidDataException($"Existing character config '{relPath}' must be a JSON array.");
        }

        static string HumanName(string code) =>
            string.Join(" ", (code ?? "").Split('-', StringSplitOptions.RemoveEmptyEntries)
                .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));

        static string Str(SysJsonObject o, string k) =>
            o != null && o.TryGetPropertyValue(k, out var n) && n != null ? n.ToString().Trim() : null;

        static int Int(SysJsonObject o, string k, int fallback) =>
            o != null && o.TryGetPropertyValue(k, out var n) && n != null &&
            int.TryParse(n.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        static double Dbl(SysJsonObject o, string k, double fallback) =>
            o != null && o.TryGetPropertyValue(k, out var n) && n != null &&
            double.TryParse(n.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;

        static bool Bool(SysJsonObject o, string k, bool fallback = false) =>
            o != null && o.TryGetPropertyValue(k, out var n) && n != null &&
            bool.TryParse(n.ToString(), out bool b) ? b : fallback;

        static int[] IntTriple(SysJsonObject o, string k)
        {
            if (o == null || !o.TryGetPropertyValue(k, out var n) || n == null) return null;
            if (n is SysJsonArray arr)
            {
                var parsedArr = JArray.Parse(arr.ToJsonString());
                if (parsedArr.Count == 3 && parsedArr.All(t => t.Type == JTokenType.Integer))
                    return new[] { parsedArr[0].Value<int>(), parsedArr[1].Value<int>(), parsedArr[2].Value<int>() };
                throw new ArgumentException($"{k} must be 3 integers [H, S, V].");
            }
            var raw = n.ToString().Trim();
            if (raw.StartsWith('[') && raw.EndsWith(']'))
                raw = raw[1..^1];
            var parts = raw.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3
                && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int a)
                && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int b)
                && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int c))
                return new[] { a, b, c };
            throw new ArgumentException($"{k} must be 3 integers [H, S, V].");
        }
    }
}
