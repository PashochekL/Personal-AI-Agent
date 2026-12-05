namespace AiAgent.Integrations;

public static class OAuthFiles
{
    public static string OutsideWorkspace(string path, string workspace)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar);
        var comparison = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (full.Equals(root, comparison) || full.StartsWith(root + Path.DirectorySeparatorChar, comparison))
            throw new IntegrationException("OAuth-файлы должны находиться вне рабочей папки проекта.");
        if (new FileInfo(full).LinkTarget is not null) throw new IntegrationException("Символические ссылки для OAuth-файлов запрещены.");
        for (var parent = new DirectoryInfo(Path.GetDirectoryName(full)!); parent is not null; parent = parent.Parent)
        {
            if (parent.LinkTarget is not null) throw new IntegrationException("Родительские каталоги OAuth-файлов не должны быть символическими ссылками.");
            if (Directory.Exists(Path.Combine(parent.FullName, ".git")) || File.Exists(Path.Combine(parent.FullName, ".git")))
                throw new IntegrationException("OAuth-файлы нельзя сохранять или читать из Git-репозитория.");
        }
        return full;
    }
    public static void RequirePrivate(string path)
    {
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) != 0)
            throw new IntegrationException("OAuth-файл должен иметь приватные права (chmod 600).");
    }
}
