using CommunityToolkit.Mvvm.Input;

namespace WinExSpectrumTest.ViewModel;

public sealed record CommunityPackageInfo(string Name, string Details)
{
    internal static string FormatDetails(string? author, string version, string id) =>
        string.IsNullOrWhiteSpace(author) ? $"v{version} · {id}" : $"{author} · v{version} · {id}";
}

public sealed record CommunityPackageIssue(string Title, string Details, IAsyncRelayCommand? Retry = null)
{
    public bool CanRetry => Retry != null;
}
