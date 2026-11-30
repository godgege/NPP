namespace NPP.Nodes;

/// <summary>Application resources and writable data supplied by the host application.</summary>
public sealed record NodeClientPaths(string ApplicationDirectory, string DataDirectory);
