namespace AiHub.Modules.Projects.Detection;

/// <summary>The repository as the station reports it: its tree plus the text of the few files detectors asked for.</summary>
internal sealed class RepoSnapshot
{
    private readonly HashSet<string> files = new(StringComparer.Ordinal);
    private readonly HashSet<string> directories = new(StringComparer.Ordinal) { string.Empty };
    private readonly Dictionary<string, string> contents;

    public RepoSnapshot(IEnumerable<(string Path, bool IsDirectory)> entries, IReadOnlyDictionary<string, string>? contents = null)
    {
        foreach (var (path, isDirectory) in entries)
        {
            var normalized = Normalize(path);
            if (normalized.Length == 0)
            {
                continue;
            }

            (isDirectory ? directories : files).Add(normalized);
            // A file implies its parent directories even when the tree omitted them.
            for (var parent = ParentOf(normalized); parent.Length > 0; parent = ParentOf(parent))
            {
                directories.Add(parent);
            }
        }

        this.contents = contents?.ToDictionary(x => Normalize(x.Key), x => x.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public IReadOnlyCollection<string> Files => files;

    public IReadOnlyCollection<string> Directories => directories;

    public RepoSnapshot WithContents(IReadOnlyDictionary<string, string> read) =>
        new(files.Select(x => (x, false)).Concat(directories.Select(x => (x, true))), read);

    public bool FileExists(string path) => files.Contains(Normalize(path));

    public bool HasFile(string directory, string name) => files.Contains(Join(directory, name));

    public string? Read(string path) => contents.GetValueOrDefault(Normalize(path));

    public string? Read(string directory, string name) => Read(Join(directory, name));

    /// <summary>Names (not paths) of the files directly inside <paramref name="directory"/>.</summary>
    public IEnumerable<string> FileNames(string directory) =>
        files.Where(x => ParentOf(x) == directory).Select(x => x[(directory.Length == 0 ? 0 : directory.Length + 1)..]);

    public IEnumerable<string> FileNamesMatching(string directory, Func<string, bool> predicate) =>
        FileNames(directory).Where(predicate);

    public static string Join(string directory, string name) => directory.Length == 0 ? name : directory + "/" + name;

    public static string ParentOf(string path)
    {
        var index = path.LastIndexOf('/');
        return index < 0 ? string.Empty : path[..index];
    }

    public static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    public static string Normalize(string path)
    {
        var value = path.Replace('\\', '/').Trim('/');
        while (value.StartsWith("./", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        return value == "." ? string.Empty : value;
    }
}
