using CommunityToolkit.Mvvm.ComponentModel;

namespace NPP.Models;

public partial class ProcessEntry : ObservableObject
{
    [ObservableProperty]
    private bool _isEditable = true;

    public required string FullPath { get; init; }

    public string FileName => Path.GetFileName(FullPath);
    public string DirectoryPath => Path.GetDirectoryName(FullPath) ?? string.Empty;

    [ObservableProperty]
    private bool _isSelected = true;
}
