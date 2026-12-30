using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsLive.Checks;

namespace VsLive.Authoring
{
    internal sealed record ModelImportResult(
        string RelPath,
        string FullPath,
        string ShapeRelPath,
        string TextureRelPath,
        string StubRelPath,
        string HostRelPath,
        string CodeRelPath,
        string FullCode,
        string Format,
        string Kind,
        string Name,
        int CuboidCount,
        int BoneCount,
        string[] Animations,
        string Motion,
        int? Legs,
        bool SkeletonFits,
        string Note,
        int TriangleCount,
        bool CreatedCSharp,
        List<string> Findings);

    /// <summary>
    /// Converts Tripo/OBJ/FBX/BLEND 3D models into Vintage Story shapes (OBJ mesh or Blender 5.0
    /// native cuboid/rigged JSON + palette PNG) and optionally wires a ready-to-compile block, item,
    /// or creature definition with language entries.
    /// </summary>
    internal static class ModelImportService
    {
        static readonly Regex NameRx = new(@"\A[a-z][a-z0-9_-]{0,47}\z", RegexOptions.Compiled);

        public static async Task<ModelImportResult> ImportModelAsync(
            string repoRoot,
            string gameDir,
            string modDir,
            string sourcePath,
            string kind,
            string name,
            string format,
            double size,
            int textureSize,
            int resolution,
            bool? floor,
            string motion,
            string turn,
            bool createAsset,
            bool overwrite,
            AssetUndoHistory history,
            Func<byte[], int, byte[]> toPng,
            CancellationToken ct = default)
        {
            var project = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("Open a valid mod with modinfo.json before importing a 3D model.");
            if (string.IsNullOrWhiteSpace(sourcePath))
                throw new ArgumentException("source_path is required.");
            var sourceFull = Path.GetFullPath(sourcePath.Trim());
            if (!File.Exists(sourceFull))
                throw new FileNotFoundException($"Source 3D model file not found: {sourceFull}", sourceFull);

            var ext = Path.GetExtension(sourceFull).ToLowerInvariant();
            if (ext is ".glb" or ".gltf")
                throw new ArgumentException("The game cannot show .glb and .gltf models (VSL002). Export the model once more as OBJ or FBX.");
            if (ext is not (".zip" or ".obj" or ".fbx" or ".blend"))
                throw new ArgumentException($"Unsupported 3D model file '{ext}'. Expected .zip, .obj, .fbx, or .blend.");

            kind = (kind ?? "").Trim().ToLowerInvariant();
            if (kind == "creature") kind = "entity";
            if (kind is not ("block" or "item" or "entity"))
                throw new ArgumentException("kind must be 'block', 'item', or 'entity' (creature).");

            format = string.IsNullOrWhiteSpace(format) ? "auto" : format.Trim().ToLowerInvariant();
            if (format is not ("auto" or "obj" or "native"))
                throw new ArgumentException("format must be 'auto', 'obj', or 'native'.");
            if (kind == "entity" && format == "obj")
                throw new ArgumentException("A creature with an OBJ shape is invisible in the game (VSL005). Leave the format on auto.");

            name = (name ?? "").Trim().ToLowerInvariant();
            if (!NameRx.IsMatch(name))
                throw new ArgumentException($"Invalid model name '{name}'. Use lowercase letters, digits, '-' or '_' starting with a letter.");

            if (!double.IsFinite(size) || size <= 0.05 || size > 8.0)
                throw new ArgumentException("size must be a finite number in (0.05, 8.0] blocks.");
            if (textureSize < 16 || textureSize > 512)
                throw new ArgumentException("texture_size must be between 16 and 512 pixels.");
            if (resolution < 6 || resolution > 24)
                throw new ArgumentException("resolution must be between 6 and 24 cuboids.");
            if (motion is not ("auto" or "file" or "own"))
                throw new ArgumentException("motion must be auto, file or own.");
            if (turn is not ("auto" or "0" or "90" or "180" or "270"))
                throw new ArgumentException("turn must be auto, 0, 90, 180 or 270.");

            string resolvedFmt = format;
            if (resolvedFmt == "auto")
            {
                if (kind == "entity" || ext is ".fbx" or ".blend") resolvedFmt = "native";
                else if (ext == ".zip" && NeedsBlender(sourceFull)) resolvedFmt = "native";
                else resolvedFmt = "obj";
            }

            string modId = project.ModId;
            string assetsRel = $"assets/{modId}";
            string shapeRel = $"{assetsRel}/shapes/{kind}/{name}.{(resolvedFmt == "obj" ? "obj" : "json")}";
            string texRel = $"{assetsRel}/textures/{kind}/{name}.png";
            string assetRel = createAsset
                ? kind switch
                {
                    "block" => $"{assetsRel}/blocktypes/{name}.json",
                    "item" => $"{assetsRel}/itemtypes/{name}.json",
                    _ => $"{assetsRel}/entities/{name}.json",
                }
                : null;

            string stubRelCheck = kind == "item" && resolvedFmt == "obj" ? $"{assetsRel}/shapes/{kind}/{name}.json" : null;
            if (!overwrite)
            {
                foreach (var rel in new[] { shapeRel, texRel, stubRelCheck, assetRel })
                {
                    if (rel == null) continue;
                    var p = AssetModel.SafeResolveInside(modDir, rel);
                    if (File.Exists(p))
                        throw new InvalidOperationException($"Target asset already exists: {rel}. Set overwrite=true to replace it.");
                }
            }

            string actualStubRel = null, madeMotion = null, note = null;
            string[] anims = Array.Empty<string>();
            int cuboids = 0, bones = 0, tris;
            int? legs = null;
            bool fits = true;
            bool onFloor = floor ?? kind == "entity";
            if (resolvedFmt == "obj")
            {
                var (text, triangles, picture, about) = await Task.Run(() =>
                {
                    var model = ObjModel.Read(sourceFull);
                    var (converted, count) = ObjModel.Convert(model.Obj, size, onFloor, turn == "auto" ? 0 : int.Parse(turn));
                    return (converted, count, toPng(model.Picture, textureSize), model.Note);
                }, ct);
                WriteWithUndo(modDir, shapeRel, Encoding.ASCII.GetBytes(text), history);
                WriteWithUndo(modDir, texRel, picture, history);
                if (kind == "item")
                {
                    // The game also looks for an item's <name>.json, and its tool rack reads the textures in it (VSL008).
                    actualStubRel = stubRelCheck;
                    WriteWithUndo(modDir, actualStubRel, Encoding.ASCII.GetBytes("{ \"textures\": {}, \"elements\": [] }\n"), history);
                }
                tris = triangles;
                note = about;
                if (tris > 20_000) note = $"{note} It has {tris:N0} triangles, which the game draws for each one that is placed. Some thousands are enough for most.".Trim();
            }
            else
            {
                var made = await BlenderModel.ConvertAsync(repoRoot, sourceFull, modId, kind, name, size, textureSize, resolution, onFloor, motion, turn, ct);
                WriteWithUndo(modDir, shapeRel, made.Shape, history);
                WriteWithUndo(modDir, texRel, made.Picture, history);
                var told = made.Told;
                string[] Names(string key) => told.GetProperty(key).EnumerateArray().Select(x => x.GetString()).ToArray();
                cuboids = told.GetProperty("cuboidCount").GetInt32();
                bones = told.GetProperty("boneCount").GetInt32();
                tris = told.GetProperty("triangleCount").GetInt32();
                anims = Names("animations");
                madeMotion = told.GetProperty("motion").GetString();
                legs = told.GetProperty("legs") is { ValueKind: JsonValueKind.Number } n ? n.GetInt32() : null;
                fits = told.GetProperty("skeletonFits").GetBoolean();
                note = CreatureNote(kind, madeMotion, motion, legs ?? 0, fits, bones, Names("inFile"), told.GetProperty("turned").GetInt32(), turn);
                if (Names("others") is { Length: > 0 } others)
                    note = $"It was made from {told.GetProperty("source").GetString()}; {string.Join(", ", others.Take(4))} {(others.Length == 1 ? "was" : "were")} left out. {note}".Trim();
            }

            string hostRel = null;
            string codeRel = null;
            bool createdCSharp = false;
            string primaryRel = shapeRel;

            if (createAsset)
            {
                if (resolvedFmt == "obj")
                {
                    var (blockClass, entityClass, ensuredCodeRel, didCreateCs) = EnsureMeshModelClasses(modDir, modId, gameDir, history);
                    codeRel = ensuredCodeRel;
                    createdCSharp = didCreateCs;

                    if (kind == "block")
                    {
                        var blockObj = new JObject
                        {
                            ["code"] = name,
                            ["class"] = blockClass,
                            ["entityClass"] = entityClass,
                            ["shape"] = new JObject { ["format"] = "obj", ["base"] = $"block/{name}" },
                            ["textures"] = new JObject { ["obj"] = new JObject { ["base"] = $"block/{name}" } },
                            ["drawtype"] = "json",
                            ["blockmaterial"] = "Stone",
                            ["resistance"] = 2.0,
                            ["sideopaque"] = new JObject { ["all"] = false },
                            ["sidesolid"] = new JObject { ["all"] = false },
                            ["creativeinventory"] = new JObject { ["general"] = new JArray("*"), [modId] = new JArray("*") },
                        };
                        WriteJsonWithUndo(modDir, assetRel, blockObj, history);
                        CommentPreservingJson.WriteLangEntry(modDir, modId, "en", $"block-{name}", HumanName(name), history);
                        primaryRel = assetRel;
                    }
                    else
                    {
                        hostRel = UpsertModelHostBlock(modDir, modId, name, blockClass, entityClass, history);
                        var itemObj = new JObject
                        {
                            ["code"] = name,
                            ["shape"] = new JObject { ["format"] = "obj", ["base"] = $"item/{name}" },
                            ["textures"] = new JObject { ["obj"] = new JObject { ["base"] = $"item/{name}" } },
                            ["maxstacksize"] = 64,
                            ["creativeinventory"] = new JObject { ["general"] = new JArray("*"), [modId] = new JArray("*") },
                        };
                        WriteJsonWithUndo(modDir, assetRel, itemObj, history);
                        CommentPreservingJson.WriteLangEntry(modDir, modId, "en", $"item-{name}", HumanName(name), history);
                        primaryRel = assetRel;
                    }
                }
                else
                {
                    if (kind == "block")
                    {
                        var blockObj = new JObject
                        {
                            ["code"] = name,
                            ["drawtype"] = "json",
                            ["shape"] = new JObject { ["base"] = $"block/{name}" },
                            ["textures"] = new JObject { [name] = new JObject { ["base"] = $"block/{name}" } },
                            ["blockmaterial"] = "Stone",
                            ["resistance"] = 2.0,
                            ["sideopaque"] = new JObject { ["all"] = false },
                            ["sidesolid"] = new JObject { ["all"] = false },
                            ["creativeinventory"] = new JObject { ["general"] = new JArray("*"), [modId] = new JArray("*") },
                        };
                        WriteJsonWithUndo(modDir, assetRel, blockObj, history);
                        CommentPreservingJson.WriteLangEntry(modDir, modId, "en", $"block-{name}", HumanName(name), history);
                        primaryRel = assetRel;
                    }
                    else if (kind == "item")
                    {
                        var itemObj = new JObject
                        {
                            ["code"] = name,
                            ["shape"] = new JObject { ["base"] = $"item/{name}" },
                            ["textures"] = new JObject { [name] = new JObject { ["base"] = $"item/{name}" } },
                            ["maxstacksize"] = 64,
                            ["creativeinventory"] = new JObject { ["general"] = new JArray("*"), [modId] = new JArray("*") },
                        };
                        WriteJsonWithUndo(modDir, assetRel, itemObj, history);
                        CommentPreservingJson.WriteLangEntry(modDir, modId, "en", $"item-{name}", HumanName(name), history);
                        primaryRel = assetRel;
                    }
                    else
                    {
                        var entityObj = BuildNativeEntityJson(modId, name, size, anims);
                        WriteJsonWithUndo(modDir, assetRel, entityObj, history);
                        CommentPreservingJson.WriteLangEntry(modDir, modId, "en", $"item-creature-{name}", HumanName(name), history);
                        primaryRel = assetRel;
                    }
                }
            }

            var findings = ModDoctor.Check(modDir).Select(f => f.ToString()).ToList();
            return new ModelImportResult(
                primaryRel,
                AssetModel.SafeResolveInside(modDir, primaryRel),
                shapeRel,
                texRel,
                actualStubRel,
                hostRel,
                codeRel,
                $"{modId}:{name}",
                resolvedFmt,
                kind,
                name,
                cuboids,
                bones,
                anims,
                madeMotion,
                legs,
                fits,
                note,
                tris,
                createdCSharp,
                findings);
        }

