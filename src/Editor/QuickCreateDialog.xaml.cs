using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace VsLive.Editor
{
    internal sealed record Model3dImportRequest(
        string SourcePath,
        string Kind,
        string Name,
        string Format,
        double Size,
        int Resolution,
        bool OwnWalk,
        string Turn,
        bool CreateAsset,
        bool Overwrite);

    public partial class QuickCreateDialog : Window
    {
        bool isNewMod;
        bool isImportMedia;
        string modDir;
        string gameDir, dataPath;
        AssetUndoHistory history;
        bool modIdEdited;
        bool modNameEdited;

        internal ModProjectInfo CreatedMod { get; private set; }
        internal bool OpenCreatedMod => OpenCreatedModBox.IsChecked == true;
        internal (string RelPath, string FullPath, string FullCode, System.Collections.Generic.List<string> Findings) CreatedAsset { get; private set; }
        internal (string RelPath, string FullPath, string AssetRef, AssetMediaInfo Media, System.Collections.Generic.List<string> Findings) ImportedMedia { get; private set; }
        internal Model3dImportRequest RequestedModel { get; private set; }

        QuickCreateDialog()
        {
            InitializeComponent();
            if (Environment.GetEnvironmentVariable("VSLIVE_HEADLESS") == "1")
                Native.ConfigureHeadlessWindow(this);
        }

        internal static QuickCreateDialog ForNewMod(string defaultParentDir)
        {
            var dlg = new QuickCreateDialog
            {
                isNewMod = true,
                Title = "New Mod"
            };
            dlg.HeaderText.Text = "Create a new Vintage Story mod";
            dlg.ModPanel.Visibility = Visibility.Visible;
            dlg.ParentDirBox.Text = defaultParentDir;
            dlg.ModFolderBox.Text = "MyMod";
            dlg.ModIdBox.TextChanged += (_, _) => { if (dlg.ModIdBox.IsKeyboardFocusWithin) dlg.modIdEdited = true; };
            dlg.ModNameBox.TextChanged += (_, _) => { if (dlg.ModNameBox.IsKeyboardFocusWithin) dlg.modNameEdited = true; };
            return dlg;
        }

        internal static QuickCreateDialog ForQuickAsset(string modDir, string initialKind = "block", string gameDir = null, string dataPath = null)
        {
            var dlg = new QuickCreateDialog
            {
                isNewMod = false,
                modDir = modDir,
                gameDir = gameDir,
                dataPath = dataPath,
                Title = "Quick Create Asset"
            };
            dlg.HeaderText.Text = "Add an asset visually";
            dlg.AssetPanel.Visibility = Visibility.Visible;
            foreach (ComboBoxItem item in dlg.AssetKindBox.Items)
            {
                if (string.Equals(item.Tag as string, initialKind, StringComparison.OrdinalIgnoreCase))
                {
                    dlg.AssetKindBox.SelectedItem = item;
                    break;
                }
            }
            dlg.UpdateAssetOptionPanels();
            return dlg;
        }

        internal static QuickCreateDialog ForImportMedia(string modDir, AssetUndoHistory history)
        {
            var dlg = new QuickCreateDialog
            {
                isImportMedia = true,
                modDir = modDir,
                history = history,
                Title = "Import Media"
            };
            dlg.HeaderText.Text = "Import texture, icon, shape, sound, or shader";
            dlg.MediaPanel.Visibility = Visibility.Visible;
            dlg.ConfirmButton.Content = "Import";
            return dlg;
        }

        void ModFolder_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!modIdEdited)
                ModIdBox.Text = new string((ModFolderBox.Text ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
            if (!modNameEdited)
                ModNameBox.Text = ModFolderBox.Text;
        }

        // A mod without code is on both sides, whatever its side says.
        void ModType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ModSideBox == null) return;
            ModSideBox.IsEnabled = (ModTypeBox.SelectedItem as ComboBoxItem)?.Tag as string == "code";
            if (!ModSideBox.IsEnabled) ModSideBox.SelectedIndex = 0;
        }

        void BrowseParent_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose parent folder for new mod", InitialDirectory = ParentDirBox.Text };
            if (dlg.ShowDialog(this) == true) ParentDirBox.Text = dlg.FolderName;
        }

        void AssetKind_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAssetOptionPanels();

        void RecipeFamily_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (RecipeOutputBox == null) return;
            var family = (RecipeFamilyBox?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "grid";
            var cur = (RecipeOutputBox.Text ?? "").Trim();
            if (string.Equals(family, "alloy", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(cur) || string.Equals(cur, "game:stick", StringComparison.OrdinalIgnoreCase))
                    RecipeOutputBox.Text = "game:ingot-electrum";
            }
            else if (string.Equals(cur, "game:ingot-electrum", StringComparison.OrdinalIgnoreCase))
            {
                RecipeOutputBox.Text = "game:stick";
            }
        }

        void WorldgenSubtype_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (WorldgenBlockBox == null) return;
            var sub = (WorldgenSubtypeBox?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "blockpatch";
            var cur = (WorldgenBlockBox.Text ?? "").Trim();
            if (string.Equals(sub, "deposit", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(sub, "structure", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(cur) || string.Equals(cur, "game:flower-horsetail-free", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cur, "game:soil-medium-normal", StringComparison.OrdinalIgnoreCase))
                    WorldgenBlockBox.Text = "game:cobblestone-granite";
            }
            else if (string.Equals(sub, "terrain", StringComparison.OrdinalIgnoreCase))
            {
                WorldgenBlockBox.Text = "game:soil-medium-normal";
            }
            else if (string.Equals(cur, "game:cobblestone-granite", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(cur, "game:soil-medium-normal", StringComparison.OrdinalIgnoreCase))
            {
                WorldgenBlockBox.Text = "game:flower-horsetail-free";
            }
        }

        void UpdateAssetOptionPanels()
        {
            if (!IsLoaded && BlockOptions == null) return;
            var kind = (AssetKindBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "block";
            if (BlockOptions != null) BlockOptions.Visibility = kind == "block" ? Visibility.Visible : Visibility.Collapsed;
            if (ItemOptions != null) ItemOptions.Visibility = kind == "item" ? Visibility.Visible : Visibility.Collapsed;
            if (RecipeOptions != null) RecipeOptions.Visibility = kind == "recipe" ? Visibility.Visible : Visibility.Collapsed;
            if (CreatureOptions != null) CreatureOptions.Visibility = kind == "creature" ? Visibility.Visible : Visibility.Collapsed;
            if (PatchOptions != null) PatchOptions.Visibility = kind == "patch" ? Visibility.Visible : Visibility.Collapsed;
            if (HandbookOptions != null) HandbookOptions.Visibility = kind == "handbook" ? Visibility.Visible : Visibility.Collapsed;
            if (WorldgenOptions != null) WorldgenOptions.Visibility = kind == "worldgen" ? Visibility.Visible : Visibility.Collapsed;
            if (TraitOptions != null) TraitOptions.Visibility = kind == "trait" ? Visibility.Visible : Visibility.Collapsed;
            if (CharClassOptions != null) CharClassOptions.Visibility = kind == "characterclass" ? Visibility.Visible : Visibility.Collapsed;
            if (ShapeOptions != null) ShapeOptions.Visibility = kind == "shape" ? Visibility.Visible : Visibility.Collapsed;
            if (CodeOptions != null) CodeOptions.Visibility = kind == "code" ? Visibility.Visible : Visibility.Collapsed;
        }

        void MediaKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (MediaTargetBox == null) return;
            var kind = (MediaKindBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "texture";
            bool isModel3d = kind == "model3d";
            if (MediaTargetPanel != null) MediaTargetPanel.Visibility = isModel3d ? Visibility.Collapsed : Visibility.Visible;
            if (Model3dOptions != null) Model3dOptions.Visibility = isModel3d ? Visibility.Visible : Visibility.Collapsed;
            MediaTargetBox.IsEnabled = kind != "icon" && !isModel3d;
            if (kind == "icon") MediaTargetBox.Text = "modicon.png";
            else if (string.Equals(MediaTargetBox.Text, "modicon.png", StringComparison.OrdinalIgnoreCase)) MediaTargetBox.Text = "";
        }

        void BrowseMedia_Click(object sender, RoutedEventArgs e)
        {
            var kind = (MediaKindBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "texture";
            string filter = kind switch
            {
                "texture" or "icon" => "PNG image (*.png)|*.png",
                "sound" => "OGG audio (*.ogg)|*.ogg",
                "shape" => "3D shape (*.json;*.obj;*.gltf;*.glb)|*.json;*.obj;*.gltf;*.glb",
                "shader" => "Shader (*.vsh;*.fsh;*.gsh)|*.vsh;*.fsh;*.gsh",
                "model3d" => "3D model (*.zip;*.obj;*.fbx;*.blend)|*.zip;*.obj;*.fbx;*.blend",
                _ => "All files (*.*)|*.*"
            };
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Select media asset to import", Filter = filter };
            if (dlg.ShowDialog(this) == true)
            {
                MediaSourceBox.Text = dlg.FileName;
                if (kind == "model3d" && Model3dNameBox != null && string.IsNullOrWhiteSpace(Model3dNameBox.Text))
                {
                    var stem = new string(Path.GetFileNameWithoutExtension(dlg.FileName).ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
                    Model3dNameBox.Text = stem;
                }
            }
        }

        void Create_Click(object sender, RoutedEventArgs e)
        {
            ErrorText.Visibility = Visibility.Collapsed;
            try
            {
                if (isImportMedia)
                {
                    var mKind = (MediaKindBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "texture";
                    if (mKind == "model3d")
                    {
                        if (string.IsNullOrWhiteSpace(MediaSourceBox.Text))
                            throw new ArgumentException("Choose a 3D model file (.zip, .obj, .fbx, or .blend).");
                        var targetKind = (Model3dKindBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "block";
                        var outFmt = (Model3dFormatBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
                        var modelName = (Model3dNameBox?.Text ?? "").Trim().ToLowerInvariant();
                        if (string.IsNullOrWhiteSpace(modelName))
                            throw new ArgumentException("Enter a lowercase model & asset code (e.g. lantern).");
                        if (!double.TryParse(Model3dSizeBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double sz) || !double.IsFinite(sz) || sz <= 0.05 || sz > 8.0)
                            throw new ArgumentException("Scale (blocks) must be a number between 0.05 and 8.0.");
                        if (!int.TryParse(Model3dResBox?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int res) || res < 6 || res > 24)
                            throw new ArgumentException("Cuboid resolution must be an integer between 6 and 24.");
                        RequestedModel = new Model3dImportRequest(
                            MediaSourceBox.Text,
                            targetKind,
                            modelName,
                            outFmt,
                            sz,
                            res,
                            Model3dOwnWalkBox?.IsChecked == true,
                            (Model3dTurnBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto",
                            Model3dCreateAssetBox?.IsChecked != false,
                            MediaOverwriteBox.IsChecked == true);
                    }
                    else
                    {
                        ImportedMedia = QuickCreate.ImportMedia(
                            modDir,
                            mKind,
                            MediaSourceBox.Text,
                            mKind == "icon" ? "modicon.png" : MediaTargetBox.Text,
                            MediaOverwriteBox.IsChecked == true,
                            history);
                    }
                }
                else if (isNewMod)
                {
                    var side = (ModSideBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Universal";
                    CreatedMod = QuickCreate.CreateMod(
                        ParentDirBox.Text,
                        ModFolderBox.Text,
                        ModIdBox.Text,
                        ModNameBox.Text,
                        ModVersionBox.Text,
                        (ModTypeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "code",
                        side,
                        ModDescBox.Text);
                }
                else
                {
                    var kind = (AssetKindBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "block";
                    var spec = new JsonObject
                    {
                        ["code"] = AssetCodeBox.Text,
                        ["display_name"] = string.IsNullOrWhiteSpace(AssetDisplayBox.Text) ? null : AssetDisplayBox.Text
                    };
                    if (kind == "block")
                    {
                        spec["resistance"] = double.TryParse(BlockResistanceBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double r) ? r : 2.0;
                        if (!string.IsNullOrWhiteSpace(BlockLightBox.Text)) spec["lightHsv"] = BlockLightBox.Text;
                    }
                    else if (kind == "item")
                    {
                        if (double.TryParse(ItemSatietyBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double sat) && sat > 0) spec["satiety"] = sat;
                        spec["foodcategory"] = (ItemFoodCatBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Fruit";
                    }
                    else if (kind == "recipe")
                    {
                        spec["family"] = (RecipeFamilyBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "grid";
                        spec["outputCode"] = RecipeOutputBox.Text;
                        spec["outputQuantity"] = int.TryParse(RecipeQtyBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int q) ? q : 1;
                        if (!string.IsNullOrWhiteSpace(RecipeIngredientBox.Text))
                            spec["ingredientCode"] = RecipeIngredientBox.Text;
                    }
                    else if (kind == "creature")
                    {
                        if (double.TryParse(CreatureHealthBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double hp)) spec["maxHealth"] = hp;
                        if (double.TryParse(CreatureWeightBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double w)) spec["weight"] = w;
                    }
                    else if (kind == "patch")
                    {
                        spec["file"] = PatchFileBox.Text;
                        spec["op"] = PatchOpBox.Text;
                        spec["path"] = PatchPathBox.Text;
                        spec["value"] = double.TryParse(PatchValueBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double pv)
                            ? JsonValue.Create(pv)
                            : JsonValue.Create(PatchValueBox.Text);
                    }
                    else if (kind == "handbook")
                    {
                        if (!string.IsNullOrWhiteSpace(HandbookTitleBox.Text)) spec["title"] = HandbookTitleBox.Text;
                        if (!string.IsNullOrWhiteSpace(HandbookTextBox.Text)) spec["text"] = HandbookTextBox.Text;
                    }
                    else if (kind == "worldgen")
                    {
                        spec["subtype"] = (WorldgenSubtypeBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "blockpatch";
                        if (!string.IsNullOrWhiteSpace(WorldgenBlockBox.Text)) spec["blockCode"] = WorldgenBlockBox.Text;
                    }
                    else if (kind == "trait")
                    {
                        spec["type"] = (TraitTypeBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "positive";
                        if (!string.IsNullOrWhiteSpace(TraitAttrsBox.Text)) spec["attributes"] = TraitAttrsBox.Text;
                    }
                    else if (kind == "characterclass")
                    {
                        if (!string.IsNullOrWhiteSpace(CharClassTraitsBox.Text)) spec["traits"] = CharClassTraitsBox.Text;
                        if (!string.IsNullOrWhiteSpace(CharClassDescBox.Text)) spec["description"] = CharClassDescBox.Text;
                    }
                    else if (kind == "shape")
                    {
                        spec["subtype"] = (ShapeSubtypeBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "block";
                        if (!string.IsNullOrWhiteSpace(ShapeTextureBox.Text)) spec["texture"] = ShapeTextureBox.Text.Trim();
                    }
                    else if (kind == "code")
                    {
                        spec["template"] = (CodeTemplateBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "modsystem";
                        if (!string.IsNullOrWhiteSpace(CodeClassBox?.Text)) spec["class_name"] = CodeClassBox.Text.Trim();
                        spec["auto_register"] = CodeAutoRegisterBox?.IsChecked == true;
                    }
                    CreatedAsset = QuickCreate.CreateAsset(modDir, kind, spec, gameDir, dataPath);
                }
                DialogResult = true;
            }
            catch (Exception ex)
            {
                ErrorText.Text = ex.Message;
                ErrorText.Visibility = Visibility.Visible;
            }
        }

        void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    }
}
