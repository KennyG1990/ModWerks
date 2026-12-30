using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using AvalonDock.Layout;

namespace VsLive.Editor
{
    /// <summary>What is in the world around the player, and what is selected there.</summary>
    internal sealed class Outliner(MainWindow main)
    {
        internal sealed record Row(long Id, string Code)
        {
            public string Label => $"#{Id}   {Code}";
        }

        readonly Dictionary<Row, (JsonNode Server, JsonNode Client)> observed = new();
        readonly Dictionary<string, JsonNode> cachedTypeInfos = new(StringComparer.OrdinalIgnoreCase);
        internal Row[] allRows = Array.Empty<Row>();
        int observedTotal;
        bool observedTruncated;
        string observedWorld;
        Task inspection;
        long nextInspection;
        JsonNode target;
        bool placing;
        int observedProcess;

        internal bool suppressingOutlinerSync;
        internal string selectedKind = "none";
        internal long? selectedEntityId;
        internal string selectedTypeCode;
        internal JsonObject selectedBlock;
        JsonNode selectedTypeInfo;
        internal JsonObject selectedEntitySnapshot;
        internal bool selectedEntityIsPlayer;

        internal object InspectorState() => new
        {
            active = main.OutlinerTab.IsSelected && main.EntityList.IsVisible,
            selected = selectedEntityId ?? (main.EntityList.SelectedItem as Row)?.Id,
            kind = selectedKind,
            filter = main.OutlinerFilterBox?.Text ?? "",
            status = main.EntityStatus.Text,
            total = observedTotal,
            truncated = observedTruncated,
            heading = main.EntityHeading.Text,
            details = main.EntityDetails.Text,
            placement = target,
            result = main.PlaceResult.Text,
            entities = observed.Keys.Select(e => new { id = e.Id, code = e.Code }).ToArray()
        };

        internal object SelectionSummary() => new
        {
            kind = selectedKind,
            entityId = selectedEntityId,
            code = selectedTypeCode,
            block = selectedBlock,
            editableAsset = main.Inspector.ResolveAssetPathForCode(selectedTypeCode, selectedKind),
        };

        internal void ClearInspector(string message, bool preserveSelection = false)
        {
            observed.Clear();
            allRows = Array.Empty<Row>();
            observedTotal = 0;
            observedTruncated = false;
            if (!preserveSelection)
            {
                observedWorld = null;
                observedProcess = 0;
                selectedKind = "none";
                selectedEntityId = null;
                selectedTypeCode = null;
                selectedBlock = null;
                selectedTypeInfo = null;
                selectedEntitySnapshot = null;
                selectedEntityIsPlayer = false;
                cachedTypeInfos.Clear();
                UpdatePlacement(null);
                PlacementMessage("");
                if (main.PickAimButton != null) main.PickAimButton.IsEnabled = false;
            }
            suppressingOutlinerSync = true;
            try { main.EntityList.ItemsSource = null; }
            finally { suppressingOutlinerSync = false; }
            main.EntityStatus.Text = message;
            ShowDetails();
        }

        internal Task PollEntities(bool force = false)
        {
            if (inspection is { IsCompleted: false }) return inspection;
            if (!force && Environment.TickCount64 < nextInspection) return Task.CompletedTask;
            nextInspection = Environment.TickCount64 + 800;
            return inspection = ReadEntities();
        }

