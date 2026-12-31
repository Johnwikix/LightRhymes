using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.ViewModel;

public sealed class WallpaperPropertyEditor : ObservableObject
{
    internal readonly WallpaperProperty Definition;
    private readonly Action<WallpaperPropertyEditor> _commit;
    private string _value;

    internal WallpaperPropertyEditor(WallpaperProperty definition, string value, Action<WallpaperPropertyEditor> commit)
    {
        Definition = definition;
        _value = value;
        _commit = commit;
    }

    public string Label => Definition.Label;
    internal CancellationTokenSource? Import { get; set; }
    public bool TextureUnavailable { get; internal set; }
    public bool HasTexture => Text.Length != 0 || TextureUnavailable;
    public string[] Options => Definition.Labels;
    public string Range => $"{Definition.Minimum} – {Definition.Maximum}";
    // A new range on a recycled Slider would clamp the last row's Value
    // and write it to the new row before x:Bind supplies the new Value.
    private double Span => Definition.Maximum - Definition.Minimum;
    public double SliderStep => Definition.Step / Span;
    public double Fraction
    {
        get => (Number - Definition.Minimum) / Span;
        set
        {
            if (double.IsFinite(value) && value != Fraction)
            {
                SetNumber(value >= 1 ? Definition.Maximum : Definition.Minimum + value * Span);
                OnPropertyChanged(nameof(NumberText));
            }
        }
    }
    public int TextLimit => WallpaperProperty.TextLimit;
    public string Text
    {
        get => _value;
        set => Update(value, nameof(Text));
    }
    public bool IsOn
    {
        get => _value == "true";
        set => Update(value ? "true" : "false", nameof(IsOn));
    }
    public int SelectedIndex
    {
        get => Array.IndexOf(Definition.Choices, _value);
        set
        {
            if ((uint)value < (uint)Definition.Choices.Length)
                Update(Definition.Choices[value], nameof(SelectedIndex));
        }
    }
    private double Number => double.Parse(_value, CultureInfo.InvariantCulture);

    // Closing a window or recycling a row can precede a control's focus-loss
    // validation. Commit each valid number without rewriting partial edits.
    public string NumberText
    {
        get => Number.ToString("R", CultureInfo.CurrentCulture);
        set
        {
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out double number))
                SetNumber(number);
        }
    }

    private void SetNumber(double value)
    {
        if (!double.IsFinite(value) || value < Definition.Minimum || value > Definition.Maximum || value == Number) return;
        Update(value.ToString("R", CultureInfo.InvariantCulture), nameof(Fraction));
    }
    public Color SelectedColor
    {
        get
        {
            WallpaperPropertyBindings.TryRgb(_value, out var rgb);
            static byte Channel(float c) => (byte)MathF.Round(255 * c);
            return Color.FromArgb(255, Channel(rgb.X), Channel(rgb.Y), Channel(rgb.Z));
        }
        set
        {
            if (value == SelectedColor) return;
            Update(FormattableString.Invariant($"{value.R / 255d:R} {value.G / 255d:R} {value.B / 255d:R}"), nameof(SelectedColor));
            OnPropertyChanged(nameof(ColorLabel));
        }
    }
    public string ColorLabel => $"#{SelectedColor.R:X2}{SelectedColor.G:X2}{SelectedColor.B:X2}";

    private void Update(string value, string property)
    {
        if (value == _value && !TextureUnavailable || !Definition.TryValue(value, out _)) return;
        _value = value;
        if (TextureUnavailable)
        {
            TextureUnavailable = false;
            OnPropertyChanged(nameof(TextureUnavailable));
        }
        OnPropertyChanged(property);
        if (Definition.Type == "scenetexture") OnPropertyChanged(nameof(HasTexture));
        _commit(this);
    }
}

public sealed partial class WallpaperPropertySelector : DataTemplateSelector
{
    public DataTemplate? Slider { get; set; }
    public DataTemplate? Toggle { get; set; }
    public DataTemplate? Choice { get; set; }
    public DataTemplate? Color { get; set; }
    public DataTemplate? Text { get; set; }
    public DataTemplate? Texture { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => SelectTemplateCore(item, null!);

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) =>
        (item as WallpaperPropertyEditor)?.Definition.Type switch
        {
            "bool" => Toggle,
            "slider" => Slider,
            "color" => Color,
            "combo" => Choice,
            "textinput" => Text,
            "scenetexture" => Texture,
            _ => null
        };
}

