using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json.Linq;

namespace VsLive.Editor
{
    /// <summary>A shape's elements and animations.</summary>
    internal sealed class ShapePanel(MainWindow main)
    {
        string selectedShapePath;
        string selectedShapeElementPath;

        internal void RenderShapeTreePanel(InspectedAsset inspected)
        {
            var dimBrush = main.ThemeBrush("Dim");
            var textBrush = main.ThemeBrush("Text");
            var accentBrush = main.ThemeBrush("Accent");
            var cardBg = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C));
            var cardBorder = new SolidColorBrush(Color.FromRgb(0x38, 0x3C, 0x45));
            var selBg = new SolidColorBrush(Color.FromRgb(0x2C, 0x39, 0x48));

            if (!inspected.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                main.InspectorTools.Children.Add(Controls.MakeLabel(
                    "Mesh asset (.obj/.gltf/.glb). Cuboid hierarchy editing applies to Vintage Story JSON shapes.",
                    dimBrush, 11, margin: new Thickness(0, 2, 0, 4)));
                main.Media.RenderUsedBySection(main.InspectorTools, inspected.Media?.AssetRef, dimBrush, textBrush, accentBrush, cardBg, cardBorder);
                return;
            }

            ShapeTreeState tree;
            try
            {
                tree = ShapeTreeService.Load(main.paths.ModDir, inspected.Path);
            }
            catch (Exception ex)
            {
                main.InspectorTools.Children.Add(Controls.MakeLabel("Shape tree error: " + ex.Message, main.ThemeBrush("Bad")));
                return;
            }