        async Task ReadEntities()
        {
            var running = main.Game.session;
            if (running == null || running.HasExited)
            {
                ClearInspector("Play to inspect loaded entities");
                return;
            }
            var world = main.WorldBox.Text;
            try
            {
                using var deadline = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
                async Task<JsonNode> Read(string route) =>
                    JsonNode.Parse(await GameClient.http.GetStringAsync($"http://127.0.0.1:{main.paths.ApiPort}/{route}", deadline.Token));
                var data = await Read("entities?placement=1");
                var status = await Read("status");
                if (main.Game.session != running || running.HasExited) return;
                if ((string)status["phase"] != "in world" || (int)status["process"] != running.Process.Id ||
                    (string)status["world"] != world || world != main.WorldBox.Text)
                {
                    ClearInspector("Waiting for the current world", preserveSelection: true);
                    return;
                }
                static Row Key(JsonNode e) => new((long)e["id"], (string)e["code"]);
                var servers = data["server"].AsArray().ToDictionary(Key);
                var clients = data["client"].AsArray().ToDictionary(Key);
                allRows = servers.Keys.Concat(clients.Keys).Distinct().ToArray();
                int serverTotal = data["serverTotal"]?.GetValue<int>() ?? servers.Count;
                int clientTotal = data["clientTotal"]?.GetValue<int>() ?? clients.Count;
                observedTotal = Math.Max(serverTotal, clientTotal);
                observedTruncated = (data["serverTruncated"]?.GetValue<bool>() ?? false) ||
                                    (data["clientTruncated"]?.GetValue<bool>() ?? false);
                bool worldChanged = !string.IsNullOrEmpty(observedWorld) &&
                                    !string.Equals(observedWorld, world, StringComparison.Ordinal);
                observedWorld = world;
                observedProcess = running.Process.Id;
                UpdatePlacement(data["placement"]);
                if (main.PickAimButton != null) main.PickAimButton.IsEnabled = true;
                observed.Clear();
                foreach (var row in allRows)
                    observed[row] = (servers.GetValueOrDefault(row), clients.GetValueOrDefault(row));
                if (worldChanged)
                {
                    selectedKind = "none";
                    selectedEntityId = null;
                    selectedBlock = null;
                    selectedTypeCode = null;
                    selectedTypeInfo = null;
                    selectedEntitySnapshot = null;
                    selectedEntityIsPlayer = false;
                }
                ApplyOutlinerFilter();
                ShowDetails();
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
            {
                if (main.Game.session == running) ClearInspector("Waiting for entity data", preserveSelection: true);
            }
        }

        void ApplyOutlinerFilter()
        {
            var q = main.OutlinerFilterBox?.Text?.Trim();
            Row[] filtered = string.IsNullOrEmpty(q)
                ? allRows
                : allRows.Where(r => r.Label.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();

            suppressingOutlinerSync = true;
            try
            {
                var currentSelected = selectedKind == "entity" && selectedEntityId.HasValue
                    ? filtered.FirstOrDefault(r => r.Id == selectedEntityId.Value)
                    : null;
                if (main.EntityList.ItemsSource is not Row[] old || !old.SequenceEqual(filtered))
                    main.EntityList.ItemsSource = filtered;
                main.EntityList.SelectedItem = currentSelected;
            }
            finally { suppressingOutlinerSync = false; }

            if (allRows.Length == 0 && observedProcess == 0)
                main.EntityStatus.Text = "Play to inspect loaded entities";
            else if (string.IsNullOrEmpty(q))
                main.EntityStatus.Text = observedTruncated
                    ? $"{allRows.Length} closest of {observedTotal} loaded"
                    : $"{allRows.Length} loaded";
            else
                main.EntityStatus.Text = observedTruncated
                    ? $"{filtered.Length} of {allRows.Length} closest ({observedTotal} loaded) match '{q}'"
                    : $"{filtered.Length} of {allRows.Length} match '{q}'";
        }

        internal void OutlinerFilter_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (observedProcess == 0 && allRows.Length == 0) return;
            ApplyOutlinerFilter();
        }

        internal async void EntityList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (suppressingOutlinerSync) return;
            if (main.EntityList.SelectedItem is Row key)
            {
                selectedKind = "entity";
                selectedEntityId = key.Id;
                selectedTypeCode = key.Code;
                selectedBlock = null;
                selectedEntitySnapshot = null;
                selectedEntityIsPlayer = false;
                selectedTypeInfo = !string.IsNullOrWhiteSpace(key.Code) && cachedTypeInfos.TryGetValue(key.Code, out var cached)
                    ? cached
                    : null;
                ShowDetails();
                if (selectedTypeInfo == null && !string.IsNullOrWhiteSpace(key.Code))
                    await RefreshTypeInfoAsync(key.Code);
            }
            else if (selectedKind == "entity")
            {
                selectedKind = "none";
                selectedEntityId = null;
                selectedTypeCode = null;
                selectedTypeInfo = null;
                selectedEntitySnapshot = null;
                selectedEntityIsPlayer = false;
                ShowDetails();
            }
        }

        void UpdatePlacement(JsonNode next)
        {
            target = next;
            var codes = next?["codes"]?.AsArray().Select(c => (string)c).ToArray() ?? Array.Empty<string>();
            if (main.CreatureCodes.ItemsSource is not string[] old || !old.SequenceEqual(codes))
            {
                var previous = main.CreatureCodes.SelectedItem as string;
                main.CreatureCodes.ItemsSource = codes;
                main.CreatureCodes.SelectedItem = codes.Contains(previous) ? previous : codes.FirstOrDefault();
            }
            main.PlaceButton.IsEnabled = !placing && codes.Length != 0;
            main.CreatureCodes.IsEnabled = main.PlaceButton.IsEnabled;
        }

