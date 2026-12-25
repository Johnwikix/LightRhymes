using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.Service.RayscapeScenes;
using WinExSpectrumTest.ViewModel;

namespace WinExSpectrumTest.View;

public sealed partial class WindowSettingsPage
{
    private SettingsExpander? _previewExpander;
    private long _expansionToken;
    private int _previewGeneration;

    private void OnRayscapeSceneChanged(object sender, SelectionChangedEventArgs args)
    {
        if (sender is ComboBox { SelectedItem: RayscapeSceneOption option })
            ViewModel?.SelectRayscapeOption(option);
    }

    private void OnRayscapeExpanderLoaded(object sender, RoutedEventArgs args)
    {
        if (ViewModel is not { } vm || _previewExpander != null) return;
        _previewExpander = (SettingsExpander)sender;
        _expansionToken = _previewExpander.RegisterPropertyChangedCallback(
            SettingsExpander.IsExpandedProperty, (_, _) => RefreshRayscapePreview());
        vm.PropertyChanged += OnRayscapePreviewChanged;
        RefreshRayscapePreview();
    }

    private void OnRayscapeExpanderUnloaded(object sender, RoutedEventArgs args) => DetachRayscapePreview();

    private void DetachRayscapePreview()
    {
        if (_previewExpander == null) return;
        _previewExpander.UnregisterPropertyChangedCallback(SettingsExpander.IsExpandedProperty, _expansionToken);
        if (ViewModel is { } vm) vm.PropertyChanged -= OnRayscapePreviewChanged;
        _previewExpander = null;
        RefreshRayscapePreview();
    }

    private void OnRayscapePreviewChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SettingViewModel.RayscapePreview)) RefreshRayscapePreview();
    }

    private async void RefreshRayscapePreview()
    {
        int generation = ++_previewGeneration;
        RayscapePreviewImage.Source = null;
        RayscapePreviewImage.Visibility = Visibility.Collapsed;
        if (_previewExpander?.IsExpanded != true || ViewModel?.RayscapePreview is not { } scene) return;
        try
        {
            byte[] bytes = await Task.Run(() => RayscapePackage.ReadPreview(scene.DirectoryPath));
            if (_previewGeneration != generation) return;
            int width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16));
            int height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20));
            var bitmap = new BitmapImage();
            if (width >= height) bitmap.DecodePixelWidth = Math.Min(640, width);
            else bitmap.DecodePixelHeight = Math.Min(640, height);
            using var memory = new MemoryStream(bytes, writable: false);
            using var stream = memory.AsRandomAccessStream();
            await bitmap.SetSourceAsync(stream);
            if (_previewGeneration != generation) return;
            RayscapePreviewImage.Source = bitmap;
            RayscapePreviewImage.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            AppLog.Caught(ex, "Loading optional community scene preview");
        }
    }
}
