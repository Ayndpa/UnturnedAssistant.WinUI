using Windows.Storage.Pickers;
using WinRT.Interop;

namespace UnturnedAssistant.WinUI.Helpers;

public static class PickerHelper
{
    public static async Task<string?> PickFolderAsync()
    {
        var window = App.MainWindowInstance;
        if (window is null) return null;

        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.ComputerFolder,
        };
        picker.FileTypeFilter.Add("*");

        var hwnd = WindowNative.GetWindowHandle(window);
        InitializeWithWindow.Initialize(picker, hwnd);

        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }
}