        void PlacementMessage(string message)
        {
            main.PlaceResult.Text = message;
            main.PlaceResult.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        internal async void Place_Click(object sender, RoutedEventArgs args) =>
            await PlaceCreature(main.CreatureCodes.SelectedItem as string);

        public Task<object> Place(string code) => PlaceCreature(code);

        async Task<object> PlaceCreature(string code)
        {
            var running = main.Game.session;
            if (placing || running == null || running.HasExited || observedProcess != running.Process.Id ||
                observedWorld != main.WorldBox.Text || target == null || !main.OutlinerTab.IsSelected || !main.CreatureCodes.Items.Contains(code))
                return new { placed = false, error = "Open the Outliner and select a current mod creature." };
            placing = true;
            main.CreatureCodes.SelectedItem = code;
            UpdatePlacement(target);
            PlacementMessage("Placing " + code + "…");
            var request = new { code, world = observedWorld, process = observedProcess,
                x = (int)target["x"], y = (int)target["y"], z = (int)target["z"] };
            try
            {
                // AgentApi uses Content-Length and does not decode chunked uploads.
                using var body = new StringContent(JsonSerializer.Serialize(request), System.Text.Encoding.UTF8, "application/json");
                using var reply = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/entity/place", body);
                var result = JsonNode.Parse(await reply.Content.ReadAsStringAsync());
                if (!reply.IsSuccessStatusCode) throw new InvalidOperationException((string)result["error"]);
                long id = (long)result["id"];
                if (running == main.Game.session && !running.HasExited && observedWorld == request.world)
                {
                    PlacementMessage($"Placed #{id}  ·  {code}");
                    await PollEntities(true);
                    if (running == main.Game.session && observedWorld == request.world)
                    {
                        var row = observed.Keys.FirstOrDefault(r => r.Id == id && r.Code == code);
                        if (row != null)
                        {
                            selectedKind = "entity";
                            selectedEntityId = row.Id;
                            selectedTypeCode = row.Code;
                            selectedBlock = null;
                            selectedEntitySnapshot = null;
                            selectedEntityIsPlayer = false;
                        }
                        suppressingOutlinerSync = true;
                        try
                        {
                            main.EntityList.SelectedItem = row;
                            if (row != null) main.EntityList.ScrollIntoView(row);
                        }
                        finally { suppressingOutlinerSync = false; }
                        await RefreshTypeInfoAsync(code);
                        ShowDetails();
                    }
                }
                return new { placed = true, id, code };
            }
            catch (Exception e)
            {
                var message = e is InvalidOperationException ? e.Message : "Placement uncertain. Check the Outliner before retrying.";
                if (running == main.Game.session && observedWorld == request.world) PlacementMessage(message);
                return new { placed = false, error = message };
            }
            finally
            {
                placing = false;
                UpdatePlacement(target);
            }
        }

        internal async Task RefreshTypeInfoAsync(string code)
        {
            if (string.IsNullOrWhiteSpace(code) || main.Game.session == null || main.Game.session.HasExited) return;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var jsonStr = await GameClient.http.GetStringAsync($"http://127.0.0.1:{main.paths.ApiPort}/type?code={Uri.EscapeDataString(code)}", cts.Token);
                var node = JsonNode.Parse(jsonStr);
                if (node != null)
                {
                    cachedTypeInfos[code] = node;
                    if (string.Equals(selectedTypeCode, code, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedTypeInfo = node;
                        ShowDetails();
                    }
                }
            }
            catch { }
        }

        void UpdateSelectionActionButtons()
        {
            bool hasSelection = selectedKind is "entity" or "block";
            bool running = main.Game.session != null && !main.Game.session.HasExited;
            if (main.FocusButton != null) main.FocusButton.IsEnabled = hasSelection && running;
            if (main.TeleportButton != null) main.TeleportButton.IsEnabled = hasSelection && running;
            if (main.EditSelectedTypeButton != null)
                main.EditSelectedTypeButton.IsEnabled = !string.IsNullOrEmpty(main.Inspector.ResolveAssetPathForCode(selectedTypeCode, selectedKind));
            if (main.RemoveEntityButton != null)
                main.RemoveEntityButton.IsEnabled = running && selectedKind == "entity" && selectedEntityId.HasValue && !selectedEntityIsPlayer;
            if (main.RespawnEntityButton != null)
                main.RespawnEntityButton.IsEnabled = running && selectedKind == "entity" && selectedEntityId.HasValue && !selectedEntityIsPlayer;
        }

        internal void ShowDetails()
        {
            UpdateSelectionActionButtons();

            if (selectedKind == "block" && selectedBlock != null)
            {
                int bx = selectedBlock["x"]?.GetValue<int>() ?? 0;
                int by = selectedBlock["y"]?.GetValue<int>() ?? 0;
                int bz = selectedBlock["z"]?.GetValue<int>() ?? 0;
                string code = selectedBlock["code"]?.GetValue<string>() ?? "unknown";
                string face = selectedBlock["face"]?.GetValue<string>();
                main.EntityHeading.Text = string.IsNullOrEmpty(face)
                    ? $"Block ({bx}, {by}, {bz})  ·  {code}"
                    : $"Block ({bx}, {by}, {bz})  ·  {code} ({face})";

                var lines = new List<string>
                {
                    "INSTANCE STATE",
                    $"Coordinates    X {bx}    Y {by}    Z {bz}",
                    $"Block id       {selectedBlock["id"]?.ToString() ?? "—"}    Light {selectedBlock["light"]?.ToString() ?? "—"}    Class {selectedBlock["cls"]?.GetValue<string>() ?? "—"} ({selectedBlock["asm"]?.GetValue<string>() ?? "game"})",
                };
                if (selectedBlock["blockEntity"]?.GetValue<string>() is string beCls && !string.IsNullOrWhiteSpace(beCls))
                {
                    lines.Add($"BlockEntity    {beCls} ({selectedBlock["blockEntityAsm"]?.GetValue<string>() ?? "game"})");
                    if (selectedBlock["attributes"] is JsonObject attrs && attrs.Count > 0)
                    {
                        foreach (var kv in attrs)
                            lines.Add($"  {kv.Key}    {kv.Value?.ToJsonString() ?? "null"}");
                    }
                    else if (selectedBlock["blockEntityData"] is JsonObject beData && beData.Count > 0)
                    {
                        foreach (var kv in beData.Take(16))
                            lines.Add($"  {kv.Key}    {kv.Value?.GetValue<string>() ?? "null"}");
                    }
                }
                AppendTypeSettingsLines(lines, code, "block");
                main.EntityDetails.Text = string.Join(Environment.NewLine, lines);
                return;
            }

            if (selectedKind != "entity" || !selectedEntityId.HasValue)
            {
                main.EntityHeading.Text = "Select a block or entity";
                main.EntityDetails.Text = "";
                return;
            }

            var match = observed.FirstOrDefault(kv => kv.Key.Id == selectedEntityId.Value);
            if (match.Key != null)
            {
                var key = match.Key;
                var pair = match.Value;
                var entity = pair.Server ?? pair.Client;
                string Build(JsonNode e) => e == null ? "absent" : (string)e["asm"] ?? "game";
                main.EntityHeading.Text = $"{key.Label}  ·  {entity["cls"]}";
                var elines = new List<string>
                {
                    "INSTANCE STATE",
                    $"Server {Build(pair.Server)}    Client {Build(pair.Client)}",
                    $"{((bool)entity["alive"] ? "Alive" : "Dead")}    X {entity["x"]}    Y {entity["y"]}    Z {entity["z"]}",
                };
                if (entity["health"] is JsonObject hObj)
                    elines.Add($"Health         {hObj["current"]}/{hObj["max"]}");
                var server = pair.Server?["watched"]?.AsObject() ?? new JsonObject();
                var client = pair.Client?["watched"]?.AsObject() ?? new JsonObject();
                foreach (var field in server.Concat(client).Select(kv => kv.Key).Distinct().Order())
                {
                    string a = server[field]?.ToString(), b = client[field]?.ToString();
                    elines.Add(a == b ? $"  {field}    {a}" : $"  {field}    server {a ?? "—"}    client {b ?? "—"}");
                }
                AppendEntityAiLines(elines, pair.Server?["aiTasks"] ?? pair.Client?["aiTasks"] ?? entity["aiTasks"]);
                AppendTypeSettingsLines(elines, key.Code, "creature");
                main.EntityDetails.Text = string.Join(Environment.NewLine, elines);
                return;
            }

            if (selectedEntitySnapshot != null)
            {
                var cls = selectedEntitySnapshot["cls"]?.GetValue<string>() ?? "Entity";
                var code = selectedTypeCode ?? selectedEntitySnapshot["code"]?.GetValue<string>() ?? "unknown";
                main.EntityHeading.Text = $"#{selectedEntityId.Value}   {code}  ·  {cls}";
                bool alive = selectedEntitySnapshot["alive"]?.GetValue<bool>() ?? true;
                var snapLines = new List<string>
                {
                    "INSTANCE STATE",
                    $"Assembly       {selectedEntitySnapshot["asm"]?.GetValue<string>() ?? "game"}{(selectedEntityIsPlayer ? "  (player entity)" : "")}",
                    $"{(alive ? "Alive" : "Dead")}    X {selectedEntitySnapshot["x"]}    Y {selectedEntitySnapshot["y"]}    Z {selectedEntitySnapshot["z"]}",
                };
                var srvSnap = selectedEntitySnapshot["server"] as JsonObject;
                var cliSnap = selectedEntitySnapshot["client"] as JsonObject;
                if ((srvSnap?["health"] ?? cliSnap?["health"]) is JsonObject sh)
                    snapLines.Add($"Health         {sh["current"]}/{sh["max"]}");
                var sw = srvSnap?["watched"]?.AsObject() ?? new JsonObject();
                var cw = cliSnap?["watched"]?.AsObject() ?? new JsonObject();
                foreach (var field in sw.Concat(cw).Select(kv => kv.Key).Distinct().Order())
                {
                    string a = sw[field]?.ToString(), b = cw[field]?.ToString();
                    snapLines.Add(a == b ? $"  {field}    {a}" : $"  {field}    server {a ?? "—"}    client {b ?? "—"}");
                }
                AppendEntityAiLines(snapLines, srvSnap?["aiTasks"] ?? cliSnap?["aiTasks"]);
                AppendTypeSettingsLines(snapLines, code, "creature");
                main.EntityDetails.Text = string.Join(Environment.NewLine, snapLines);
                return;
            }

            main.EntityHeading.Text = "Select a block or entity";
            main.EntityDetails.Text = "";
        }

        static void AppendEntityAiLines(List<string> lines, JsonNode aiNode)
        {
            if (aiNode is not JsonObject aiObj) return;
            var activeIds = (aiObj["active"] as JsonArray)?
                .Select(x => x?["id"]?.GetValue<string>())
                .Where(s => !string.IsNullOrEmpty(s))
                .ToArray() ?? Array.Empty<string>();
            var cfgIds = (aiObj["configured"] as JsonArray)?
                .Select(x =>
                {
                    var id = x?["id"]?.GetValue<string>() ?? "?";
                    var pr = x?["priority"]?.ToString();
                    return string.IsNullOrEmpty(pr) ? id : $"{id}({pr})";
                })
                .ToArray() ?? Array.Empty<string>();
            lines.Add("");
            lines.Add("AI TASKS");
            lines.Add($"Active         {(activeIds.Length > 0 ? string.Join(", ", activeIds) : "idle")}");
            lines.Add($"Configured     {(cfgIds.Length > 0 ? string.Join(", ", cfgIds) : "none")}");
        }

        void AppendTypeSettingsLines(List<string> lines, string code, string kindHint)
        {
            var srvType = selectedTypeInfo?["server"] ?? selectedTypeInfo?["client"];
            if (srvType is JsonObject t)
            {
                lines.Add("");
                lines.Add("TYPE SETTINGS");
                if (t["name"] != null) lines.Add($"Name           {t["name"]?.GetValue<string>()}");
                if (t["entityClass"] != null || t["cls"] != null)
                    lines.Add($"Class          {t["entityClass"]?.GetValue<string>() ?? t["cls"]?.GetValue<string>()}");
                if (t["resistance"] != null) lines.Add($"Resistance     {t["resistance"]}");
                if (t["lightAbsorption"] != null) lines.Add($"LightAbsorb    {t["lightAbsorption"]}");
                if (t["lightHsv"] != null) lines.Add($"LightHsv       {t["lightHsv"]?.ToJsonString()}");
                if (t["maxHealth"] != null) lines.Add($"MaxHealth      {t["maxHealth"]}");
                if (t["eyeHeight"] != null) lines.Add($"EyeHeight      {t["eyeHeight"]}");
                if (t["shape"] != null) lines.Add($"Shape          {t["shape"]?.GetValue<string>()}");
                if (t["drops"] is JsonArray drops && drops.Count > 0)
                    lines.Add($"Drops          {string.Join(", ", drops.Select(d => d?.ToString()))}");
                if (t["aiTasks"] is JsonArray typeAi && typeAi.Count > 0)
                    lines.Add($"Type AI        {string.Join(", ", typeAi.Select(a => a?["code"]?.GetValue<string>()).Where(s => !string.IsNullOrEmpty(s)))}");
                if (t["spawnConditions"] is JsonObject sc)
                {
                    lines.Add($"Spawn          worldgen={sc["worldgenTriesPerChunk"]?.ToString() ?? "—"} runtime={sc["runtimeGroup"]?.ToString() ?? "—"}");
                    if (sc["climate"] is JsonObject cl)
                        lines.Add($"Climate        temp {cl["minTemp"]}..{cl["maxTemp"]}°C rain {cl["minRain"]}..{cl["maxRain"]}");
                }
            }
            var relAsset = main.Inspector.ResolveAssetPathForCode(code, kindHint);
            if (!string.IsNullOrEmpty(relAsset))
            {
                lines.Add("");
                lines.Add($"Mod asset      {relAsset} (click 'Edit type…')");
            }
        }

        void ActivateOutlinerTab()
        {
            var output = main.Contents.OfType<LayoutAnchorable>().Single(p => p.ContentId == "output");
            output.IsSelected = true;
            main.OutlinerTab.IsSelected = true;
        }

        internal async void OnViewportSelected(string json)
        {
            try
            {
                var node = JsonNode.Parse(json)?.AsObject();
                if (node == null) return;
                string kind = node["kind"]?.GetValue<string>() ?? "none";
                ActivateOutlinerTab();
                if (kind == "block" && node["block"] is JsonObject bObj)
                {
                    await ApplyEngineSelectionAsync(new JsonObject
                    {
                        ["kind"] = "block",
                        ["bx"] = bObj["x"]?.DeepClone(),
                        ["by"] = bObj["y"]?.DeepClone(),
                        ["bz"] = bObj["z"]?.DeepClone(),
                    });
                }
                else if (kind == "entity" && node["entity"] is JsonObject eObj)
                {
                    await ApplyEngineSelectionAsync(new JsonObject
                    {
                        ["kind"] = "entity",
                        ["id"] = eObj["id"]?.DeepClone(),
                    });
                }
                else
                {
                    selectedKind = "none";
                    selectedEntityId = null;
                    selectedBlock = null;
                    selectedTypeCode = null;
                    selectedTypeInfo = null;
                    selectedEntitySnapshot = null;
                    selectedEntityIsPlayer = false;
                    suppressingOutlinerSync = true;
                    try { main.EntityList.SelectedItem = null; }
                    finally { suppressingOutlinerSync = false; }
                    ShowDetails();
                    main.SetStatus("Viewport selection cleared (hit sky)", "Dim");
                }
            }
            catch { }
        }

        internal async void PickAim_Click(object sender, RoutedEventArgs e)
        {
            try { await SelectInViewportAsync(null); }
            catch (Exception ex) { main.SetStatus("Pick failed: " + ex.Message, "Bad"); }
        }

        internal async void FocusSelected_Click(object sender, RoutedEventArgs e)
        {
            try { await FocusSelectionAsync(null); }
            catch (Exception ex) { main.SetStatus("Focus failed: " + ex.Message, "Bad"); }
        }

        internal async void TeleportSelected_Click(object sender, RoutedEventArgs e)
        {
            try { await TeleportToSelectionAsync(null); }
            catch (Exception ex) { main.SetStatus("Teleport failed: " + ex.Message, "Bad"); }
        }

        internal void EditSelectedType_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var res = OpenSelectedTypeInInspector();
                var node = JsonSerializer.SerializeToNode(res);
                if (node?["opened"]?.GetValue<bool>() != true)
                    main.SetStatus(node?["reason"]?.GetValue<string>() ?? "Selected type is not in active mod.", "Dim");
            }
            catch (Exception ex) { main.SetStatus("Could not open type asset: " + ex.Message, "Bad"); }
        }

