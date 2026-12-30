using System.Text.Json.Nodes;
using System.Windows;

namespace VsLive.Editor
{
    /// <summary>Adds things to the open mod: new assets from a template, and pictures, sounds and models from files.</summary>
    internal sealed class NewAssets(MainWindow main)
    {
        internal async void QuickCreate_Click(object sender, RoutedEventArgs e)
        {
            var dlg = QuickCreateDialog.ForQuickAsset(main.paths.ModDir, gameDir: main.paths.GameDir, dataPath: main.paths.DataPath);
            dlg.Owner = main;
            if (dlg.ShowDialog() != true) return;
            var asset = dlg.CreatedAsset;
            if (asset.RelPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                try { await main.Code.SyncCodeWorkspaceCoreAsync(); }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            }
            main.Files.RefreshFileTreePreservingSelection();
            main.Inspector.InvalidateAssetCodeCache();
            main.Problems.RefreshDoctorProblems();
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Quick-created {asset.FullCode}", "Good", asset.RelPath);
            main.SetStatus($"Created {asset.RelPath}", "Good");
            main.Inspector.LoadAssetIntoInspector(asset.RelPath, focusTab: true);
        }

        internal async void ImportMedia_Click(object sender, RoutedEventArgs e)
        {
            var dlg = QuickCreateDialog.ForImportMedia(main.paths.ModDir, main.Inspector.assetHistory);
            dlg.Owner = main;
            if (dlg.ShowDialog() != true) return;
            if (dlg.RequestedModel is { } req)
            {
                try
                {
                    main.SetStatus($"Converting {req.Name} 3D model…", "Dim");
                    var body = new JsonObject
                    {
                        ["source_path"] = req.SourcePath,
                        ["kind"] = req.Kind,
                        ["name"] = req.Name,
                        ["format"] = req.Format,
                        ["size"] = req.Size,
                        ["resolution"] = req.Resolution,
                        ["motion"] = req.OwnWalk ? "own" : "auto",
                        ["turn"] = req.Turn,
                        ["create_asset"] = req.CreateAsset,
                        ["overwrite"] = req.Overwrite,
                        ["select_in_inspector"] = true,
                    };
                    await ImportModelCoreAsync(body);
                }
                catch (Exception ex)
                {
                    main.Inspector.ShowNotice(ex.Message, isError: true);
                    main.SetStatus("3D model import failed", "Bad");
                }
                return;
            }
            var imported = dlg.ImportedMedia;
            main.Files.RefreshFileTreePreservingSelection();
            main.Inspector.InvalidateAssetCodeCache();
            main.Problems.RefreshDoctorProblems();
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Imported {imported.AssetRef}", "Good", imported.RelPath);
            main.SetStatus($"Imported {imported.RelPath}", "Good");
            main.Inspector.LoadAssetIntoInspector(imported.RelPath, focusTab: true);
        }

        public async Task<object> CreateAsset(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string kind = obj["kind"]?.GetValue<string>() ?? throw new ArgumentException("Asset kind is required.");
            var spec = obj["spec"] as JsonObject ?? obj;
            bool select = obj["select_in_inspector"]?.GetValue<bool>() ?? true;

            var (relPath, fullPath, fullCode, findings) = QuickCreate.CreateAsset(main.paths.ModDir, kind, spec, main.paths.GameDir, main.paths.DataPath);
            if (string.Equals(kind, "code", StringComparison.OrdinalIgnoreCase))
                await main.Code.SyncCodeWorkspaceCoreAsync();
            main.Files.RefreshFileTreePreservingSelection();
            main.Inspector.InvalidateAssetCodeCache();
            main.Problems.RefreshDoctorProblems();
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Quick-created {fullCode}", "Good", relPath);
            if (select) main.Inspector.LoadAssetIntoInspector(relPath, focusTab: true);

            return new
            {
                ok = true,
                path = relPath,
                fullPath,
                kind,
                code = fullCode,
                findings
            };
        }

        public async Task<object> ImportMedia(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string kind = obj["kind"]?.GetValue<string>() ?? throw new ArgumentException("Media kind is required (texture, icon, shape, sound, shader).");
            string sourcePath = obj["source_path"]?.GetValue<string>() ?? obj["sourcePath"]?.GetValue<string>()
                ?? throw new ArgumentException("source_path is required.");
            string targetPath = obj["target_path"]?.GetValue<string>() ?? obj["targetPath"]?.GetValue<string>();
            bool overwrite = obj["overwrite"]?.GetValue<bool>() ?? false;
            bool select = obj["select_in_inspector"]?.GetValue<bool>() ?? true;

            var imported = QuickCreate.ImportMedia(main.paths.ModDir, kind, sourcePath, targetPath, overwrite, main.Inspector.assetHistory);
            main.Files.RefreshFileTreePreservingSelection();
            main.Inspector.InvalidateAssetCodeCache();
            main.Problems.RefreshDoctorProblems();
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Imported {imported.AssetRef}", "Good", imported.RelPath);
            if (select) main.Inspector.LoadAssetIntoInspector(imported.RelPath, focusTab: true);

            return new
            {
                ok = true,
                path = imported.RelPath,
                fullPath = imported.FullPath,
                kind,
                assetRef = imported.AssetRef,
                media = AssetInspector.FormatMediaResponse(imported.Media),
                findings = imported.Findings
            };
        }

