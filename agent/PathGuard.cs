namespace UseCaseAgent;

public sealed class ToolException(string message) : Exception(message);

/// <summary>Keeps every file operation inside the workspace and away from secrets.</summary>
public sealed class PathGuard
{
    public static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".vs", "node_modules", "bin", "obj", "dist", "out", "packages", "__pycache__", ".venv", "venv", "target" };

    private static readonly string[] SecretExtensions = [".pem", ".key", ".pfx", ".p12", ".snk", ".jks"];
    private static readonly string[] SecretNames =
        ["id_rsa", "id_ed25519", "secrets.json", ".npmrc", ".netrc", ".pypirc", ".git-credentials"];

    public string Root { get; }

    public PathGuard(string root) => Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    public string Resolve(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) relative = ".";
        relative = relative.Replace('\\', '/');
        if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.Contains('\0'))
            throw new ToolException("Use a path relative to the workspace folder.");

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Root, relative)));
        if (full != Root && !full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ToolException("That path is outside the workspace folder.");

        var current = Root;
        foreach (var part in Relative(full).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part.EndsWith('.') || part.EndsWith(' '))
                throw new ToolException("File and folder names can't end in a dot or a space.");
            if (part.Equals(".git", StringComparison.OrdinalIgnoreCase))
                throw new ToolException("The .git folder is off limits.");
            current = Path.Combine(current, part);
            // A link could lead out of the workspace, so links are never followed.
            if (new FileInfo(current).LinkTarget is not null)
                throw new ToolException("That path goes through a link, which isn't allowed.");
        }
        if (IsSecret(full)) throw new ToolException("That file may hold secrets, so the agent can't open it.");
        return full;
    }

    public string Relative(string full) => Path.GetRelativePath(Root, full).Replace('\\', '/');

    public static bool IsSecret(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        if (name is ".env.example" or ".env.sample" or ".env.template") return false;
        return name == ".env" || name.StartsWith(".env.") || SecretNames.Contains(name)
            || SecretExtensions.Contains(Path.GetExtension(name));
    }

    /// <summary>Files that can run code on their own; "approve all" never covers these.</summary>
    public static bool AlwaysAsk(string relative) =>
        relative.StartsWith(".vscode/", StringComparison.OrdinalIgnoreCase)
        || relative.StartsWith(".github/", StringComparison.OrdinalIgnoreCase)
        || relative.StartsWith(".husky/", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<string> Files(string start)
    {
        if (File.Exists(start)) { yield return start; yield break; }
        var stack = new Stack<string>([start]);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(dir);
                dirs = Directory.GetDirectories(dir);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { continue; }
            Array.Sort(files, StringComparer.Ordinal);
            foreach (var f in files)
                if (!IsSecret(f) && new FileInfo(f).LinkTarget is null) yield return f;
            foreach (var d in dirs.OrderDescending(StringComparer.Ordinal))
                if (!SkippedFolders.Contains(Path.GetFileName(d)) && new DirectoryInfo(d).LinkTarget is null) stack.Push(d);
        }
    }
}
