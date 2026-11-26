using DotNetCommons.Commands;
using DotNetCommons.Sys;
using DotNetCommons.Security;
using mydeploy.Schema;
using MySql.Data.MySqlClient;

namespace mydeploy.Commands;

[CommandAction(["schema", "generate"], "Generate a local .sql schema from a remote database", [
    "This command generates a local .sql schema from a remote database.",
    "It writes one .sql file per table, view, procedure, function, and trigger. Table files include indexes and keys.",
    "Specify --database and either --login-path or --user. Explicit connection options override the login path.",
    "Changed files are overwritten. Existing SQL files outside the export are listed for review.",
    "Use an account that can see all source objects. It needs access to tables, SELECT and SHOW VIEW for views, " +
    "TRIGGER for triggers, and SHOW_ROUTINE or equivalent access to routine definitions."
])]
public class SchemaGenerateCommand : CommandAction<SchemaGenerateCommand.CommandArgs>
{
    private readonly MySqlCnfReader _loginPaths;

    public class CommandArgs : ConnectionArgs
    {
        [CommandLineOption('g', "group-objects", "Group .sql files by object type, e.g. tables/, views/ etc.")]
        public bool GroupObjects { get; set; }
    }

    public SchemaGenerateCommand(MySqlCnfReader loginPaths)
    {
        _loginPaths = loginPaths;
    }

    public override async Task<int> ExecuteAsync(CancellationToken ct)
    {
        var connectionString = MySqlConnectionOptions.Build(Args, _loginPaths);
        var project = new SchemaProject(Args.Project, Args.GroupObjects);

        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(ct);

        var definitions = await SchemaReader.ReadAsync(connection, ct);
        var result = await project.WriteAsync(definitions, ct);

        Console.WriteLine($"Exported {definitions.Count} objects to {project.DirectoryPath} ({result.Written} written, " +
                          $"{definitions.Count - result.Written} unchanged).");
        foreach (var path in result.OtherFiles)
            Console.WriteLine($"Existing SQL file outside this export: {path}");

        return 0;
    }
}
