using System.Diagnostics;
using System.Text;

namespace mydeploy.Tests;

[TestClass, TestCategory("MySql")]
public class SchemaGenerateTests
{
    private const string LoginPath = "root.local";
    private static readonly string Mysql = Environment.GetEnvironmentVariable("MYSQL_CLIENT") ?? "mysql";
    private static readonly string[] GroupedFiles =
    [
        "tables/accounts.sql", "tables/events.sql", "tables/tick`name.sql",
        "views/account_names.sql", "views/visible_names.sql",
        "procedures/accounts.sql", "functions/accounts.sql",
        "triggers/z_first.sql", "triggers/a_second.sql"
    ];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ExportsAndReplaysSchema()
    {
        var token = Guid.NewGuid().ToString("N");
        var source = $"mydeploy_test_{token}_source";
        var target = $"mydeploy_test_{token}_target";
        var project = Directory.CreateTempSubdirectory("mydeploy-test-");
        var grouped = Path.Combine(project.FullName, "grouped");
        var flat = Path.Combine(project.FullName, "flat");
        var replayed = Path.Combine(project.FullName, "replayed");
        var created = new List<string>();

        try
        {
            TestContext.WriteLine($"MySQL {await RunSqlAsync("SELECT VERSION();")}");
            foreach (var database in new[] { source, target })
            {
                await RunSqlAsync($"CREATE DATABASE {database} CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;");
                created.Add(database);
            }

            var fixture = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "schema.sql"));
            await RunSqlAsync(fixture, source);
            StringAssert.Contains(await ExportAsync(source, grouped, groupObjects: true), "9 written, 0 unchanged");
            CollectionAssert.AreEquivalent(GroupedFiles, GetSqlFiles(grouped));
            var unchanged = await PlanAsync(source, grouped);
            Assert.AreEqual(0, unchanged.Code, unchanged.Output + unchanged.Error);
            Assert.AreEqual("", unchanged.Output, unchanged.Output + unchanged.Error);
            StringAssert.Contains(unchanged.Error, "No schema changes.");

            var accountsPath = Path.Combine(grouped, "tables", "accounts.sql");
            var accountsSql = await File.ReadAllTextAsync(accountsPath);
            StringAssert.Contains(accountsSql, "AUTO_INCREMENT,");
            StringAssert.Contains(accountsSql, "AUTO_INCREMENT=987");
            StringAssert.Contains(accountsSql, "AUTO_INCREMENT=999");
            StringAssert.Contains(accountsSql, "KEY `by_event_and_name`");
            StringAssert.Contains(accountsSql, "FOREIGN KEY");
            Assert.IsFalse(accountsSql.Contains("AUTO_INCREMENT=700", StringComparison.Ordinal));

            var timestamp = File.GetLastWriteTimeUtc(accountsPath);
            await RunSqlAsync("INSERT INTO accounts(name) VALUES ('original');", source);
            StringAssert.Contains(await ExportAsync(source, grouped, groupObjects: true), "0 written, 9 unchanged");
            Assert.AreEqual(timestamp, File.GetLastWriteTimeUtc(accountsPath));

            var stalePath = Path.Combine(grouped, "views", "stale.sql");
            await File.WriteAllTextAsync(stalePath, "-- stale");
            await File.WriteAllTextAsync(accountsPath, "-- edited");
            var summary = await ExportAsync(source, grouped, groupObjects: true);
            StringAssert.Contains(summary, "1 written, 8 unchanged");
            StringAssert.Contains(summary, Path.Combine("views", "stale.sql"));
            Assert.AreEqual("-- stale", await File.ReadAllTextAsync(stalePath));
            Assert.AreEqual(accountsSql, await File.ReadAllTextAsync(accountsPath));

            StringAssert.Contains(await ExportAsync(source, flat, groupObjects: false), "9 written, 0 unchanged");
            CollectionAssert.AreEquivalent(new[]
            {
                "table.accounts.sql", "table.events.sql", "table.tick`name.sql",
                "view.account_names.sql", "view.visible_names.sql",
                "procedure.accounts.sql", "function.accounts.sql", "trigger.z_first.sql", "trigger.a_second.sql"
            }, GetSqlFiles(flat));

            // Replay tables before their dependents, with trigger statements in action order.
            var replay = new StringBuilder("SET FOREIGN_KEY_CHECKS = 0;\n");
            foreach (var file in GroupedFiles)
                replay.AppendLine(await File.ReadAllTextAsync(Path.Combine(grouped, file)));
            replay.AppendLine("SET FOREIGN_KEY_CHECKS = 1;");
            await RunSqlAsync(replay.ToString(), target);

