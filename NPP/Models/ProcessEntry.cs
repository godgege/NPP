using CommunityToolkit.Mvvm.ComponentModel;

namespace NPP.Models;

public partial class ProcessEntry : ObservableObject
{
    public required string FullPath { get; init; }

    public string FileName => Path.GetFileName(FullPath);
    public string DirectoryPath => Path.GetDirectoryName(FullPath) ?? string.Empty;

    [ObservableProperty]
    public partial bool IsSelected { get; set; } = true;
}
