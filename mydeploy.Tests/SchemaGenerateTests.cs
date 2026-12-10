using System.Diagnostics;
using System.Text;
using DotNetCommons.Security;
using MySql.Data.MySqlClient;

namespace mydeploy.Tests;

[TestClass, TestCategory("MySql")]
public class SchemaGenerateTests
{
    private const string LoginPath = "root.local";
    private static readonly string Mysql = Environment.GetEnvironmentVariable("MYSQL_CLIENT") ?? "mysql";
    internal static readonly string? Container = Environment.GetEnvironmentVariable("MYDEPLOY_TEST_CONTAINER");
    private static readonly string FixtureCollation = Container != null && Mysql == "mariadb"
        ? "utf8mb4_unicode_ci" : "utf8mb4_0900_ai_ci";
    private static readonly string[] ConnectionOptions = Container == null ? ["--login-path", LoginPath] :
        ["--server", "127.0.0.1", "--port", MatrixVariable("PORT"), "--user", "root", "--password", MatrixVariable("PASSWORD")];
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
            TestContext.WriteLine($"Server version {await RunSqlAsync("SELECT VERSION();")}");
            foreach (var database in new[] { source, target })
            {
                await RunSqlAsync($"CREATE DATABASE {database} CHARACTER SET utf8mb4 COLLATE {FixtureCollation};");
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
                var originalPath = Path.Combine(grouped, file);
                var replayedPath = Path.Combine(replayed, file);
                var originalBytes = await File.ReadAllBytesAsync(originalPath);
                var replayedBytes = await File.ReadAllBytesAsync(replayedPath);
                Assert.IsTrue(originalBytes.AsSpan().SequenceEqual(replayedBytes),
                    $"{file} differs after replay.\nOriginal:\n{Encoding.UTF8.GetString(originalBytes)}\nReplayed:\n{Encoding.UTF8.GetString(replayedBytes)}");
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
    public async Task RoundTripsNonDefaultCollationsAndDetectsRealChanges()
    {
        var token = Guid.NewGuid().ToString("N");
        var source = $"mydeploy_test_{token}_collation";
        var target = $"mydeploy_test_{token}_replayed";
        var project = Directory.CreateTempSubdirectory("mydeploy-collation-");
        var replayed = Directory.CreateTempSubdirectory("mydeploy-collation-replay-");
        var created = new List<string>();
        try
        {
            foreach (var database in new[] { source, target })
            {
                await RunSqlAsync($"CREATE DATABASE {database} CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;");
                created.Add(database);
            }
            await RunSqlAsync("""
                CREATE TABLE labels (
                    id INT PRIMARY KEY,
                    inherited_text VARCHAR(20),
                    binary_text VARCHAR(20) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin
                );
                INSERT INTO labels VALUES (1, 'a', 'b');
                """, source);
            await ExportAsync(source, project.FullName, groupObjects: true);

            var path = Path.Combine("tables", "labels.sql");
            var sourcePath = Path.Combine(project.FullName, path);
            var original = await File.ReadAllTextAsync(sourcePath);
            StringAssert.Contains(original, "utf8mb4_bin");
            StringAssert.Contains(original, "utf8mb4_unicode_ci");
            await RunSqlAsync(original, target);
            await ExportAsync(target, replayed.FullName, groupObjects: true);
            Assert.AreEqual(original, await File.ReadAllTextAsync(Path.Combine(replayed.FullName, path)));

            await File.WriteAllTextAsync(sourcePath, original.Replace("`inherited_text` varchar(20)",
                "`inherited_text` varchar(20) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci", StringComparison.Ordinal));
            var same = await PlanAsync(source, project.FullName);
            Assert.AreEqual(0, same.Code, same.Output + same.Error);
            Assert.AreEqual("", same.Output);

            await File.WriteAllTextAsync(sourcePath, original.Replace("`inherited_text` varchar(20)",
                "`inherited_text` varchar(20) COLLATE utf8mb4_bin", StringComparison.Ordinal)
                .Replace("COLLATE=utf8mb4_unicode_ci", "COLLATE=utf8mb4_bin", StringComparison.Ordinal));
            var change = await PlanAsync(source, project.FullName);
            Assert.AreEqual(2, change.Code, change.Output + change.Error);
            StringAssert.Contains(change.Output, "MODIFY COLUMN `inherited_text` varchar(20) COLLATE utf8mb4_bin");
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
                replayed.Delete(recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task PlansMixedLayoutsAndCyclicForeignKeysWithoutApplying()
    {
        var schema = $"mydeploy_test_{Guid.NewGuid():N}_deploy";
        var project = Directory.CreateTempSubdirectory("mydeploy-plan-");
        await RunSqlAsync($"CREATE DATABASE {schema} CHARACTER SET utf8mb4 COLLATE {FixtureCollation};");
        try
        {
            Directory.CreateDirectory(Path.Combine(project.FullName, "tables"));
            Directory.CreateDirectory(Path.Combine(project.FullName, "other", "nested"));
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "MyTable.sql"), """
                CREATE TABLE accounts (id INT PRIMARY KEY, event_id INT,
                    CONSTRAINT fk_account_event FOREIGN KEY (event_id) REFERENCES events (id));
                CREATE SQL SECURITY DEFINER VIEW account_ids AS SELECT id FROM accounts;
                SET SESSION sql_mode = 'ANSI_QUOTES,NO_BACKSLASH_ESCAPES';
                DELIMITER //
                CREATE PROCEDURE active_accounts()
                BEGIN
                    SELECT 'semicolon; inside a routine\body' AS "message";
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

            var applied = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(0, applied.Code, applied.Output + applied.Error);
            StringAssert.Contains(applied.Output, "CREATE TABLE `accounts`");
            StringAssert.Contains(applied.Output, "CREATE PROCEDURE `active_accounts`");
            Assert.IsFalse(applied.Output.Contains("DELIMITER", StringComparison.Ordinal));
            StringAssert.Contains(applied.Error, "Verified the target schema.");
            Assert.AreEqual("2", await RunSqlAsync("SELECT COUNT(*) FROM information_schema.referential_constraints WHERE constraint_schema = DATABASE();", schema));
            Assert.AreEqual("4", await RunSqlAsync("INSERT INTO accounts VALUES (1, NULL); SELECT id FROM a_dependent;", schema));
            Assert.AreEqual("semicolon; inside a routine\\body\n4", (await RunSqlAsync("CALL active_accounts();", schema)).Replace("\r\n", "\n"));
            var repeated = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(0, repeated.Code, repeated.Output + repeated.Error);
            Assert.AreEqual("", repeated.Output, repeated.Output + repeated.Error);
            StringAssert.Contains(repeated.Error, "No schema changes.");

            var addition = Path.Combine(project.FullName, "extra-object.sql");
            await File.WriteAllTextAsync(addition, "ALTER TABLE events ADD COLUMN label VARCHAR(20), ADD COLUMN rank_no INT NOT NULL DEFAULT 0;");
            var alter = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(0, alter.Code, alter.Output + alter.Error);
            StringAssert.Contains(alter.Output, "ADD COLUMN `label` VARCHAR(20)");
            Assert.IsFalse(alter.Output.Contains("DROP FOREIGN KEY", StringComparison.Ordinal));
            var quietApply = await DeployAsync(schema, project.FullName, "-q");
            Assert.AreEqual(0, quietApply.Code, quietApply.Output + quietApply.Error);
            Assert.AreEqual("", quietApply.Output);
            StringAssert.Contains(quietApply.Error, "Verified the target schema.");
            var altered = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(0, altered.Code, altered.Output + altered.Error);
            StringAssert.Contains(altered.Error, "No schema changes.");

            File.Delete(addition);
            await RunSqlAsync("CREATE TABLE stale (id INT PRIMARY KEY); INSERT INTO stale VALUES (42);", schema);
            var preserve = await PlanAsync(schema, project.FullName, "--violent");
            Assert.AreEqual(0, preserve.Code, preserve.Output + preserve.Error);
            Assert.IsFalse(preserve.Output.Contains("DROP TABLE", StringComparison.Ordinal));
            var destructive = await PlanAsync(schema, project.FullName, "--remove-missing-objects");
            Assert.AreEqual(2, destructive.Code, destructive.Output + destructive.Error);
            StringAssert.Contains(destructive.Output, "DROP TABLE `stale`;");
            StringAssert.Contains(destructive.Error, "Destructive step");
            var violentPreview = await PlanAsync(schema, project.FullName, "--remove-missing-objects", "--violent", "--quiet");
            Assert.AreEqual(0, violentPreview.Code, violentPreview.Output + violentPreview.Error);
            Assert.AreEqual("", violentPreview.Output);

            await File.WriteAllTextAsync(addition, "CREATE TABLE fresh (id INT PRIMARY KEY);");
            var blocked = await DeployAsync(schema, project.FullName, "--remove-missing-objects");
            Assert.AreEqual(2, blocked.Code, blocked.Output + blocked.Error);
            StringAssert.Contains(blocked.Output, "DROP TABLE `stale`;");
            StringAssert.Contains(blocked.Error, "No migration SQL was executed.");
            Assert.AreEqual("42", await RunSqlAsync("SELECT id FROM stale;", schema));
            Assert.AreEqual("0", await RunSqlAsync("""
                SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'fresh';
                """, schema));

            var defaultDeploy = await DeployAsync(schema, project.FullName, "--quiet");
            Assert.AreEqual(0, defaultDeploy.Code, defaultDeploy.Output + defaultDeploy.Error);
            Assert.AreEqual("42", await RunSqlAsync("SELECT id FROM stale;", schema));
            Assert.AreEqual("0", await RunSqlAsync("SELECT COUNT(*) FROM fresh;", schema));

            var violent = await DeployAsync(schema, project.FullName, "--remove-missing-objects", "--violent", "--quiet");
            Assert.AreEqual(0, violent.Code, violent.Output + violent.Error);
            Assert.AreEqual("", violent.Output);
            Assert.AreEqual("fresh", await RunSqlAsync("""
                SELECT table_name FROM information_schema.tables
                WHERE table_schema = DATABASE() AND table_name IN ('fresh', 'stale');
                """, schema));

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

    [TestMethod]
    public async Task LeavesDependenciesAndUnmanagedTriggerOrderInPlace()
    {
        var schema = $"mydeploy_test_{Guid.NewGuid():N}_dependencies";
        var project = Directory.CreateTempSubdirectory("mydeploy-dependencies-");
        await RunSqlAsync($"CREATE DATABASE {schema};");
        try
        {
            await RunSqlAsync("""
                CREATE TABLE parents (id INT PRIMARY KEY);
                CREATE TABLE items (
                    id INT PRIMARY KEY, parent_id INT COMMENT 'before',
                    CONSTRAINT fk_parent FOREIGN KEY (parent_id) REFERENCES parents (id)
                );
                CREATE VIEW item_ids AS SELECT id FROM items;
                CREATE TRIGGER chosen BEFORE INSERT ON items FOR EACH ROW SET NEW.id = NEW.id + 1;
                CREATE TRIGGER server_anchor BEFORE INSERT ON items FOR EACH ROW SET NEW.id = NEW.id * 2;
                """, schema);
            var path = Path.Combine(project.FullName, "schema.sql");
            const string local = """
                CREATE TABLE items (
                    id INT PRIMARY KEY, parent_id INT COMMENT 'after',
                    CONSTRAINT fk_parent FOREIGN KEY (parent_id) REFERENCES parents (id)
                );
                CREATE VIEW item_ids AS SELECT id FROM items;
                CREATE TRIGGER chosen BEFORE INSERT ON items FOR EACH ROW PRECEDES server_anchor SET NEW.id = NEW.id + 1;
                """;
            await File.WriteAllTextAsync(path, local);

            var exact = await PlanAsync(schema, project.FullName, "--remove-missing-objects");
            Assert.AreEqual(1, exact.Code, exact.Output + exact.Error);
            StringAssert.Contains(exact.Error, "Referenced table 'parents' is undeclared.");
            var preview = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(0, preview.Code, preview.Output + preview.Error);
            Assert.AreEqual("ALTER TABLE `items`\n  MODIFY COLUMN `parent_id` INT COMMENT 'after';",
                preview.Output.Replace("\r\n", "\n", StringComparison.Ordinal));

            var applied = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(0, applied.Code, applied.Output + applied.Error);
            Assert.AreEqual("4", await RunSqlAsync("INSERT INTO items VALUES (1, NULL); SELECT id FROM item_ids;", schema));

            await File.WriteAllTextAsync(path, local.Replace(
                "PRECEDES server_anchor SET NEW.id = NEW.id + 1", "FOLLOWS server_anchor SET NEW.id = NEW.id + 2",
                StringComparison.Ordinal));
            var reordered = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(0, reordered.Code, reordered.Output + reordered.Error);
            StringAssert.Contains(reordered.Output, "DROP TRIGGER `chosen`;");
            StringAssert.Contains(reordered.Output, "FOLLOWS `server_anchor`");
            Assert.IsFalse(reordered.Output.Contains("DROP TRIGGER `server_anchor`", StringComparison.Ordinal));
            Assert.AreEqual("8", await RunSqlAsync("INSERT INTO items VALUES (3, NULL); SELECT MAX(id) FROM item_ids;", schema));
        }
        finally
        {
            try { await RunSqlAsync($"DROP DATABASE {schema};"); }
            finally { project.Delete(recursive: true); }
        }
    }

    [TestMethod]
    public async Task OnlyRebuildsForeignKeysWhoseDependenciesChange()
    {
        var schema = $"mydeploy_test_{Guid.NewGuid():N}_fkcols";
        var project = Directory.CreateTempSubdirectory("mydeploy-fkcols-");
        await RunSqlAsync($"CREATE DATABASE {schema};");
        try
        {
            const string original = """
                CREATE TABLE parents (id SMALLINT PRIMARY KEY);
                CREATE TABLE items (id INT PRIMARY KEY, parent_id SMALLINT,
                    CONSTRAINT fk_parent FOREIGN KEY (parent_id) REFERENCES parents (id));
                """;
            await RunSqlAsync(original + "\nINSERT INTO parents VALUES (7); INSERT INTO items VALUES (1, 7);", schema);
            var path = Path.Combine(project.FullName, "schema.sql");
            await File.WriteAllTextAsync(path, "CREATE TABLE parents (id INT PRIMARY KEY);");
            var blocked = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(1, blocked.Code, blocked.Output + blocked.Error);
            StringAssert.Contains(blocked.Error, "outside the project");
            Assert.AreEqual("", blocked.Output);

            await File.WriteAllTextAsync(path, original.Replace("SMALLINT", "INT", StringComparison.Ordinal));
            var preview = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(0, preview.Code, preview.Output + preview.Error);
            StringAssert.Contains(preview.Output, "DROP FOREIGN KEY `fk_parent`;");
            var alter = preview.Output.IndexOf("MODIFY COLUMN", StringComparison.Ordinal);
            Assert.IsTrue(preview.Output.IndexOf("DROP FOREIGN KEY", StringComparison.Ordinal) < alter);
            Assert.IsTrue(alter < preview.Output.IndexOf("ADD CONSTRAINT", StringComparison.Ordinal));
            var applied = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(0, applied.Code, applied.Output + applied.Error);
            Assert.AreEqual("7", await RunSqlAsync("SELECT parent_id FROM items;", schema));
            Assert.AreEqual("fk_parent", await RunSqlAsync("""
                SELECT constraint_name FROM information_schema.referential_constraints WHERE constraint_schema = DATABASE();
                """, schema));
        }
        finally
        {
            try { await RunSqlAsync($"DROP DATABASE {schema};"); }
            finally { project.Delete(recursive: true); }
        }
    }

    [TestMethod]
    public async Task AppliesValuePreservingChangesToPopulatedTablesWithoutViolent()
    {
        var schema = $"mydeploy_test_{Guid.NewGuid():N}_safe";
        var project = Directory.CreateTempSubdirectory("mydeploy-safe-");
        await RunSqlAsync($"CREATE DATABASE {schema};");
        try
        {
            await RunSqlAsync("""
                CREATE TABLE parents (id INT PRIMARY KEY);
                INSERT INTO parents VALUES (1);
                CREATE TABLE items (
                    id INT PRIMARY KEY, alternate INT, relax INT NOT NULL, tighten INT,
                    note VARCHAR(20) DEFAULT 'old' COMMENT 'old comment',
                    default_only INT DEFAULT 1, count_value SMALLINT UNSIGNED, name VARCHAR(8),
                    amount DECIMAL(6,2), parent_id INT, tag INT,
                    UNIQUE KEY ux_tag (tag), KEY idx_old (relax),
                    CONSTRAINT check_tag CHECK (tag > 0),
                    CONSTRAINT fk_items_parent FOREIGN KEY (parent_id) REFERENCES parents (id)
                );
                INSERT INTO items VALUES (1, 11, 12, 13, 'existing', 14, 65000, 'short', 9999.25, 1, 15);
                CREATE VIEW old_view AS SELECT id FROM items;
                CREATE PROCEDURE old_proc() SELECT 1;
                CREATE TRIGGER old_trigger BEFORE INSERT ON items FOR EACH ROW SET NEW.tag = NEW.tag;
                """, schema);
            var rows = await RunSqlAsync("SELECT * FROM items;", schema);
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "schema.sql"), """
                CREATE TABLE parents (id INT PRIMARY KEY);
                CREATE TABLE items (
                    id INT NOT NULL, alternate INT, relax INT DEFAULT 4, tighten INT NOT NULL,
                    note VARCHAR(20) COMMENT 'Bob''s comment' DEFAULT 'new',
                    default_only INT, count_value INT UNSIGNED, name VARCHAR(40),
                    amount DECIMAL(9,3), parent_id INT, tag INT,
                    PRIMARY KEY (alternate), UNIQUE KEY ux_parent_tag (parent_id, tag), KEY idx_new (relax, tag)
                );
                """);

            var preview = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(0, preview.Code, preview.Output + preview.Error);
            StringAssert.Contains(preview.Output, "DROP PRIMARY KEY");
            StringAssert.Contains(preview.Output, "DROP FOREIGN KEY");
            StringAssert.Contains(preview.Output, Mysql == "mariadb" ? "DROP CONSTRAINT" : "DROP CHECK");
            Assert.IsFalse(preview.Error.Contains("Destructive step", StringComparison.Ordinal));

            var applied = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(0, applied.Code, applied.Output + applied.Error);
            StringAssert.Contains(applied.Error, "Verified the target schema.");
            var after = await RunSqlAsync("SELECT * FROM items;", schema);
            // DECIMAL is rendered with the new scale. Its numeric value stays the same.
            Assert.AreEqual(rows.Replace("9999.25\t", "9999.250\t", StringComparison.Ordinal), after);
            Assert.AreEqual("Bob's comment", await RunSqlAsync("""
                SELECT column_comment FROM information_schema.columns
                WHERE table_schema = DATABASE() AND table_name = 'items' AND column_name = 'note';
                """, schema));
            Assert.AreEqual("alternate", await RunSqlAsync("""
                SELECT column_name FROM information_schema.statistics
                WHERE table_schema = DATABASE() AND table_name = 'items' AND index_name = 'PRIMARY';
                """, schema));

            Assert.AreEqual("1", await RunSqlAsync("SELECT COUNT(*) FROM old_view;", schema));
            Assert.AreEqual("1", await RunSqlAsync("CALL old_proc();", schema));
            Assert.AreEqual("old_trigger", await RunSqlAsync("""
                SELECT trigger_name FROM information_schema.triggers WHERE trigger_schema = DATABASE();
                """, schema));
            var exact = await DeployAsync(schema, project.FullName, "--remove-missing-objects");
            Assert.AreEqual(0, exact.Code, exact.Output + exact.Error);
            StringAssert.Contains(exact.Output, "DROP VIEW `old_view`;");
            StringAssert.Contains(exact.Output, "DROP PROCEDURE `old_proc`;");
            StringAssert.Contains(exact.Output, "DROP TRIGGER `old_trigger`;");
        }
        finally
        {
            try { await RunSqlAsync($"DROP DATABASE {schema};"); }
            finally { project.Delete(recursive: true); }
        }
    }

    [TestMethod]
    public async Task RenamesIndexesInPlace()
    {
        var schema = $"mydeploy_test_{Guid.NewGuid():N}_rename";
        var project = Directory.CreateTempSubdirectory("mydeploy-rename-");
        await RunSqlAsync($"CREATE DATABASE {schema};");
        try
        {
            await RunSqlAsync("""
                CREATE TABLE parents (id INT PRIMARY KEY);
                INSERT INTO parents VALUES (1);
                CREATE TABLE items (
                    id INT PRIMARY KEY, parent_id INT, code INT, a INT, b INT, x INT, y INT,
                    UNIQUE KEY ux_code_old (code), KEY idx_ab_old (a, b), KEY idx_parent_old (parent_id),
                    KEY idx_x (x), KEY idx_y (y),
                    CONSTRAINT fk_items_parent FOREIGN KEY (parent_id) REFERENCES parents (id)
                );
                INSERT INTO items VALUES (1, 1, 10, 1, 2, 3, 4);
                """, schema);
            // Renamed indexes keep their definitions. idx_x and idx_y swap columns, so they are rebuilt instead.
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "schema.sql"), """
                CREATE TABLE parents (id INT PRIMARY KEY);
                CREATE TABLE items (
                    id INT PRIMARY KEY, parent_id INT, code BIGINT, a INT, b INT, x INT, y INT,
                    UNIQUE KEY ux_code (code), KEY idx_ab (a, b), KEY idx_parent (parent_id),
                    KEY idx_x (y), KEY idx_y (x),
                    CONSTRAINT fk_items_parent FOREIGN KEY (parent_id) REFERENCES parents (id)
                );
                """);

            var preview = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(0, preview.Code, preview.Output + preview.Error);
            StringAssert.Contains(preview.Output, "RENAME INDEX `ux_code_old` TO `ux_code`");
            StringAssert.Contains(preview.Output, "RENAME INDEX `idx_ab_old` TO `idx_ab`");
            StringAssert.Contains(preview.Output, "RENAME INDEX `idx_parent_old` TO `idx_parent`");
            StringAssert.Contains(preview.Output, "DROP INDEX `idx_x`");
            Assert.IsFalse(preview.Output.Contains("DROP INDEX `ux_code_old`", StringComparison.Ordinal));
            Assert.IsFalse(preview.Output.Contains("DROP FOREIGN KEY", StringComparison.Ordinal));
            Assert.IsFalse(preview.Output.Contains("ADD UNIQUE KEY `ux_code`", StringComparison.Ordinal));
            Assert.IsFalse(preview.Output.Contains("ADD KEY `idx_ab`", StringComparison.Ordinal));

            var applied = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(0, applied.Code, applied.Output + applied.Error);
            StringAssert.Contains(applied.Error, "Verified the target schema.");
            var indexes = (await RunSqlAsync("""
                SELECT DISTINCT index_name FROM information_schema.statistics
                WHERE table_schema = DATABASE() AND table_name = 'items';
                """, schema)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            CollectionAssert.AreEquivalent(new[] { "PRIMARY", "idx_ab", "idx_parent", "idx_x", "idx_y", "ux_code" }, indexes);
        }
        finally
        {
            try { await RunSqlAsync($"DROP DATABASE {schema};"); }
            finally { project.Delete(recursive: true); }
        }
    }

    [TestMethod]
    public async Task EmptyTablesAllowNarrowingAndDropsWithoutViolent()
    {
        var schema = $"mydeploy_test_{Guid.NewGuid():N}_empty";
        var project = Directory.CreateTempSubdirectory("mydeploy-empty-");
        await RunSqlAsync($"CREATE DATABASE {schema};");
        try
        {
            await RunSqlAsync("""
                CREATE TABLE parents (id INT PRIMARY KEY);
                CREATE TABLE items (
                    id INT PRIMARY KEY, parent_id INT, keep_text VARCHAR(50), old_value INT,
                    CONSTRAINT fk_items_parent FOREIGN KEY (parent_id) REFERENCES parents (id)
                );
                CREATE TABLE obsolete (id INT PRIMARY KEY);
                INSERT INTO items (id, keep_text, old_value) VALUES (1, 'short', 12);
                """, schema);
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "schema.sql"), """
                CREATE TABLE parents (id INT PRIMARY KEY);
                CREATE TABLE items (id INT PRIMARY KEY, parent_id INT, keep_text VARCHAR(10));
                """);

            var populated = await DeployAsync(schema, project.FullName, "-q");
            Assert.AreEqual(2, populated.Code, populated.Output + populated.Error);
            StringAssert.Contains(populated.Error, "requires --violent");
            Assert.AreEqual("12", await RunSqlAsync("SELECT old_value FROM items;", schema));
            Assert.AreEqual("items\nobsolete\nparents", (await RunSqlAsync("SHOW TABLES;", schema)).Replace("\r\n", "\n"));

            await RunSqlAsync("DELETE FROM items;", schema);
            var preview = await PlanAsync(schema, project.FullName, "--remove-missing-objects");
            Assert.AreEqual(0, preview.Code, preview.Output + preview.Error);
            StringAssert.Contains(preview.Output, "DROP TABLE `obsolete`;");
            StringAssert.Contains(preview.Output, "DROP COLUMN `old_value`");
            StringAssert.Contains(preview.Output, "MODIFY COLUMN `keep_text` VARCHAR(10)");
            Assert.IsFalse(preview.Output.Contains("LOCK TABLES", StringComparison.Ordinal));
            Assert.AreEqual("items\nobsolete\nparents", (await RunSqlAsync("SHOW TABLES;", schema)).Replace("\r\n", "\n"));

            var applied = await DeployAsync(schema, project.FullName, "--remove-missing-objects");
            Assert.AreEqual(0, applied.Code, applied.Output + applied.Error);
            StringAssert.Contains(applied.Output, "LOCK TABLES `items` WRITE;");
            StringAssert.Contains(applied.Output, "DROP FOREIGN KEY `fk_items_parent`;");
            StringAssert.Contains(applied.Output, "UNLOCK TABLES;");
            Assert.AreEqual("items\nparents", (await RunSqlAsync("SHOW TABLES;", schema)).Replace("\r\n", "\n"));
            Assert.AreEqual("10", await RunSqlAsync("""
                SELECT character_maximum_length FROM information_schema.columns
                WHERE table_schema = DATABASE() AND table_name = 'items' AND column_name = 'keep_text';
                """, schema));
        }
        finally
        {
            try { await RunSqlAsync($"DROP DATABASE {schema};"); }
            finally { project.Delete(recursive: true); }
        }
    }

    [TestMethod]
    [DataRow(false, 2, "now contains data", "DROP COLUMN", "23")]
    [DataRow(true, 1, "contains NULL values", "ADD PRIMARY KEY", "null")]
    public async Task RechecksRowsAfterWaitingForAConcurrentWriter(bool addPrimaryKey, int exitCode, string error, string ddl,
        string preservedValue)
    {
        var schema = $"mydeploy_test_{Guid.NewGuid():N}_writer";
        var project = Directory.CreateTempSubdirectory("mydeploy-writer-");
        await RunSqlAsync($"CREATE DATABASE {schema};");
        try
        {
            await RunSqlAsync("CREATE TABLE items (id INT PRIMARY KEY, old_value INT);", schema);
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "schema.sql"), addPrimaryKey
                ? "CREATE TABLE items (id INT NOT NULL, old_value INT, PRIMARY KEY (old_value));"
                : "CREATE TABLE items (id INT PRIMARY KEY);");
            await using var writer = new MySqlConnection(TestConnectionString(schema));
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using var insert = new MySqlCommand("INSERT INTO items VALUES (1, @value)", writer, transaction);
            insert.Parameters.AddWithValue("@value", addPrimaryKey ? DBNull.Value : (object)23);
            await insert.ExecuteNonQueryAsync();

            var deploy = DeployAsync(schema, project.FullName);
            await using var observe = new MySqlCommand("""
                SELECT 1 FROM information_schema.processlist
                WHERE db = DATABASE() AND info = 'LOCK TABLES `items` WRITE' LIMIT 1
                """, writer, transaction);
            var deadline = Stopwatch.StartNew();
            var waitingForLock = false;
            while (!deploy.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (await observe.ExecuteScalarAsync() != null)
                {
                    waitingForLock = true;
                    break;
                }
                await Task.Delay(50);
            }
            await transaction.CommitAsync();
            var blocked = await deploy;

            Assert.IsTrue(waitingForLock, blocked.Output + blocked.Error);
            Assert.AreEqual(exitCode, blocked.Code, blocked.Output + blocked.Error);
            StringAssert.Contains(blocked.Error, error);
            Assert.IsFalse(blocked.Output.Contains(ddl, StringComparison.Ordinal));
            Assert.AreEqual(preservedValue, await RunSqlAsync("SELECT IFNULL(CAST(old_value AS CHAR), 'null') FROM items;", schema));
        }
        finally
        {
            try { await RunSqlAsync($"DROP DATABASE {schema};"); }
            finally { project.Delete(recursive: true); }
        }
    }

    [TestMethod]
    public async Task PreflightRejectsDuplicateOrOrphanedDataBeforeAnyDdl()
    {
        var schema = $"mydeploy_test_{Guid.NewGuid():N}_preflight";
        var project = Directory.CreateTempSubdirectory("mydeploy-preflight-");
        await RunSqlAsync($"CREATE DATABASE {schema};");
        try
        {
            const string existing = """
                CREATE TABLE parents (id INT PRIMARY KEY);
                CREATE TABLE records (id INT PRIMARY KEY, parent_id INT, code VARCHAR(10));
                """;
            await RunSqlAsync(existing + "\nINSERT INTO records VALUES (1, 99, 'same'), (2, NULL, 'same');", schema);
            var files = Path.Combine(project.FullName, "schema.sql");
            const string wouldCreate = "\nCREATE TABLE before_records (id INT PRIMARY KEY);\n";
            await File.WriteAllTextAsync(files, existing + wouldCreate + "CREATE UNIQUE INDEX code_unique ON records (code);");
            var duplicate = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(1, duplicate.Code, duplicate.Output + duplicate.Error);
            StringAssert.Contains(duplicate.Error, "duplicate values for key");
            Assert.AreEqual("", duplicate.Output);

            await File.WriteAllTextAsync(files, existing + wouldCreate +
                "ALTER TABLE records ADD CONSTRAINT fk_parent FOREIGN KEY (parent_id) REFERENCES parents (id);");
            var orphan = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(1, orphan.Code, orphan.Output + orphan.Error);
            StringAssert.Contains(orphan.Error, "violate foreign key");
            Assert.AreEqual("", orphan.Output);

            await File.WriteAllTextAsync(files,
                existing.Replace("parent_id INT,", "parent_id INT NOT NULL DEFAULT 0,", StringComparison.Ordinal) + wouldCreate);
            var nulls = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(1, nulls.Code, nulls.Output + nulls.Error);
            StringAssert.Contains(nulls.Error, "contains NULL values");
            Assert.AreEqual("", nulls.Output);
            var violent = await DeployAsync(schema, project.FullName, "--violent");
            Assert.AreEqual(1, violent.Code, violent.Output + violent.Error);
            StringAssert.Contains(violent.Error, "contains NULL values");
            Assert.AreEqual("1", await RunSqlAsync("SELECT COUNT(*) FROM records WHERE parent_id IS NULL;", schema));

            await File.WriteAllTextAsync(files, existing.Replace(
                "id INT PRIMARY KEY, parent_id INT, code VARCHAR(10)", "id INT NOT NULL, parent_id INT, code VARCHAR(10), PRIMARY KEY (parent_id)",
                StringComparison.Ordinal) + wouldCreate);
            var primary = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(1, primary.Code, primary.Output + primary.Error);
            StringAssert.Contains(primary.Error, "contains NULL values");
            Assert.AreEqual("id", await RunSqlAsync("""
                SELECT column_name FROM information_schema.statistics
                WHERE table_schema = DATABASE() AND table_name = 'records' AND index_name = 'PRIMARY';
                """, schema));
            Assert.AreEqual("0", await RunSqlAsync("""
                SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'before_records';
                """, schema));
        }
        finally
        {
            try { await RunSqlAsync($"DROP DATABASE {schema};"); }
            finally { project.Delete(recursive: true); }
        }
    }

    [TestMethod]
    public async Task ReportsPartialApplicationAndReplansOnRetry()
    {
        var schema = $"mydeploy_test_{Guid.NewGuid():N}_retry";
        var project = Directory.CreateTempSubdirectory("mydeploy-retry-");
        await RunSqlAsync($"CREATE DATABASE {schema};");
        try
        {
            var file = Path.Combine(project.FullName, "objects.sql");
            const string sql = "CREATE TABLE objects (id INT PRIMARY KEY);\nCREATE VIEW projected AS SELECT missing FROM objects;\n";
            await File.WriteAllTextAsync(file, sql);
            var failed = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(1, failed.Code, failed.Output + failed.Error);
            StringAssert.Contains(failed.Output, "CREATE VIEW `projected` AS SELECT missing FROM objects;");
            StringAssert.Contains(failed.Error, "1 of 2 migration statements completed.");
            Assert.AreEqual("objects", await RunSqlAsync("SHOW TABLES;", schema));

            await File.WriteAllTextAsync(file, sql.Replace("SELECT missing", "SELECT id", StringComparison.Ordinal));
            var retried = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(0, retried.Code, retried.Output + retried.Error);
            Assert.IsFalse(retried.Output.Contains("CREATE TABLE", StringComparison.Ordinal));
            StringAssert.Contains(retried.Error, "Applied 1 migration statements. Verified");
        }
        finally
        {
            try { await RunSqlAsync($"DROP DATABASE {schema};"); }
            finally { project.Delete(recursive: true); }
        }
    }

    [TestMethod]
    public async Task DeployScriptsRunAroundSchemaChangesOnly()
    {
        var schema = $"mydeploy_test_{Guid.NewGuid():N}_scripts";
        var project = Directory.CreateTempSubdirectory("mydeploy-scripts-");
        await RunSqlAsync($"CREATE DATABASE {schema};");
        try
        {
            await RunSqlAsync("""
                CREATE TABLE people (id INT PRIMARY KEY, fullname VARCHAR(50));
                INSERT INTO people VALUES (1, 'Ada Lovelace');
                """, schema);
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "schema.sql"),
                "CREATE TABLE people (id INT PRIMARY KEY, name VARCHAR(50), first VARCHAR(20));");
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "predeploy.sql"),
                "ALTER TABLE people RENAME COLUMN fullname TO name;");
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "postdeploy.sql"), """
                SET @separator = ' ';
                UPDATE people SET first = SUBSTRING_INDEX(name, @separator, 1);
                """);

            // The preview plans against the current schema. The rename in predeploy.sql is not simulated.
            var preview = await PlanAsync(schema, project.FullName, "-q");
            Assert.AreEqual(2, preview.Code, preview.Output + preview.Error);
            StringAssert.Contains(preview.Error, "predeploy.sql would run first (1 statement)");
            StringAssert.Contains(preview.Error, "postdeploy.sql would run last (2 statements)");
            Assert.AreEqual("1\tAda Lovelace", await RunSqlAsync("SELECT * FROM people;", schema));

            var applied = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(0, applied.Code, applied.Output + applied.Error);
            StringAssert.Contains(applied.Error, "Running predeploy.sql (1 statement).");
            StringAssert.Contains(applied.Error, "Applied 1 migration statements. Verified the target schema.");
            StringAssert.Contains(applied.Error, "Running postdeploy.sql (2 statements).");
            StringAssert.Contains(applied.Output, "RENAME COLUMN fullname TO name;");
            StringAssert.Contains(applied.Output, "ADD COLUMN `first`");
            Assert.AreEqual("1\tAda Lovelace\tAda", await RunSqlAsync("SELECT * FROM people;", schema));

            var unchanged = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(0, unchanged.Code, unchanged.Output + unchanged.Error);
            StringAssert.Contains(unchanged.Error, "No schema changes. Skipping predeploy.sql and postdeploy.sql.");
            Assert.AreEqual("", unchanged.Output);

            // Forced scripts run again. This predeploy.sql is not written to be repeated.
            var forced = await DeployAsync(schema, project.FullName, "--force-scripts");
            Assert.AreEqual(1, forced.Code, forced.Output + forced.Error);
            StringAssert.Contains(forced.Error, "predeploy.sql:1:");
            StringAssert.Contains(forced.Error, "predeploy.sql failed. No migration SQL was executed.");

            var export = await ExportAsync(schema, project.FullName, groupObjects: false);
            Assert.IsFalse(export.Contains("predeploy.sql", StringComparison.Ordinal), export);
            Assert.IsFalse(export.Contains("postdeploy.sql", StringComparison.Ordinal), export);
        }
        finally
        {
            try { await RunSqlAsync($"DROP DATABASE {schema};"); }
            finally { project.Delete(recursive: true); }
        }
    }

    [TestMethod]
    public async Task PreviewStillWorksWhenAnotherSessionHoldsTheDeploymentLock()
    {
        var schema = $"mydeploy_test_{Guid.NewGuid():N}_lock";
        var project = Directory.CreateTempSubdirectory("mydeploy-lock-");
        await RunSqlAsync($"CREATE DATABASE {schema};");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "objects.sql"), "CREATE TABLE items (id INT PRIMARY KEY);");
            var options = new MySqlConnectionStringBuilder(TestConnectionString(schema))
            {
                Pooling = false
            };
            await using var connection = new MySqlConnection(options.ConnectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand("""
                SELECT GET_LOCK(CONCAT('mydeploy:', LEFT(SHA2(
                    IF(@@lower_case_table_names = 0, DATABASE(), UPPER(DATABASE())), 256), 55)), 0);
                """, connection);
            Assert.AreEqual(1, Convert.ToInt32(await command.ExecuteScalarAsync()));

            var preview = await PlanAsync(schema, project.FullName);
            Assert.AreEqual(0, preview.Code, preview.Output + preview.Error);
            StringAssert.Contains(preview.Output, "CREATE TABLE");
            var blocked = await DeployAsync(schema, project.FullName);
            Assert.AreEqual(1, blocked.Code, blocked.Output + blocked.Error);
            StringAssert.Contains(blocked.Error, "Could not acquire the deployment lock");
            Assert.AreEqual("", blocked.Output);
            Assert.AreEqual("", await RunSqlAsync("SHOW TABLES;", schema));
        }
        finally
        {
            try { await RunSqlAsync($"DROP DATABASE {schema};"); }
            finally { project.Delete(recursive: true); }
        }
    }

    private static Task<(int Code, string Output, string Error)> PlanAsync(string database, string project, params string[] options) =>
        DeployAsync(database, project, ["--dry-run", .. options]);

    private static Task<(int Code, string Output, string Error)> DeployAsync(string database, string project, params string[] options) =>
        ReadProcessAsync("dotnet", [typeof(ConnectionArgs).Assembly.Location, "schema", "deploy",
            "--project", project, "--database", database, .. ConnectionOptions, .. options]);

    private static Task<string> ExportAsync(string database, string project, bool groupObjects)
    {
        List<string> arguments =
        [
            typeof(ConnectionArgs).Assembly.Location, "schema", "generate",
            "--project", project, "--database", database, .. ConnectionOptions
        ];
        if (groupObjects)
            arguments.Add("--group-objects");
        return RunAsync("dotnet", arguments);
    }

    internal static Task<string> RunSqlAsync(string sql, string? database = null)
    {
        List<string> arguments =
        [
            "--no-defaults", "--default-character-set=utf8mb4",
            "--batch", "--skip-column-names", "--binary-mode", "--raw"
        ];
        if (database != null)
            arguments.Add($"--database={database}");

        if (Container == null)
        {
            arguments.Insert(1, $"--login-path={LoginPath}");
            return RunAsync(Mysql, arguments, sql + "\n");
        }
        return RunAsync("docker", ["exec", "-i", "-e", $"MYSQL_PWD={MatrixVariable("PASSWORD")}", Container, Mysql,
            .. arguments, "--user=root"], sql + "\n");
    }

    private static string TestConnectionString(string database) =>
        MySqlConnectionOptions.Build(Container == null
            ? new ConnectionArgs { Database = database, Connection = LoginPath }
            : new ConnectionArgs
            {
                Database = database, User = "root", Server = "127.0.0.1",
                Port = int.Parse(MatrixVariable("PORT"), System.Globalization.CultureInfo.InvariantCulture),
                Password = MatrixVariable("PASSWORD")
            }, new MySqlCnfReader());

    private static string MatrixVariable(string name) =>
        Environment.GetEnvironmentVariable($"MYDEPLOY_TEST_{name}") ??
        throw new InvalidOperationException($"The database matrix must supply MYDEPLOY_TEST_{name}.");

    private static async Task<string> RunAsync(string executable, IEnumerable<string> arguments, string? input = null)
    {
        var (code, output, error) = await ReadProcessAsync(executable, arguments, input);
        Assert.AreEqual(0, code, $"{executable} failed.\n{error}\n{output}");
        return output;
    }

    internal static async Task<(int Code, string Output, string Error)> ReadProcessAsync(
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
