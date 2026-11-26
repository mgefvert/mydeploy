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
            var text = (await output).TrimEnd();
            Assert.AreEqual(0, process.ExitCode, $"{executable} failed.\n{await error}\n{text}");
            return text;
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }
}
