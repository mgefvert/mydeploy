using static mydeploy.Tests.SchemaGenerateTests;

namespace mydeploy.Tests;

/// Runs the shadow workflow against the root.local login path, with two scratch databases as remote and local.
/// Needs mysql and mysqldump on PATH. The container matrix has no host login path, so it skips these tests.
[TestClass, TestCategory("MySql")]
public class ShadowTests
{
    [TestMethod]
    public async Task PullsReloadsAndTransformsALocalCopy()
    {
        if (Container != null)
            Assert.Inconclusive("Shadow tests use the root.local login path and host clients.");

        var token = Guid.NewGuid().ToString("N");
        var remote = $"mydeploy_test_{token}_remote";
        var local = $"mydeploy_test_{token}_local";
        var directory = Directory.CreateTempSubdirectory("mydeploy-shadow-");
        var schema = Path.Combine(directory.FullName, "schema");
        Directory.CreateDirectory(schema);
        await RunSqlAsync($"CREATE DATABASE {remote};");
        try
        {
            await RunSqlAsync("""
                CREATE TABLE users (id INT PRIMARY KEY, email VARCHAR(100), pw VARCHAR(50), bio TEXT, avatar BLOB);
                INSERT INTO users VALUES (1, 'ada@example.com', 'secret', 'DEFINER=`root`@`localhost` NO_AUTO_CREATE_USER', 0x00FF10),
                                         (2, 'bob@example.com', 'hunter2', 'åäö 日本 😀', NULL);
                CREATE TABLE log (id INT PRIMARY KEY, created DATE);
                INSERT INTO log VALUES (1, '2000-01-01'), (2, CURDATE());
                CREATE TABLE reports (id INT PRIMARY KEY);
                INSERT INTO reports VALUES (1), (2);
                CREATE VIEW user_emails AS SELECT id, email FROM users;
                CREATE TRIGGER users_bi BEFORE INSERT ON users FOR EACH ROW SET NEW.email = LOWER(NEW.email);
                """, remote);
            await File.WriteAllTextAsync(Path.Combine(schema, "objects.sql"), """
                CREATE TABLE users (id INT PRIMARY KEY, email VARCHAR(100), password_hash VARCHAR(50), bio TEXT, avatar BLOB,
                                    display VARCHAR(50));
                CREATE TABLE log (id INT PRIMARY KEY, created DATE);
                CREATE TABLE reports (id INT PRIMARY KEY);
                CREATE VIEW user_emails AS SELECT id, email FROM users;
                DELIMITER //
                CREATE TRIGGER users_bi BEFORE INSERT ON users FOR EACH ROW SET NEW.email = LOWER(NEW.email)//
                """);
            await File.WriteAllTextAsync(Path.Combine(schema, "predeploy.sql"), "ALTER TABLE users RENAME COLUMN pw TO password_hash;");
            await File.WriteAllTextAsync(Path.Combine(schema, "postdeploy.sql"), "UPDATE users SET display = SUBSTRING_INDEX(email, '@', 1);");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "shadow.sql"), "SET @pw = 'test';\nUPDATE users SET password_hash = @pw;");
            var config = Path.Combine(directory.FullName, "mydeploy.json");
            await File.WriteAllTextAsync(config, $$"""
                {
                  "project": "schema",
                  "remoteConnection": { "loginPath": "root.local", "database": "{{remote}}" },
                  "localConnection":  { "loginPath": "root.local", "database": "{{local}}" },
                  "shadow": {
                    "dumpFile": "dump/remote.sql.gz",
                    "tables": {
                      "log": { "where": "created >= CURDATE() - INTERVAL 1 MONTH" },
                      "reports": { "data": false },
                      "missing": { "data": false }
                    }
                  }
                }
                """);

            var reloadFirst = await ShadowAsync(config, "reload", "--yes");
            Assert.AreEqual(1, reloadFirst.Code, reloadFirst.Error);
            StringAssert.Contains(reloadFirst.Error, "Run 'mydeploy shadow pull' first.");

            var pull = await ShadowAsync(config, "pull");
            Assert.AreEqual(0, pull.Code, pull.Error);
            StringAssert.Contains(pull.Error, "shadow.tables.missing does not match a table");
            Assert.IsTrue(File.Exists(Path.Combine(directory.FullName, "dump", "remote.sql.gz")));
            Assert.IsTrue(File.Exists(Path.Combine(directory.FullName, "dump", "remote.sql.gz.json")));

