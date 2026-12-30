using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json.Linq;

namespace VsLive.Editor
{
    /// <summary>A creature's AI tasks and spawning, and respawning it in the game.</summary>
    internal sealed class CreaturePanel(MainWindow main)
    {
        internal void RenderCreatureVisualPanel(InspectedAsset inspected)
        {
            CreatureAiState aiState;
            JObject rootObj;
            try
            {
                aiState = CreatureAiService.Load(main.paths.ModDir, inspected.Path, main.Inspector.liveSchema);
                rootObj = JToken.Parse(CommentPreservingJson.StripUtf8Bom(inspected.RawText), AssetModel.RelaxedJson) as JObject ?? new JObject();
            }
            catch (Exception ex)
            {
                main.InspectorTools.Children.Add(new TextBlock
                {
                    Text = "Creature inspector error: " + ex.Message,
                    Foreground = (Brush)main.FindResource("Bad"),
                    TextWrapping = TextWrapping.Wrap
                });
                main.InspectorToolsPanel.Visibility = Visibility.Visible;
                return;
            }

            var spawnReport = CreatureSpawnAnalyzer.Analyze(rootObj);
            var dimBrush = (Brush)main.FindResource("Dim");
            var textBrush = (Brush)main.FindResource("Text");
            var accentBrush = (Brush)main.FindResource("Accent");
            var warnBrush = new SolidColorBrush(Color.FromRgb(0xF0, 0xB8, 0x5A));
            var cardBg = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C));
            var cardBorder = new SolidColorBrush(Color.FromRgb(0x38, 0x3C, 0x45));

