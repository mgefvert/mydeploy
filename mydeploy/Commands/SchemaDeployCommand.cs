using System.ComponentModel.DataAnnotations;
using DotNetCommons.Commands;
using DotNetCommons.Sys;

namespace mydeploy.Commands;

[CommandAction(["schema", "deploy"], "Deploy a local .sql schema to a remote database", [
    "This command deploys a local .sql schema to a remote database.",
    "It reads the local .sql files and applies them to the remote database, figuring out what operations are needed " +
    "to migrate the remote database to match the local schema. It will apply changes nondestructively, and will " +
    "try to apply them in proper sequence to avoid foreign key conflicts.",
    "If there are destructive changes, it will print out the SQL required and exit, unless the --violent flag is set. " +
    "Destructive changes are those that may cause data loss, such as dropping tables or columns; resizing columns to " +
    "a smaller size or fewer decimals."
])]
public class SchemaDeployCommand : CommandAction<SchemaDeployCommand.CommandArgs>
{
    public class CommandArgs : ConnectionArgs
    {
        [CommandLineOption("violent", "Apply destructive changes. Note: This may cause data loss.")]
        public bool Violent { get; set; }
    }

    public override async Task<int> ExecuteAsync(CancellationToken ct)
    {
        return 0;
    }
}