            if (!string.Equals(selectedShapePath, inspected.Path, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(selectedShapeElementPath) ||
                !tree.Elements.Any(e => e.Path == selectedShapeElementPath))
            {
                selectedShapePath = inspected.Path;
                selectedShapeElementPath = tree.Elements.FirstOrDefault()?.Path ?? "";
            }

            int rootCount = tree.Elements.Count(e => e.Depth == 0);
            var previewHostBtn = Controls.MakeButton("Preview Host", "P07PreviewShapeHostButton", textBrush, enabled: main.GameApi.IsGameRunning());
            previewHostBtn.Click += async (_, _) =>
            {
                try { await main.Inspector.PreviewAssetAsync(inspected.Path); }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            var mcBtn = Controls.MakeButton("Open in Model Creator", "P07OpenModelCreatorButton", textBrush, enabled: true);
            mcBtn.Click += (_, _) =>
            {
                try
                {
                    var spec = IdeService.ResolveModelCreatorLaunch(main.Code.prefs, main.paths.ModDir, inspected.Path);
                    IdeService.LaunchModelCreator(spec);
                    main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Opened VS Model Creator", "Good", spec.FilePath);
                    main.SetStatus("Launched VS Model Creator", "Good");
                    main.Inspector.ShowNotice($"Opened '{inspected.Path}' in VS Model Creator.", isError: false);
                }
                catch (Exception ex)
                {
                    main.Inspector.ShowNotice(ex.Message, isError: true);
                }
            };

            main.InspectorTools.Children.Add(Controls.MakeHeaderBlock(
                $"Shape Tree · {rootCount} root ({tree.Elements.Length} total), {tree.Animations.Length} anim · {tree.TextureWidth}×{tree.TextureHeight}px",
                accentBrush, previewHostBtn, mcBtn));

            // Texture map strip
            var texPanel = new StackPanel();
            var texList = tree.Textures.Count > 0
                ? string.Join(", ", tree.Textures.Select(kv => $"#{kv.Key} → {kv.Value}"))
                : "(no texture aliases mapped yet)";
            texPanel.Children.Add(Controls.MakeLabel("Textures: " + texList, dimBrush, 11, margin: new Thickness(0, 0, 0, 4)));
            var texRow = new WrapPanel { Orientation = Orientation.Horizontal };
            var firstTex = tree.Textures.FirstOrDefault();
            var texKeyBox = Controls.MakeTextBox("P07TexKeyBox", string.IsNullOrEmpty(firstTex.Key) ? "all" : firstTex.Key, "Texture alias key", 72);
            var texValBox = Controls.MakeTextBox("P07TexValBox", firstTex.Value ?? "game:block/stone/brick/granite1", "Texture domain:path", 210);
            var setTexBtn = Controls.MakeButton("Set texture", "P07SetShapeTextureButton", textBrush);
            setTexBtn.Click += (_, _) =>
            {
                try
                {
                    var key = texKeyBox.Text?.Trim();
                    var props = new JObject { ["key"] = key, ["value"] = texValBox.Text?.Trim() ?? "" };
                    ShapeTreeService.Mutate(main.paths.ModDir, inspected.Path, "set_texture", null, key, props, main.Inspector.assetHistory);
                    main.Inspector.RefreshAfterEdit(inspected.Path, $"Updated shape texture #{key}");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };
            texRow.Children.Add(texKeyBox);
            texRow.Children.Add(texValBox);
            texRow.Children.Add(setTexBtn);
            texPanel.Children.Add(texRow);
            main.InspectorTools.Children.Add(Controls.MakeCard(texPanel, cardBg, cardBorder));

            // Elements tree list
            var treeScroll = new ScrollViewer
            {
                MaxHeight = 115,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 2, 0, 4)
            };
            var treeList = new StackPanel();
            foreach (var el in tree.Elements)
            {
                bool isSelected = el.Path == selectedShapeElementPath;
                var rowBtn = new Button
                {
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = isSelected ? selBg : cardBg,
                    BorderBrush = isSelected ? accentBrush : cardBorder,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(6 + el.Depth * 14, 3, 6, 3),
                    Margin = new Thickness(0, 1, 0, 1),
                    Foreground = textBrush,
                    Content = $"[{el.Path}] {el.Name} · from ({ShapeTreeService.FormatVec3(el.From)}) to ({ShapeTreeService.FormatVec3(el.To)}) · {(el.PrimaryTexture ?? "#?")}"
                };
                AutomationProperties.SetAutomationId(rowBtn, "P07ShapeElem_" + el.Path.Replace('.', '_'));
                AutomationProperties.SetName(rowBtn, $"{el.Path} {el.Name}");
                var capPath = el.Path;
                rowBtn.Click += (_, _) =>
                {
                    selectedShapePath = inspected.Path;
                    selectedShapeElementPath = capPath;
                    main.Inspector.LoadAssetIntoInspector(inspected.Path, focusTab: false);
                };
                treeList.Children.Add(rowBtn);
            }
            treeScroll.Content = treeList;
            main.InspectorTools.Children.Add(treeScroll);

            // Add / Remove row
            var addRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 4) };
            var newNameBox = Controls.MakeTextBox("P07NewElemNameBox", "NewCuboid", "Name for newly added root or child cuboid", 130);
            var addRootBtn = Controls.MakeButton("+ Root cuboid", "P07AddRootCuboidButton", textBrush);
            var addChildBtn = Controls.MakeButton("+ Child cuboid", "P07AddChildCuboidButton", textBrush, enabled: !string.IsNullOrEmpty(selectedShapeElementPath));
            int rootElemCount = tree.Elements.Count(e => e.Depth == 0);
            bool canRemove = !string.IsNullOrEmpty(selectedShapeElementPath) &&
                             !(selectedShapeElementPath == "0" && rootElemCount <= 1);
            var removeBtn = Controls.MakeButton("Remove", "P07RemoveElementButton", textBrush, enabled: canRemove);

