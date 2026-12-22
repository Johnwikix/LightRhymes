namespace WinExSpectrumTest.ViewModel;

public partial class SettingViewModel
{
    public bool IsRunningBackend
    {
        get => _settings.IsRunningBackend;
        set => _settings.IsRunningBackend = value;
    }
}
