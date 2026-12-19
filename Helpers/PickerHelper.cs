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

    public static async Task<string?> PickSaveZipFileAsync(string suggestedFileName)
    {
        var window = App.MainWindowInstance;
        if (window is null) return null;

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.Desktop,
            SuggestedFileName = suggestedFileName,
        };
        picker.FileTypeChoices.Add("汉化压缩包 (ZIP)", [".zip"]);

        var hwnd = WindowNative.GetWindowHandle(window);
        InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    public static async Task<string?> PickImageFileAsync()
    {
        var window = App.MainWindowInstance;
        if (window is null) return null;

        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            ViewMode = PickerViewMode.Thumbnail,
        };
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".gif");

        var hwnd = WindowNative.GetWindowHandle(window);
        InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }
}
