namespace NPP.Configuration;

public static class ApplicationData
{
    public static string Resolve(string applicationDirectory, string localApplicationData, string? packageLocalState = null)
    {
        if (packageLocalState is not null)
            return Path.GetFullPath(packageLocalState);
        var parent = Directory.GetParent(applicationDirectory)?.FullName;
        return Path.GetFullPath(parent is not null && File.Exists(Path.Combine(parent, ".portable"))
            ? parent : Path.Combine(localApplicationData, "NPP"));
    }

    public static string Prepare(string applicationDirectory, string localApplicationData, string? packageLocalState = null)
    {
        var parent = Directory.GetParent(applicationDirectory)?.FullName;
        var portable = parent is not null && File.Exists(Path.Combine(parent, ".portable"));
        var target = Resolve(applicationDirectory, localApplicationData, packageLocalState);
        Directory.CreateDirectory(target);
        var marker = Path.Combine(target, ".data-imported-v1");
        if (File.Exists(marker)) return target;

        if (packageLocalState is not null)
        {
            // The old MSI may still own its settings and runtime. Import user configuration only.
            var legacy = Path.Combine(localApplicationData, "NPP");
            if (!Directory.Exists(legacy))
                legacy = Path.Combine(localApplicationData, "NetchX", "NPP");
            CopyMissing(legacy, target, "data");
            CopyMissing(legacy, target, Path.Combine("clients", "v2rayN", "guiConfigs"));
            CopyMissing(legacy, target, Path.Combine("clients", "v2rayN", "guiBackups"));
            File.WriteAllText(marker, "1");
            return target;
        }

        // Only these old locations are read for the first-run import.
        var previous = Path.Combine(localApplicationData, "NetchX", "NPP");
        if (!portable)
        {
            CopyMissing(previous, target, "data");
            CopyMissing(previous, target, "clients");
        }
        CopyMissing(applicationDirectory, target, "data");
        File.WriteAllText(marker, "1");
        return target;
    }

    private static void CopyMissing(string sourceRoot, string targetRoot, string directory)
    {
        var source = Path.GetFullPath(Path.Combine(sourceRoot, directory));
        var target = Path.GetFullPath(Path.Combine(targetRoot, directory));
        if (!Directory.Exists(source) || source.Equals(target, StringComparison.OrdinalIgnoreCase)) return;
        VerifyImportDirectory(sourceRoot, source);
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in Directory.EnumerateFiles(source, "*", options))
        {
            var relative = Path.GetRelativePath(source, file);
            if (directory == "data" && relative is not ("settings.json" or "settings.json.bak")) continue;
            var destination = Path.GetFullPath(Path.Combine(target, relative));
            if (!destination.StartsWith(target.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("设置导入路径超出目标目录。");
            if (File.Exists(destination)) continue;
            var destinationDirectory = Path.GetDirectoryName(destination)!;
            VerifyImportDirectory(targetRoot, destinationDirectory);
            Directory.CreateDirectory(destinationDirectory);
            var temporary = destination + ".import-" + Guid.NewGuid().ToString("N");
            try
            {
                File.Copy(file, temporary);
                File.Move(temporary, destination);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    private static void VerifyImportDirectory(string root, string directory)
    {
        var importRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
        {
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("设置导入目录不能是重解析点。");
            if (current.FullName.Equals(importRoot, StringComparison.OrdinalIgnoreCase))
                return;
        }
        throw new IOException("设置导入目录超出数据目录。");
    }
}
