using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace mydeploy.Shadow;

/// Identifies a running server independently of the host name used to reach it, so an SSH tunnel to production on
/// a local port is still recognized as production. MySQL reports @@server_uuid. MariaDB has no server UUID, so its
/// identity combines the server's own host name, port and data directory.
internal sealed record ServerIdentity(string Id, string Hostname, string Version)
{
    public bool MariaDb => Version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);

    public string Describe() => $"{Hostname} ({(MariaDb ? "MariaDB" : "MySQL")} {Version.Split('-')[0]})";

    public static async Task<ServerIdentity> ReadAsync(MySqlClientTools tools, string loginPath, CancellationToken ct)
    {
        var rows = await tools.QueryAsync(loginPath, "SELECT VERSION(), @@hostname, @@port, @@datadir", ct);
        if (rows.Length != 1 || rows[0].Length != 4)
            throw new ShadowException($"Could not read the server identity through login path '{loginPath}'.");
        var (version, hostname, port, datadir) = (rows[0][0], rows[0][1], rows[0][2], rows[0][3]);
        if (version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase))
            return new ServerIdentity($"mariadb:{hostname}:{port}:{datadir}", hostname, version);

        var uuid = await tools.QueryAsync(loginPath, "SELECT @@server_uuid", ct);
        if (uuid.Length != 1 || uuid[0].Length != 1 || string.IsNullOrWhiteSpace(uuid[0][0]))
            throw new ShadowException($"Could not read the server UUID through login path '{loginPath}'.");
        return new ServerIdentity("mysql:" + uuid[0][0], hostname, version);
    }

    /// Reads the identity through mydeploy's own connection, to confirm it reaches the server the mysql client reaches.
    public static async Task<ServerIdentity> ReadAsync(MySql.Data.MySqlClient.MySqlConnection connection, CancellationToken ct)
    {
        string version, hostname, port, datadir;
        await using (var command = new MySql.Data.MySqlClient.MySqlCommand("SELECT VERSION(), @@hostname, @@port, @@datadir", connection))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                throw new ShadowException("Could not read the local server identity.");
            (version, hostname, port, datadir) = (reader.GetString(0), reader.GetString(1),
                Convert.ToString(reader.GetValue(2), System.Globalization.CultureInfo.InvariantCulture)!, reader.GetString(3));
        }
        if (version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase))
            return new ServerIdentity($"mariadb:{hostname}:{port}:{datadir}", hostname, version);
        await using var uuid = new MySql.Data.MySqlClient.MySqlCommand("SELECT @@server_uuid", connection);
        return new ServerIdentity("mysql:" + Convert.ToString(await uuid.ExecuteScalarAsync(ct)), hostname, version);
    }

    /// True for host names and addresses that cannot leave this machine. A tunnel is caught by the identity check instead.
    public static bool IsLoopback(string? host) =>
        string.IsNullOrEmpty(host) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
}

/// Written next to the dump file by `shadow pull`. Reload and transform compare it to the local server before writing.
internal sealed record DumpInfo(
    string RemoteLoginPath,
    string RemoteDatabase,
    string RemoteServerId,
    string RemoteHostname,
    string RemoteVersion,
    string RemoteCollation,
    DateTimeOffset PulledAt)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
    };

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    public static DumpInfo Load(ShadowConfig config)
    {
        if (!File.Exists(config.DumpFile) || !File.Exists(config.DumpInfoFile))
            throw new ShadowException($"No dump found at '{config.DumpFile}'. Run 'mydeploy shadow pull' first.");
        DumpInfo? info;
        try
        {
            info = JsonSerializer.Deserialize<DumpInfo>(File.ReadAllText(config.DumpInfoFile), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new ShadowException($"Could not read '{config.DumpInfoFile}'. Run 'mydeploy shadow pull' again. {ex.Message}", ex);
        }
        if (info == null || string.IsNullOrEmpty(info.RemoteServerId))
            throw new ShadowException($"'{config.DumpInfoFile}' is incomplete. Run 'mydeploy shadow pull' again.");
        if (!info.RemoteLoginPath.Equals(config.Remote.LoginPath, StringComparison.OrdinalIgnoreCase) ||
            !info.RemoteDatabase.Equals(config.Remote.Database, StringComparison.Ordinal))
            throw new ShadowException($"The dump at '{config.DumpFile}' came from {info.RemoteLoginPath}/{info.RemoteDatabase}, " +
                                      $"not from remoteConnection {config.Remote.LoginPath}/{config.Remote.Database}. Run 'mydeploy shadow pull' again.");
        return info;
    }
}
