using DotNetCommons.Security;
using MySql.Data.MySqlClient;

namespace mydeploy;

internal static class MySqlConnectionOptions
{
    public static string Build(ConnectionArgs args, MySqlCnfReader loginPaths)
    {
        if (string.IsNullOrWhiteSpace(args.Database))
            throw new ArgumentException("Specify a MySQL database with --database.");
        if (args.Port is < 1 or > 65535)
            throw new ArgumentException("Specify a MySQL port between 1 and 65535.");

        var login = args.Connection != null ? LoadLoginPath(args.Connection, loginPaths) : null;

        var user = args.User ?? login?.User;
        if (string.IsNullOrWhiteSpace(user))
            throw new ArgumentException("Specify --user or select a login path containing a MySQL user.");

        return new MySqlConnectionStringBuilder
        {
            Server = args.Server ?? login?.Host ?? "localhost",
            Port = (uint)(args.Port ?? login?.Port ?? 3306),
            UserID = user,
            Password = args.Password ?? login?.Password ?? "",
            Database = args.Database,
            CharacterSet = "utf8mb4"
        }.ConnectionString;
    }

    /// Reads a login path from .mylogin.cnf. MYSQL_TEST_LOGIN_FILE overrides the location, as it does for the MySQL clients.
    public static MySqlCnfReader.Parameters LoadLoginPath(string name, MySqlCnfReader loginPaths)
    {
        var file = Environment.GetEnvironmentVariable("MYSQL_TEST_LOGIN_FILE");
        if (string.IsNullOrEmpty(file) && !OperatingSystem.IsWindows())
            file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".mylogin.cnf");

        if (!loginPaths.Loaded)
        {
            var loaded = string.IsNullOrEmpty(file) ? loginPaths.Load() : loginPaths.Load(file);
            if (!loaded)
                throw new InvalidOperationException("Could not find the MySQL login file (.mylogin.cnf).");
        }
        if (!loginPaths.Entries.TryGetValue(name, out var login))
            throw new ArgumentException($"MySQL login path '{name}' was not found.");
        return login;
    }
}