public partial class SettingViewModel
{
    private bool _editingWallpaper;
    private CancellationTokenSource? _propertyRead;
    private string? _editorPath;
    private WallpaperPropertyEditor[] _editors = [];
    private WallpaperPropertyEditor[] _visibleProperties = [];

    public WallpaperPropertyEditor[] VisibleProperties => _visibleProperties;
    internal WallpaperPropertyEditor[] PropertySelection => _editors;
    internal bool ResetsScriptStorage => _settings.VideoResult is { HasScriptStorage: true } result &&
        result.Path == _editorPath && _editorPath == _settings.VideoPath;
    public bool HasWallpaperProperties => ResetsScriptStorage || _visibleProperties.Length != 0 ||
        (_editors.Length != 0 && _settings.CurrentVideoProperties != null);
    public bool CanResetWallpaperProperties => ResetsScriptStorage ||
        HasWallpaperProperties && _settings.CurrentVideoProperties != null;

    internal void SetWallpaperEditorActive(bool active)
    {
        if (!active && !_editingWallpaper) return;
        _editingWallpaper = active;
        _ = ReadWallpaperPropertiesAsync();
    }

    private async Task ReadWallpaperPropertiesAsync()
    {
        _propertyRead?.Cancel();
        _propertyRead = null;
        _editorPath = null;
        ShowProperties([]);
        string path = _settings.VideoPath;
        if (!_editingWallpaper || _disposed || !WallpaperLibrary.IsProjectPath(path)) return;
        using var read = new CancellationTokenSource();
        _propertyRead = read;
        try
        {
            var saved = _settings.CurrentVideoProperties;
            var location = new WallpaperScriptStorage.Location(UserDataPaths.SettingsDirectory, path, _settings.WindowId);
            var missing = new HashSet<string>(StringComparer.Ordinal);
            var rows = await Task.Run(() =>
            {
                var result = WallpaperProperty.ReadProject(path, read.Token);
                foreach (var row in result)
                {
                    read.Token.ThrowIfCancellationRequested();
                    if (row.Type == "scenetexture" && saved != null && saved.TryGetValue(row.Name, out var value) &&
                        value.Length != 0 && !new WallpaperSceneTexture(location, row.Name).Available(value))
                        missing.Add(row.Name);
                }
                return result;
            }, read.Token);
            if (_disposed || read.IsCancellationRequested || path != _settings.VideoPath) return;
            _editorPath = path;
            ShowProperties(rows, missing);
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error) { AppLog.Caught(error, "Reading scene properties"); }
        finally
        {
            if (_propertyRead == read) _propertyRead = null;
        }
    }

    private void ShowProperties(WallpaperProperty[] rows, HashSet<string>? missing = null)
    {
        CancelTextureImports();
        _editors = new WallpaperPropertyEditor[rows.Length];
        for (int i = 0; i < rows.Length; i++)
            _editors[i] = new(rows[i], rows[i].Read(_settings.CurrentVideoProperties), CommitProperty)
            {
                TextureUnavailable = missing?.Contains(rows[i].Name) == true
            };
        UpdateVisibleProperties();
    }

    private void UpdateVisibleProperties()
    {
        Dictionary<string, WallpaperPropertyCondition.Operand> values = new(StringComparer.Ordinal);
        foreach (var row in _editors)
            values.Add(row.Definition.Name, WallpaperPropertyCondition.Operand.From(row.Definition.Type, row.Text));
        // Most projects declare a desktop scheme color. Only show it when
        // this scene actually consumes the color as a property.
        bool scheme = _settings.VideoResult is { UsesSchemeColor: true } result && result.Path == _editorPath;
        var visible = Array.FindAll(_editors, item => (scheme || item.Definition.Name != "schemecolor") &&
            WallpaperPropertyCondition.Visible(item.Definition.Condition, values));
        if (!_visibleProperties.AsSpan().SequenceEqual(visible))
        {
            _visibleProperties = visible;
            OnPropertyChanged(nameof(VisibleProperties));
        }
        OnPropertyChanged(nameof(HasWallpaperProperties));
        OnPropertyChanged(nameof(CanResetWallpaperProperties));
    }