        // A block or an item keeps its exact shape from an .obj, and needs no other program. So that one is taken when there is one.
        static bool NeedsBlender(string zipPath)
        {
            using var zip = ObjModel.Open(zipPath);
            return !zip.Entries.Any(e => !ObjModel.IsJunk(e.FullName) && e.FullName.EndsWith(".obj", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>What the editor decided for a creature, and what to do when it decided wrongly. Null when there is nothing to say.</summary>
        internal static string CreatureNote(string kind, string made, string asked, int legs, bool fits, int bones, string[] inFile, int turned, string turn)
        {
            if (kind != "entity") return null;
            var says = new List<string>();
            var why = bones == 0 ? "The file has no bones" : !fits ? "The bones in the file do not fit the body"
                : inFile.Length == 0 ? "The file has no walk" : !inFile.Contains("walk") ? $"The file has no walk, only {string.Join(", ", inFile)}" : null;
            if (made == "own")
                says.Add((asked == "own" || why == null ? "The editor" : why + ", so the editor") + (legs == 0
                    ? " looked for legs and could tell none apart. It only breathes."
                    : $" made a walk for the {legs} legs it found."));
            else if (made == null) says.Add("The file has no movement, so it stands still.");
            else if (!fits) says.Add("The bones in the file do not fit the body. If the walk looks wrong, import it again with a walk made for its body.");
            else if (!inFile.Contains("walk")) says.Add($"The file has no walk, only {string.Join(", ", inFile)}.");
            if (turn == "auto") says.Add($"It was turned by {turned}°. If it walks backwards, import it again with a turn of {(turned + 180) % 360}°; if sideways, with {(turned + 90) % 360}° or {(turned + 270) % 360}°.");
            return string.Join(" ", says);
        }

        static void WriteWithUndo(string modDir, string relPath, byte[] bytes, AssetUndoHistory history)
        {
            var full = AssetModel.SafeResolveInside(modDir, relPath);
            if (File.Exists(full)) history?.RecordEdit(full, File.ReadAllBytes(full), bytes);
            AssetUndoHistory.WriteAtomic(full, bytes);
        }

        static void WriteJsonWithUndo(string modDir, string relPath, JObject json, AssetUndoHistory history)
        {
            var full = AssetModel.SafeResolveInside(modDir, relPath);
            var oldBytes = File.Exists(full) ? File.ReadAllBytes(full) : null;
            var newBytes = new UTF8Encoding(false).GetBytes(json.ToString(Formatting.Indented) + "\n");
            if (oldBytes != null) history?.RecordEdit(full, oldBytes, newBytes);
            AssetUndoHistory.WriteAtomic(full, newBytes);
        }

        static string HumanName(string code) =>
            string.Join(" ", Regex.Split(code ?? "model", @"[-_]+").Where(s => s.Length > 0)
                .Select(s => char.ToUpperInvariant(s[0]) + (s.Length > 1 ? s[1..] : "")));

        static (string BlockClass, string EntityClass, string CodeRel, bool CreatedCs) EnsureMeshModelClasses(
            string modDir, string modId, string gameDir, AssetUndoHistory history)
        {
            var csFiles = Directory.GetFiles(modDir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") &&
                            !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
                .ToList();
            foreach (var f in csFiles)
            {
                var txt = File.ReadAllText(f);
                var blk = Regex.Match(txt, @"RegisterBlockClass\(\s*""([^""]+)""\s*,\s*typeof\(MeshModelBlock\)\s*\)");
                var be = Regex.Match(txt, @"RegisterBlockEntityClass\(\s*""([^""]+)""\s*,\s*typeof\(MeshModelBlockEntity\)\s*\)");
                if (txt.Contains("OnJsonTesselation", StringComparison.Ordinal) && blk.Success && be.Success)
                    return (blk.Groups[1].Value, be.Groups[1].Value, AssetModel.ForwardRel(modDir, f), false);
            }

            string modNs = CodeTemplateService.ToPascalIdentifier(modId, "ModModels");
            string blockClass = $"{modId}.MeshModelBlock";
            string entityClass = $"{modId}.MeshModel";
            string codeRel = "src/MeshModelBlock.cs";
            string fullPath = AssetModel.SafeResolveInside(modDir, codeRel);

            string source = $@"using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace {modNs}
{{
    /// <summary>Empties the SSBO chunk mesh for OBJ mesh blocks and delegates world drawing to MeshModelRenderer.</summary>
    public class MeshModelBlock : Block
    {{
        public override void OnJsonTesselation(ref MeshData sourceMesh, ref int[] lightRgbsByCorner, BlockPos pos, Block[] chunkExtBlocks, int extIndex3d)
        {{
            sourceMesh = new MeshData(4, 3);
        }}
    }}

    public class MeshModelBlockEntity : BlockEntity
    {{
        MeshModelRenderer renderer;

        public override void Initialize(ICoreAPI api)
        {{
            base.Initialize(api);
            if (api is ICoreClientAPI capi)
            {{
                renderer = new MeshModelRenderer(capi, Pos, Block);
                capi.Event.RegisterRenderer(renderer, EnumRenderStage.Opaque, ""{modId}-meshmodel"");
            }}
        }}

        public override void OnBlockRemoved() {{ base.OnBlockRemoved(); renderer?.Dispose(); }}
        public override void OnBlockUnloaded() {{ base.OnBlockUnloaded(); renderer?.Dispose(); }}
    }}

    public class MeshModelRenderer : IRenderer
    {{
        readonly ICoreClientAPI capi;
        readonly BlockPos pos;
        readonly Block block;
        readonly Matrixf model = new Matrixf();

        public double RenderOrder => 0.5;
        public int RenderRange => 64;

        public MeshModelRenderer(ICoreClientAPI capi, BlockPos pos, Block block)
        {{
            this.capi = capi;
            this.pos = pos.Copy();
            this.block = block;
        }}

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {{
            var mesh = capi.TesselatorManager.GetDefaultBlockMeshRef(block);
            if (mesh == null || mesh.Disposed || !mesh.Initialized) return;
            var render = capi.Render;
            var cam = capi.World.Player.Entity.CameraPos;
            render.GlDisableCullFace();
            var shader = render.PreparedStandardShader(pos.X, pos.Y, pos.Z);
            shader.ModelMatrix = model.Identity().Translate(pos.X - cam.X, pos.Y - cam.Y, pos.Z - cam.Z).Values;
            shader.ViewMatrix = render.CameraMatrixOriginf;
            shader.ProjectionMatrix = render.CurrentProjectionMatrix;
            render.RenderMultiTextureMesh(mesh, ""tex"");
            shader.Stop();
            render.GlEnableCullFace();
        }}

        public void Dispose()
        {{
            capi.Event.UnregisterRenderer(this, EnumRenderStage.Opaque);
        }}
    }}

    public class MeshModelSystem : ModSystem
    {{
        public override void Start(ICoreAPI api)
        {{
            api.RegisterBlockClass(""{blockClass}"", typeof(MeshModelBlock));
            api.RegisterBlockEntityClass(""{entityClass}"", typeof(MeshModelBlockEntity));
        }}
    }}
}}
";
            var oldBytes = File.Exists(fullPath) ? File.ReadAllBytes(fullPath) : null;
            var newBytes = new UTF8Encoding(false).GetBytes(source);
            if (oldBytes != null) history?.RecordEdit(fullPath, oldBytes, newBytes);
            AssetUndoHistory.WriteAtomic(fullPath, newBytes);

            CodeTemplateService.UpgradeModInfoToCodeIfNeeded(modDir);
            ModProjectGenerator.EnsureProjectFile(modDir, gameDir);
            return (blockClass, entityClass, codeRel, true);
        }

        static string UpsertModelHostBlock(string modDir, string modId, string itemName, string blockClass, string entityClass, AssetUndoHistory history)
        {
            string hostRel = $"assets/{modId}/blocktypes/modelhost.json";
            string hostFull = AssetModel.SafeResolveInside(modDir, hostRel);
            JObject hostObj;
            if (File.Exists(hostFull))
            {
                var raw = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(hostFull, Encoding.UTF8));
                hostObj = JToken.Parse(raw, AssetModel.RelaxedJson) as JObject ?? new JObject();
            }
            else
            {
                hostObj = new JObject
                {
                    ["code"] = "modelhost",
                    ["class"] = blockClass,
                    ["entityClass"] = entityClass,
                    ["variantgroups"] = new JArray(new JObject { ["code"] = "model", ["states"] = new JArray() }),
                    ["shapeByType"] = new JObject(),
                    ["texturesByType"] = new JObject(),
                    ["blockmaterial"] = "Wood",
                    ["sideopaque"] = new JObject { ["all"] = false },
                    ["sidesolid"] = new JObject { ["all"] = false },
                    ["attributes"] = new JObject { ["handbook"] = new JObject { ["exclude"] = true } },
                };
            }

            if (hostObj["variantgroups"] is not JArray vgs)
            {
                vgs = new JArray();
                hostObj["variantgroups"] = vgs;
            }
            var modelGroup = vgs.OfType<JObject>().FirstOrDefault(v => string.Equals((string)v["code"], "model", StringComparison.OrdinalIgnoreCase));
            if (modelGroup == null)
            {
                modelGroup = new JObject { ["code"] = "model", ["states"] = new JArray() };
                vgs.Add(modelGroup);
            }
            if (modelGroup["states"] is not JArray states)
            {
                states = new JArray();
                modelGroup["states"] = states;
            }
            if (!states.Any(s => string.Equals((string)s, itemName, StringComparison.OrdinalIgnoreCase)))
                states.Add(itemName);

            if (hostObj["shapeByType"] is not JObject shapeByType)
            {
                shapeByType = new JObject();
                hostObj["shapeByType"] = shapeByType;
            }
            shapeByType[$"*-{itemName}"] = new JObject { ["format"] = "obj", ["base"] = $"item/{itemName}" };

            if (hostObj["texturesByType"] is not JObject texturesByType)
            {
                texturesByType = new JObject();
                hostObj["texturesByType"] = texturesByType;
            }
            texturesByType[$"*-{itemName}"] = new JObject { ["obj"] = new JObject { ["base"] = $"item/{itemName}" } };

            WriteJsonWithUndo(modDir, hostRel, hostObj, history);
            return hostRel;
        }

        static JObject BuildNativeEntityJson(string modId, string name, double size, string[] anims)
        {
            var animArr = new JArray();
            var animSet = new HashSet<string>(anims, StringComparer.OrdinalIgnoreCase);
            foreach (var code in anims)
            {
                var entry = new JObject
                {
                    ["code"] = code,
                    ["animation"] = code,
                    ["easeOutSpeed"] = 4,
                    ["blendMode"] = code is "idle" or "hurt" ? "AddAverage" : "Average",
                };
                if (code == "hurt")
                {
                    entry["animationSpeed"] = 1.4;
                    entry["weight"] = 10;
                }
                else if (code == "die")
                {
                    entry["weight"] = 10;
                    entry["triggeredBy"] = new JObject { ["onControls"] = new JArray("dead") };
                }
                else if (code == "idle")
                {
                    entry["triggeredBy"] = new JObject { ["defaultAnim"] = true };
                }
                animArr.Add(entry);
            }

            var aiTasks = new JArray();
            if (animSet.Contains("walk"))
            {
                aiTasks.Add(new JObject
                {
                    ["code"] = "wander",
                    ["priority"] = 1.0,
                    ["movespeed"] = 0.008,
                    ["animation"] = "walk",
                    ["animationSpeed"] = 1.2,
                });
            }
            if (animSet.Contains("idle"))
            {
                aiTasks.Add(new JObject
                {
                    ["code"] = "idle",
                    ["priority"] = 0.8,
                    ["minduration"] = 1500,
                    ["maxduration"] = 4000,
                    ["mincooldown"] = 2000,
                    ["maxcooldown"] = 8000,
                    ["animation"] = "idle",
                });
            }
            aiTasks.Add(new JObject { ["code"] = "lookaround", ["priority"] = 0.5 });

            double boxW = Math.Round(Math.Clamp(size * 0.65, 0.35, 2.5), 2);
            double boxH = Math.Round(Math.Clamp(size * 0.9, 0.4, 3.0), 2);
            return new JObject
            {
                ["code"] = name,
                ["class"] = "EntityAgent",
                ["tags"] = new JArray("animal", "habitat-land"),
                ["weight"] = 15,
                ["collisionBoxSize"] = new JObject { ["x"] = boxW, ["y"] = boxH },
                ["selectionBoxSize"] = new JObject { ["x"] = Math.Round(boxW + 0.1, 2), ["y"] = Math.Round(boxH + 0.1, 2) },
                ["deadHitboxSize"] = new JObject { ["x"] = boxW, ["y"] = Math.Round(boxH * 0.45, 2) },
                ["eyeHeight"] = Math.Round(boxH * 0.72, 2),
                ["client"] = new JObject
                {
                    ["renderer"] = "Shape",
                    ["shape"] = new JObject { ["base"] = $"{modId}:entity/{name}" },
                    ["textures"] = new JObject { [name] = new JObject { ["base"] = $"{modId}:entity/{name}" } },
                    ["behaviors"] = new JArray(
                        new JObject { ["code"] = "repulseagents" },
                        new JObject { ["code"] = "controlledphysics", ["stepHeight"] = 1.1251 },
                        new JObject { ["code"] = "floatupwhenstuck", ["onlyWhenDead"] = true },
                        new JObject { ["code"] = "interpolateposition" }
                    ),
                    ["animations"] = animArr,
                },
                ["server"] = new JObject
                {
                    ["behaviors"] = new JArray(
                        new JObject { ["code"] = "repulseagents" },
                        new JObject { ["code"] = "controlledphysics", ["stepHeight"] = 1.1251 },
                        new JObject { ["code"] = "health", ["currenthealth"] = 10, ["maxhealth"] = 10 },
                        new JObject { ["code"] = "floatupwhenstuck", ["onlyWhenDead"] = true },
                        new JObject { ["code"] = "breathe" },
                        new JObject { ["code"] = "taskai", ["aiCreatureType"] = "LandCreature", ["aitasks"] = aiTasks }
                    ),
                },
            };
        }
    }
}
