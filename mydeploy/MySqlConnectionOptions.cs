using DotNetCommons.Security;
using MySql.Data.MySqlClient;

namespace mydeploy;

internal static class MySqlConnectionOptions
{
    public static string Build(ConnectionArgs args, MySqlCnfReader loginPaths)
    {
        if (string.IsNullOrWhiteSpace(args.Database))
            throw new ArgumentException("Specify a MySQL database with --database.");

        MySqlCnfReader.Parameters? login = null;
        if (args.Connection != null)
        {
            var file = Environment.GetEnvironmentVariable("MYSQL_TEST_LOGIN_FILE");
            if (string.IsNullOrEmpty(file) && !OperatingSystem.IsWindows())
                file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".mylogin.cnf");

            var loaded = string.IsNullOrEmpty(file) ? loginPaths.Load() : loginPaths.Load(file);
            if (!loaded)
                throw new InvalidOperationException("Could not find the MySQL login file (.mylogin.cnf).");
            if (!loginPaths.Entries.TryGetValue(args.Connection, out login))
                throw new ArgumentException($"MySQL login path '{args.Connection}' was not found.");
        }

        var user = args.User ?? login?.User;
        if (string.IsNullOrWhiteSpace(user))
            throw new ArgumentException("Specify --user or select a login path containing a MySQL user.");

        return new MySqlConnectionStringBuilder
        {
            Server = args.Server ?? login?.Host ?? "localhost",
            UserID = user,
            Password = args.Password ?? login?.Password ?? "",
            Database = args.Database,
            CharacterSet = "utf8mb4"
        }.ConnectionString;
    }
}
