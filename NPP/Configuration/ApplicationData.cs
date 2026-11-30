namespace NPP.Configuration;

public static class ApplicationData
{
    public static string Resolve(string applicationDirectory, string localApplicationData)
    {
        var parent = Directory.GetParent(applicationDirectory)?.FullName;
        return Path.GetFullPath(parent is not null && File.Exists(Path.Combine(parent, ".portable"))
            ? parent : Path.Combine(localApplicationData, "NPP"));
    }

    public static string Prepare(string applicationDirectory, string localApplicationData)
    {
        var parent = Directory.GetParent(applicationDirectory)?.FullName;
        var portable = parent is not null && File.Exists(Path.Combine(parent, ".portable"));
        var target = Resolve(applicationDirectory, localApplicationData);
        Directory.CreateDirectory(target);
        var marker = Path.Combine(target, ".data-imported-v1");
        if (File.Exists(marker)) return target;

        // Only these old locations are read for the first-run import.
        var previous = Path.Combine(localApplicationData, "NetchX", "NPP");
        if (!portable)
            foreach (var directory in new[] { "data", "logging", "clients" }) CopyMissing(previous, target, directory);
        foreach (var directory in new[] { "data", "logging" }) CopyMissing(applicationDirectory, target, directory);
        File.WriteAllText(marker, "1");
        return target;
    }

    private static void CopyMissing(string sourceRoot, string targetRoot, string directory)
    {
        var source = Path.GetFullPath(Path.Combine(sourceRoot, directory));
        var target = Path.GetFullPath(Path.Combine(targetRoot, directory));
        if (!Directory.Exists(source) || source.Equals(target, StringComparison.OrdinalIgnoreCase)) return;
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("设置导入目录不能是重解析点。");
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in Directory.EnumerateFiles(source, "*", options))
        {
            if (directory == "data" && Path.GetFileName(file) is not ("settings.json" or "settings.json.bak")) continue;
            var destination = Path.GetFullPath(Path.Combine(target, Path.GetRelativePath(source, file)));
            if (!destination.StartsWith(target.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("设置导入路径超出目标目录。");
            if (File.Exists(destination)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }
}
