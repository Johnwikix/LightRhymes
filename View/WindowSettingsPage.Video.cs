using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Vanara.PInvoke;
using Windows.Storage;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.ViewModel;

namespace WinExSpectrumTest.View;

public sealed partial class WindowSettingsPage
{
    private void OnSceneNumberLostFocus(object sender, RoutedEventArgs args)
    {
        if (sender is TextBox { DataContext: WallpaperPropertyEditor row } input && row.Definition.Type == "slider")
            input.Text = row.NumberText;
    }

    private async void ResetWallpaperProperties(object sender, RoutedEventArgs args) => await RunActionAsync(sender, async () =>
    {
        if (ViewModel is not { CanResetWallpaperProperties: true } vm) return;
        var selection = vm.PropertySelection;
        bool clearStorage = vm.ResetsScriptStorage;
        string title = clearStorage ? "VideoResetStorageTitle" : "VideoResetPropertiesTitle";
        if (await AskAsync(title, vm.VideoSourceLabel, true) &&
            ViewModel == vm && _owner.CanEditWindow(Target))
            await vm.ResetWallpaperPropertiesAsync(selection, clearStorage);
    });

    private async void ChooseVideo(object sender, RoutedEventArgs args) => await RunActionAsync(sender, async () =>
    {
        if (await PickFileAsync(WallpaperLibrary.PickerExtensions) is not { } path || ViewModel == null) return;
        string? source = WallpaperLibrary.IsSourcePath(path) ? path : null;
        if (source != null && WallpaperLibrary.IsProjectPath(path))
        {
            var project = await Task.Run(() => WallpaperLibrary.ReadProject(Path.GetDirectoryName(path)!));
            source = project?.MediaPath;
        }
        if (ViewModel == null || !_owner.CanEditWindow(Target)) return;
        if (source == null) await AskAsync("VideoEffectName", _resources.GetString("VideoInvalidProject"));
        else ViewModel.SelectVideo(source);
    });

    private void OnWallpaperClicked(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is WallpaperItem { Project.MediaPath: { } path } && _owner.CanEditWindow(Target))
            ViewModel?.SelectVideo(path);
    }

    private void OnWallpaperContainerChanged(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is WallpaperItem item)
            args.ItemContainer.IsEnabled = item.Available;
    }

    // The items panel receives the bubbling wheel before either ScrollViewer can consume it.
    // At a boundary, walk to the page viewer. The header and input controls lie outside this route.
    private unsafe void OnGalleryWheel(object sender, PointerRoutedEventArgs args)
    {
        if (args.Handled || args.KeyModifiers != Windows.System.VirtualKeyModifiers.None ||
            args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) return;
        var properties = args.GetCurrentPoint((UIElement)sender).Properties;
        int delta = properties.MouseWheelDelta;
        if (properties.IsHorizontalMouseWheel || delta == 0) return;

        uint lines = 0;
        if (!User32.SystemParametersInfo(User32.SPI.SPI_GETWHEELSCROLLLINES, 0, (nint)(&lines), 0) || lines == 0) return;
        for (var node = (DependencyObject)sender; node != null && node != this; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer viewer || viewer.ScrollableHeight <= 0) continue;
            // The Windows "one screen at a time" setting returns UINT_MAX.
            double step = Math.Min(viewer.ViewportHeight, lines * 16d);
            double target = Math.Clamp(viewer.VerticalOffset - delta / 120d * step, 0, viewer.ScrollableHeight);
            if (target == viewer.VerticalOffset) continue;
            args.Handled = viewer.ChangeView(null, target, null, disableAnimation: true);
            return;
        }
    }

    // GridView recycles containers. Never assign the previous item's bitmap after a filter or scroll.
    private static readonly SemaphoreSlim ThumbnailReaders = new(4);

    private void OnThumbnailLoaded(object sender, RoutedEventArgs args) => _ = LoadThumbnailAsync((Image)sender);

    private void OnThumbnailChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender.IsLoaded) _ = LoadThumbnailAsync((Image)sender);
    }

    private void OnThumbnailUnloaded(object sender, RoutedEventArgs args)
    {
        ((Image)sender).Source = null;
    }

    private static async Task LoadThumbnailAsync(Image image)
    {
        image.Source = null;
        if (image.DataContext is not WallpaperItem { Project.PreviewPath: { } path } item) return;
        await ThumbnailReaders.WaitAsync();
        try
        {
            if (!image.IsLoaded || image.DataContext != item) return;
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            if (!image.IsLoaded || image.DataContext != item) return;
            var bitmap = new BitmapImage { DecodePixelWidth = 256, AutoPlay = false };
            await bitmap.SetSourceAsync(stream);
            if (image.IsLoaded && image.DataContext == item) image.Source = bitmap;
        }
        catch (Exception error) { AppLog.Caught(error, "Loading wallpaper thumbnail"); }
        finally { ThumbnailReaders.Release(); }
    }
}
