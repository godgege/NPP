using CommunityToolkit.Mvvm.ComponentModel;
using NPP.Routing;

namespace NPP.Models;

public partial class ProcessGroup : ObservableObject
{
    public string GroupName { get; init; } = "";

    public string SourceKey { get; init; } = "";

    // With an explicit scope, Processes is the file preview only.
    public ApplicationRoutingRule? RoutingRule { get; set; }

    public IEnumerable<string> ExactPaths => RoutingRule?.Executables ??
        Processes.Where(process => process.IsSelected).Select(process => process.FullPath);

    public BulkObservableCollection<ProcessEntry> Processes { get; } = new();

    [ObservableProperty]
    public partial bool IsEditable { get; set; } = true;
}