        internal async void RemoveEntity_Click(object sender, RoutedEventArgs e)
        {
            try { await RemoveSelectedEntityAsync(); }
            catch (Exception ex) { main.SetStatus("Remove failed: " + ex.Message, "Bad"); }
        }

        internal async void RespawnEntity_Click(object sender, RoutedEventArgs e)
        {
            if (selectedKind != "entity" || !selectedEntityId.HasValue) return;
            try { await main.Creatures.RespawnEntityAsync(new JsonObject { ["id"] = selectedEntityId.Value }); }
            catch (Exception ex) { main.SetStatus("Respawn failed: " + ex.Message, "Bad"); }
        }

        public Task<object> Select(JsonNode body) => SelectInViewportAsync(body);
        public Task<object> Focus(JsonNode body) => FocusSelectionAsync(body);
        public Task<object> TeleportSelected(JsonNode body) => TeleportToSelectionAsync(body);
        public object OpenSelectedAsset() => OpenSelectedTypeInInspector();
        public Task<object> RemoveSelectedEntity() => RemoveSelectedEntityAsync();

        async Task<object> SelectInViewportAsync(JsonNode body)
        {
            ActivateOutlinerTab();
            // The editor opens the asset itself; the game only selects.
            var selection = body?.DeepClone();
            (selection as JsonObject)?.Remove("open_asset");
            (selection as JsonObject)?.Remove("openAsset");
            var res = await ApplyEngineSelectionAsync(selection);
            if (body?["open_asset"] is JsonValue oa && oa.TryGetValue(out bool openAsset) && openAsset ||
                body?["openAsset"] is JsonValue oa2 && oa2.TryGetValue(out bool openAsset2) && openAsset2)
            {
                var opened = OpenSelectedTypeInInspector();
                var combined = JsonSerializer.SerializeToNode(res)?.AsObject() ?? new JsonObject();
                combined["asset"] = JsonSerializer.SerializeToNode(opened);
                return combined;
            }
            return res;
        }

