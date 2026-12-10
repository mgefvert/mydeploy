using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using DotNetCommons.Security;
using mydeploy.Schema.Deploy;
using MySql.Data.MySqlClient;

namespace mydeploy.Shadow;

internal sealed record TransformOptions(
    bool DryRun = false,
    bool Quiet = false,
    bool RemoveMissingObjects = false,
    bool Violent = false,
    bool ForceScripts = false);

/// Copies the remote database to the local one: pull, reload, transform.
/// <remarks>
/// Data only flows from remote to local. The remote login path is only used for read-only queries and mysqldump.
/// Every step that writes checks first that the local server is not the remote server.
/// </remarks>
internal sealed class ShadowService(ShadowConfig config, MySqlCnfReader loginPaths)
{
    private RemoteSource Remote => config.Remote;
    private LocalTarget Local => config.Local;
    private MySqlClientTools? _tools;
    private bool _warnedSameServer;

    /// Asks the user to confirm a destructive step. Returns false to cancel.
    public required Func<string, bool> Confirm { get; init; }

    private async Task<MySqlClientTools> ToolsAsync(CancellationToken ct) =>
        _tools ??= await MySqlClientTools.LocateAsync(loginPaths, ct);

    public async Task PullAsync(CancellationToken ct, Func<ServerIdentity, CancellationToken, Task>? beforeDump = null)
    {
        var tools = await ToolsAsync(ct);
        var identity = await ServerIdentity.ReadAsync(tools, Remote.LoginPath, ct);
        var database = Literal(Remote.Database);
        var collation = await tools.QueryAsync(Remote.LoginPath,
            $"SELECT DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = {database}", ct);
        if (collation.Length != 1)
            throw new ShadowException($"Remote database '{Remote.Database}' was not found on {identity.Describe()}.");
        var tables = (await tools.QueryAsync(Remote.LoginPath,
                $"SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = {database} AND TABLE_TYPE = 'BASE TABLE'", ct))
            .Select(row => row[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var filters = new List<ShadowTable>();
        foreach (var table in config.Tables)
        {
            if (tables.Contains(table.Name))
                filters.Add(table);
            else
                Console.Error.WriteLine($"Warning: shadow.tables.{table.Name} does not match a table in the remote database.");
        }

        if (beforeDump != null)
            await beforeDump(identity, ct);

        Directory.CreateDirectory(Path.GetDirectoryName(config.DumpFile)!);
        WarnIfInRepository(config.DumpFile);

        var common = new List<string>
        {
            "--single-transaction", "--no-tablespaces", "--default-character-set=utf8mb4"
        };
        if (await tools.DumpSupportsAsync("--set-gtid-purged", ct))
            common.Add("--set-gtid-purged=OFF");
        if (await tools.DumpSupportsAsync("--column-statistics", ct))
            common.Add("--column-statistics=0");
        common.AddRange(config.DumpArguments);
        string[] data = ["--no-create-info", "--skip-triggers", "--quick", "--hex-blob"];

        var passes = new List<(string Label, List<string> Arguments)>
        {
            ("structure, routines and triggers", [.. common, "--no-data", "--routines", "--triggers", Remote.Database]),
            ("table data", [.. common, .. data, .. filters.Select(table => $"--ignore-table={Remote.Database}.{table.Name}"), Remote.Database])
        };
        foreach (var table in filters.Where(table => table.Data && table.Where != null))
            passes.Add(($"table {table.Name} where {table.Where}", [.. common, .. data, $"--where={table.Where}", Remote.Database, table.Name]));

        Console.Error.WriteLine($"Pulling {Remote.Database} from {identity.Describe()} to {config.DumpFile}");
        var timer = Stopwatch.StartNew();
        var partial = config.DumpFile + ".partial";
        try
        {
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
            await using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            {
                foreach (var (label, arguments) in passes)
                {
                    Console.Error.WriteLine($"  Dumping {label}");
                    await using var process = await tools.StartAsync(tools.Mysqldump, Remote.LoginPath, arguments,
                        redirectInput: false, redirectOutput: true, ct);
                    await process.Process.StandardOutput.BaseStream.CopyToAsync(gzip, ct);
                    var code = await process.WaitAsync(ct);
                    if (code != 0)
                        throw new ShadowException($"mysqldump failed with exit code {code}. The previous dump was kept.");
                }
            }

            var info = new DumpInfo(Remote.LoginPath, Remote.Database, identity.Id, identity.Hostname, identity.Version,
                collation[0][0], DateTimeOffset.Now);
            await File.WriteAllTextAsync(partial + ".json", info.Serialize(), ct);
            File.Move(partial, config.DumpFile, overwrite: true);
            File.Move(partial + ".json", config.DumpInfoFile, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
            File.Delete(partial + ".json");
        }

        Console.Error.WriteLine($"Pulled {Remote.Database} in {timer.Elapsed.TotalSeconds:0.0} s " +
                                $"({new FileInfo(config.DumpFile).Length / 1048576.0:0.0} MB compressed).");
    }

    public async Task ReloadAsync(CancellationToken ct, bool confirmed = false)
    {
        var info = DumpInfo.Load(config);
        var tools = await ToolsAsync(ct);
        var identity = await CheckLocalAsync(tools, info.RemoteServerId, info.RemoteDatabase, ct);
        var collation = Local.Collation ?? info.RemoteCollation;
        if (!collation.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ShadowException($"Invalid collation name '{collation}'.");
        var known = await tools.QueryAsync(Local.LoginPath,
            $"SELECT COUNT(*) FROM information_schema.COLLATIONS WHERE COLLATION_NAME = {Literal(collation)}", ct);
        if (known.Length != 1 || known[0][0] == "0")
            throw new ShadowException($"The local server does not support collation '{collation}'. Set localConnection.collation in {ShadowConfig.FileName}.");

        if (!confirmed && !Confirm(DescribeReload(identity, info)))
            throw new ShadowException("Canceled. The local database was not changed.");

        Console.Error.WriteLine($"Recreating local database {Local.Database} with collation {collation}");
        var name = Quote(Local.Database);
        await tools.QueryAsync(Local.LoginPath, $"DROP DATABASE IF EXISTS {name}; CREATE DATABASE {name} COLLATE {collation};", ct);

        Console.Error.WriteLine($"Loading the dump of {info.RemoteDatabase} pulled {info.PulledAt.ToLocalTime():yyyy-MM-dd HH:mm}");
        var timer = Stopwatch.StartNew();
        await using (var process = await tools.StartAsync(tools.Mysql, Local.LoginPath,
                         ["--binary-mode", "--default-character-set=utf8mb4", Local.Database],
                         redirectInput: true, redirectOutput: false, ct))
        {
            // Latin-1 maps every byte to one char, so the filter sees ASCII SQL syntax while row bytes pass through unchanged.
            try
            {
                await using var file = new FileStream(config.DumpFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
                await using var gzip = new GZipStream(file, CompressionMode.Decompress);
                using var reader = new StreamReader(gzip, Encoding.Latin1, detectEncodingFromByteOrderMarks: false, 1 << 16);
                await using var writer = new StreamWriter(process.Process.StandardInput.BaseStream, Encoding.Latin1, 1 << 16)
                {
                    NewLine = "\n"
                };
                while (await reader.ReadLineAsync(ct) is { } line)
                    await writer.WriteLineAsync(DumpFilter.Line(line).AsMemory(), ct);
            }
            catch (IOException) when (process.Process.HasExited || WaitBriefly(process.Process))
            {
                // mysql stopped reading. Its exit code and message explain why.
            }
            var code = await process.WaitAsync(ct);
            if (code != 0)
                throw new ShadowException($"mysql failed with exit code {code} while loading. The local database {Local.Database} is incomplete.");
        }
        Console.Error.WriteLine($"Reloaded {Local.Database} in {timer.Elapsed.TotalSeconds:0.0} s.");
    }

    public async Task<int> TransformAsync(TransformOptions options, CancellationToken ct)
    {
        var info = DumpInfo.Load(config);
        var tools = await ToolsAsync(ct);
        var identity = await CheckLocalAsync(tools, info.RemoteServerId, info.RemoteDatabase, ct);
        var connectionString = MySqlConnectionOptions.Build(
            new ConnectionArgs { Connection = Local.LoginPath, Database = Local.Database }, loginPaths);
        await using (var connection = new MySqlConnection(connectionString))
        {
            await connection.OpenAsync(ct);
            var direct = await ServerIdentity.ReadAsync(connection, ct);
            if (direct.Id != identity.Id)
                throw new ShadowException($"Login path '{Local.LoginPath}' reaches {identity.Describe()} through mysql but " +
                                          $"{direct.Describe()} through mydeploy. mydeploy reads only host, user and password " +
                                          "from a login path; remove other settings such as port or socket from it.");
        }

        var shadow = await DeployScript.LoadAsync(config.ShadowScript, ShadowConfig.ShadowScriptName, ct);
        Console.Error.WriteLine($"Deploying {config.Project} to local database {Local.Database}");
        var code = await SchemaDeployer.RunAsync(connectionString, new SchemaDeployOptions(config.Project, options.DryRun,
            options.Quiet, options.RemoveMissingObjects, options.Violent, options.ForceScripts), ct);
        if (code != 0)
        {
            if (shadow != null)
                Console.Error.WriteLine($"{ShadowConfig.ShadowScriptName} was not run.");
            return code;
        }

        if (shadow == null)
        {
            Console.Error.WriteLine($"No {ShadowConfig.ShadowScriptName} next to {ShadowConfig.FileName}. Nothing more to apply.");
            return 0;
        }
        var statements = shadow.Statements.Count == 1 ? "1 statement" : $"{shadow.Statements.Count} statements";
        if (options.DryRun)
        {
            Console.Error.WriteLine($"{ShadowConfig.ShadowScriptName} would run ({statements}).");
            return 0;
        }

        Console.Error.WriteLine($"Running {ShadowConfig.ShadowScriptName} ({statements}).");
        try
        {
            await shadow.RunAsync(connectionString, null, options.Quiet, ct);
        }
        catch (DeployScriptException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine($"{ShadowConfig.ShadowScriptName} failed. Earlier statements in the script may have committed.");
            return 1;
        }
        return 0;
    }

    /// Confirms the local login path cannot be the production server before anything is written to it.
    public async Task<ServerIdentity> CheckLocalAsync(MySqlClientTools tools, string remoteServerId, string remoteDatabase,
        CancellationToken ct)
    {
        var login = MySqlConnectionOptions.LoadLoginPath(Local.LoginPath, loginPaths);
        if (!ServerIdentity.IsLoopback(login.Host) && !Local.AllowNonLoopback)
            throw new ShadowException($"localConnection login path '{Local.LoginPath}' connects to '{login.Host}', which is not this machine. " +
                                      "Set localConnection.allowNonLoopback to true if that server is a development server.");

        var identity = await ServerIdentity.ReadAsync(tools, Local.LoginPath, ct);
        if (identity.Id == remoteServerId)
        {
            if (Local.Database.Equals(remoteDatabase, StringComparison.OrdinalIgnoreCase))
                throw new ShadowException($"localConnection reaches the remote server {identity.Describe()} and names the remote " +
                                          $"database '{remoteDatabase}'. Refusing to write to it.");
            if (!_warnedSameServer)
                Console.Error.WriteLine($"Warning: localConnection and remoteConnection reach the same server, {identity.Describe()}.");
            _warnedSameServer = true;
        }
        return identity;
    }

    public async Task<ServerIdentity> CheckLocalAsync(ServerIdentity remote, CancellationToken ct) =>
        await CheckLocalAsync(await ToolsAsync(ct), remote.Id, Remote.Database, ct);

    public string DescribeReload(ServerIdentity local, DumpInfo? info) =>
        $"This drops database '{Local.Database}' on {local.Describe()} (login path {Local.LoginPath}) and reloads it from " +
        (info != null
            ? $"the dump of '{info.RemoteDatabase}' pulled {info.PulledAt.ToLocalTime():yyyy-MM-dd HH:mm}."
            : $"a new dump of '{Remote.Database}'.");

    private static bool WaitBriefly(Process process) => process.WaitForExit(TimeSpan.FromSeconds(5));

    private static void WarnIfInRepository(string path)
    {
        for (var directory = Path.GetDirectoryName(path); directory != null; directory = Path.GetDirectoryName(directory))
        {
            if (Directory.Exists(Path.Combine(directory, ".git")) || File.Exists(Path.Combine(directory, ".git")))
            {
                Console.Error.WriteLine($"Warning: the dump file is inside the Git working tree '{directory}'. " +
                                        "It contains production data; make sure it is ignored.");
                return;
            }
        }
    }

    private static string Literal(string value) =>
        "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string Quote(string name) => "`" + name.Replace("`", "``", StringComparison.Ordinal) + "`";
}