    private bool CanEditProperties => !_disposed && _editingWallpaper && !App.IsExiting &&
        _editorPath == _settings.VideoPath && _owner.WindowsManager.IsOpen(_owner);

    private void CancelTextureImports()
    {
        foreach (var editor in _editors) editor.Import?.Cancel();
    }

    internal async Task SetSceneTextureAsync(WallpaperPropertyEditor editor, string? pickedPath)
    {
        if (!CanEditProperties || editor.Definition.Type != "scenetexture" ||
            Array.IndexOf(_visibleProperties, editor) < 0) return;
        editor.Import?.Cancel();
        using var request = new CancellationTokenSource();
        editor.Import = request;
        string previous = editor.Text;
        var file = new WallpaperSceneTexture(new(UserDataPaths.SettingsDirectory, _editorPath!, _settings.WindowId),
            editor.Definition.Name);
        string next = "";
        try
        {
            if (pickedPath != null)
                next = await Task.Run(() => file.ImportAsync(pickedPath, request.Token), request.Token);
            if (request.IsCancellationRequested || !CanEditProperties || editor.Text != previous ||
                Array.IndexOf(_visibleProperties, editor) < 0) return;
            editor.Text = next;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (editor.Import == request) editor.Import = null;
            // Recycled rows, resets and closing the editor can all win the
            // race with a completed file move. Only keep a committed copy.
            string obsolete = editor.Text == next ? previous : next;
            if (obsolete.Length != 0) await Task.Run(() => file.Delete(obsolete));
        }
    }

    private void CommitProperty(WallpaperPropertyEditor item)
    {
        if (!CanEditProperties || Array.IndexOf(_editors, item) < 0) return;
        var current = _settings.CurrentVideoProperties;
        Dictionary<string, string> overrides = current == null ? new(StringComparer.Ordinal) : new(current, StringComparer.Ordinal);
        string key = item.Definition.Name;
        if (item.Text == item.Definition.Default) overrides.Remove(key);
        else overrides[key] = item.Text;
        // Preserve unknown fields across project updates, except when the
        // limit is reached. In that case favor currently editable fields.
        if (overrides.Count > 256)
        {
            overrides.Clear();
            foreach (var row in _editors)
                if (row.Text != row.Definition.Default) overrides.Add(row.Definition.Name, row.Text);
        }
        _settings.SetVideoProperties(_editorPath!, overrides);
        if (Array.Exists(_editors, row => row.Definition.Condition.Contains(key, StringComparison.Ordinal)))
            UpdateVisibleProperties();
        else OnPropertyChanged(nameof(CanResetWallpaperProperties));
    }

    internal async Task ResetWallpaperPropertiesAsync(WallpaperPropertyEditor[] expected, bool clearStorage)
    {
        if (!CanEditProperties || !CanResetWallpaperProperties || !ReferenceEquals(expected, _editors) ||
            clearStorage != ResetsScriptStorage) return;
        if (clearStorage)
        {
            var store = new WallpaperScriptStorage.Location(UserDataPaths.SettingsDirectory, _editorPath!, _settings.WindowId);
            await Task.Run(store.Reset);
            if (!CanEditProperties || !ReferenceEquals(expected, _editors) || store.Project != _editorPath) return;
        }
        var location = new WallpaperScriptStorage.Location(UserDataPaths.SettingsDirectory, _editorPath!, _settings.WindowId);
        var previous = _settings.CurrentVideoProperties;
        _settings.SetVideoProperties(_editorPath!, []);
        if (clearStorage) _settings.SelectVideo(_editorPath!);
        ShowProperties(Array.ConvertAll(_editors, item => item.Definition));
        if (previous != null)
            await Task.Run(() =>
            {
                foreach (var pair in previous)
                    if (WallpaperSceneTexture.IsSelection(pair.Value))
                        new WallpaperSceneTexture(location, pair.Key).Delete(pair.Value);
            });
    }
}