        async Task<JsonNode> ApplyEngineSelectionAsync(JsonNode body)
        {
            if (main.Game.session == null || main.Game.session.HasExited)
                throw new InvalidOperationException("Start the game with Play before selecting in the viewport.");

            using var content = new StringContent((body ?? new JsonObject()).ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            using var reply = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/select", content);
            var raw = await reply.Content.ReadAsStringAsync();
            var node = JsonNode.Parse(raw)?.AsObject() ?? throw new InvalidOperationException("Invalid engine /select response.");
            if (!reply.IsSuccessStatusCode)
                throw new InvalidOperationException(node["error"]?.GetValue<string>() ?? "Selection failed.");

            string kind = node["kind"]?.GetValue<string>() ?? "none";
            if (node["typeInfo"] is JsonNode ti)
            {
                var codeKey = (node["block"]?["code"] ?? node["entity"]?["code"])?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(codeKey)) cachedTypeInfos[codeKey] = ti;
                selectedTypeInfo = ti;
            }
            else
            {
                selectedTypeInfo = null;
            }

            if (kind == "entity" && node["entity"] is JsonObject eObj)
            {
                long id = eObj["id"].GetValue<long>();
                selectedKind = "entity";
                selectedEntityId = id;
                selectedTypeCode = eObj["code"]?.GetValue<string>();
                selectedBlock = null;
                selectedEntitySnapshot = eObj.DeepClone().AsObject();
                selectedEntityIsPlayer = (eObj["isPlayer"]?.GetValue<bool>() == true) ||
                    string.Equals(eObj["cls"]?.GetValue<string>(), "EntityPlayer", StringComparison.OrdinalIgnoreCase);
                await PollEntities(true);
                var row = allRows.FirstOrDefault(r => r.Id == id);
                suppressingOutlinerSync = true;
                try
                {
                    if (row != null)
                    {
                        if (main.EntityList.ItemsSource is Row[] current && !current.Contains(row) && main.OutlinerFilterBox != null)
                        {
                            main.OutlinerFilterBox.Text = "";
                            ApplyOutlinerFilter();
                        }
                        main.EntityList.SelectedItem = row;
                        main.EntityList.ScrollIntoView(row);
                    }
                    else
                    {
                        main.EntityList.SelectedItem = null;
                    }
                }
                finally { suppressingOutlinerSync = false; }
                ShowDetails();
                main.SetStatus($"Selected #{id} ({selectedTypeCode})", "Good");
            }
            else if (kind == "block" && node["block"] is JsonObject bObj)
            {
                selectedKind = "block";
                selectedEntityId = null;
                selectedBlock = bObj.DeepClone().AsObject();
                selectedTypeCode = bObj["code"]?.GetValue<string>();
                selectedEntitySnapshot = null;
                selectedEntityIsPlayer = false;
                suppressingOutlinerSync = true;
                try { main.EntityList.SelectedItem = null; }
                finally { suppressingOutlinerSync = false; }
                ShowDetails();
                main.SetStatus($"Selected {selectedTypeCode} ({bObj["x"]},{bObj["y"]},{bObj["z"]})", "Good");
            }
            else
            {
                selectedKind = "none";
                selectedEntityId = null;
                selectedBlock = null;
                selectedTypeCode = null;
                selectedTypeInfo = null;
                selectedEntitySnapshot = null;
                selectedEntityIsPlayer = false;
                suppressingOutlinerSync = true;
                try { main.EntityList.SelectedItem = null; }
                finally { suppressingOutlinerSync = false; }
                ShowDetails();
                main.SetStatus("No block or entity under cursor", "Dim");
            }
            return node;
        }

