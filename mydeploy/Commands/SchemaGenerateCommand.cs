using DotNetCommons.Commands;
using DotNetCommons.Sys;

namespace mydeploy.Commands;

[CommandAction(["schema", "generate"], "Generate a local .sql schema from a remote database", [
    "This command generates a local .sql schema from a remote database.",
    "It writes the remote database tables, views, stored procedures and so on to local .sql files, " +
    "one file per object."
])]
public class SchemaGenerateCommand : CommandAction<SchemaGenerateCommand.CommandArgs>
{
    public class CommandArgs : ConnectionArgs
    {
        [CommandLineOption('g', "group-objects", "Group .sql files by object type, e.g. tables/, views/ etc.")]
        public bool GroupObjects { get; set; }
    }

    public override async Task<int> ExecuteAsync(CancellationToken ct)
    {
        return 0;
    }
}