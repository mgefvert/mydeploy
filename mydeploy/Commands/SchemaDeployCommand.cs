using System.Globalization;
using DotNetCommons.Commands;
using DotNetCommons.Security;
using DotNetCommons.Sys;
using mydeploy.Schema;
using mydeploy.Schema.Deploy;
using MySql.Data.MySqlClient;

namespace mydeploy.Commands;

[CommandAction(["schema", "deploy"], "Deploy a local .sql schema to a MySQL database", [
    "Compare local schema declarations to the target database and apply the planned migration.",
    "Use --dry-run for a read-only preview or --quiet to suppress SQL output.",
    "Objects absent from the project are kept unless --remove-missing-objects is specified.",
    "A destructive plan exits with code 2 before applying any changes unless --violent is specified."
])]
public class SchemaDeployCommand : CommandAction<SchemaDeployCommand.CommandArgs>
{
    private readonly MySqlCnfReader _loginPaths;

    public class CommandArgs : ConnectionArgs
    {
        [CommandLineOption("dry-run", "Print a migration plan without applying it.")]
        public bool DryRun { get; set; }

        [CommandLineOption('q', "quiet", "Suppress SQL output.")]
        public bool Quiet { get; set; }

        [CommandLineOption("remove-missing-objects", "Remove server objects absent from the project.")]
        public bool RemoveMissingObjects { get; set; }

        [CommandLineOption("violent", "Allow migration steps that can lose or convert existing values.")]
        public bool Violent { get; set; }
    }

    public SchemaDeployCommand(MySqlCnfReader loginPaths)
    {
        _loginPaths = loginPaths;
    }

    public override async Task<int> ExecuteAsync(CancellationToken ct)
    {
        try
        {
            var options = new MySqlConnectionStringBuilder(MySqlConnectionOptions.Build(Args, _loginPaths));
            if (!Args.DryRun)
            {
                options.Pooling = false; // Closing this session releases its advisory lock.
                options.AllowBatch = false;
                options.AllowUserVariables = true;
            }
            await using var connection = new MySqlConnection(options.ConnectionString);
            await connection.OpenAsync(ct);
            var (foldTables, defaultMode, defaultCollation, mariaDb) = await ReadSessionAsync(connection, ct);
            var desired = await DesiredSchema.ReadProjectAsync(Args.Project, connection.Database, foldTables, ct);
            if (!Args.DryRun)
                await AcquireLockAsync(connection, foldTables, ct);

            var definitions = await SchemaReader.ReadAsync(connection, ct);
            var live = DesiredSchema.ReadLive(definitions, connection.Database, foldTables);
            var plan = DeploymentPlan.Build(desired, live, Args.RemoveMissingObjects, mariaDb);
            var count = plan.Steps.Count;
            if (count == 0)
            {
                Console.Error.WriteLine("No schema changes.");
                return 0;
            }

            var executor = new DeploymentExecutor(connection, defaultMode, defaultCollation, Args.Quiet)
            {
                AllowDestructive = Args.Violent
            };
            var destructive = await executor.FindDestructiveStepsAsync(plan, ct);
            var blocked = destructive.Contains(true) && !Args.Violent;
            ReportRisks(plan, destructive);
            if (Args.DryRun || blocked)
            {
                if (!Args.Quiet)
                {
                    foreach (var step in plan.Steps)
                    {
                        Console.WriteLine(step.Render());
                        Console.WriteLine();
                    }
                }
                if (Args.DryRun)
                    Console.Error.WriteLine($"Dry run planned {count} changes. No migration SQL was executed.");
                else
                    Console.Error.WriteLine("Deployment requires --violent. No migration SQL was executed.");
                return blocked ? 2 : 0;
            }

            await executor.CheckDataAsync(plan, ct);
            var snapshot = await SchemaReader.ReadAsync(connection, ct);
            if (!definitions.SequenceEqual(snapshot))
                throw new InvalidOperationException("The target schema changed during planning. Run deploy again to build a fresh plan.");
            if (!await executor.ApplyAsync(plan, ct))
                return 1;

            return await VerifyAsync(connection, desired, foldTables, count, Args.RemoveMissingObjects, mariaDb, ct);
        }
        catch (DeploymentTableNotEmptyException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
                                   ex is FormatException or IOException or InvalidOperationException or MySqlException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void ReportRisks(DeploymentPlan plan, bool[] destructive)
    {
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            if (destructive[i])
                Console.Error.WriteLine($"Destructive step {i + 1}: {step.Risk}");
        }
    }

    private static async Task<(bool FoldTables, string Mode, string Collation, bool MariaDb)> ReadSessionAsync(
        MySqlConnection connection, CancellationToken ct)
    {
        await using var command = new MySqlCommand(
            "SELECT @@lower_case_table_names, @@SESSION.sql_mode, @@SESSION.collation_connection, VERSION()", connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("Could not read the target session settings.");
        return (reader.GetInt32(0) != 0, reader.GetString(1), reader.GetString(2),
            reader.GetString(3).Contains("MariaDB", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task AcquireLockAsync(MySqlConnection connection, bool foldTables, CancellationToken ct)
    {
        await using var command = new MySqlCommand(
            "SELECT GET_LOCK(CONCAT('mydeploy:', LEFT(SHA2(@database, 256), 55)), 0)", connection);
        command.Parameters.AddWithValue("@database", foldTables ? connection.Database.ToUpperInvariant() : connection.Database);
        if (Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 1)
            throw new InvalidOperationException($"Could not acquire the deployment lock for '{connection.Database}'.");
    }

    private static async Task<int> VerifyAsync(MySqlConnection connection, DesiredSchema desired, bool foldTables,
        int applied, bool removeMissingObjects, bool mariaDb, CancellationToken ct)
    {
        try
        {
            var definitions = await SchemaReader.ReadAsync(connection, ct);
            var remaining = DeploymentPlan.Build(desired, DesiredSchema.ReadLive(definitions, connection.Database, foldTables),
                removeMissingObjects, mariaDb);
            if (remaining.Steps.Count != 0)
            {
                Console.Error.WriteLine($"Applied {applied} migration statements, but verification found {remaining.Steps.Count} remaining changes.");
                Console.Error.WriteLine("Run --dry-run to review the remaining differences.");
                return 1;
            }
            Console.Error.WriteLine($"Applied {applied} migration statements. Verified the target schema.");
            return 0;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Applied {applied} migration statements. Verification was canceled.");
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or MySqlException)
        {
            Console.Error.WriteLine($"Applied {applied} migration statements, but verification failed. {ex.Message}");
            return 1;
        }
    }
}