        async Task<(double X, double Y, double Z, string Label)> ResolveTargetCoordinatesAsync(JsonNode body)
        {
            if (main.Game.session == null || main.Game.session.HasExited)
                throw new InvalidOperationException("Start the game with Play first.");

            if (body?["x"] != null && body["y"] != null && body["z"] != null)
            {
                double x = body["x"].GetValue<double>();
                double y = body["y"].GetValue<double>();
                double z = body["z"].GetValue<double>();
                return (x, y, z, $"({x:0.#}, {y:0.#}, {z:0.#})");
            }

            if (body?["id"] != null || (string.Equals(body?["kind"]?.GetValue<string>(), "entity", StringComparison.OrdinalIgnoreCase) && body?["id"] != null))
            {
                long reqId = body["id"].GetValue<long>();
                await ApplyEngineSelectionAsync(new JsonObject { ["kind"] = "entity", ["id"] = reqId });
            }

            if (selectedKind == "entity" && selectedEntityId.HasValue)
            {
                var cachedPair = observed.FirstOrDefault(kv => kv.Key.Id == selectedEntityId.Value).Value;
                var prevEnt = cachedPair.Server ?? cachedPair.Client;
                await PollEntities(true);
                var pair = observed.FirstOrDefault(kv => kv.Key.Id == selectedEntityId.Value).Value;
                var ent = pair.Server ?? pair.Client ?? prevEnt ?? selectedEntitySnapshot;
                if (ent != null)
                {
                    double ex = ent["x"].GetValue<double>();
                    double boxH = selectedTypeInfo?["server"]?["selectionBox"]?["y"]?.GetValue<double>()
                        ?? selectedTypeInfo?["client"]?["selectionBox"]?["y"]?.GetValue<double>()
                        ?? 0.7;
                    double ey = ent["y"].GetValue<double>() + Math.Clamp(boxH * 0.5, 0.25, 1.0);
                    double ez = ent["z"].GetValue<double>();
                    return (ex, ey, ez, $"#{selectedEntityId.Value} {selectedTypeCode}");
                }
            }

            if (selectedKind == "block" && selectedBlock != null)
            {
                double bx = selectedBlock["x"].GetValue<int>() + 0.5;
                double by = selectedBlock["y"].GetValue<int>() + 0.5;
                double bz = selectedBlock["z"].GetValue<int>() + 0.5;
                return (bx, by, bz, $"{selectedTypeCode} ({selectedBlock["x"]},{selectedBlock["y"]},{selectedBlock["z"]})");
            }

            throw new InvalidOperationException($"Select a block or entity first, or supply explicit coordinates (state={selectedKind}, id={selectedEntityId}, obs={observed.Count}, status={main.EntityStatus.Text}).");
        }