            addRootBtn.Click += (_, _) =>
            {
                try
                {
                    var next = ShapeTreeService.Mutate(main.paths.ModDir, inspected.Path, "add_element", null, newNameBox.Text?.Trim(), null, main.Inspector.assetHistory);
                    selectedShapeElementPath = next.Elements.LastOrDefault(e => e.Depth == 0)?.Path ?? "0";
                    main.Inspector.RefreshAfterEdit(inspected.Path, "Added root cuboid");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };
            addChildBtn.Click += (_, _) =>
            {
                try
                {
                    var next = ShapeTreeService.Mutate(main.paths.ModDir, inspected.Path, "add_element", selectedShapeElementPath, newNameBox.Text?.Trim(), null, main.Inspector.assetHistory);
                    var childPrefix = selectedShapeElementPath + ".";
                    selectedShapeElementPath = next.Elements.LastOrDefault(e => e.Path.StartsWith(childPrefix, StringComparison.Ordinal))?.Path ?? selectedShapeElementPath;
                    main.Inspector.RefreshAfterEdit(inspected.Path, "Added child cuboid");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };
            removeBtn.Click += (_, _) =>
            {
                try
                {
                    var next = ShapeTreeService.Mutate(main.paths.ModDir, inspected.Path, "remove_element", selectedShapeElementPath, null, null, main.Inspector.assetHistory);
                    selectedShapeElementPath = next.Elements.FirstOrDefault()?.Path ?? "";
                    main.Inspector.RefreshAfterEdit(inspected.Path, "Removed cuboid element");
                }
                catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
            };

            addRow.Children.Add(newNameBox);
            addRow.Children.Add(addRootBtn);
            addRow.Children.Add(addChildBtn);
            addRow.Children.Add(removeBtn);
            main.InspectorTools.Children.Add(addRow);

            // Selected element editor card
            var active = tree.Elements.FirstOrDefault(e => e.Path == selectedShapeElementPath);
            if (active != null)
            {
                var form = new StackPanel();
                form.Children.Add(Controls.MakeLabel($"Selected element [{active.Path}] · faces: {string.Join(", ", active.EnabledFaces)}", dimBrush, 11, margin: new Thickness(0, 0, 0, 4)));

                var grid = new WrapPanel { Orientation = Orientation.Horizontal };
                var nameBox = Controls.MakeTextBox("P07ElemNameBox", active.Name, "Cuboid name", 110);
                var fromBox = Controls.MakeTextBox("P07ElemFromBox", ShapeTreeService.FormatVec3(active.From), "From X, Y, Z", 105);
                var toBox = Controls.MakeTextBox("P07ElemToBox", ShapeTreeService.FormatVec3(active.To), "To X, Y, Z", 105);
                var originBox = Controls.MakeTextBox("P07ElemOriginBox", ShapeTreeService.FormatVec3(active.RotationOrigin), "Rotation origin X, Y, Z", 105);
                var rotText = string.Create(CultureInfo.InvariantCulture, $"{active.RotationX:0.###}, {active.RotationY:0.###}, {active.RotationZ:0.###}");
                var rotBox = Controls.MakeTextBox("P07ElemRotBox", rotText, "Rotation X, Y, Z degrees", 95);
                var texBox = Controls.MakeTextBox("P07ElemTextureBox", active.PrimaryTexture ?? "#all", "Face texture key (#all)", 80);

                grid.Children.Add(Controls.MakeLabeledField("Name", nameBox, dimBrush));
                grid.Children.Add(Controls.MakeLabeledField("From (X,Y,Z)", fromBox, dimBrush));
                grid.Children.Add(Controls.MakeLabeledField("To (X,Y,Z)", toBox, dimBrush));
                grid.Children.Add(Controls.MakeLabeledField("Origin (X,Y,Z)", originBox, dimBrush));
                grid.Children.Add(Controls.MakeLabeledField("Rot (X,Y,Z)", rotBox, dimBrush));
                grid.Children.Add(Controls.MakeLabeledField("Face tex", texBox, dimBrush));

                var updateBtn = Controls.MakeButton("Update element", "P07UpdateElementButton", textBrush, margin: new Thickness(0, 12, 6, 2));
                updateBtn.Click += (_, _) =>
                {
                    try
                    {
                        var rotVec = ShapeTreeService.ParseVec3String(rotBox.Text, "rotation");
                        var props = new JObject
                        {
                            ["name"] = nameBox.Text?.Trim(),
                            ["from"] = fromBox.Text?.Trim(),
                            ["to"] = toBox.Text?.Trim(),
                            ["rotationOrigin"] = originBox.Text?.Trim(),
                            ["rotationX"] = rotVec[0],
                            ["rotationY"] = rotVec[1],
                            ["rotationZ"] = rotVec[2],
                            ["texture"] = texBox.Text?.Trim()
                        };
                        ShapeTreeService.Mutate(main.paths.ModDir, inspected.Path, "update_element", active.Path, nameBox.Text?.Trim(), props, main.Inspector.assetHistory);
                        main.Inspector.RefreshAfterEdit(inspected.Path, $"Updated shape element {active.Path}");
                    }
                    catch (Exception ex) { main.Inspector.ShowNotice(ex.Message, isError: true); }
                };
                grid.Children.Add(updateBtn);
                form.Children.Add(grid);
                main.InspectorTools.Children.Add(Controls.MakeCard(form, cardBg, cardBorder));
            }

            if (tree.Animations.Length > 0)
            {
                var animSummary = string.Join("\n", tree.Animations.Select(a =>
                    $"• {a.Name} ({a.Code}) · {a.QuantityFrames} frames · stop: {a.OnActivityStopped} · end: {a.OnAnimationEnd}"));
                main.InspectorTools.Children.Add(Controls.MakeCard(
                    Controls.MakeLabel("Animations:\n" + animSummary, dimBrush, 11),
                    cardBg, cardBorder));
            }

            main.Media.RenderUsedBySection(main.InspectorTools, tree.AssetRef, dimBrush, textBrush, accentBrush, cardBg, cardBorder);
        }

        object FormatShapeTreeResponse(ShapeTreeState tree, InspectedAsset inspected = null) => new
        {
            ok = true,
            path = tree.Path,
            assetRef = tree.AssetRef,
            textureWidth = tree.TextureWidth,
            textureHeight = tree.TextureHeight,
            textures = tree.Textures,
            elements = tree.Elements.Select(e => new
            {
                path = e.Path,
                depth = e.Depth,
                name = e.Name,
                from = e.From,
                to = e.To,
                rotationOrigin = e.RotationOrigin,
                rotationX = e.RotationX,
                rotationY = e.RotationY,
                rotationZ = e.RotationZ,
                primaryTexture = e.PrimaryTexture,
                enabledFaces = e.EnabledFaces,
                childCount = e.ChildCount
            }).ToArray(),
            animations = tree.Animations.Select(a => new
            {
                name = a.Name,
                code = a.Code,
                quantityFrames = a.QuantityFrames,
                onActivityStopped = a.OnActivityStopped,
                onAnimationEnd = a.OnAnimationEnd
            }).ToArray(),
            usedBy = MediaReferenceService.FindReferences(main.paths.ModDir, tree.AssetRef)
                .Select(r => new { path = r.Path, kind = r.Kind, code = r.Code })
                .ToArray(),
            canUndo = inspected?.CanUndo ?? false,
            canRedo = inspected?.CanRedo ?? false,
            undoCount = inspected?.UndoCount ?? 0,
            redoCount = inspected?.RedoCount ?? 0,
        };

        public object GetShapeTree(string path)
        {
            main.Inspector.RequireOpenMod();
            var target = string.IsNullOrWhiteSpace(path) ? main.Inspector.currentAsset?.Path : path;
            if (string.IsNullOrWhiteSpace(target))
                throw new ArgumentException("Specify a shape path or inspect a shape first.");
            var tree = ShapeTreeService.Load(main.paths.ModDir, target);
            selectedShapePath = tree.Path;
            main.Inspector.LoadAssetIntoInspector(tree.Path, focusTab: false);
            return FormatShapeTreeResponse(tree, main.Inspector.currentAsset);
        }

        public object EditShapeTree(JsonNode body)
        {
            main.Inspector.RequireOpenMod();
            var target = body?["path"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(target)) target = main.Inspector.currentAsset?.Path;
            if (string.IsNullOrWhiteSpace(target))
                throw new ArgumentException("Specify a shape path or inspect a shape first.");

            var action = body?["action"]?.GetValue<string>()?.Trim();
            var elementPath = body?["element_path"]?.GetValue<string>() ?? body?["elementPath"]?.GetValue<string>();
            var name = body?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(action))
                action = !string.IsNullOrWhiteSpace(elementPath) ? "update_element" : "inspect";

            if (string.Equals(action, "inspect", StringComparison.OrdinalIgnoreCase))
            {
                var loaded = ShapeTreeService.Load(main.paths.ModDir, target);
                selectedShapePath = loaded.Path;
                main.Inspector.LoadAssetIntoInspector(loaded.Path, focusTab: false);
                return FormatShapeTreeResponse(loaded, main.Inspector.currentAsset);
            }

            JObject props = body?["props"] != null
                ? JToken.Parse(body["props"].ToJsonString()) as JObject ?? new JObject()
                : new JObject();
            if (body is JsonObject obj)
            {
                foreach (var k in new[] { "from", "to", "rotationOrigin", "rotationX", "rotationY", "rotationZ", "texture", "key", "value" })
                {
                    if (obj[k] != null && props[k] == null)
                        props[k] = JToken.Parse(obj[k].ToJsonString());
                }
            }

            var updated = ShapeTreeService.Mutate(main.paths.ModDir, target, action, elementPath, name, props, main.Inspector.assetHistory);
            selectedShapePath = updated.Path;
            if (action.Equals("remove_element", StringComparison.OrdinalIgnoreCase))
                selectedShapeElementPath = updated.Elements.FirstOrDefault()?.Path ?? "";
            else if (action.Equals("add_element", StringComparison.OrdinalIgnoreCase))
            {
                selectedShapeElementPath = !string.IsNullOrWhiteSpace(elementPath)
                    ? updated.Elements.LastOrDefault(e => e.Path.StartsWith(elementPath + ".", StringComparison.Ordinal))?.Path ?? elementPath
                    : updated.Elements.LastOrDefault(e => e.Depth == 0)?.Path ?? "";
            }
            else if (!string.IsNullOrWhiteSpace(elementPath))
                selectedShapeElementPath = elementPath;

            main.Inspector.RefreshAfterEdit(updated.Path, $"Shape {action}", $"{updated.Path} ({updated.Elements.Length} elements)");
            return FormatShapeTreeResponse(updated, main.Inspector.currentAsset);
        }

        public object OpenInModelCreator(JsonNode body)
        {
            main.Inspector.RequireOpenMod();
            var target = body?["path"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(target)) target = main.Inspector.currentAsset?.Path;
            if (string.IsNullOrWhiteSpace(target))
                throw new ArgumentException("Specify a shape path or inspect a shape first.");

            bool dryRun = body?["dry_run"]?.GetValue<bool>() ?? body?["dryRun"]?.GetValue<bool>() ?? false;
            var spec = IdeService.ResolveModelCreatorLaunch(main.Code.prefs, main.paths.ModDir, target);
            if (!dryRun)
            {
                IdeService.LaunchModelCreator(spec);
                main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), "Opened VS Model Creator", "Good", spec.FilePath);
                main.SetStatus("Launched VS Model Creator", "Good");
            }
            return new
            {
                ok = true,
                launched = !dryRun,
                dryRun,
                path = AssetModel.ForwardRel(main.paths.ModDir, spec.FilePath),
                file = spec.FilePath,
                executable = spec.Executable,
                configuredPath = spec.ConfiguredPath,
                arguments = spec.Arguments,
                command = spec.DisplayCommand
            };
        }
    }
}
