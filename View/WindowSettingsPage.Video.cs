using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.ViewModel;

namespace WinExSpectrumTest.View;

public sealed partial class WindowSettingsPage
{
    private async void ChooseVideo(object sender, RoutedEventArgs args) => await RunActionAsync(sender, async () =>
    {
        if (await PickFileAsync("*") is not { } path || ViewModel == null) return;
        if (Path.GetFileName(path).Equals("project.json", StringComparison.OrdinalIgnoreCase))
        {
            var project = await Task.Run(() => WallpaperLibrary.ReadProject(Path.GetDirectoryName(path)!));
            if (project?.MediaPath == null)
            {
                await AskAsync("VideoEffectName", _resources.GetString("VideoInvalidProject"));
                return;
            }
            if (project.Kind != WallpaperKind.Video &&
                !await AskAsync("VideoEffectName", _resources.GetString("VideoConfirmPreview"), true)) return;
            path = project.MediaPath;
        }
        if (_owner.CanEditWindow(Target)) ViewModel?.SelectVideo(path);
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
