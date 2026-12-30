using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace VsLive.Editor
{
    // Which part of the window handles each event MainWindow.xaml names.
    public partial class MainWindow
    {
        void Plugins_Click(object sender, RoutedEventArgs e) => Agents.Plugins_Click(sender, e);
        void AgentsToggle_Click(object sender, RoutedEventArgs e) => Agents.AgentsToggle_Click(sender, e);
        void McpStatus_Click(object sender, RoutedEventArgs e) => Agents.McpStatus_Click(sender, e);
        void AgentsCopyUrl_Click(object sender, RoutedEventArgs e) => Agents.AgentsCopyUrl_Click(sender, e);

        void ContentSourceMod_Click(object sender, RoutedEventArgs e) => Browser.ContentSourceMod_Click(sender, e);
        void ContentSourceVanilla_Click(object sender, RoutedEventArgs e) => Browser.ContentSourceVanilla_Click(sender, e);
        void ContentKindCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => Browser.ContentKindCombo_SelectionChanged(sender, e);
        void ContentSearchBox_TextChanged(object sender, TextChangedEventArgs e) => Browser.ContentSearchBox_TextChanged(sender, e);
        void ContentList_SelectionChanged(object sender, SelectionChangedEventArgs e) => Browser.ContentList_SelectionChanged(sender, e);
        void ContentList_DoubleClick(object sender, MouseButtonEventArgs e) => Browser.ContentList_DoubleClick(sender, e);
        void ContentInspect_Click(object sender, RoutedEventArgs e) => Browser.ContentInspect_Click(sender, e);
        void ContentCopyVanilla_Click(object sender, RoutedEventArgs e) => Browser.ContentCopyVanilla_Click(sender, e);
        void ContentRename_Click(object sender, RoutedEventArgs e) => Renames.Open(Browser.SelectedModAsset);
        void RenameInspector_Click(object sender, RoutedEventArgs e) => Renames.Open(null);
        void ContentDuplicate_Click(object sender, RoutedEventArgs e) => Browser.ContentDuplicate_Click(sender, e);
        void ContentDelete_Click(object sender, RoutedEventArgs e) => Browser.ContentDelete_Click(sender, e);

        void AttachDebugger_Click(object sender, RoutedEventArgs e) => Code.AttachDebugger_Click(sender, e);
        void Preferences_Click(object sender, RoutedEventArgs e) => Code.Preferences_Click(sender, e);
        void OpenCode_Click(object sender, RoutedEventArgs e) => Code.OpenCode_Click(sender, e);

        void QuickCreate_Click(object sender, RoutedEventArgs e) => Creating.QuickCreate_Click(sender, e);
        void ImportMedia_Click(object sender, RoutedEventArgs e) => Creating.ImportMedia_Click(sender, e);

        void ApplyOnSave_Click(object sender, RoutedEventArgs e) => Edits.ApplyOnSave_Click(sender, e);
        void CompileOne_Click(object sender, RoutedEventArgs e) => Edits.CompileOne_Click(sender, e);
        void Compile_Click(object sender, RoutedEventArgs e) => Edits.Compile_Click(sender, e);

        void FileTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e) => Files.FileTree_SelectedItemChanged(sender, e);
        void NewMod_Click(object sender, RoutedEventArgs e) => Files.NewMod_Click(sender, e);
        void OpenMod_Click(object sender, RoutedEventArgs e) => Files.OpenMod_Click(sender, e);
        void RefreshFiles_Click(object sender, RoutedEventArgs e) => Files.RefreshFiles_Click(sender, e);
        void FileTree_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => Files.FileTree_DoubleClick(sender, e);

        void Play_Click(object sender, RoutedEventArgs e) => Game.Play_Click(sender, e);
        void ConfirmSources_Click(object sender, RoutedEventArgs e) => Game.ConfirmSources_Click(sender, e);
        void PopOut_Click(object sender, RoutedEventArgs e) => Game.PopOut_Click(sender, e);
        void Eject_Click(object sender, RoutedEventArgs e) => Game.Eject_Click(sender, e);
        void PossessHere_Click(object sender, RoutedEventArgs e) => Game.PossessHere_Click(sender, e);
        void Gizmos_Click(object sender, RoutedEventArgs e) => Game.Gizmos_Click(sender, e);
        void MoveHandles_Click(object sender, RoutedEventArgs e) => Game.ChooseHandles("move");
        void TurnHandles_Click(object sender, RoutedEventArgs e) => Game.ChooseHandles("turn");
        void BoxHandles_Click(object sender, RoutedEventArgs e) => Game.ChooseHandles("box");
        void Stop_Click(object sender, RoutedEventArgs e) => Game.Stop_Click(sender, e);

        void PreviewInspector_Click(object sender, RoutedEventArgs e) => Inspector.PreviewInspector_Click(sender, e);
        void SaveInspector_Click(object sender, RoutedEventArgs e) => Inspector.SaveInspector_Click(sender, e);
        void UndoInspector_Click(object sender, RoutedEventArgs e) => Inspector.UndoInspector_Click(sender, e);
        void RedoInspector_Click(object sender, RoutedEventArgs e) => Inspector.RedoInspector_Click(sender, e);
        void RawJsonToggle_Click(object sender, RoutedEventArgs e) => Inspector.RawJsonToggle_Click(sender, e);
        void InspectorOpenCode_Click(object sender, RoutedEventArgs e) => Inspector.InspectorOpenCode_Click(sender, e);

        void OutlinerFilter_TextChanged(object sender, TextChangedEventArgs e) => Outline.OutlinerFilter_TextChanged(sender, e);
        void EntityList_SelectionChanged(object sender, SelectionChangedEventArgs e) => Outline.EntityList_SelectionChanged(sender, e);
        void Place_Click(object sender, RoutedEventArgs args) => Outline.Place_Click(sender, args);
        void PickAim_Click(object sender, RoutedEventArgs e) => Outline.PickAim_Click(sender, e);
        void FocusSelected_Click(object sender, RoutedEventArgs e) => Outline.FocusSelected_Click(sender, e);
        void TeleportSelected_Click(object sender, RoutedEventArgs e) => Outline.TeleportSelected_Click(sender, e);
        void EditSelectedType_Click(object sender, RoutedEventArgs e) => Outline.EditSelectedType_Click(sender, e);
        void RemoveEntity_Click(object sender, RoutedEventArgs e) => Outline.RemoveEntity_Click(sender, e);
        void RespawnEntity_Click(object sender, RoutedEventArgs e) => Outline.RespawnEntity_Click(sender, e);

        void MeasureCost_Click(object sender, RoutedEventArgs e) => Cost.Measure_Click();
        void CostList_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => Cost.Open(e.OriginalSource);
        void CostParts_Click(object sender, RoutedEventArgs e) => Cost.Open(sender);
        void CostList_KeyDown(object sender, System.Windows.Input.KeyEventArgs e) => Cost.Key(e);
        void RefreshProblems_Click(object sender, RoutedEventArgs e) => Problems.RefreshProblems_Click(sender, e);
        void ProblemsList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => Problems.ProblemsList_DoubleClick(sender, e);

        void ShipBump_Click(object sender, RoutedEventArgs e) => Release.ShipBump_Click(sender, e);
        void ShipOpenManifest_Click(object sender, RoutedEventArgs e) => Release.ShipOpenManifest_Click(sender, e);
        void ShipPreflight_Click(object sender, RoutedEventArgs e) => Release.ShipPreflight_Click(sender, e);
        void ShipPackage_Click(object sender, RoutedEventArgs e) => Release.ShipPackage_Click(sender, e);
        void ShipVerifyStock_Click(object sender, RoutedEventArgs e) => Release.ShipVerifyStock_Click(sender, e);
        void ShipCompat_Click(object sender, RoutedEventArgs e) => Release.ShipCompat_Click(sender, e);
        void ShipRefreshPackages_Click(object sender, RoutedEventArgs e) => Release.ShipRefreshPackages_Click(sender, e);
        void ShipPackagesList_SelectionChanged(object sender, SelectionChangedEventArgs e) => Release.ShipPackagesList_SelectionChanged(sender, e);
        void ShipBundle_Click(object sender, RoutedEventArgs e) => Release.ShipBundle_Click(sender, e);
        void ShipGithubDryRun_Click(object sender, RoutedEventArgs e) => Release.ShipGithubDryRun_Click(sender, e);
        void ShipModdbPrep_Click(object sender, RoutedEventArgs e) => Release.ShipModdbPrep_Click(sender, e);
        void Package_Click(object sender, RoutedEventArgs e) => Release.Package_Click(sender, e);

        void OpenTranslations_Click(object sender, RoutedEventArgs e) => Translations.OpenTranslations_Click(sender, e);

        void WorldTimePreset_Click(object sender, RoutedEventArgs e) => World.WorldTimePreset_Click(sender, e);
        void WorldTimePause_Click(object sender, RoutedEventArgs e) => World.WorldTimePause_Click(sender, e);
        void WorldSeason_Click(object sender, RoutedEventArgs e) => World.WorldSeason_Click(sender, e);
        void WorldWeatherApply_Click(object sender, RoutedEventArgs e) => World.WorldWeatherApply_Click(sender, e);
        void WorldStopRain_Click(object sender, RoutedEventArgs e) => World.WorldStopRain_Click(sender, e);
        void WorldEnvRefresh_Click(object sender, RoutedEventArgs e) => World.WorldEnvRefresh_Click(sender, e);
        void WorldGenRefresh_Click(object sender, RoutedEventArgs e) => World.WorldGenRefresh_Click(sender, e);
        void WorldRegen_Click(object sender, RoutedEventArgs e) => World.WorldRegen_Click(sender, e);
        void WorldScan_Click(object sender, RoutedEventArgs e) => World.WorldScan_Click(sender, e);
        void WorldSettingsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => World.WorldSettingsCombo_SelectionChanged(sender, e);
        void WorldSettingApply_Click(object sender, RoutedEventArgs e) => World.WorldSettingApply_Click(sender, e);
    }
}
