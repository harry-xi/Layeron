using Aprillz.MewUI;
using Layeron.Localization;

namespace Layeron.App.Host;

/// <summary>
/// Applies Layeron's active language catalog to <see cref="MewUIStrings"/>, the framework-owned
/// strings MewUI renders itself (message boxes, busy indicator, standard commands, the built-in
/// file dialog, and the color picker). The English baseline is restored first so partial
/// translations fall back to MewUI's defaults instead of stale text from a previous language.
/// </summary>
public static class MewUIStringLocalizer
{
    public static void Apply(LocalizationService localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);

        MewUIStrings.ResetToDefaults();

        // Common access-key labels
        MewUIStrings.CommonOK.Value = localizer.T("mewui.common.ok", "_OK");
        MewUIStrings.CommonCancel.Value = localizer.T("mewui.common.cancel", "_Cancel");
        MewUIStrings.CommonYes.Value = localizer.T("mewui.common.yes", "_Yes");
        MewUIStrings.CommonNo.Value = localizer.T("mewui.common.no", "_No");
        MewUIStrings.CommonRetry.Value = localizer.T("mewui.common.retry", "_Retry");
        MewUIStrings.CommonIgnore.Value = localizer.T("mewui.common.ignore", "_Ignore");
        MewUIStrings.CommonAbort.Value = localizer.T("mewui.common.abort", "_Abort");

        // Prompt titles and detail toggle
        MewUIStrings.PromptInformation.Value = localizer.T("mewui.prompt.information", "Information");
        MewUIStrings.PromptWarning.Value = localizer.T("mewui.prompt.warning", "Warning");
        MewUIStrings.PromptError.Value = localizer.T("mewui.prompt.error", "Error");
        MewUIStrings.PromptQuestion.Value = localizer.T("mewui.prompt.question", "Confirm");
        MewUIStrings.PromptSuccess.Value = localizer.T("mewui.prompt.success", "Success");
        MewUIStrings.PromptShield.Value = localizer.T("mewui.prompt.shield", "Security");
        MewUIStrings.PromptCrash.Value = localizer.T("mewui.prompt.crash", "Crash");
        MewUIStrings.PromptShowDetail.Value = localizer.T("mewui.prompt.showDetail", "Show _Details");

        // Busy indicator
        MewUIStrings.BusyIndicatorAbortConfirmation.Value = localizer.T(
            "mewui.busy.abortConfirmation",
            "Are you sure you want to abort this operation?");
        MewUIStrings.BusyIndicatorAborting.Value = localizer.T("mewui.busy.aborting", "Aborting...");

        // Standard editing command presentation (TextBox context-menu aliases share these values)
        MewUIStrings.CommandUndo.Value = localizer.T("mewui.command.undo", "_Undo");
        MewUIStrings.CommandRedo.Value = localizer.T("mewui.command.redo", "_Redo");
        MewUIStrings.CommandCut.Value = localizer.T("mewui.command.cut", "Cu_t");
        MewUIStrings.CommandCopy.Value = localizer.T("mewui.command.copy", "_Copy");
        MewUIStrings.CommandPaste.Value = localizer.T("mewui.command.paste", "_Paste");
        MewUIStrings.CommandDelete.Value = localizer.T("mewui.command.delete", "_Delete");
        MewUIStrings.CommandSelectAll.Value = localizer.T("mewui.command.selectAll", "Select _All");

        // Managed file dialog chrome
        MewUIStrings.FileDialogTitleOpenSingle.Value = localizer.T("mewui.fileDialog.titleOpenSingle", "Open File");
        MewUIStrings.FileDialogTitleOpenMultiple.Value = localizer.T("mewui.fileDialog.titleOpenMultiple", "Open Files");
        MewUIStrings.FileDialogTitleSave.Value = localizer.T("mewui.fileDialog.titleSave", "Save File");
        MewUIStrings.FileDialogTitleSelectFolder.Value = localizer.T("mewui.fileDialog.titleSelectFolder", "Select Folder");
        MewUIStrings.FileDialogTitleFallback.Value = localizer.T("mewui.fileDialog.titleFallback", "File Dialog");
        MewUIStrings.FileDialogAcceptOpen.Value = localizer.T("mewui.fileDialog.acceptOpen", "_Open");
        MewUIStrings.FileDialogAcceptSave.Value = localizer.T("mewui.fileDialog.acceptSave", "_Save");
        MewUIStrings.FileDialogAcceptSelect.Value = localizer.T("mewui.fileDialog.acceptSelect", "_Select");
        MewUIStrings.FileDialogFileNameLabel.Value = localizer.T("mewui.fileDialog.fileNameLabel", "File name:");
        MewUIStrings.FileDialogFileTypeLabel.Value = localizer.T("mewui.fileDialog.fileTypeLabel", "File type:");
        MewUIStrings.FileDialogNavBack.Value = localizer.T("mewui.fileDialog.navBack", "Back");
        MewUIStrings.FileDialogNavForward.Value = localizer.T("mewui.fileDialog.navForward", "Forward");
        MewUIStrings.FileDialogNavUp.Value = localizer.T("mewui.fileDialog.navUp", "Up");
        MewUIStrings.FileDialogViewGrid.Value = localizer.T("mewui.fileDialog.viewGrid", "Grid");
        MewUIStrings.FileDialogViewList.Value = localizer.T("mewui.fileDialog.viewList", "List");
        MewUIStrings.FileDialogAllFiles.Value = localizer.T("mewui.fileDialog.allFiles", "All files");
        MewUIStrings.FileDialogColumnName.Value = localizer.T("mewui.fileDialog.columnName", "Name");
        MewUIStrings.FileDialogColumnSize.Value = localizer.T("mewui.fileDialog.columnSize", "Size");
        MewUIStrings.FileDialogColumnModified.Value = localizer.T("mewui.fileDialog.columnModified", "Modified");

        // File dialog sidebar headings
        MewUIStrings.SidebarQuickAccess.Value = localizer.T("mewui.sidebar.quickAccess", "Quick access");
        MewUIStrings.SidebarThisPC.Value = localizer.T("mewui.sidebar.thisPC", "This PC");
        MewUIStrings.SidebarFavorites.Value = localizer.T("mewui.sidebar.favorites", "Favorites");
        MewUIStrings.SidebarLocations.Value = localizer.T("mewui.sidebar.locations", "Locations");
        MewUIStrings.SidebarPlaces.Value = localizer.T("mewui.sidebar.places", "Places");
        MewUIStrings.SidebarDevices.Value = localizer.T("mewui.sidebar.devices", "Devices");

        // Known-folder shortcuts
        MewUIStrings.FolderHome.Value = localizer.T("mewui.folder.home", "Home");
        MewUIStrings.FolderDesktop.Value = localizer.T("mewui.folder.desktop", "Desktop");
        MewUIStrings.FolderDownloads.Value = localizer.T("mewui.folder.downloads", "Downloads");
        MewUIStrings.FolderDocuments.Value = localizer.T("mewui.folder.documents", "Documents");
        MewUIStrings.FolderPictures.Value = localizer.T("mewui.folder.pictures", "Pictures");
        MewUIStrings.FolderMusic.Value = localizer.T("mewui.folder.music", "Music");
        MewUIStrings.FolderVideos.Value = localizer.T("mewui.folder.videos", "Videos");
        MewUIStrings.FolderApplications.Value = localizer.T("mewui.folder.applications", "Applications");

        // Color picker
        MewUIStrings.ColorPickerHex.Value = localizer.T("mewui.colorPicker.hex", "Hex");
    }
}
