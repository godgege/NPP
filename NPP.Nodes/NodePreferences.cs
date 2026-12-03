using System.Text.Json.Serialization;

namespace NPP.Nodes;

public sealed class NodePreferences
{
    // The former autoStart flag was enabled by default; require a fresh opt-in.
    [JsonPropertyName("startWithNpp")]
    public bool AutoStart { get; set; }
}