        public async Task<object> ImportModel(JsonNode body) => await ImportModelCoreAsync(body);

        async Task<object> ImportModelCoreAsync(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string sourcePath = obj["source_path"]?.GetValue<string>() ?? obj["sourcePath"]?.GetValue<string>()
                ?? throw new ArgumentException("source_path is required.");
            string kind = obj["kind"]?.GetValue<string>() ?? throw new ArgumentException("kind is required (block, item, or entity).");
            string name = obj["name"]?.GetValue<string>() ?? throw new ArgumentException("name is required.");
            string format = obj["format"]?.GetValue<string>() ?? "auto";
            double size = ReadOptionalDouble(obj["size"], 1.0, "size");
            int textureSize = ReadOptionalInt(obj["texture_size"] ?? obj["textureSize"], 128, "texture_size");
            int resolution = ReadOptionalInt(obj["resolution"], 14, "resolution");
            bool? floor = ReadOptionalNullableBool(obj["floor"]);
            string motion = obj["motion"]?.GetValue<string>() ?? "auto";
            string turn = obj["turn"]?.ToString() ?? "auto";
            bool createAsset = obj["create_asset"]?.GetValue<bool>() ?? obj["createAsset"]?.GetValue<bool>() ?? true;
            bool overwrite = obj["overwrite"]?.GetValue<bool>() ?? false;
            bool select = obj["select_in_inspector"]?.GetValue<bool>() ?? obj["selectInInspector"]?.GetValue<bool>() ?? true;

            var imported = await ModelImportService.ImportModelAsync(
                main.paths.Root, main.paths.GameDir, main.paths.ModDir,
                sourcePath, kind, name, format, size, textureSize, resolution, floor, motion, turn,
                createAsset, overwrite, main.Inspector.assetHistory, SquarePicture.ToPng);

            if (imported.CreatedCSharp)
            {
                try { await main.Code.SyncCodeWorkspaceCoreAsync(); }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            }
            main.Files.RefreshFileTreePreservingSelection();
            main.Inspector.InvalidateAssetCodeCache();
            main.Browser.RefreshContentBrowser();
            main.Problems.RefreshDoctorProblems();
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Converted 3D {imported.Format} {imported.Kind} {imported.FullCode}", "Good", imported.RelPath);
            main.SetStatus($"Imported {imported.FullCode}", "Good");
            if (select) main.Inspector.LoadAssetIntoInspector(imported.RelPath, focusTab: true);
            if (imported.Note != null)
            {
                // Above the new asset, where there is room for it, and in the list of events, where it stays.
                var above = string.Join("\n", imported.Findings.Append(imported.Note));
                if (select) main.Inspector.ShowNotice(above, isError: imported.Findings.Count > 0);
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"About {imported.FullCode}", "Dim", imported.Note);
            }

            return new
            {
                ok = true,
                format = imported.Format,
                kind = imported.Kind,
                name = imported.Name,
                fullCode = imported.FullCode,
                path = imported.RelPath,
                fullPath = imported.FullPath,
                shapePath = imported.ShapeRelPath,
                texturePath = imported.TextureRelPath,
                stubPath = imported.StubRelPath,
                hostPath = imported.HostRelPath,
                codePath = imported.CodeRelPath,
                createdCSharp = imported.CreatedCSharp,
                cuboidCount = imported.CuboidCount,
                boneCount = imported.BoneCount,
                animations = imported.Animations,
                motion = imported.Motion,
                legs = imported.Legs,
                skeletonFits = imported.SkeletonFits,
                note = imported.Note,
                triangleCount = imported.TriangleCount,
                findings = imported.Findings,
            };
        }

        static double ReadOptionalDouble(JsonNode n, double fallback, string field)
        {
            if (n == null) return fallback;
            if (n is JsonValue v && (v.TryGetValue(out double d) || (v.TryGetValue(out int i) && (d = i) == i)))
                return d;
            throw new ArgumentException($"{field} must be a number.");
        }

        static int ReadOptionalInt(JsonNode n, int fallback, string field)
        {
            if (n == null) return fallback;
            if (n is JsonValue v && v.TryGetValue(out int i)) return i;
            throw new ArgumentException($"{field} must be an integer.");
        }

        static bool? ReadOptionalNullableBool(JsonNode n)
        {
            if (n == null) return null;
            if (n is JsonValue v && v.TryGetValue(out bool b)) return b;
            throw new ArgumentException("floor must be a boolean.");
        }
    }
}
