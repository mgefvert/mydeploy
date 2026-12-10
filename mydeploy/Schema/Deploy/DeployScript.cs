using System.Text;
using MySql.Data.MySqlClient;

namespace mydeploy.Schema.Deploy;

internal sealed class DeployScriptException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

/// A SQL script that runs statement by statement on its own session: predeploy.sql, postdeploy.sql or shadow.sql.
/// Session changes in the script, such as user variables or foreign_key_checks, end with the script.
internal sealed class DeployScript
{
    public const string PreDeploy = "predeploy.sql";
    public const string PostDeploy = "postdeploy.sql";

    private static readonly UTF8Encoding Utf8 = new(false, true);

    public string Name { get; }
    public IReadOnlyList<SqlStatement> Statements { get; }

    private DeployScript(string name, IReadOnlyList<SqlStatement> statements)
    {
        Name = name;
        Statements = statements;
    }

    /// True for the predeploy.sql and postdeploy.sql files at the root of a schema project.
    public static bool IsReserved(string root, string path)
    {
        var name = Path.GetFileName(path);
        return (name.Equals(PreDeploy, StringComparison.OrdinalIgnoreCase) || name.Equals(PostDeploy, StringComparison.OrdinalIgnoreCase)) &&
               string.Equals(Path.GetFullPath(Path.GetDirectoryName(Path.GetFullPath(path))!).TrimEnd(Path.DirectorySeparatorChar),
                   Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    }

    /// Reads and splits a script. Returns null when the file does not exist. Syntax errors surface before anything runs.
    public static async Task<DeployScript?> LoadAsync(string path, string name, CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;
        var text = await File.ReadAllTextAsync(path, Utf8, ct);
        return Parse(text, name);
    }

    public static DeployScript Parse(string text, string name) =>
        new(name, new SqlScript(text, name, passThrough: true).Read().ToList());

    /// Runs the script. A null defaultMode starts from the server's session default.
    public async Task RunAsync(string connectionString, string? defaultMode, bool quiet, CancellationToken ct)
    {
        var options = new MySqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            AllowBatch = false,
            AllowUserVariables = true
        };
        await using var connection = new MySqlConnection(options.ConnectionString);
        await connection.OpenAsync(ct);
        if (defaultMode == null)
        {
            await using var read = new MySqlCommand("SELECT @@SESSION.sql_mode", connection);
            defaultMode = Convert.ToString(await read.ExecuteScalarAsync(ct)) ?? "";
        }

        // Start from the deploy session's mode without the quoting modes. The lexer splits statements the same way.
        await using (var setup = new MySqlCommand(
            $"SET SESSION sql_mode = '{DeploymentExecutor.ParserMode(defaultMode).Replace("'", "''", StringComparison.Ordinal)}'", connection))
            await setup.ExecuteNonQueryAsync(ct);

        foreach (var statement in Statements)
        {
            ct.ThrowIfCancellationRequested();
            if (!quiet)
            {
                Console.WriteLine(statement.Sql.EndsWith(';') ? statement.Sql : statement.Sql + ";");
                Console.Out.Flush();
            }
            try
            {
                await using var command = new MySqlCommand(statement.Sql, connection) { CommandTimeout = 0 };
                await command.ExecuteNonQueryAsync(ct);
            }
            catch (MySqlException ex)
            {
                throw new DeployScriptException($"{statement.Source}:{statement.Line}: {ex.Message}", ex);
            }
        }
    }
}
