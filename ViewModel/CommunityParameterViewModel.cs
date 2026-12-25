using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace WinExSpectrumTest.ViewModel;

public sealed class CommunityParameterViewModel : ObservableObject
{
    private readonly Action<CommunityParameterViewModel, float> _commit;
    private double _value;

    internal CommunityParameterViewModel(string label, float minimum, float maximum, float step, float value,
        Action<CommunityParameterViewModel, float> commit)
    {
        Label = label;
        Minimum = minimum;
        Maximum = maximum;
        Step = step;
        _value = value;
        _commit = commit;
    }

    public string Label { get; }
    public double Minimum { get; }
    public double Maximum { get; }
    public double Step { get; }
    public double Value
    {
        get => _value;
        set
        {
            if (!double.IsFinite(value)) return;
            float next = (float)Math.Clamp(value, Minimum, Maximum);
            if (next != _value) _commit(this, next);
        }
    }

    internal void Sync(float value) => SetProperty(ref _value, (double)value, nameof(Value));
}