        async Task<object> FocusSelectionAsync(JsonNode body)
        {
            var targetCoords = await ResolveTargetCoordinatesAsync(body);
            var vpRaw = await GameClient.http.GetStringAsync($"http://127.0.0.1:{main.paths.ApiPort}/viewport");
            var vp = JsonNode.Parse(vpRaw)?.AsObject();
            string mode = vp?["mode"]?.GetValue<string>() ?? "free";

            if (mode == "eject" && vp?["camera"] is JsonObject cam)
            {
                double eyeY = vp["eyeOffsetY"]?.GetValue<double>() ?? 1.7;
                double cx = cam["x"].GetValue<double>();
                double cy = cam["y"].GetValue<double>();
                double cz = cam["z"].GetValue<double>();
                double dx0 = targetCoords.X - cx, dy0 = targetCoords.Y - (cy + eyeY), dz0 = targetCoords.Z - cz;
                if (dx0 * dx0 + dy0 * dy0 + dz0 * dz0 < 0.25)
                {
                    cx = targetCoords.X + 3.0;
                    cy = targetCoords.Y + 2.0 - eyeY;
                    cz = targetCoords.Z + 3.0;
                }
                double dx = targetCoords.X - cx;
                double dy = targetCoords.Y - (cy + eyeY);
                double dz = targetCoords.Z - cz;
                double yawDeg = Math.Atan2(dx, dz) * 180.0 / Math.PI;
                double pitchRad = Math.Atan2(dy, -Math.Sqrt(dx * dx + dz * dz));
                if (pitchRad < 0) pitchRad += 2.0 * Math.PI;
                double pitchDeg = Math.Clamp((Math.PI - pitchRad) * 180.0 / Math.PI, -89.0, 89.0);

                using var post = new StringContent(
                    JsonSerializer.Serialize(new { mode = "eject", camera = new { x = cx, y = cy, z = cz, yaw = yawDeg, pitch = pitchDeg } }),
                    System.Text.Encoding.UTF8, "application/json");
                using var reply = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/viewport", post);
                reply.EnsureSuccessStatusCode();
                var vpOut = JsonNode.Parse(await reply.Content.ReadAsStringAsync());
                main.SetStatus($"Focused camera on {targetCoords.Label}", "Good");
                return new { ok = true, mode = "eject", target = new { x = targetCoords.X, y = targetCoords.Y, z = targetCoords.Z }, viewport = vpOut };
            }

            using var lookBody = new StringContent(
                JsonSerializer.Serialize(new { x = targetCoords.X - 0.5, y = targetCoords.Y - 0.5, z = targetCoords.Z - 0.5 }),
                System.Text.Encoding.UTF8, "application/json");
            using var lookReply = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/look", lookBody);
            lookReply.EnsureSuccessStatusCode();
            var lookOut = JsonNode.Parse(await lookReply.Content.ReadAsStringAsync());
            main.SetStatus($"Focused gaze on {targetCoords.Label}", "Good");
            return new { ok = true, mode, target = new { x = targetCoords.X, y = targetCoords.Y, z = targetCoords.Z }, look = lookOut };
        }

        async Task<bool> IsAirPairAsync(int bx, int by, int bz)
        {
            try
            {
                async Task<string> ReadCode(int y)
                {
                    var s = await GameClient.http.GetStringAsync($"http://127.0.0.1:{main.paths.ApiPort}/block?x={bx}&y={y}&z={bz}");
                    return JsonNode.Parse(s)?["block"]?.GetValue<string>() ?? "";
                }
                string feet = await ReadCode(by);
                string head = await ReadCode(by + 1);
                return (feet is "" or "game:air") && (head is "" or "game:air");
            }
            catch { return false; }
        }

