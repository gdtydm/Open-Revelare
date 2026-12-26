namespace OpenRevelare.Core;

/// <summary>Source names are never valid export targets, even when replacing earlier exports.</summary>
public sealed class ExportInputs
{
    private readonly HashSet<string> _paths = ExportFile.NewReservations();

    public ExportInputs(IEnumerable<string?> paths)
    {
        foreach (string? path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string full = Path.GetFullPath(path);
            if (_paths.Add(full)) _paths.Add(Resolve(full));
        }
    }

    public void RequireSeparate(string destination)
    {
        string full = Path.GetFullPath(destination);
        if (_paths.Contains(full) || _paths.Contains(Resolve(full)))
            throw new IOException(CoreText.T("导出不能覆盖原片、工程或参考文件，请选择其他名称或目录。") + " " + full);
    }

    // Resolve parent links as well as the final file. A new output directory may not exist yet.
    private static string Resolve(string path, int links = 0)
    {
        if (links > 40) throw new IOException("Too many symbolic links: " + path);
        string root = Path.GetPathRoot(path)!;
        string current = root;
        foreach (string part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo entry = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (entry.LinkTarget is not null && entry.ResolveLinkTarget(false) is { } target)
                current = Resolve(target.FullName, links + 1);
        }
        return current;
    }
}
