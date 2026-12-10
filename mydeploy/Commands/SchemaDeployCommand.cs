using DotNetCommons.Commands;
using DotNetCommons.Security;
using DotNetCommons.Sys;
using mydeploy.Schema.Deploy;

namespace mydeploy.Commands;

[CommandAction(["schema", "deploy"], "Deploy a local .sql schema to a MySQL database", [
    "Compare local schema declarations to the target database and apply the planned migration.",
    "Use --dry-run for a read-only preview or --quiet to suppress SQL output.",
    "Objects absent from the project are kept unless --remove-missing-objects is specified.",
    "A destructive plan exits with code 2 before applying any changes unless --violent is specified.",
    "predeploy.sql and postdeploy.sql in the project directory run before and after the schema changes. " +
    "They are skipped when there are no schema changes, unless --force-scripts is specified."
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

        [CommandLineOption("force-scripts", "Run predeploy.sql and postdeploy.sql even when there are no schema changes.")]
        public bool ForceScripts { get; set; }
    }

    public SchemaDeployCommand(MySqlCnfReader loginPaths)
    {
        _loginPaths = loginPaths;
    }

    public override Task<int> ExecuteAsync(CancellationToken ct) =>
        SchemaDeployer.RunAsync(MySqlConnectionOptions.Build(Args, _loginPaths),
            new SchemaDeployOptions(Args.Project, Args.DryRun, Args.Quiet, Args.RemoveMissingObjects, Args.Violent, Args.ForceScripts),
            ct);
}
