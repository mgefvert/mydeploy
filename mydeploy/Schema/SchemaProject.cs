using System.Text;
using DotNetCommons.Security;

namespace mydeploy.Schema;

internal sealed class SchemaProject(string directoryPath, bool groupObjects)
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    public string DirectoryPath { get; } = Path.GetFullPath(directoryPath);

    public async Task<(int Written, IReadOnlyList<string> OtherFiles)> WriteAsync(
        IReadOnlyList<SchemaDefinition> definitions, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var output = new SortedDictionary<string, SchemaDefinition>(PathComparer);
        foreach (var definition in definitions)
        {
            var path = GetRelativePath(definition);
            if (!output.TryAdd(path, definition))
                throw new InvalidOperationException($"MySQL objects '{output[path].Name}' and '{definition.Name}' map to the same file '{path}'.");
        }

        var existing = GetExistingEntries(output.Keys).ToLookup(path => path, PathComparer);
        foreach (var path in output.Keys)
        {
            var matches = existing[path].ToArray();
            if (matches.Length > 1 || (matches.Length == 1 && matches[0] != path))
                throw new IOException($"An existing path differs only by case from '{path}'. Rename it before exporting.");
            if (matches.Length == 1 &&
                (File.GetAttributes(Path.Combine(DirectoryPath, path)) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException($"Expected a regular SQL file at '{path}'.");
        }

        var otherFiles = existing.SelectMany(group => group)
            .Where(path => PathComparer.Equals(Path.GetExtension(path), ".sql") && !output.ContainsKey(path))
            .Where(path => !Directory.Exists(Path.Combine(DirectoryPath, path)))
            .Where(path => !Deploy.DeployScript.IsReserved(DirectoryPath, Path.Combine(DirectoryPath, path)))
            .Order(PathComparer)
            .ToArray();

        var pending = new List<(string Temp, string Destination)>();
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            foreach (var (path, definition) in output)
            {
                ct.ThrowIfCancellationRequested();
                var destination = Path.Combine(DirectoryPath, path);
                var content = Encoding.UTF8.GetBytes(definition.Sql);
                if (existing.Contains(path))
                {
                    var previous = await File.ReadAllBytesAsync(destination, ct);
                    if (previous.AsSpan().SequenceEqual(content))
                        continue;
                }

                var directory = Path.GetDirectoryName(destination)!;
                Directory.CreateDirectory(directory);
                var temp = Path.Combine(directory, $".mydeploy-{Guid.NewGuid():N}.tmp");
                await using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 4096, FileOptions.Asynchronous);
                pending.Add((temp, destination));
                await stream.WriteAsync(content, ct);
            }

            ct.ThrowIfCancellationRequested();
            foreach (var (temp, destination) in pending)
                File.Move(temp, destination, overwrite: true);

            return (pending.Count, otherFiles);
        }
        finally
        {
            foreach (var (temp, _) in pending)
                File.Delete(temp);
        }
    }

    private IEnumerable<string> GetExistingEntries(IEnumerable<string> outputPaths)
    {
        if (!Directory.Exists(DirectoryPath))
            yield break;

        var paths = Directory.EnumerateFileSystemEntries(DirectoryPath)
            .Select(path => Path.GetFileName(path))
            .ToLookup(name => name, PathComparer);
        foreach (var name in paths.SelectMany(group => group))
            yield return name;

        var outputFolders = outputPaths.Select(Path.GetDirectoryName).ToHashSet(PathComparer);
        foreach (var type in Enum.GetValues<SchemaObjectType>())
        {
            var folder = TypeName(type) + "s";
            foreach (var actualName in paths[folder])
            {
                var path = Path.Combine(DirectoryPath, actualName);
                var attributes = File.GetAttributes(path);
                var isDirectory = (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
                if (outputFolders.Contains(folder) && (actualName != folder || !isDirectory))
                    throw new IOException($"Expected a regular directory named '{folder}' in '{DirectoryPath}'.");

                if (isDirectory)
                {
                    foreach (var item in Directory.EnumerateFileSystemEntries(path))
                        yield return Path.Combine(actualName, Path.GetFileName(item));
                }
            }
        }
    }

    private string GetRelativePath(SchemaDefinition definition)
    {
        var type = TypeName(definition.Type);
        var name = Sanitizer.EscapeFileName(definition.Name);

        return groupObjects ? Path.Combine(type + "s", name + ".sql") : $"{type}.{name}.sql";
    }

    private static string TypeName(SchemaObjectType type) => type.ToString().ToLowerInvariant();
}