            await ExportAsync(target, replayed, groupObjects: true);
            CollectionAssert.AreEquivalent(GroupedFiles, GetSqlFiles(replayed));
            foreach (var file in GroupedFiles)
            {
                CollectionAssert.AreEqual(await File.ReadAllBytesAsync(Path.Combine(grouped, file)),
                    await File.ReadAllBytesAsync(Path.Combine(replayed, file)), file);
            }

            var output = await RunSqlAsync("""
                INSERT INTO accounts(name) VALUES ('round trip');
                SELECT id, name FROM accounts;
                SELECT name FROM visible_names;
                SELECT accounts();
                CALL accounts();
                """, target);
            CollectionAssert.AreEqual(new[] { "1\tround trip12", "round trip12", "42",
                @"semicolon; dollar $$ and \ backslash", "1" }, output.Split('\n', StringSplitOptions.TrimEntries));
        }
        finally
        {
            try
            {
                foreach (var database in created)
                    await RunSqlAsync($"DROP DATABASE {database};");
            }
            finally
            {
                project.Delete(recursive: true);
            }
        }
    }

    private static string[] GetSqlFiles(string root) =>
        Directory.GetFiles(root, "*.sql", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .ToArray();

    [TestMethod]
    public async Task PlansMixedLayoutsAndCyclicForeignKeysWithoutApplying()
    {
        var schema = $"mydeploy_test_{Guid.NewGuid():N}_deploy";
        var project = Directory.CreateTempSubdirectory("mydeploy-plan-");
        await RunSqlAsync($"CREATE DATABASE {schema} CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;");
        try
        {
            Directory.CreateDirectory(Path.Combine(project.FullName, "tables"));
            Directory.CreateDirectory(Path.Combine(project.FullName, "other", "nested"));
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "MyTable.sql"), """
                CREATE TABLE accounts (id INT PRIMARY KEY, event_id INT,
                    CONSTRAINT fk_account_event FOREIGN KEY (event_id) REFERENCES events (id));
                CREATE VIEW account_ids AS SELECT id FROM accounts;
                DELIMITER //
                CREATE PROCEDURE active_accounts()
                BEGIN
                    SELECT 'semicolon; inside a routine';
                    SELECT id FROM account_ids;
                END//
                DELIMITER ;
                """);
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "tables", "events.sql"),
                "CREATE TABLE events (id INTEGER PRIMARY KEY, account_id INT);");
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "other", "nested", "mixed.SQL"), """
                # File paths and declaration order are unrelated to object dependencies.
                CREATE VIEW a_dependent AS SELECT id FROM account_ids;
                ALTER TABLE events ADD CONSTRAINT fk_event_account FOREIGN KEY (account_id) REFERENCES accounts (id);
                CREATE INDEX by_account ON events (account_id);
                CREATE TRIGGER two BEFORE INSERT ON accounts FOR EACH ROW SET NEW.id = NEW.id * 2;
                CREATE TRIGGER one BEFORE INSERT ON accounts FOR EACH ROW PRECEDES two SET NEW.id = NEW.id + 1;
                """);

            var preview = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(0, preview.Code, preview.Output + preview.Error);
            StringAssert.Contains(preview.Error, "No migration SQL was executed.");
            var sql = preview.Output;
            var tablesEnd = sql.IndexOf("CREATE TABLE `events`", StringComparison.Ordinal);
            var firstKey = sql.IndexOf(" ADD CONSTRAINT ", StringComparison.Ordinal);
            Assert.IsTrue(tablesEnd >= 0 && firstKey > tablesEnd);
            StringAssert.Contains(sql, "ALTER TABLE `accounts` ADD CONSTRAINT `fk_account_event`");
            StringAssert.Contains(sql, "ALTER TABLE `events` ADD CONSTRAINT `fk_event_account`");
            Assert.IsFalse(sql.Contains("FOREIGN_KEY_CHECKS", StringComparison.OrdinalIgnoreCase));
            Assert.IsTrue(sql.IndexOf("VIEW `account_ids`", StringComparison.Ordinal) <
                          sql.IndexOf("VIEW `a_dependent`", StringComparison.Ordinal));
            Assert.IsTrue(sql.IndexOf("TRIGGER `one`", StringComparison.Ordinal) <
                          sql.IndexOf("TRIGGER `two`", StringComparison.Ordinal));
            Assert.AreEqual("0", await RunSqlAsync("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE();", schema));

            var quiet = await PlanAsync(schema, project.FullName, "-q");
            Assert.AreEqual(0, quiet.Code, quiet.Output + quiet.Error);
            Assert.AreEqual("", quiet.Output);
            StringAssert.Contains(quiet.Error, "Dry run planned");
            Assert.AreEqual(sql, (await PlanAsync(schema, project.FullName)).Output);

            // The test invokes the mysql client to validate the preview. The deploy command only reads metadata.
            await RunSqlAsync(sql, schema);
            Assert.AreEqual("2", await RunSqlAsync("SELECT COUNT(*) FROM information_schema.referential_constraints WHERE constraint_schema = DATABASE();", schema));
            Assert.AreEqual("4", await RunSqlAsync("INSERT INTO accounts VALUES (1, NULL); SELECT id FROM a_dependent;", schema));
            var repeated = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(0, repeated.Code, repeated.Output + repeated.Error);
            Assert.AreEqual("", repeated.Output, repeated.Output + repeated.Error);
            StringAssert.Contains(repeated.Error, "No schema changes.");

            var addition = Path.Combine(project.FullName, "extra-object.sql");
            await File.WriteAllTextAsync(addition, "ALTER TABLE events ADD COLUMN label VARCHAR(20);");
            var alter = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(0, alter.Code, alter.Output + alter.Error);
            StringAssert.Contains(alter.Output, "ADD COLUMN `label` VARCHAR(20)");
            Assert.IsTrue(alter.Output.IndexOf("DROP FOREIGN KEY", StringComparison.Ordinal) <
                          alter.Output.IndexOf("ADD COLUMN", StringComparison.Ordinal));
            await RunSqlAsync(alter.Output, schema);
            var altered = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(0, altered.Code, altered.Output + altered.Error);
            StringAssert.Contains(altered.Error, "No schema changes.");

            File.Delete(addition);
            await RunSqlAsync("CREATE TABLE stale (id INT PRIMARY KEY);", schema);
            var destructive = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(2, destructive.Code, destructive.Output + destructive.Error);
            StringAssert.Contains(destructive.Output, "DROP TABLE `stale`;");
            StringAssert.Contains(destructive.Error, "Destructive step");
            var violent = await PlanAsync(schema, project.FullName, "--violent", "--quiet");
            Assert.AreEqual(0, violent.Code, violent.Output + violent.Error);
            Assert.AreEqual("", violent.Output);
            Assert.AreEqual("0", await RunSqlAsync("SELECT COUNT(*) FROM stale;", schema));

            await File.WriteAllTextAsync(Path.Combine(project.FullName, "invalid.sql"), "\nDROP TABLE accounts;");
            var rejected = await PlanAsync(schema, project.FullName);
            Assert.AreNotEqual(0, rejected.Code);
            StringAssert.Contains(rejected.Output + rejected.Error, "invalid.sql:2:");
        }
        finally
        {
            try { await RunSqlAsync($"DROP DATABASE {schema};"); }
            finally { project.Delete(recursive: true); }
        }
    }

    private static Task<(int Code, string Output, string Error)> PlanAsync(string database, string project, params string[] options) =>
        ReadProcessAsync("dotnet", [typeof(ConnectionArgs).Assembly.Location, "schema", "deploy",
            "--project", project, "--database", database, "--login-path", LoginPath, "--dry-run", .. options]);

    private static Task<string> ExportAsync(string database, string project, bool groupObjects)
    {
        var arguments = new List<string>
        {
            typeof(ConnectionArgs).Assembly.Location, "schema", "generate",
            "--project", project, "--database", database, "--login-path", LoginPath
        };
        if (groupObjects)
            arguments.Add("--group-objects");
        return RunAsync("dotnet", arguments);
    }

    private static Task<string> RunSqlAsync(string sql, string? database = null)
    {
        var arguments = new List<string>
        {
            "--no-defaults", $"--login-path={LoginPath}", "--default-character-set=utf8mb4",
            "--batch", "--skip-column-names", "--binary-mode", "--raw"
        };
        if (database != null)
            arguments.Add($"--database={database}");
        return RunAsync(Mysql, arguments, sql + "\n");
    }

    private static async Task<string> RunAsync(string executable, IEnumerable<string> arguments, string? input = null)
    {
        var (code, output, error) = await ReadProcessAsync(executable, arguments, input);
        Assert.AreEqual(0, code, $"{executable} failed.\n{error}\n{output}");
        return output;
    }

    private static async Task<(int Code, string Output, string Error)> ReadProcessAsync(
        string executable, IEnumerable<string> arguments, string? input = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = input != null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (input != null)
            start.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            if (input != null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token);
                process.StandardInput.Close();
            }

            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, (await output).TrimEnd(), (await error).TrimEnd());
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }
}
