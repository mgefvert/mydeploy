using DotNetCommons.Commands;
using DotNetCommons.Security;
using DotNetCommons.Sys;
using mydeploy.Shadow;
using MySql.Data.MySqlClient;

namespace mydeploy.Commands;

/// Options shared by the shadow commands. Connections come only from mydeploy.json, never from the command line.
public class ShadowArgs
{
    [CommandLineOption("config", "Path to mydeploy.json. Defaults to mydeploy.json in the current directory.")]
    public string? Config { get; set; }
}

public class ShadowReloadArgs : ShadowArgs
{
    [CommandLineOption('y', "yes", "Drop and reload the local database without asking.")]
    public bool Yes { get; set; }
}

public class ShadowTransformArgs : ShadowArgs
{
    [CommandLineOption("dry-run", "Print the migration plan without applying it or running any script.")]
    public bool DryRun { get; set; }

    [CommandLineOption('q', "quiet", "Suppress SQL output.")]
    public bool Quiet { get; set; }

    [CommandLineOption("remove-missing-objects", "Remove local objects absent from the project.")]
    public bool RemoveMissingObjects { get; set; }

    [CommandLineOption("violent", "Allow migration steps that can lose or convert existing values.")]
    public bool Violent { get; set; }

    [CommandLineOption("force-scripts", "Run predeploy.sql and postdeploy.sql even when there are no schema changes.")]
    public bool ForceScripts { get; set; }

    internal TransformOptions Options => new(DryRun, Quiet, RemoveMissingObjects, Violent, ForceScripts);
}

public class ShadowRefreshArgs : ShadowTransformArgs
{
    [CommandLineOption('y', "yes", "Drop and reload the local database without asking.")]
    public bool Yes { get; set; }
}

public abstract class ShadowCommand<TArgs>(MySqlCnfReader loginPaths) : CommandAction<TArgs> where TArgs : ShadowArgs, new()
{
    public override async Task<int> ExecuteAsync(CancellationToken ct)
    {
        try
        {
            var config = ShadowConfig.Load(Args.Config);
            var service = new ShadowService(config, loginPaths) { Confirm = Confirm };
            return await RunAsync(service, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
                                   ex is ShadowException or MySqlException or IOException or ArgumentException or InvalidOperationException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private protected abstract Task<int> RunAsync(ShadowService service, CancellationToken ct);

    protected virtual bool AssumeYes => false;

    private bool Confirm(string message)
    {
        Console.Error.WriteLine(message);
        if (AssumeYes)
            return true;
        if (Console.IsInputRedirected)
            throw new ShadowException("Confirmation needs an interactive terminal. Use --yes to continue without asking.");
        Console.Error.Write("Continue? [y/N] ");
        var answer = Console.ReadLine()?.Trim();
        return answer != null && (answer.Equals("y", StringComparison.OrdinalIgnoreCase) || answer.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }
}

[CommandAction(["shadow", "pull"], "Dump the remote database to the local dump file", [
    "Runs mysqldump against remoteConnection from mydeploy.json and replaces the local dump file when it succeeds.",
    "Table filters in shadow.tables keep a table's structure and limit or skip its rows."
])]
public class ShadowPullCommand(MySqlCnfReader loginPaths) : ShadowCommand<ShadowArgs>(loginPaths)
{
    private protected override async Task<int> RunAsync(ShadowService service, CancellationToken ct)
    {
        await service.PullAsync(ct);
        return 0;
    }
}

[CommandAction(["shadow", "reload"], "Recreate the local database from the dump file", [
    "Drops and recreates localConnection's database from mydeploy.json, then loads the dump made by 'shadow pull'.",
    "Refuses to run when the local login path reaches the remote server. Asks before dropping unless --yes is given."
])]
public class ShadowReloadCommand(MySqlCnfReader loginPaths) : ShadowCommand<ShadowReloadArgs>(loginPaths)
{
    protected override bool AssumeYes => Args.Yes;

    private protected override async Task<int> RunAsync(ShadowService service, CancellationToken ct)
    {
        await service.ReloadAsync(ct);
        return 0;
    }
}

[CommandAction(["shadow", "transform"], "Deploy the schema project to the local database, then run shadow.sql", [
    "Deploys the project to localConnection exactly as 'schema deploy' would, including predeploy.sql and postdeploy.sql.",
    "Then runs shadow.sql from the directory of mydeploy.json, for local-only changes such as test passwords.",
    "A destructive plan exits with code 2 unless --violent is given, as it would in production."
])]
public class ShadowTransformCommand(MySqlCnfReader loginPaths) : ShadowCommand<ShadowTransformArgs>(loginPaths)
{
    private protected override Task<int> RunAsync(ShadowService service, CancellationToken ct) =>
        service.TransformAsync(Args.Options, ct);
}

[CommandAction(["shadow", "refresh"], "Pull, reload and transform: a fresh local copy with this branch's schema", [
    "Runs 'shadow pull', 'shadow reload' and 'shadow transform' in order and stops at the first failure.",
    "Asks before dropping the local database, before the dump starts, unless --yes is given."
])]
public class ShadowRefreshCommand(MySqlCnfReader loginPaths) : ShadowCommand<ShadowRefreshArgs>(loginPaths)
{
    protected override bool AssumeYes => Args.Yes;

    private protected override async Task<int> RunAsync(ShadowService service, CancellationToken ct)
    {
        await service.PullAsync(ct, async (remote, token) =>
        {
            var local = await service.CheckLocalAsync(remote, token);
            if (!service.Confirm(service.DescribeReload(local, null)))
                throw new ShadowException("Canceled. Nothing was changed.");
        });
        await service.ReloadAsync(ct, confirmed: true);
        return await service.TransformAsync(Args.Options, ct);
    }
}
