using System.Globalization;
using DotNetCommons.Commands;
using DotNetCommons.Security;
using DotNetCommons.Sys;
using mydeploy.Schema;
using mydeploy.Schema.Deploy;
using MySql.Data.MySqlClient;

namespace mydeploy.Commands;

[CommandAction(["schema", "deploy"], "Preview a migration from local .sql files", [
    "Use --dry-run to compare local schema declarations to the target database and print the planned SQL.",
    "The preview reads database metadata. It applies no migration statements.",
    "Use --quiet to show only the summary and risk messages. A destructive plan exits with code 2 unless --violent is specified."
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

        [CommandLineOption("violent", "Allow a successful preview of a destructive plan.")]
        public bool Violent { get; set; }
    }

    public SchemaDeployCommand(MySqlCnfReader loginPaths)
    {
        _loginPaths = loginPaths;
    }

    public override async Task<int> ExecuteAsync(CancellationToken ct)
    {
        if (!Args.DryRun)
        {
            Console.Error.WriteLine("Only preview is available. Specify --dry-run.");
            return 1;
        }

        await using var connection = new MySqlConnection(MySqlConnectionOptions.Build(Args, _loginPaths));
        await connection.OpenAsync(ct);
        await using var settings = new MySqlCommand("SELECT @@lower_case_table_names", connection);
        var foldTables = Convert.ToInt32(await settings.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0;
        DeploymentPlan plan;
        try
        {
            var desired = await DesiredSchema.ReadProjectAsync(Args.Project, connection.Database, foldTables, ct);
            var definitions = await SchemaReader.ReadAsync(connection, ct);
            var live = DesiredSchema.ReadLive(definitions, connection.Database, foldTables);
            plan = DeploymentPlan.Build(desired, live);
        }
        catch (Exception ex) when (ex is FormatException or IOException or InvalidOperationException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        // Send executable SQL to stdout and diagnostics to stderr so the plan can be redirected to a file.
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            if (step.Risk != null)
                Console.Error.WriteLine($"Destructive step {i + 1}: {step.Risk}");
            if (!Args.Quiet)
            {
                Console.WriteLine(step.Sql);
                Console.WriteLine();
            }
        }
        Console.Error.WriteLine(plan.Steps.Count == 0 ? "No schema changes." :
            $"Dry run planned {plan.Steps.Count} changes. No migration SQL was executed.");
        return plan.Destructive && !Args.Violent ? 2 : 0;
    }
}
