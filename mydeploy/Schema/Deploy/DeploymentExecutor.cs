using MySql.Data.MySqlClient;

namespace mydeploy.Schema.Deploy;

internal sealed class DeploymentTableNotEmptyException(string table)
    : InvalidOperationException($"Table {SqlSyntax.Quote(table)} now contains data. Run deploy again to review the plan or use --violent.");

internal sealed class DeploymentExecutor(MySqlConnection connection, string defaultMode, string defaultCollation, bool quiet)
{
    // Match the input lexer's default quoting rules. Explicit modes in declarations still take precedence.
    private readonly string _defaultMode = ParserMode(defaultMode);
    private readonly string _defaultCollation = defaultCollation;
    private string? _currentMode;
    private string _currentCollation = defaultCollation;

    public bool AllowDestructive { get; init; }

    public async Task<bool[]> FindDestructiveStepsAsync(DeploymentPlan plan, CancellationToken ct)
    {
        var populated = new Dictionary<string, bool>(StringComparer.Ordinal);
        var destructive = new bool[plan.Steps.Count];
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            if (step.Risk == null)
                continue;
            if (step.EmptyTableGuard is not { } table)
            {
                destructive[i] = true;
                continue;
            }
            if (!populated.TryGetValue(table, out var hasRows))
                populated.Add(table, hasRows = await HasRowsAsync(table, ct));
            destructive[i] = hasRows;
        }
        return destructive;
    }

    public async Task CheckDataAsync(DeploymentPlan plan, CancellationToken ct)
        => await CheckRowsAsync(plan.Checks, ct);

    private async Task CheckRowsAsync(IReadOnlyList<DeploymentCheck> checks, CancellationToken ct)
    {
        foreach (var check in checks)
        {
            await using var command = new MySqlCommand(check.Sql, connection) { CommandTimeout = 0 };
            if (await command.ExecuteScalarAsync(ct) != null)
                throw new InvalidOperationException(check.Failure);
        }
    }

    public async Task<bool> ApplyAsync(DeploymentPlan plan, CancellationToken ct)
    {
        var completed = 0;
        var operation = "setting up the migration session";
        try
        {
            await ExecuteAsync("SET SESSION foreign_key_checks = 1, SESSION unique_checks = 1", ct);
            foreach (var step in plan.Steps)
            {
                operation = $"preparing statement {completed + 1}";
                await SetContextAsync(step, ct);
                var emptyTable = AllowDestructive ? null : step.EmptyTableGuard;
                var table = emptyTable ?? step.RowChecks?.Table;
                if (table != null)
                {
                    operation = $"checking table {SqlSyntax.Quote(table)} for statement {completed + 1}";
                    await ExecuteAsync($"LOCK TABLES {SqlSyntax.Quote(table)} WRITE", ct);
                    if (emptyTable != null && await HasRowsAsync(table, ct))
                        throw new DeploymentTableNotEmptyException(table);
                    // Keep writers out between validation and ALTER. A copying primary-key ALTER can coerce NULLs.
                    if (step.RowChecks != null)
                        await CheckRowsAsync(step.RowChecks.Checks, ct);
                }
                operation = $"executing statement {completed + 1}";
                await ExecuteAsync(step.Sql, ct);
                completed++;
                if (table != null)
                {
                    operation = $"unlocking table {SqlSyntax.Quote(table)} after statement {completed}";
                    await ExecuteAsync("UNLOCK TABLES", ct);
                }
            }
            return true;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Deployment canceled while {operation}. {completed} of {plan.Steps.Count} migration statements completed.");
            Console.Error.WriteLine("Check the live schema before retrying. The last statement may have committed.");
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex) when (ex is MySqlException or IOException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Deployment failed while {operation}. {completed} of {plan.Steps.Count} migration statements completed.");
            if (ex is DeploymentTableNotEmptyException)
                throw;
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine("Completed DDL may have committed. The next deployment will plan from the live schema.");
            return false;
        }
    }

    private async Task<bool> HasRowsAsync(string table, CancellationToken ct)
    {
        await using var command = new MySqlCommand($"SELECT 1 FROM {SqlSyntax.Quote(table)} LIMIT 1", connection);
        return await command.ExecuteScalarAsync(ct) != null;
    }

    private async Task SetContextAsync(DeploymentStep step, CancellationToken ct)
    {
        var mode = step.Settings.Mode ?? _defaultMode;
        if (step.IsTableDdl)
            mode = string.Join(',', SplitModes(mode).Union(["STRICT_ALL_TABLES", "NO_ENGINE_SUBSTITUTION"], StringComparer.Ordinal));
        if (mode != _currentMode)
        {
            await ExecuteAsync($"SET SESSION sql_mode = {Literal(mode)}", ct);
            _currentMode = mode;
        }

        var collation = step.Settings.Collation ?? _defaultCollation;
        if (!collation.Equals(_currentCollation, StringComparison.OrdinalIgnoreCase))
        {
            await ExecuteAsync($"SET SESSION collation_connection = {Literal(collation)}", ct);
            _currentCollation = collation;
        }
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!quiet)
        {
            Console.WriteLine(sql.EndsWith(';') ? sql : sql + ";");
            Console.Out.Flush();
        }
        await using var command = new MySqlCommand(sql, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(ct);
    }

    /// Removes the session modes that change how the SQL lexer reads quotes and backslashes.
    public static string ParserMode(string mode) => string.Join(',', SplitModes(mode)
        .Where(value => value is not ("ANSI" or "ANSI_QUOTES" or "NO_BACKSLASH_ESCAPES")));

    private static string[] SplitModes(string mode) =>
        mode.ToUpperInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Literal(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";
}