            var unconfirmed = await ShadowAsync(config, "reload");
            Assert.AreEqual(1, unconfirmed.Code, unconfirmed.Error);
            StringAssert.Contains(unconfirmed.Error, "Use --yes");
            Assert.AreEqual("", await RunSqlAsync($"SHOW DATABASES LIKE '{local}';"));

            var reload = await ShadowAsync(config, "reload", "--yes");
            Assert.AreEqual(0, reload.Code, reload.Error);
            Assert.AreEqual("""
                1	ada@example.com	secret	DEFINER=`root`@`localhost` NO_AUTO_CREATE_USER	00FF10
                2	bob@example.com	hunter2	åäö 日本 😀	NULL
                """.ReplaceLineEndings("\n"),
                (await RunSqlAsync("SELECT id, email, pw, bio, HEX(avatar) FROM users ORDER BY id;", local)).ReplaceLineEndings("\n"));
            Assert.AreEqual("2", await RunSqlAsync("SELECT id FROM log;", local));
            Assert.AreEqual("0", await RunSqlAsync("SELECT COUNT(*) FROM reports;", local));
            Assert.AreEqual("users_bi", await RunSqlAsync("SELECT TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE();", local));

            var transform = await ShadowAsync(config, "transform", "-q");
            Assert.AreEqual(0, transform.Code, transform.Error);
            StringAssert.Contains(transform.Error, "Running predeploy.sql (1 statement).");
            StringAssert.Contains(transform.Error, "Running postdeploy.sql (1 statement).");
            StringAssert.Contains(transform.Error, "Running shadow.sql (2 statements).");
            Assert.AreEqual("1\ttest\tada\n2\ttest\tbob",
                (await RunSqlAsync("SELECT id, password_hash, display FROM users ORDER BY id;", local)).ReplaceLineEndings("\n"));
            Assert.AreEqual("1\tsecret", await RunSqlAsync("SELECT id, pw FROM users WHERE id = 1;", remote));

            var again = await ShadowAsync(config, "transform", "-q");
            Assert.AreEqual(0, again.Code, again.Error);
            StringAssert.Contains(again.Error, "Skipping predeploy.sql and postdeploy.sql");
            StringAssert.Contains(again.Error, "Running shadow.sql");

            // A destructive branch change stops transform as it would stop a production deploy, and shadow.sql does not run.
            // The rename has shipped, so predeploy.sql is emptied as it would be after a release.
            File.Delete(Path.Combine(schema, "predeploy.sql"));
            File.Delete(Path.Combine(schema, "postdeploy.sql"));
            await File.WriteAllTextAsync(Path.Combine(schema, "objects.sql"),
                (await File.ReadAllTextAsync(Path.Combine(schema, "objects.sql"))).Replace("bio TEXT, ", "", StringComparison.Ordinal));
            await RunSqlAsync("UPDATE users SET password_hash = 'changed';", local);
            var blocked = await ShadowAsync(config, "transform", "-q");
            Assert.AreEqual(2, blocked.Code, blocked.Error);
            StringAssert.Contains(blocked.Error, "requires --violent");
            StringAssert.Contains(blocked.Error, "shadow.sql was not run.");
            Assert.AreEqual("changed", await RunSqlAsync("SELECT DISTINCT password_hash FROM users;", local));
        }
        finally
        {
            try { await RunSqlAsync($"DROP DATABASE IF EXISTS {remote}; DROP DATABASE IF EXISTS {local};"); }
            finally { directory.Delete(recursive: true); }
        }
    }

    [TestMethod]
    public async Task RefusesTheSameEndpointAsRemoteAndLocal()
    {
        var directory = Directory.CreateTempSubdirectory("mydeploy-shadow-");
        try
        {
            // The check needs only the config. No connection is made, so the login path does not have to exist.
            var config = Path.Combine(directory.FullName, "mydeploy.json");
            await File.WriteAllTextAsync(config, """
                {
                  "project": "schema",
                  "remoteConnection": { "loginPath": "prod", "database": "app" },
                  "localConnection":  { "loginPath": "prod", "database": "app" }
                }
                """);
            var same = await ShadowAsync(config, "transform", "--dry-run");
            Assert.AreEqual(1, same.Code, same.Error);
            StringAssert.Contains(same.Error, "same login path and database");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Task<(int Code, string Output, string Error)> ShadowAsync(string config, string command, params string[] options) =>
        ReadProcessAsync("dotnet", [typeof(ConnectionArgs).Assembly.Location, "shadow", command, "--config", config, .. options], input: "");
}
