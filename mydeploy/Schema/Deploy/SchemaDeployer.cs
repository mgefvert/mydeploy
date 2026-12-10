using System.Globalization;
using MySql.Data.MySqlClient;

namespace mydeploy.Schema.Deploy;

internal sealed record SchemaDeployOptions(
    string Project,
    bool DryRun = false,
    bool Quiet = false,
    bool RemoveMissingObjects = false,
    bool Violent = false,
    bool ForceScripts = false);

/// Deploys a schema project to one database. Shared by `schema deploy` and `shadow transform`.
/// <remarks>
/// Order: lock, plan, predeploy.sql, plan again, check risks, apply, verify, postdeploy.sql.
/// The scripts run only when the first plan has changes, unless ForceScripts is set.
/// </remarks>
internal static class SchemaDeployer
{
    public const int ExitBlocked = 2;

    public static async Task<int> RunAsync(string connectionString, SchemaDeployOptions args, CancellationToken ct)
    {
        try
        {
            var options = new MySqlConnectionStringBuilder(connectionString);
            if (!args.DryRun)
            {
                options.Pooling = false; // Closing this session releases its advisory lock.
                options.AllowBatch = false;
                options.AllowUserVariables = true;
            }
            await using var connection = new MySqlConnection(options.ConnectionString);
            await connection.OpenAsync(ct);
            var (foldTables, defaultMode, defaultCollation, mariaDb) = await ReadSessionAsync(connection, ct);
            var desired = await DesiredSchema.ReadProjectAsync(args.Project, connection.Database, foldTables, ct);
            var root = Path.GetFullPath(args.Project);
            var preDeploy = await DeployScript.LoadAsync(Path.Combine(root, DeployScript.PreDeploy), DeployScript.PreDeploy, ct);
            var postDeploy = await DeployScript.LoadAsync(Path.Combine(root, DeployScript.PostDeploy), DeployScript.PostDeploy, ct);
            var scripts = new[] { preDeploy, postDeploy }.OfType<DeployScript>().ToArray();
            if (!args.DryRun)
                await AcquireLockAsync(connection, foldTables, ct);

            var definitions = await SchemaReader.ReadAsync(connection, ct);
            var plan = DeploymentPlan.Build(desired, DesiredSchema.ReadLive(definitions, connection.Database, foldTables),
                args.RemoveMissingObjects, mariaDb);
            var runScripts = scripts.Length != 0 && (plan.Steps.Count != 0 || args.ForceScripts);
            if (plan.Steps.Count == 0 && !runScripts)
            {
                if (scripts.Length != 0)
                    Console.Error.WriteLine($"No schema changes. Skipping {Names(scripts)}. Use --force-scripts to run them anyway.");
                else
                    Console.Error.WriteLine("No schema changes.");
                return 0;
            }

            var executor = new DeploymentExecutor(connection, defaultMode, defaultCollation, args.Quiet)
            {
                AllowDestructive = args.Violent
            };
            if (args.DryRun)
                return await PreviewAsync(plan, executor, preDeploy, postDeploy, args.Quiet, ct);

            if (preDeploy != null && runScripts)
            {
                await RunScriptAsync(preDeploy, connectionString, defaultMode, args.Quiet, ct);
                definitions = await SchemaReader.ReadAsync(connection, ct);
                plan = DeploymentPlan.Build(desired, DesiredSchema.ReadLive(definitions, connection.Database, foldTables),
                    args.RemoveMissingObjects, mariaDb);
            }

            var count = plan.Steps.Count;
            if (count == 0)
            {
                Console.Error.WriteLine(preDeploy != null && runScripts
                    ? $"No schema changes remain after {DeployScript.PreDeploy}."
                    : "No schema changes.");
            }
            else
            {
                var destructive = await executor.FindDestructiveStepsAsync(plan, ct);
                ReportRisks(plan, destructive);
                if (destructive.Contains(true) && !args.Violent)
                {
                    PrintPlan(plan, args.Quiet);
                    Console.Error.WriteLine("Deployment requires --violent. No migration SQL was executed.");
                    if (preDeploy != null && runScripts)
                        Console.Error.WriteLine($"{DeployScript.PreDeploy} has already run. {DeployScript.PostDeploy} was not run.");
                    return ExitBlocked;
                }

                await executor.CheckDataAsync(plan, ct);
                var snapshot = await SchemaReader.ReadAsync(connection, ct);
                if (!definitions.SequenceEqual(snapshot))
                    throw new InvalidOperationException("The target schema changed during planning. Run deploy again to build a fresh plan.");
                if (!await executor.ApplyAsync(plan, ct))
                    return 1;

                var verified = await VerifyAsync(connection, desired, foldTables, count, args.RemoveMissingObjects, mariaDb, ct);
                if (verified != 0)
                {
                    if (postDeploy != null && runScripts)
                        Console.Error.WriteLine($"{DeployScript.PostDeploy} was not run.");
                    return verified;
                }
            }

            if (postDeploy != null && runScripts)
                await RunScriptAsync(postDeploy, connectionString, defaultMode, args.Quiet, ct);
            return 0;
        }
        catch (DeploymentTableNotEmptyException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return ExitBlocked;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
                                   ex is FormatException or IOException or InvalidOperationException or MySqlException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task<int> PreviewAsync(DeploymentPlan plan, DeploymentExecutor executor, DeployScript? preDeploy,
        DeployScript? postDeploy, bool quiet, CancellationToken ct)
    {
        var destructive = await executor.FindDestructiveStepsAsync(plan, ct);
        ReportRisks(plan, destructive);
        PrintPlan(plan, quiet);
        if (preDeploy != null)
            Console.Error.WriteLine($"{DeployScript.PreDeploy} would run first ({Statements(preDeploy)}). It can change the plan above.");
        if (postDeploy != null)
            Console.Error.WriteLine($"{DeployScript.PostDeploy} would run last ({Statements(postDeploy)}).");
        Console.Error.WriteLine($"Dry run planned {plan.Steps.Count} changes. No migration SQL was executed.");
        return destructive.Contains(true) && !executor.AllowDestructive ? ExitBlocked : 0;
    }

    private static async Task RunScriptAsync(DeployScript script, string connectionString, string defaultMode, bool quiet,
        CancellationToken ct)
    {
        Console.Error.WriteLine($"Running {script.Name} ({Statements(script)}).");
        try
        {
            await script.RunAsync(connectionString, defaultMode, quiet, ct);
        }
        catch (DeployScriptException)
        {
            Console.Error.WriteLine(script.Name == DeployScript.PreDeploy
                ? $"{script.Name} failed. No migration SQL was executed. Earlier statements in the script may have committed."
                : $"{script.Name} failed after the schema was deployed. Earlier statements in the script may have committed.");
            throw;
        }
    }

    private static string Names(IEnumerable<DeployScript> scripts) => string.Join(" and ", scripts.Select(script => script.Name));

    private static string Statements(DeployScript script) =>
        script.Statements.Count == 1 ? "1 statement" : $"{script.Statements.Count} statements";

    private static void PrintPlan(DeploymentPlan plan, bool quiet)
    {
        if (quiet)
            return;
        foreach (var step in plan.Steps)
        {
            Console.WriteLine(step.Render());
            Console.WriteLine();
        }
    }

    private static void ReportRisks(DeploymentPlan plan, bool[] destructive)
    {
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            if (destructive[i])
                Console.Error.WriteLine($"Destructive step {i + 1}: {plan.Steps[i].Risk}");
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