        async Task<object> TeleportToSelectionAsync(JsonNode body)
        {
            var targetCoords = await ResolveTargetCoordinatesAsync(body);
            int baseBx = (int)Math.Floor(targetCoords.X);
            int baseBy = (int)Math.Floor(targetCoords.Y);
            int baseBz = (int)Math.Floor(targetCoords.Z);

            double destX = baseBx + 0.5, destY = baseBy + 1.1, destZ = baseBz + 0.5;
            var offsets = new[] { (2, 0, 0), (-2, 0, 0), (0, 0, 2), (0, 0, -2), (2, 1, 0), (-2, 1, 0), (0, 1, 2), (0, 1, -2) };
            foreach (var (ox, oy, oz) in offsets)
            {
                if (await IsAirPairAsync(baseBx + ox, baseBy + oy, baseBz + oz))
                {
                    destX = baseBx + ox + 0.5;
                    destY = baseBy + oy + 0.05;
                    destZ = baseBz + oz + 0.5;
                    break;
                }
            }

            using var tpBody = new StringContent(
                JsonSerializer.Serialize(new { x = destX, y = destY, z = destZ }),
                System.Text.Encoding.UTF8, "application/json");
            using var tpReply = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/teleport", tpBody);
            tpReply.EnsureSuccessStatusCode();
            var tpOut = JsonNode.Parse(await tpReply.Content.ReadAsStringAsync());

            using var lookBody = new StringContent(
                JsonSerializer.Serialize(new { x = targetCoords.X - 0.5, y = targetCoords.Y - 0.5, z = targetCoords.Z - 0.5 }),
                System.Text.Encoding.UTF8, "application/json");
            using var lookReply = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/look", lookBody);
            lookReply.EnsureSuccessStatusCode();
            var lookOut = JsonNode.Parse(await lookReply.Content.ReadAsStringAsync());

            main.SetStatus($"Teleported near {targetCoords.Label}", "Good");
            return new { ok = true, target = new { x = targetCoords.X, y = targetCoords.Y, z = targetCoords.Z }, teleport = tpOut, look = lookOut };
        }

        object OpenSelectedTypeInInspector()
        {
            if (string.IsNullOrWhiteSpace(selectedTypeCode))
                return new { ok = true, opened = false, reason = "Select a block or creature first." };
            var rel = main.Inspector.ResolveAssetPathForCode(selectedTypeCode, selectedKind);
            if (string.IsNullOrEmpty(rel))
                return new { ok = true, opened = false, code = selectedTypeCode, reason = $"Selected type '{selectedTypeCode}' is not an editable asset in {main.paths.ModName}." };
            main.Inspector.LoadAssetIntoInspector(rel, focusTab: true);
            main.SetStatus($"Inspecting {rel}", "Good");
            return new { ok = true, opened = true, code = selectedTypeCode, path = rel, asset = main.Inspector.InspectorPanelState() };
        }

        internal async Task RefreshEntitiesFreshAsync()
        {
            if (inspection is { IsCompleted: false } pending)
            {
                try { await pending; } catch { }
            }
            await PollEntities(true);
        }

        async Task<object> RemoveSelectedEntityAsync()
        {
            if (main.Game.session == null || main.Game.session.HasExited)
                throw new InvalidOperationException("Start the game with Play first.");
            if (selectedKind != "entity" || !selectedEntityId.HasValue || selectedEntityIsPlayer)
                throw new InvalidOperationException("Select a non-player entity in the Outliner or viewport before removing it.");
            long id = selectedEntityId.Value;

            using var remBody = new StringContent(JsonSerializer.Serialize(new { id }), System.Text.Encoding.UTF8, "application/json");
            using var reply = await GameClient.http.PostAsync($"http://127.0.0.1:{main.paths.ApiPort}/entity/remove", remBody);
            var raw = await reply.Content.ReadAsStringAsync();
            var node = JsonNode.Parse(raw)?.AsObject() ?? throw new InvalidOperationException("Invalid engine remove response.");
            if (!reply.IsSuccessStatusCode)
                throw new InvalidOperationException(node["error"]?.GetValue<string>() ?? "Remove failed.");

            selectedKind = "none";
            selectedEntityId = null;
            selectedTypeCode = null;
            selectedTypeInfo = null;
            selectedEntitySnapshot = null;
            selectedEntityIsPlayer = false;
            await RefreshEntitiesFreshAsync();
            ShowDetails();
            main.SetStatus($"Removed entity #{id}", "Good");
            return new { ok = true, removed = id, code = node["code"]?.GetValue<string>() };
        }

        public async Task<object> Inspect(long? id)
        {
            ActivateOutlinerTab();
            await PollEntities(true);
            if (id.HasValue)
            {
                var row = allRows.SingleOrDefault(k => k.Id == id.Value)
                    ?? throw new ArgumentException("Entity is not in the current Outliner.");
                selectedKind = "entity";
                selectedEntityId = row.Id;
                selectedTypeCode = row.Code;
                selectedBlock = null;
                selectedEntitySnapshot = null;
                selectedEntityIsPlayer = false;
                suppressingOutlinerSync = true;
                try
                {
                    if (main.EntityList.ItemsSource is Row[] filtered && !filtered.Contains(row) && main.OutlinerFilterBox != null)
                    {
                        main.OutlinerFilterBox.Text = "";
                        ApplyOutlinerFilter();
                    }
                    main.EntityList.SelectedItem = row;
                    main.EntityList.ScrollIntoView(row);
                }
                finally { suppressingOutlinerSync = false; }
                await RefreshTypeInfoAsync(row.Code);
                ShowDetails();
            }
            return InspectorState();
        }
    }
}
