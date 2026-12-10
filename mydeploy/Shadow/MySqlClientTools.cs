using System.Diagnostics;
using System.Text;
using DotNetCommons.Security;

namespace mydeploy.Shadow;

/// Locates and runs the mysql and mysqldump client programs without a shell.
/// <remarks>
/// MySQL clients read login paths natively. MariaDB clients do not read .mylogin.cnf, so mydeploy passes the decoded
/// login path through a temporary option file that only the current user can read.
/// </remarks>
internal sealed class MySqlClientTools
{
    public string Mysql { get; }
    public string Mysqldump { get; }
    public bool MariaDbClient { get; }
    private readonly MySqlCnfReader _loginPaths;
    private string? _dumpHelp;

    private MySqlClientTools(string mysql, string mysqldump, bool mariaDbClient, MySqlCnfReader loginPaths)
    {
        Mysql = mysql;
        Mysqldump = mysqldump;
        MariaDbClient = mariaDbClient;
        _loginPaths = loginPaths;
    }

    /// Finds the clients on PATH. MYDEPLOY_MYSQL and MYDEPLOY_MYSQLDUMP override the search.
    public static async Task<MySqlClientTools> LocateAsync(MySqlCnfReader loginPaths, CancellationToken ct)
    {
        var mysql = Environment.GetEnvironmentVariable("MYDEPLOY_MYSQL") ?? FindOnPath("mysql", "mariadb")
            ?? throw new ShadowException("Could not find the mysql client on PATH. Install it or set MYDEPLOY_MYSQL.");
        var mysqldump = Environment.GetEnvironmentVariable("MYDEPLOY_MYSQLDUMP") ?? FindOnPath("mysqldump", "mariadb-dump")
            ?? throw new ShadowException("Could not find mysqldump on PATH. Install it or set MYDEPLOY_MYSQLDUMP.");

        var mysqlVersion = await CaptureAsync(mysql, ["--version"], ct);
        var dumpVersion = await CaptureAsync(mysqldump, ["--version"], ct);
        var mariaDb = mysqlVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
        if (mariaDb != dumpVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase))
            throw new ShadowException($"mysql and mysqldump come from different client families:\n  {mysqlVersion.Trim()}\n  {dumpVersion.Trim()}");
        return new MySqlClientTools(mysql, mysqldump, mariaDb, loginPaths);
    }

    /// True when mysqldump lists the option in its help output, for flags that only some client versions accept.
    public async Task<bool> DumpSupportsAsync(string option, CancellationToken ct)
    {
        _dumpHelp ??= await CaptureAsync(Mysqldump, ["--help"], ct);
        return _dumpHelp.Contains(option, StringComparison.Ordinal);
    }

    /// Runs a query with mysql and returns its tab-separated rows.
    public async Task<string[][]> QueryAsync(string loginPath, string sql, CancellationToken ct)
    {
        await using var connection = await ConnectionOptionsAsync(loginPath, ct);
        var output = await CaptureAsync(Mysql,
            [.. connection.Arguments, "--batch", "--raw", "--skip-column-names", "--default-character-set=utf8mb4", "-e", sql], ct);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Split('\t'))
            .ToArray();
    }

    /// Starts a client with the login path's connection options first and returns the running process.
    public async Task<ClientProcess> StartAsync(string program, string loginPath, IEnumerable<string> arguments,
        bool redirectInput, bool redirectOutput, CancellationToken ct)
    {
        var connection = await ConnectionOptionsAsync(loginPath, ct);
        try
        {
            var start = new ProcessStartInfo(program)
            {
                UseShellExecute = false,
                RedirectStandardInput = redirectInput,
                RedirectStandardOutput = redirectOutput,
                RedirectStandardError = false
            };
            foreach (var argument in connection.Arguments.Concat(arguments))
                start.ArgumentList.Add(argument);
            var process = Process.Start(start) ?? throw new ShadowException($"Could not start {program}.");
            return new ClientProcess(process, connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task<ConnectionOptions> ConnectionOptionsAsync(string loginPath, CancellationToken ct)
    {
        if (!MariaDbClient)
            return new ConnectionOptions([$"--login-path={loginPath}"], null);

        var login = MySqlConnectionOptions.LoadLoginPath(loginPath, _loginPaths);
        var path = Path.Combine(Path.GetTempPath(), $"mydeploy-{Guid.NewGuid():N}.cnf");
        var text = new StringBuilder("[client]\n");
        if (login.Host != null)
            text.Append("host=").Append(OptionValue(login.Host)).Append('\n');
        if (login.User != null)
            text.Append("user=").Append(OptionValue(login.User)).Append('\n');
        if (login.Port != null)
            text.Append("port=").Append(login.Port.Value).Append('\n');
        if (login.Password != null)
            text.Append("password=").Append(OptionValue(login.Password)).Append('\n');

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var stream = new FileStream(path, options))
            await stream.WriteAsync(Encoding.UTF8.GetBytes(text.ToString()), ct);
        return new ConnectionOptions([$"--defaults-extra-file={path}"], path);
    }

    private static string OptionValue(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string? FindOnPath(params string[] names)
    {
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var name in names)
        {
            var file = OperatingSystem.IsWindows() ? name + ".exe" : name;
            foreach (var directory in directories)
            {
                var path = Path.Combine(directory.Trim('"'), file);
                if (File.Exists(path))
                    return path;
            }
        }
        return null;
    }

    private static async Task<string> CaptureAsync(string program, IEnumerable<string> arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new ShadowException($"Could not start {program}.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ShadowException($"Could not start {program}: {ex.Message}", ex);
        }
        using (process)
        {
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(ct);
                var error = process.StandardError.ReadToEndAsync(ct);
                await process.WaitForExitAsync(ct);
                if (process.ExitCode != 0)
                    throw new ShadowException($"{Path.GetFileName(program)} failed with exit code {process.ExitCode}. {(await error).Trim()}");
                return await output;
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
        }
    }

    internal sealed record ConnectionOptions(string[] Arguments, string? TemporaryFile) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            if (TemporaryFile != null)
                File.Delete(TemporaryFile);
            return ValueTask.CompletedTask;
        }
    }

    /// A running client. Disposing it stops the process if it is still running and removes any temporary option file.
    internal sealed class ClientProcess(Process process, ConnectionOptions connection) : IAsyncDisposable
    {
        public Process Process { get; } = process;

        public async Task<int> WaitAsync(CancellationToken ct)
        {
            await Process.WaitForExitAsync(ct);
            return Process.ExitCode;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!Process.HasExited)
                    Process.Kill(entireProcessTree: true);
                Process.Dispose();
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }
}
