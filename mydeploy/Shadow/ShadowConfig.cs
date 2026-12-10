using System.Text.Json;
using System.Text.Json.Serialization;

namespace mydeploy.Shadow;

internal class ShadowException(string message, Exception? inner = null) : Exception(message, inner);

/// The production database that shadow commands copy from. It is only ever passed to read-only client invocations.
internal sealed record RemoteSource(string LoginPath, string Database);

/// The local development database that shadow commands drop, reload and deploy to.
internal sealed record LocalTarget(string LoginPath, string Database, string? Collation, bool AllowNonLoopback);

internal sealed record ShadowTable(string Name, string? Where, bool Data);

/// mydeploy.json: the only source of connections for shadow commands.
internal sealed class ShadowConfig
{
    public const string FileName = "mydeploy.json";
    public const string ShadowScriptName = "shadow.sql";

    public required string ConfigPath { get; init; }
    public required string Project { get; init; }
    public required RemoteSource Remote { get; init; }
    public required LocalTarget Local { get; init; }
    public required string DumpFile { get; init; }
    public required IReadOnlyList<ShadowTable> Tables { get; init; }
    public required IReadOnlyList<string> DumpArguments { get; init; }

    public string ShadowScript => Path.Combine(Path.GetDirectoryName(ConfigPath)!, ShadowScriptName);
    public string DumpInfoFile => DumpFile + ".json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static ShadowConfig Load(string? path)
    {
        var configPath = Path.GetFullPath(path ?? FileName);
        if (!File.Exists(configPath))
            throw new ShadowException($"Could not find {Path.GetFileName(configPath)} at '{configPath}'. Use --config to point at it.");
        return Parse(File.ReadAllText(configPath), configPath);
    }

    public static ShadowConfig Parse(string json, string configPath)
    {
        ConfigFile file;
        try
        {
            using (var document = JsonDocument.Parse(json, new JsonDocumentOptions
                   {
                       CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
                   }))
            {
                if (ContainsPassword(document.RootElement))
                    throw new ShadowException($"{Path.GetFileName(configPath)} must not contain passwords. " +
                                              "Store credentials in a login path with mysql_config_editor.");
            }
            file = JsonSerializer.Deserialize<ConfigFile>(json, JsonOptions)
                   ?? throw new ShadowException($"{Path.GetFileName(configPath)} is empty.");
        }
        catch (JsonException ex)
        {
            throw new ShadowException($"{Path.GetFileName(configPath)}: {ex.Message}", ex);
        }

        var directory = Path.GetDirectoryName(configPath)!;
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(file.Project))
            errors.Add("\"project\" is required: the schema project directory, relative to the config file.");
        Require(file.RemoteConnection?.LoginPath, "remoteConnection.loginPath");
        Require(file.RemoteConnection?.Database, "remoteConnection.database");
        Require(file.LocalConnection?.LoginPath, "localConnection.loginPath");
        Require(file.LocalConnection?.Database, "localConnection.database");
        if (errors.Count != 0)
            throw new ShadowException($"{Path.GetFileName(configPath)} is incomplete:\n  " + string.Join("\n  ", errors));

        var remote = new RemoteSource(file.RemoteConnection!.LoginPath!, file.RemoteConnection.Database!);
        var local = new LocalTarget(file.LocalConnection!.LoginPath!, file.LocalConnection.Database!,
            NullIfEmpty(file.LocalConnection.Collation), file.LocalConnection.AllowNonLoopback);
        if (remote.LoginPath.Equals(local.LoginPath, StringComparison.OrdinalIgnoreCase) &&
            remote.Database.Equals(local.Database, StringComparison.OrdinalIgnoreCase))
            throw new ShadowException("remoteConnection and localConnection name the same login path and database.");

        var project = Path.GetFullPath(Path.Combine(directory, file.Project!));
        if (IsWithin(directory, project))
            throw new ShadowException($"{Path.GetFileName(configPath)} is inside the schema project '{project}'. " +
                                      $"Place it, and {ShadowScriptName}, outside the project so they are not deployed as schema.");

        var dumpFile = string.IsNullOrWhiteSpace(file.Shadow?.DumpFile)
            ? DefaultDumpFile(remote)
            : Path.GetFullPath(Path.Combine(directory, Environment.ExpandEnvironmentVariables(file.Shadow.DumpFile)));

        var tables = new List<ShadowTable>();
        foreach (var (name, table) in file.Shadow?.Tables ?? [])
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ShadowException("shadow.tables contains an empty table name.");
            if (table.Data == false && table.Where != null)
                throw new ShadowException($"shadow.tables.{name} sets both \"data\": false and \"where\".");
            tables.Add(new ShadowTable(name, NullIfEmpty(table.Where), table.Data ?? true));
        }

        var dumpArguments = file.Shadow?.DumpArguments ?? [];
        if (dumpArguments.Any(argument => !argument.StartsWith('-')))
            throw new ShadowException("shadow.dumpArguments may only contain options that start with '-'.");
        if (dumpArguments.Any(argument => argument.Contains("password", StringComparison.OrdinalIgnoreCase)))
            throw new ShadowException("shadow.dumpArguments must not contain passwords.");

        return new ShadowConfig
        {
            ConfigPath = configPath,
            Project = project,
            Remote = remote,
            Local = local,
            DumpFile = dumpFile,
            Tables = tables,
            DumpArguments = dumpArguments
        };

        void Require(string? value, string key)
        {
            if (string.IsNullOrWhiteSpace(value))
                errors.Add($"\"{key}\" is required.");
        }
    }

    private static string DefaultDumpFile(RemoteSource remote)
    {
        var name = string.Concat($"{remote.LoginPath}.{remote.Database}".Select(c =>
            char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_'));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create), "mydeploy", name + ".sql.gz");
    }

    public static bool IsWithin(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative == "." || !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private static bool ContainsPassword(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(property =>
            property.Name.Contains("password", StringComparison.OrdinalIgnoreCase) || ContainsPassword(property.Value)),
        JsonValueKind.Array => element.EnumerateArray().Any(ContainsPassword),
        _ => false
    };

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private sealed class ConfigFile
    {
        public string? Project { get; set; }
        public RemoteFile? RemoteConnection { get; set; }
        public LocalFile? LocalConnection { get; set; }
        public ShadowFile? Shadow { get; set; }
    }

    private sealed class RemoteFile
    {
        public string? LoginPath { get; set; }
        public string? Database { get; set; }
    }

    private sealed class LocalFile
    {
        public string? LoginPath { get; set; }
        public string? Database { get; set; }
        public string? Collation { get; set; }
        public bool AllowNonLoopback { get; set; }
    }

    private sealed class ShadowFile
    {
        public string? DumpFile { get; set; }
        public Dictionary<string, TableFile>? Tables { get; set; }
        public List<string>? DumpArguments { get; set; }
    }

    private sealed class TableFile
    {
        public string? Where { get; set; }
        public bool? Data { get; set; }
    }
}
