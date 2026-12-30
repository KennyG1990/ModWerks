using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VsLive.Editor
{
    /// <summary>Traits and character classes.</summary>
    internal sealed class CharacterPanel(MainWindow main)
    {
        internal void RenderTraitsVisualPanel(InspectedAsset inspected)
        {
            CharacterConfigSummary cfg;
            try { cfg = CharacterConfigService.Load(main.paths.ModDir, main.paths.GameDir, inspected.Path); }
            catch (Exception ex)
            {
                main.InspectorTools.Children.Add(new TextBlock { Text = ex.Message, Foreground = (Brush)main.FindResource("Bad"), TextWrapping = TextWrapping.Wrap });
                main.InspectorToolsPanel.Visibility = Visibility.Visible;
                return;
            }

            var dimBrush = (Brush)main.FindResource("Dim");
            var textBrush = (Brush)main.FindResource("Text");
            var accentBrush = (Brush)main.FindResource("Accent");
            var cardBg = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C));
            var cardBorder = new SolidColorBrush(Color.FromRgb(0x38, 0x3C, 0x45));

            var summary = new TextBlock
            {
                Text = $"PLAYER TRAITS · {cfg.Traits.Length} mod trait(s) · {cfg.VanillaTraitCodes.Length} vanilla traits available",
                Foreground = accentBrush,
                FontWeight = FontWeights.SemiBold,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(summary, "TraitsSummary");
            main.InspectorTools.Children.Add(summary);

            var editors = new List<(TraitEntry Original, ComboBox TypeBox, TextBox AttrsBox)>();
            foreach (var tr in cfg.Traits)
            {
                var card = new Border
                {
                    Background = cardBg,
                    BorderBrush = cardBorder,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(0, 0, 0, 4)
                };
                var st = new StackPanel();
                var top = new DockPanel();
                var removeBtn = new Button
                {
                    Content = "✕",
                    Padding = new Thickness(6, 1, 6, 1),
                    IsEnabled = cfg.Traits.Length > 1
                };
                DockPanel.SetDock(removeBtn, Dock.Right);
                System.Windows.Automation.AutomationProperties.SetAutomationId(removeBtn, $"TraitRemove_{tr.Code}");
                var codeCap = tr.Code;
                removeBtn.Click += (_, _) =>
                {
                    try
                    {
                        var next = cfg.Traits.Where(x => !string.Equals(x.Code, codeCap, StringComparison.OrdinalIgnoreCase)).ToList();
                        CharacterConfigService.SaveTraits(main.paths.ModDir, main.paths.GameDir, next, main.Inspector.assetHistory, inspected.Path);
                        main.Inspector.RefreshAfterEdit(inspected.Path, $"Removed trait '{codeCap}'");
                    }
                    catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
                };
                top.Children.Add(removeBtn);

                var typeBox = new ComboBox
                {
                    ItemsSource = new[] { "positive", "negative", "mixed" },
                    SelectedItem = tr.Type is "negative" or "mixed" ? tr.Type : "positive",
                    Foreground = new SolidColorBrush(Color.FromRgb(0x17, 0x19, 0x1C)),
                    Width = 92,
                    Margin = new Thickness(6, 0, 4, 0)
                };
                DockPanel.SetDock(typeBox, Dock.Right);
                System.Windows.Automation.AutomationProperties.SetAutomationId(typeBox, $"TraitType_{tr.Code}");
                top.Children.Add(typeBox);

                top.Children.Add(new TextBlock
                {
                    Text = tr.Code,
                    Foreground = textBrush,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                });
                st.Children.Add(top);

                var attrsBox = new TextBox
                {
                    Text = CharacterConfigService.FormatAttributesInline(tr.Attributes),
                    FontSize = 11,
                    Margin = new Thickness(0, 4, 0, 0),
                    ToolTip = "Comma-separated stats: e.g. walkspeed=0.25, maxhealthExtraPoints=4"
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(attrsBox, $"TraitAttrs_{tr.Code}");
                st.Children.Add(attrsBox);
                editors.Add((tr, typeBox, attrsBox));

                card.Child = st;
                main.InspectorTools.Children.Add(card);
            }

            var addBar = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            var newCode = new TextBox { Width = 86, ToolTip = "New trait code (lowercase)", Margin = new Thickness(0, 0, 6, 2) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(newCode, "NewTraitCodeBox");
            addBar.Children.Add(Controls.MakeLabeledControl("Code:", newCode, dimBrush));
            var newType = new ComboBox
            {
                ItemsSource = new[] { "positive", "negative", "mixed" },
                SelectedIndex = 0,
                Width = 84,
                Foreground = new SolidColorBrush(Color.FromRgb(0x17, 0x19, 0x1C)),
                Margin = new Thickness(0, 0, 6, 2)
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(newType, "NewTraitTypeCombo");
            addBar.Children.Add(newType);
            var newAttrs = new TextBox { Width = 112, Text = "walkspeed=0.15", ToolTip = "Attributes (e.g. walkspeed=0.15)", Margin = new Thickness(0, 0, 6, 2) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(newAttrs, "NewTraitAttrsBox");
            addBar.Children.Add(Controls.MakeLabeledControl("Stats:", newAttrs, dimBrush));
            var addBtn = new Button { Content = "+ Trait", Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 0, 6, 2) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(addBtn, "AddTraitButton");
            addBtn.Click += (_, _) =>
            {
                try
                {
                    var code = (newCode.Text ?? "").Trim().ToLowerInvariant();
                    var attrs = CharacterConfigService.ParseAttributesInline(newAttrs.Text);
                    var next = cfg.Traits.ToList();
                    next.Add(new TraitEntry(code, newType.SelectedItem?.ToString() ?? "positive", attrs, null));
                    CharacterConfigService.SaveTraits(main.paths.ModDir, main.paths.GameDir, next, main.Inspector.assetHistory, inspected.Path);
                    main.Inspector.RefreshAfterEdit(inspected.Path, $"Added trait '{code}'");
                }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            };

            var saveBtn = new Button
            {
                Content = "Save traits",
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, 0, 2),
                Background = new SolidColorBrush(Color.FromRgb(0x2F, 0x6B, 0x3A))
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(saveBtn, "SaveTraitsButton");
            saveBtn.Click += (_, _) =>
            {
                try
                {
                    var next = editors.Select(ed => new TraitEntry(
                        ed.Original.Code,
                        ed.TypeBox.SelectedItem?.ToString() ?? ed.Original.Type,
                        CharacterConfigService.ParseAttributesInline(ed.AttrsBox.Text),
                        ed.Original.DisplayNameEn)).ToList();
                    CharacterConfigService.SaveTraits(main.paths.ModDir, main.paths.GameDir, next, main.Inspector.assetHistory, inspected.Path);
                    main.Inspector.RefreshAfterEdit(inspected.Path, "Saved player traits");
                }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            };

            addBar.Children.Add(addBtn);
            addBar.Children.Add(saveBtn);
            main.InspectorTools.Children.Add(addBar);
            main.InspectorToolsPanel.Visibility = Visibility.Visible;
        }

        internal void RenderCharacterClassesVisualPanel(InspectedAsset inspected)
        {
            CharacterConfigSummary cfg;
            try { cfg = CharacterConfigService.Load(main.paths.ModDir, main.paths.GameDir, inspected.Path); }
            catch (Exception ex)
            {
                main.InspectorTools.Children.Add(new TextBlock { Text = ex.Message, Foreground = (Brush)main.FindResource("Bad"), TextWrapping = TextWrapping.Wrap });
                main.InspectorToolsPanel.Visibility = Visibility.Visible;
                return;
            }

            var dimBrush = (Brush)main.FindResource("Dim");
            var textBrush = (Brush)main.FindResource("Text");
            var accentBrush = (Brush)main.FindResource("Accent");
            var cardBg = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x2C));
            var cardBorder = new SolidColorBrush(Color.FromRgb(0x38, 0x3C, 0x45));

            var summary = new TextBlock
            {
                Text = $"CHARACTER CLASSES · {cfg.Classes.Length} class(es) · {cfg.Traits.Length} mod trait(s) + {cfg.VanillaTraitCodes.Length} vanilla",
                Foreground = accentBrush,
                FontWeight = FontWeights.SemiBold,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, cfg.Warnings.Length > 0 ? 2 : 6)
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(summary, "CharClassesSummary");
            main.InspectorTools.Children.Add(summary);

            if (cfg.Warnings.Length > 0)
            {
                var warnTb = new TextBlock
                {
                    Text = string.Join(" | ", cfg.Warnings),
                    Foreground = (Brush)main.FindResource("Bad"),
                    FontSize = 10,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 6)
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(warnTb, "CharClassWarnings");
                main.InspectorTools.Children.Add(warnTb);
            }

            var editors = new List<(CharacterClassEntry Original, CheckBox EnabledBox, TextBox TraitsBox, TextBox GearBox)>();
            foreach (var cls in cfg.Classes)
            {
                var card = new Border
                {
                    Background = cardBg,
                    BorderBrush = cardBorder,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(0, 0, 0, 4)
                };
                var st = new StackPanel();
                var top = new DockPanel();

                var btns = new StackPanel { Orientation = Orientation.Horizontal };
                DockPanel.SetDock(btns, Dock.Right);
                var testBtn = new Button
                {
                    Content = "Test in game",
                    Padding = new Thickness(6, 1, 6, 1),
                    Margin = new Thickness(0, 0, 4, 0),
                    IsEnabled = main.Game.session != null && !main.Game.session.HasExited && cls.Enabled,
                    ToolTip = "Apply this character class to the online test player live"
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(testBtn, $"CharClassTest_{cls.Code}");
                var codeCap = cls.Code;
                testBtn.Click += async (_, _) =>
                {
                    try { await SetCharacterClassAsync(new JsonObject { ["class"] = codeCap, ["initializeGear"] = false }); }
                    catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
                };

                var removeBtn = new Button
                {
                    Content = "✕",
                    Padding = new Thickness(6, 1, 6, 1),
                    IsEnabled = cfg.Classes.Length > 1
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(removeBtn, $"CharClassRemove_{cls.Code}");
                removeBtn.Click += (_, _) =>
                {
                    try
                    {
                        var next = cfg.Classes.Where(x => !string.Equals(x.Code, codeCap, StringComparison.OrdinalIgnoreCase)).ToList();
                        CharacterConfigService.SaveClasses(main.paths.ModDir, main.paths.GameDir, next, main.Inspector.assetHistory, targetRelPath: inspected.Path);
                        main.Inspector.RefreshAfterEdit(inspected.Path, $"Removed character class '{codeCap}'");
                    }
                    catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
                };
                btns.Children.Add(testBtn);
                btns.Children.Add(removeBtn);
                top.Children.Add(btns);

                var enabledCb = new CheckBox
                {
                    IsChecked = cls.Enabled,
                    Content = cls.Code,
                    Foreground = textBrush,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(enabledCb, $"CharClassEnabled_{cls.Code}");
                top.Children.Add(enabledCb);
                st.Children.Add(top);

                st.Children.Add(new TextBlock { Text = "Traits", Foreground = dimBrush, FontSize = 10, Margin = new Thickness(0, 3, 0, 1) });
                var traitsBox = new TextBox
                {
                    Text = string.Join(", ", cls.Traits),
                    FontSize = 11
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(traitsBox, $"CharClassTraits_{cls.Code}");
                st.Children.Add(traitsBox);

                st.Children.Add(new TextBlock { Text = "Gear", Foreground = dimBrush, FontSize = 10, Margin = new Thickness(0, 3, 0, 1) });
                var gearBox = new TextBox
                {
                    Text = CharacterConfigService.FormatGearInline(cls.Gear),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(gearBox, $"CharClassGear_{cls.Code}");
                st.Children.Add(gearBox);

                editors.Add((cls, enabledCb, traitsBox, gearBox));
                card.Child = st;
                main.InspectorTools.Children.Add(card);
            }

            var addBar = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            var newCode = new TextBox { Width = 88, ToolTip = "New class code (lowercase)", Margin = new Thickness(0, 0, 6, 2) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(newCode, "NewCharClassCodeBox");
            addBar.Children.Add(Controls.MakeLabeledControl("Class:", newCode, dimBrush));
            var newTraits = new TextBox { Width = 128, ToolTip = "Comma-separated traits (mod or vanilla)", Margin = new Thickness(0, 0, 6, 2) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(newTraits, "NewCharClassTraitsBox");
            addBar.Children.Add(Controls.MakeLabeledControl("Traits:", newTraits, dimBrush));
            var addBtn = new Button { Content = "+ Class", Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 0, 6, 2) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(addBtn, "AddCharClassButton");
            addBtn.Click += (_, _) =>
            {
                try
                {
                    var code = (newCode.Text ?? "").Trim().ToLowerInvariant();
                    var next = cfg.Classes.ToList();
                    next.Add(new CharacterClassEntry(
                        code,
                        true,
                        CharacterConfigService.ParseCodeList(newTraits.Text),
                        CharacterConfigService.DefaultGear(),
                        null,
                        null));
                    CharacterConfigService.SaveClasses(main.paths.ModDir, main.paths.GameDir, next, main.Inspector.assetHistory, targetRelPath: inspected.Path);
                    main.Inspector.RefreshAfterEdit(inspected.Path, $"Added character class '{code}'");
                }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            };

            var saveBtn = new Button
            {
                Content = "Save classes",
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, 0, 2),
                Background = new SolidColorBrush(Color.FromRgb(0x2F, 0x6B, 0x3A))
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(saveBtn, "SaveCharClassesButton");
            saveBtn.Click += (_, _) =>
            {
                try
                {
                    var next = editors.Select(ed => new CharacterClassEntry(
                        ed.Original.Code,
                        ed.EnabledBox.IsChecked == true,
                        CharacterConfigService.ParseCodeList(ed.TraitsBox.Text),
                        CharacterConfigService.ParseGearInline(ed.GearBox.Text),
                        ed.Original.DisplayNameEn,
                        ed.Original.DescriptionEn)).ToList();
                    CharacterConfigService.SaveClasses(main.paths.ModDir, main.paths.GameDir, next, main.Inspector.assetHistory, targetRelPath: inspected.Path);
                    main.Inspector.RefreshAfterEdit(inspected.Path, "Saved character classes");
                }
                catch (Exception ex) { main.Inspector.ShowInspectorError(ex.Message); }
            };

            addBar.Children.Add(addBtn);
            addBar.Children.Add(saveBtn);
            main.InspectorTools.Children.Add(addBar);
            main.InspectorToolsPanel.Visibility = Visibility.Visible;
        }

        static object FormatCharacterConfigResponse(CharacterConfigSummary cfg) => new
        {
            ok = true,
            modId = cfg.ModId,
            traitsPath = cfg.TraitsPath,
            classesPath = cfg.ClassesPath,
            traits = cfg.Traits.Select(t => new
            {
                code = t.Code,
                type = t.Type,
                attributes = t.Attributes,
                displayNameEn = t.DisplayNameEn
            }).ToArray(),
            classes = cfg.Classes.Select(c => new
            {
                code = c.Code,
                enabled = c.Enabled,
                traits = c.Traits,
                gear = c.Gear.Select(g => new { type = g.Type, code = g.Code }).ToArray(),
                displayNameEn = c.DisplayNameEn,
                descriptionEn = c.DescriptionEn
            }).ToArray(),
            vanillaTraitCount = cfg.VanillaTraitCodes.Length,
            vanillaTraitsSample = cfg.VanillaTraitCodes.Take(30).ToArray(),
            warnings = cfg.Warnings
        };

        public object GetCharacterConfig() =>
            FormatCharacterConfigResponse(CharacterConfigService.Load(main.paths.ModDir, main.paths.GameDir));

        public object UpdateCharacterConfig(JsonNode body)
        {
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string target = (obj["target"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
            string action = (obj["action"]?.GetValue<string>() ?? "upsert").Trim().ToLowerInvariant();
            string relPath = obj["path"]?.GetValue<string>() ?? main.Inspector.currentAsset?.Path;
            if (target is not ("traits" or "classes"))
                throw new ArgumentException("Character config target must be 'traits' or 'classes'.");

            var cur = CharacterConfigService.Load(main.paths.ModDir, main.paths.GameDir, relPath);
            CharacterConfigSummary updated;

            if (target == "traits")
            {
                var list = cur.Traits.ToList();
                switch (action)
                {
                    case "upsert":
                    {
                        var eo = obj["entry"] as JsonObject ?? throw new ArgumentException("entry object is required.");
                        var code = (eo["code"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
                        AssetModel.ValidateCode(code);
                        var trType = (eo["type"]?.GetValue<string>() ?? "positive").Trim().ToLowerInvariant();
                        var attrs = eo["attributes"] is JsonObject ao
                            ? CharacterConfigService.ParseAttributesInline(ao.ToJsonString())
                            : CharacterConfigService.ParseAttributesInline(eo["attributes"]?.ToString() ?? "");
                        var nameEn = eo["display_name_en"]?.GetValue<string>() ?? eo["displayNameEn"]?.GetValue<string>();
                        int idx = list.FindIndex(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));
                        var nextEntry = new TraitEntry(code, trType, attrs, nameEn);
                        if (idx >= 0) list[idx] = nextEntry;
                        else list.Add(nextEntry);
                        break;
                    }
                    case "remove":
                    {
                        var code = (obj["code"]?.GetValue<string>() ?? "").Trim();
                        int removed = list.RemoveAll(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));
                        if (removed == 0) throw new ArgumentException($"Trait '{code}' was not found.");
                        break;
                    }
                    case "replace":
                    {
                        var arr = obj["entries"] as JsonArray ?? throw new ArgumentException("entries array is required.");
                        list.Clear();
                        foreach (var item in arr.OfType<JsonObject>())
                        {
                            var code = (item["code"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
                            var trType = (item["type"]?.GetValue<string>() ?? "positive").Trim().ToLowerInvariant();
                            var attrs = item["attributes"] is JsonObject ao
                                ? CharacterConfigService.ParseAttributesInline(ao.ToJsonString())
                                : CharacterConfigService.ParseAttributesInline(item["attributes"]?.ToString() ?? "");
                            var nameEn = item["display_name_en"]?.GetValue<string>() ?? item["displayNameEn"]?.GetValue<string>();
                            list.Add(new TraitEntry(code, trType, attrs, nameEn));
                        }
                        break;
                    }
                    default:
                        throw new ArgumentException($"Unsupported action '{action}'. Use upsert, remove, or replace.");
                }
                updated = CharacterConfigService.SaveTraits(main.paths.ModDir, main.paths.GameDir, list, main.Inspector.assetHistory, relPath);
                if (!string.IsNullOrEmpty(updated.TraitsPath))
                    main.Inspector.RefreshAfterEdit(updated.TraitsPath, "Updated player traits", updated.TraitsPath);
            }
            else
            {
                var list = cur.Classes.ToList();
                bool validateTraits = obj["validate_traits"]?.GetValue<bool>() ?? obj["validateTraits"]?.GetValue<bool>() ?? true;
                static CharacterClassEntry ReadClassEntry(JsonObject eo)
                {
                    var code = (eo["code"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
                    AssetModel.ValidateCode(code);
                    bool enabled = eo["enabled"]?.GetValue<bool>() ?? true;
                    string[] traits = eo["traits"] is JsonArray ta
                        ? ta.Select(x => x?.GetValue<string>()?.Trim()).Where(s => !string.IsNullOrEmpty(s)).ToArray()
                        : CharacterConfigService.ParseCodeList(eo["traits"]?.ToString() ?? "");
                    CharacterGearEntry[] gear;
                    if (eo["gear"] is JsonArray ga)
                    {
                        gear = ga.OfType<JsonObject>().Select(g =>
                        {
                            var parsed = CharacterConfigService.ParseSysJsonObject(g);
                            if (parsed != null)
                            {
                                parsed.Remove("type");
                                parsed.Remove("code");
                            }
                            return new CharacterGearEntry(
                                g["type"]?.GetValue<string>() ?? "item",
                                g["code"]?.GetValue<string>() ?? "",
                                parsed is { Count: > 0 } ? parsed : null);
                        }).Where(g => !string.IsNullOrEmpty(g.Code)).ToArray();
                    }
                    else
                    {
                        var gs = eo["gear"]?.ToString();
                        gear = string.IsNullOrWhiteSpace(gs) ? CharacterConfigService.DefaultGear() : CharacterConfigService.ParseGearInline(gs);
                    }
                    var nameEn = eo["display_name_en"]?.GetValue<string>() ?? eo["displayNameEn"]?.GetValue<string>();
                    var descEn = eo["description_en"]?.GetValue<string>() ?? eo["descriptionEn"]?.GetValue<string>();
                    return new CharacterClassEntry(code, enabled, traits, gear, nameEn, descEn);
                }

                switch (action)
                {
                    case "upsert":
                    {
                        var eo = obj["entry"] as JsonObject ?? throw new ArgumentException("entry object is required.");
                        var nextEntry = ReadClassEntry(eo);
                        int idx = list.FindIndex(x => string.Equals(x.Code, nextEntry.Code, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0) list[idx] = nextEntry;
                        else list.Add(nextEntry);
                        break;
                    }
                    case "remove":
                    {
                        var code = (obj["code"]?.GetValue<string>() ?? "").Trim();
                        int removed = list.RemoveAll(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));
                        if (removed == 0) throw new ArgumentException($"Character class '{code}' was not found.");
                        break;
                    }
                    case "replace":
                    {
                        var arr = obj["entries"] as JsonArray ?? throw new ArgumentException("entries array is required.");
                        list.Clear();
                        foreach (var item in arr.OfType<JsonObject>())
                            list.Add(ReadClassEntry(item));
                        break;
                    }
                    default:
                        throw new ArgumentException($"Unsupported action '{action}'. Use upsert, remove, or replace.");
                }
                updated = CharacterConfigService.SaveClasses(main.paths.ModDir, main.paths.GameDir, list, main.Inspector.assetHistory, validateTraits, relPath);
                if (!string.IsNullOrEmpty(updated.ClassesPath))
                    main.Inspector.RefreshAfterEdit(updated.ClassesPath, "Updated character classes", updated.ClassesPath);
            }

            return FormatCharacterConfigResponse(updated);
        }

        public async Task<object> GetCharacterState()
        {
            if (main.Game.session == null || main.Game.session.HasExited)
                throw new InvalidOperationException("Start the game with Play before inspecting live character state.");
            var raw = await GameClient.http.GetStringAsync($"http://127.0.0.1:{main.paths.ApiPort}/character");
            return JsonNode.Parse(raw);
        }

        public Task<object> SetCharacterClass(JsonNode body) => SetCharacterClassAsync(body);

        async Task<object> SetCharacterClassAsync(JsonNode body)
        {
            if (main.Game.session == null || main.Game.session.HasExited)
                throw new InvalidOperationException("Start the game with Play before changing character class.");
            var obj = body as JsonObject ?? throw new ArgumentException("JSON object body expected.");
            string clsCode = obj["class"]?.GetValue<string>() ?? obj["code"]?.GetValue<string>()
                ?? throw new ArgumentException("Character class 'class' is required.");
            bool initGear = obj["initialize_gear"]?.GetValue<bool>() ?? obj["initializeGear"]?.GetValue<bool>() ?? false;

            using var content = new StringContent(
                JsonSerializer.Serialize(new { @class = clsCode, initializeGear = initGear }),
                Encoding.UTF8,
                "application/json");
            using var reply = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/character/class", content);
            var raw = await reply.Content.ReadAsStringAsync();
            var parsed = string.IsNullOrWhiteSpace(raw) ? null : JsonNode.Parse(raw);
            if (!reply.IsSuccessStatusCode)
                throw new InvalidOperationException((string)parsed?["error"] ?? $"Set character class failed ({(int)reply.StatusCode}).");
            main.SetStatus($"Player class set to {clsCode}", "Good");
            main.AddEntry(DateTime.Now.ToString("HH:mm:ss"), $"Set character class {clsCode}", "Good", null);
            return parsed;
        }
    }
}
