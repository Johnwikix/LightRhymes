using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service.FoliaPlugins;

namespace WinExSpectrumTest.ViewModel;

/// <summary>Typed view model for a single community Folia mode parameter control.</summary>
public abstract class FoliaPluginParameterViewModel : ObservableObject
{
    private readonly Action<FoliaPluginDefinition, FoliaPluginParameterDefinition, FoliaPluginSavedValue> _commit;
    internal FoliaPluginDefinition Plugin { get; }
    internal FoliaPluginParameterDefinition Definition { get; }
    protected bool SuppressCommit;

    public string Key => Definition.Key;
    public string Label { get; }
    public string Description { get; }
    public bool HasDescription => Description.Length > 0;
    public FoliaPluginParameterType Type => Definition.Type;

    private protected FoliaPluginParameterViewModel(
        FoliaPluginDefinition plugin,
        FoliaPluginParameterDefinition definition,
        Action<FoliaPluginDefinition, FoliaPluginParameterDefinition, FoliaPluginSavedValue> commit)
    {
        Plugin = plugin;
        Definition = definition;
        _commit = commit;
        Label = FoliaPluginLocalization.Resolve(definition.Labels) ?? definition.Key;
        Description = FoliaPluginLocalization.Resolve(definition.Descriptions) ?? "";
    }

    protected void Commit(FoliaPluginSavedValue value)
    {
        if (!SuppressCommit) _commit(Plugin, Definition, value);
    }

    internal abstract void SyncFromValue(FoliaPluginSavedValue value);

    internal static FoliaPluginParameterViewModel Create(
        FoliaPluginDefinition plugin,
        FoliaPluginParameterDefinition def,
        FoliaPluginSavedValue current,
        Action<FoliaPluginDefinition, FoliaPluginParameterDefinition, FoliaPluginSavedValue> commit) =>
        def.Type switch
        {
            FoliaPluginParameterType.Slider => new FoliaPluginSliderParameterViewModel(plugin, def, current, commit),
            FoliaPluginParameterType.Toggle => new FoliaPluginToggleParameterViewModel(plugin, def, current, commit),
            FoliaPluginParameterType.Choice => new FoliaPluginChoiceParameterViewModel(plugin, def, current, commit),
            FoliaPluginParameterType.Color => new FoliaPluginColorParameterViewModel(plugin, def, current, commit),
            _ => new FoliaPluginToggleParameterViewModel(plugin, def, current, commit)
        };
}

public sealed class FoliaPluginSliderParameterViewModel : FoliaPluginParameterViewModel
{
    private double _value;
    public double Minimum => Definition.Min;
    public double Maximum => Definition.Max;
    public double Step => Definition.Step;

    public double Value
    {
        get => _value;
        set
        {
            if (!double.IsFinite(value)) return;
            double clamped = Math.Clamp(value, Minimum, Maximum);
            if (Step > 0) clamped = Math.Clamp(Minimum + Math.Round((clamped - Minimum) / Step) * Step, Minimum, Maximum);
            if (SetProperty(ref _value, clamped))
                Commit(FoliaPluginSavedValue.FromNumber(clamped));
        }
    }

    internal FoliaPluginSliderParameterViewModel(
        FoliaPluginDefinition plugin,
        FoliaPluginParameterDefinition def,
        FoliaPluginSavedValue initial,
        Action<FoliaPluginDefinition, FoliaPluginParameterDefinition, FoliaPluginSavedValue> commit)
        : base(plugin, def, commit)
    {
        SuppressCommit = true;
        _value = initial.Kind == FoliaPluginSavedValueKind.Number && double.IsFinite(initial.NumberValue)
            ? Math.Clamp(initial.NumberValue, def.Min, def.Max) : def.DefaultValue.NumberValue;
        SuppressCommit = false;
    }

    internal override void SyncFromValue(FoliaPluginSavedValue value)
    {
        SuppressCommit = true;
        if (value.Kind == FoliaPluginSavedValueKind.Number && double.IsFinite(value.NumberValue))
            SetProperty(ref _value, Math.Clamp(value.NumberValue, Minimum, Maximum), nameof(Value));
        SuppressCommit = false;
    }
}

public sealed class FoliaPluginToggleParameterViewModel : FoliaPluginParameterViewModel
{
    private bool _isOn;
    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (SetProperty(ref _isOn, value))
                Commit(FoliaPluginSavedValue.FromBool(value));
        }
    }

    internal FoliaPluginToggleParameterViewModel(
        FoliaPluginDefinition plugin,
        FoliaPluginParameterDefinition def,
        FoliaPluginSavedValue initial,
        Action<FoliaPluginDefinition, FoliaPluginParameterDefinition, FoliaPluginSavedValue> commit)
        : base(plugin, def, commit)
    {
        SuppressCommit = true;
        _isOn = initial.Kind == FoliaPluginSavedValueKind.Boolean ? initial.BoolValue : def.DefaultValue.BoolValue;
        SuppressCommit = false;
    }

    internal override void SyncFromValue(FoliaPluginSavedValue value)
    {
        SuppressCommit = true;
        if (value.Kind == FoliaPluginSavedValueKind.Boolean)
            SetProperty(ref _isOn, value.BoolValue, nameof(IsOn));
        SuppressCommit = false;
    }
}

