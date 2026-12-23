using Microsoft.UI.Xaml.Controls;

namespace WinExSpectrumTest.View;

public sealed partial class WelcomeDialog : ContentDialog
{
    public WelcomeDialog(bool machiAvailable = true)
    {
        InitializeComponent();
        Rayscape.IsEnabled = machiAvailable;
    }

    internal bool UseOnlineLyrics => Online.IsChecked == true;
    internal string Effect => Sonic.IsChecked == true ? "sonic-topography" :
        Folia.IsChecked == true ? "folia" : Rayscape.IsChecked == true ? "rayscape" : "aurora-ring";
}