            var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var respawnBtn = new Button
            {
                Content = "Respawn in world",
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(6, 0, 0, 0),
                IsEnabled = main.Game.session != null && !main.Game.session.HasExited,
                ToolTip = "Despawn and respawn instances of this creature (or spawn ahead if none loaded)"
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(respawnBtn, "CreatureRespawnAllButton");
            System.Windows.Automation.AutomationProperties.SetName(respawnBtn, "Respawn creature instances");
            DockPanel.SetDock(respawnBtn, Dock.Right);
            respawnBtn.Click += async (_, _) =>
            {
                try
                {
                    await RespawnEntityAsync(new JsonObject
                    {
                        ["code"] = inspected.PreviewCode ?? aiState.CreatureCode,
                        ["spawnIfNone"] = true
                    });
                }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            };
            topBar.Children.Add(respawnBtn);

            var taskNames = aiState.Tasks.Length > 0
                ? string.Join(", ", aiState.Tasks.Select(t => t.Code))
                : "none";
            var summaryTb = new TextBlock
            {
                Text = $"AI TASKS · {aiState.Tasks.Length} task(s) · {taskNames}",
                Foreground = accentBrush,
                FontWeight = FontWeights.SemiBold,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(summaryTb, "CreatureAiSummary");
            topBar.Children.Add(summaryTb);
            main.InspectorTools.Children.Add(topBar);

            var spawnTb = new TextBlock
            {
                Text = spawnReport.Summary,
                Foreground = spawnReport.Warnings.Length > 0 ? warnBrush : dimBrush,
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, spawnReport.Warnings.Length > 0 ? 2 : 6)
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(spawnTb, "CreatureSpawnSummary");
            main.InspectorTools.Children.Add(spawnTb);

            if (spawnReport.Warnings.Length > 0)
            {
                var warnTb = new TextBlock
                {
                    Text = "Spawn warnings: " + string.Join(" | ", spawnReport.Warnings),
                    Foreground = (Brush)main.FindResource("Bad"),
                    FontSize = 10,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 6)
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(warnTb, "CreatureSpawnWarnings");
                main.InspectorTools.Children.Add(warnTb);
            }

            var prioBoxes = new List<(int Index, TextBox Prio, TextBox Speed)>();
            for (int i = 0; i < aiState.Tasks.Length; i++)
            {
                var task = aiState.Tasks[i];
                int idxCap = task.Index;

                var card = new Border
                {
                    Background = cardBg,
                    BorderBrush = cardBorder,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(0, 0, 0, 4)
                };
                var cardStack = new StackPanel();
                var headerRow = new DockPanel();

                var actions = new StackPanel { Orientation = Orientation.Horizontal };
                DockPanel.SetDock(actions, Dock.Right);

                var upBtn = new Button
                {
                    Content = "↑",
                    Padding = new Thickness(6, 1, 6, 1),
                    Margin = new Thickness(2, 0, 2, 0),
                    IsEnabled = idxCap > 0,
                    ToolTip = "Move AI task higher in list"
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(upBtn, $"AiTaskUp_{idxCap}");
                upBtn.Click += (_, _) =>
                {
                    try
                    {
                        CreatureAiService.Mutate(main.paths.ModDir, inspected.Path, "move_up", idxCap, null, null, null, main.Inspector.assetHistory, main.Inspector.liveSchema);
                        main.Inspector.RefreshAfterEdit(inspected.Path, $"Moved AI task #{idxCap + 1} up");
                    }
                    catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
                };

                var downBtn = new Button
                {
                    Content = "↓",
                    Padding = new Thickness(6, 1, 6, 1),
                    Margin = new Thickness(0, 0, 2, 0),
                    IsEnabled = idxCap < aiState.Tasks.Length - 1,
                    ToolTip = "Move AI task lower in list"
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(downBtn, $"AiTaskDown_{idxCap}");
                downBtn.Click += (_, _) =>
                {
                    try
                    {
                        CreatureAiService.Mutate(main.paths.ModDir, inspected.Path, "move_down", idxCap, null, null, null, main.Inspector.assetHistory, main.Inspector.liveSchema);
                        main.Inspector.RefreshAfterEdit(inspected.Path, $"Moved AI task #{idxCap + 1} down");
                    }
                    catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
                };

                var delBtn = new Button
                {
                    Content = "✕",
                    Padding = new Thickness(6, 1, 6, 1),
                    ToolTip = "Remove AI task"
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(delBtn, $"AiTaskRemove_{idxCap}");
                delBtn.Click += (_, _) =>
                {
                    try
                    {
                        CreatureAiService.Mutate(main.paths.ModDir, inspected.Path, "remove", idxCap, null, null, null, main.Inspector.assetHistory, main.Inspector.liveSchema);
                        main.Inspector.RefreshAfterEdit(inspected.Path, $"Removed AI task '{task.Code}'");
                    }
                    catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
                };

                actions.Children.Add(upBtn);
                actions.Children.Add(downBtn);
                actions.Children.Add(delBtn);
                headerRow.Children.Add(actions);

                var labelTb = new TextBlock
                {
                    Text = $"#{idxCap + 1}  {task.Code}",
                    Foreground = textBrush,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(labelTb, $"AiTaskLabel_{idxCap}");
                headerRow.Children.Add(labelTb);
                cardStack.Children.Add(headerRow);

                var propsRow = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
                propsRow.Children.Add(new TextBlock { Text = "Prio", Foreground = dimBrush, FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
                var prioBox = new TextBox
                {
                    Width = 52,
                    Text = task.Priority?.ToString("0.###", CultureInfo.InvariantCulture) ?? "",
                    FontSize = 11,
                    Padding = new Thickness(4, 1, 4, 1),
                    Margin = new Thickness(0, 0, 8, 0)
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(prioBox, $"AiTaskPriority_{idxCap}");
                propsRow.Children.Add(prioBox);

                propsRow.Children.Add(new TextBlock { Text = "Speed", Foreground = dimBrush, FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
                var spdBox = new TextBox
                {
                    Width = 58,
                    Text = task.MoveSpeed?.ToString("0.####", CultureInfo.InvariantCulture) ?? "",
                    FontSize = 11,
                    Padding = new Thickness(4, 1, 4, 1),
                    Margin = new Thickness(0, 0, 8, 0)
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(spdBox, $"AiTaskSpeed_{idxCap}");
                propsRow.Children.Add(spdBox);

                if (!string.IsNullOrWhiteSpace(task.Summary))
                {
                    propsRow.Children.Add(new TextBlock
                    {
                        Text = task.Summary,
                        Foreground = dimBrush,
                        FontSize = 10,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                prioBoxes.Add((idxCap, prioBox, spdBox));
                cardStack.Children.Add(propsRow);
                card.Child = cardStack;
                main.InspectorTools.Children.Add(card);
            }

            var addBar = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            var addCombo = new ComboBox
            {
                Width = 148,
                ItemsSource = aiState.AvailableTaskTypes,
                SelectedIndex = aiState.AvailableTaskTypes.Length > 0 ? 0 : -1,
                IsEditable = true,
                Foreground = new SolidColorBrush(Color.FromRgb(0x17, 0x19, 0x1C)),
                Margin = new Thickness(0, 0, 4, 2)
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(addCombo, "AiTaskAddCombo");
            addBar.Children.Add(addCombo);

            var addBtn = new Button
            {
                Content = "+ Add task",
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, 6, 2)
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(addBtn, "AiTaskAddButton");
            addBtn.Click += (_, _) =>
            {
                var chosen = (addCombo.Text ?? addCombo.SelectedItem?.ToString() ?? "").Trim();
                if (string.IsNullOrEmpty(chosen)) return;
                try
                {
                    CreatureAiService.Mutate(main.paths.ModDir, inspected.Path, "add", null, null, chosen, null, main.Inspector.assetHistory, main.Inspector.liveSchema);
                    main.Inspector.RefreshAfterEdit(inspected.Path, $"Added AI task '{chosen}'");
                }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            };
            addBar.Children.Add(addBtn);

            if (aiState.Tasks.Length > 0)
            {
                var applyTasksBtn = new Button
                {
                    Content = "Save AI tasks",
                    Padding = new Thickness(8, 2, 8, 2),
                    Margin = new Thickness(0, 0, 0, 2),
                    Background = new SolidColorBrush(Color.FromRgb(0x2F, 0x6B, 0x3A))
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(applyTasksBtn, "AiTaskApplyButton");
                applyTasksBtn.Click += (_, _) =>
                {
                    try
                    {
                        var patches = new List<(int Index, JObject Props)>();
                        foreach (var (idx, prioBox, spdBox) in prioBoxes)
                        {
                            var patch = new JObject();
                            var pTxt = (prioBox.Text ?? "").Trim();
                            var sTxt = (spdBox.Text ?? "").Trim();
                            if (!string.IsNullOrEmpty(pTxt))
                            {
                                if (!double.TryParse(pTxt, NumberStyles.Float, CultureInfo.InvariantCulture, out double pv) || !double.IsFinite(pv))
                                    throw new ArgumentException($"Task #{idx + 1} priority expects a number, got '{pTxt}'.");
                                patch["priority"] = pv;
                            }
                            if (!string.IsNullOrEmpty(sTxt))
                            {
                                if (!double.TryParse(sTxt, NumberStyles.Float, CultureInfo.InvariantCulture, out double sv) || !double.IsFinite(sv))
                                    throw new ArgumentException($"Task #{idx + 1} speed expects a number, got '{sTxt}'.");
                                patch["movespeed"] = sv;
                            }
                            if (patch.Count > 0)
                                patches.Add((idx, patch));
                        }
                        if (patches.Count > 0)
                            CreatureAiService.UpdateMany(main.paths.ModDir, inspected.Path, patches, main.Inspector.assetHistory, main.Inspector.liveSchema);
                        main.Inspector.RefreshAfterEdit(inspected.Path, $"Updated AI task settings on {aiState.CreatureCode}");
                    }
                    catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
                };
                addBar.Children.Add(applyTasksBtn);
            }

            main.InspectorTools.Children.Add(addBar);
            main.InspectorToolsPanel.Visibility = Visibility.Visible;
        }

        // ---------------------------------------------------------------- the editor API

        static object FormatCreatureAiResponse(CreatureAiState state) => new
        {
            ok = true,
            path = state.Path,
            creatureCode = state.CreatureCode,
            hasTaskAiBehavior = state.HasTaskAiBehavior,
            behaviorIndex = state.BehaviorIndex,
            availableTaskTypes = state.AvailableTaskTypes,
            tasks = state.Tasks.Select(t => new
            {
                index = t.Index,
                code = t.Code,
                priority = t.Priority,
                movespeed = t.MoveSpeed,
                animation = t.Animation,
                seekingRange = t.SeekingRange,
                damage = t.Damage,
                wanderChance = t.WanderChance,
                entityCodes = t.EntityCodes,
                summary = t.Summary,
                rawJson = t.RawJson
            }).ToArray()
        };

        public object GetCreatureAi(string relPath)
        {
            var target = string.IsNullOrWhiteSpace(relPath) ? main.Inspector.currentAsset?.Path : relPath;
            if (string.IsNullOrWhiteSpace(target))
                throw new ArgumentException("Specify a creature asset path or inspect a creature first.");
            return FormatCreatureAiResponse(CreatureAiService.Load(main.paths.ModDir, target, main.Inspector.liveSchema));
        }

        public object EditCreatureAi(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string relPath = obj["path"]?.GetValue<string>() ?? main.Inspector.currentAsset?.Path
                ?? throw new ArgumentException("Specify a creature asset path or inspect a creature first.");
            string action = obj["action"]?.GetValue<string>()
                ?? throw new ArgumentException("AI task action is required (add, update, remove, move_up, move_down, reorder).");
            int? index = obj["index"] is JsonValue iv && iv.TryGetValue(out int i) ? i : null;
            int? toIndex = (obj["to_index"] ?? obj["toIndex"]) is JsonValue tiv && tiv.TryGetValue(out int ti) ? ti : null;
            string taskCode = obj["task_code"]?.GetValue<string>() ?? obj["taskCode"]?.GetValue<string>();
            var props = CharacterConfigService.ParseSysJsonObject(obj["props"]);

            var next = CreatureAiService.Mutate(main.paths.ModDir, relPath, action, index, toIndex, taskCode, props, main.Inspector.assetHistory, main.Inspector.liveSchema);
            main.Inspector.RefreshAfterEdit(next.Path, $"Updated creature AI ({action})", next.Path);
            return FormatCreatureAiResponse(next);
        }

        public Task<object> RespawnEntity(JsonNode body) => RespawnEntityAsync(body);

        internal async Task<object> RespawnEntityAsync(JsonNode body)
        {
            if (main.Game.session == null || main.Game.session.HasExited)
                throw new InvalidOperationException("Start the game with Play before respawning an entity.");

            var req = new JsonObject();
            if (body?["id"] != null) req["id"] = body["id"].DeepClone();
            if (body?["code"] != null) req["code"] = body["code"].DeepClone();
            bool spawnIfNone = body?["spawn_if_none"]?.GetValue<bool>() ?? body?["spawnIfNone"]?.GetValue<bool>() ?? false;
            if (spawnIfNone) req["spawnIfNone"] = true;
            if (req["id"] == null && req["code"] == null && main.Outline.selectedKind == "entity" && main.Outline.selectedEntityId.HasValue && !main.Outline.selectedEntityIsPlayer)
                req["id"] = main.Outline.selectedEntityId.Value;

            long? prevSelected = main.Outline.selectedKind == "entity" ? main.Outline.selectedEntityId : null;
            using var content = new StringContent(req.ToJsonString(), Encoding.UTF8, "application/json");
            using var reply = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/entity/respawn", content);
            var raw = await reply.Content.ReadAsStringAsync();
            var node = (string.IsNullOrWhiteSpace(raw) ? null : JsonNode.Parse(raw)) as JsonObject
                ?? throw new InvalidOperationException("Invalid engine respawn response.");
            if (!reply.IsSuccessStatusCode)
                throw new InvalidOperationException(node["error"]?.GetValue<string>() ?? "Respawn failed.");

            await main.Outline.RefreshEntitiesFreshAsync();
            var arr = node["respawned"] as JsonArray;
            var oldToNew = new Dictionary<long, (long NewId, string NewCode)>();
            var oldIds = new HashSet<long>();
            if (arr != null)
            {
                foreach (var item in arr.OfType<JsonObject>())
                {
                    if (item["oldId"] is JsonValue ov && ov.TryGetValue(out long oldId))
                    {
                        oldIds.Add(oldId);
                        if (item["id"] is JsonValue nv && nv.TryGetValue(out long newId))
                            oldToNew[oldId] = (newId, item["code"]?.GetValue<string>());
                    }
                }
            }

            (long TargetId, string TargetCode)? nextSel = null;
            if (prevSelected.HasValue && oldToNew.TryGetValue(prevSelected.Value, out var rep))
                nextSel = rep;
            else if (arr != null && arr.Count == 1 && arr[0] is JsonObject r0 && r0["id"] != null)
                nextSel = (r0["id"].GetValue<long>(), r0["code"]?.GetValue<string>());

            bool selectionUpdated = false;
            if (nextSel is { } target)
            {
                var row = main.Outline.allRows.FirstOrDefault(r => r.Id == target.TargetId);
                if (row != null)
                {
                    main.Outline.selectedKind = "entity";
                    main.Outline.selectedEntityId = row.Id;
                    main.Outline.selectedTypeCode = row.Code;
                    main.Outline.selectedBlock = null;
                    main.Outline.selectedEntitySnapshot = null;
                    main.Outline.selectedEntityIsPlayer = false;
                    main.Outline.suppressingOutlinerSync = true;
                    try
                    {
                        main.EntityList.SelectedItem = row;
                        main.EntityList.ScrollIntoView(row);
                    }
                    finally { main.Outline.suppressingOutlinerSync = false; }
                    await main.Outline.RefreshTypeInfoAsync(target.TargetCode);
                    selectionUpdated = true;
                }
            }
            if (!selectionUpdated && prevSelected.HasValue && oldIds.Contains(prevSelected.Value))
            {
                main.Outline.selectedKind = null;
                main.Outline.selectedEntityId = null;
                main.Outline.selectedTypeCode = null;
                main.Outline.selectedEntitySnapshot = null;
                main.Outline.selectedEntityIsPlayer = false;
                main.Outline.suppressingOutlinerSync = true;
                try { main.EntityList.SelectedItem = null; }
                finally { main.Outline.suppressingOutlinerSync = false; }
            }
            main.Outline.ShowDetails();
            int cnt = node["count"]?.GetValue<int>() ?? 0;
            main.SetStatus($"Respawned {cnt} entity instance(s)", "Good");
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Respawned {cnt} entity(s)", "Good", req["code"]?.ToString() ?? req["id"]?.ToString());
            return node;
        }
    }
}