public sealed class FoliaPluginChoiceParameterViewModel : FoliaPluginParameterViewModel
{
    public ObservableCollection<string> OptionLabels { get; } = [];
    private int _selectedIndex;

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if ((uint)value >= (uint)Definition.Options.Count) return;
            if (SetProperty(ref _selectedIndex, value))
                Commit(FoliaPluginSavedValue.FromString(Definition.Options[value].Value));
        }
    }

    internal FoliaPluginChoiceParameterViewModel(
        FoliaPluginDefinition plugin,
        FoliaPluginParameterDefinition def,
        FoliaPluginSavedValue initial,
        Action<FoliaPluginDefinition, FoliaPluginParameterDefinition, FoliaPluginSavedValue> commit)
        : base(plugin, def, commit)
    {
        for (int i = 0; i < def.Options.Count; i++)
            OptionLabels.Add(FoliaPluginLocalization.Resolve(def.Options[i].Labels) ?? def.Options[i].Value);
        SuppressCommit = true;
        _selectedIndex = FindIndex(initial.StringValue ?? def.DefaultValue.StringValue);
        SuppressCommit = false;
    }

    private int FindIndex(string? optionValue)
    {
        for (int i = 0; i < Definition.Options.Count; i++)
            if (string.Equals(Definition.Options[i].Value, optionValue, StringComparison.Ordinal))
                return i;
        return 0;
    }

    internal override void SyncFromValue(FoliaPluginSavedValue value)
    {
        SuppressCommit = true;
        SetProperty(ref _selectedIndex, FindIndex(value.StringValue), nameof(SelectedIndex));
        SuppressCommit = false;
    }
}

public sealed class FoliaPluginColorParameterViewModel : FoliaPluginParameterViewModel
{
    private string _hexText = "#FFFFFFFF";
    private Color _color = Color.FromArgb(255, 255, 255, 255);

    public string HexText
    {
        get => _hexText;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            string trimmed = value.Trim().ToUpperInvariant();
            if (!FoliaPluginParameterSnapshot.TryParseHexColorSrgb(trimmed, out byte r, out byte g, out byte b, out byte a))
                return;
            bool changed = SetProperty(ref _hexText, trimmed);
            SetProperty(ref _color, Color.FromArgb(a, r, g, b), nameof(SelectedColor));
            if (changed) Commit(FoliaPluginSavedValue.FromString(trimmed));
        }
    }

    public Color SelectedColor
    {
        get => _color;
        set
        {
            if (!SetProperty(ref _color, value)) return;
            string hex = FoliaPluginParameterSnapshot.FormatHexColor(value.R, value.G, value.B, value.A);
            SetProperty(ref _hexText, hex, nameof(HexText));
            Commit(FoliaPluginSavedValue.FromString(hex));
        }
    }

    internal FoliaPluginColorParameterViewModel(
        FoliaPluginDefinition plugin,
        FoliaPluginParameterDefinition def,
        FoliaPluginSavedValue initial,
        Action<FoliaPluginDefinition, FoliaPluginParameterDefinition, FoliaPluginSavedValue> commit)
        : base(plugin, def, commit)
    {
        SuppressCommit = true;
        string text = initial.Kind == FoliaPluginSavedValueKind.String ? initial.StringValue ?? def.DefaultValue.StringValue! : def.DefaultValue.StringValue!;
        if (FoliaPluginParameterSnapshot.TryParseHexColorSrgb(text, out byte r, out byte g, out byte b, out byte a))
        {
            _hexText = text.ToUpperInvariant();
            _color = Color.FromArgb(a, r, g, b);
        }
        SuppressCommit = false;
    }

    internal override void SyncFromValue(FoliaPluginSavedValue value)
    {
        if (value.Kind != FoliaPluginSavedValueKind.String || value.StringValue is null) return;
        if (!FoliaPluginParameterSnapshot.TryParseHexColorSrgb(value.StringValue, out byte r, out byte g, out byte b, out byte a))
            return;
        SuppressCommit = true;
        SetProperty(ref _hexText, value.StringValue.ToUpperInvariant(), nameof(HexText));
        SetProperty(ref _color, Color.FromArgb(a, r, g, b), nameof(SelectedColor));
        SuppressCommit = false;
    }
}

public sealed partial class FoliaPluginParameterTemplateSelector : DataTemplateSelector
{
    public DataTemplate? SliderTemplate { get; set; }
    public DataTemplate? ToggleTemplate { get; set; }
    public DataTemplate? ChoiceTemplate { get; set; }
    public DataTemplate? ColorTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) =>
        item switch
        {
            FoliaPluginSliderParameterViewModel => SliderTemplate,
            FoliaPluginToggleParameterViewModel => ToggleTemplate,
            FoliaPluginChoiceParameterViewModel => ChoiceTemplate,
            FoliaPluginColorParameterViewModel => ColorTemplate,
            _ => base.SelectTemplateCore(item, container)
        };
}
