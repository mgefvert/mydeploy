using mydeploy.Shadow;

namespace mydeploy.Tests;

[TestClass]
public class ShadowConfigTests
{
    private static readonly string ConfigPath = Path.Combine(Path.GetTempPath(), "app", ShadowConfig.FileName);

    private const string Valid = """
        {
          // Comments and trailing commas are allowed.
          "project": "schema",
          "remoteConnection": { "loginPath": "app.prod", "database": "app" },
          "localConnection":  { "loginPath": "root.local", "database": "app_dev", "collation": "utf8mb4_general_ci" },
          "shadow": {
            "dumpFile": "../dumps/app.sql.gz",
            "tables": {
              "log":     { "where": "time >= CURDATE() - INTERVAL 1 MONTH" },
              "reports": { "data": false },
            },
            "dumpArguments": ["--max-allowed-packet=256M"]
          }
        }
        """;

    [TestMethod]
    public void ReadsTwoEndpointsAndResolvesPathsFromTheConfigDirectory()
    {
        var config = ShadowConfig.Parse(Valid, ConfigPath);
        var directory = Path.GetDirectoryName(ConfigPath)!;
        Assert.AreEqual(new RemoteSource("app.prod", "app"), config.Remote);
        Assert.AreEqual(new LocalTarget("root.local", "app_dev", "utf8mb4_general_ci", false), config.Local);
        Assert.AreEqual(Path.Combine(directory, "schema"), config.Project);
        Assert.AreEqual(Path.GetFullPath(Path.Combine(directory, "..", "dumps", "app.sql.gz")), config.DumpFile);
        Assert.AreEqual(Path.Combine(directory, "shadow.sql"), config.ShadowScript);
        CollectionAssert.AreEqual(new[]
        {
            new ShadowTable("log", "time >= CURDATE() - INTERVAL 1 MONTH", true),
            new ShadowTable("reports", null, false)
        }, config.Tables.ToArray());
        CollectionAssert.AreEqual(new[] { "--max-allowed-packet=256M" }, config.DumpArguments.ToArray());
    }

    [TestMethod]
    public void DefaultsTheDumpFileOutsideTheProject()
    {
        var config = ShadowConfig.Parse("""
            { "project": "schema",
              "remoteConnection": { "loginPath": "app.prod", "database": "app" },
              "localConnection": { "loginPath": "root.local", "database": "app_dev" } }
            """, ConfigPath);
        StringAssert.EndsWith(config.DumpFile, Path.Combine("mydeploy", "app.prod.app.sql.gz"));
        Assert.IsNull(config.Local.Collation);
    }

    [TestMethod]
    [DataRow("""{ "project": "schema", "remoteConnection": { "loginPath": "p", "database": "app" } }""",
        "\"localConnection.loginPath\" is required")]
    [DataRow("""{ "remoteConnection": { "loginPath": "p", "database": "a" }, "localConnection": { "loginPath": "l", "database": "b" } }""",
        "\"project\" is required")]
    [DataRow("""{ "project": "s", "remoteConnection": { "loginPath": "p", "database": "a", "password": "x" }, "localConnection": { "loginPath": "l", "database": "b" } }""",
        "must not contain passwords")]
    [DataRow("""{ "project": "s", "source": "prod", "remoteConnection": { "loginPath": "p", "database": "a" }, "localConnection": { "loginPath": "l", "database": "b" } }""",
        "source")]
    [DataRow("""{ "project": "s", "remoteConnection": { "loginPath": "p", "database": "a" }, "localConnection": { "loginPath": "P", "database": "A" } }""",
        "same login path and database")]
    [DataRow("""{ "project": ".", "remoteConnection": { "loginPath": "p", "database": "a" }, "localConnection": { "loginPath": "l", "database": "b" } }""",
        "inside the schema project")]
    [DataRow("""{ "project": "s", "remoteConnection": { "loginPath": "p", "database": "a" }, "localConnection": { "loginPath": "l", "database": "b" }, "shadow": { "tables": { "t": { "data": false, "where": "1" } } } }""",
        "sets both")]
    [DataRow("""{ "project": "s", "remoteConnection": { "loginPath": "p", "database": "a" }, "localConnection": { "loginPath": "l", "database": "b" }, "shadow": { "dumpArguments": ["app"] } }""",
        "start with '-'")]
    public void RejectsUnsafeOrIncompleteConfigs(string json, string error)
    {
        var exception = Assert.ThrowsExactly<ShadowException>(() => ShadowConfig.Parse(json, ConfigPath));
        StringAssert.Contains(exception.Message, error);
    }

    [TestMethod]
    [DataRow("CREATE DEFINER=`app`@`%` PROCEDURE `p`()", "CREATE PROCEDURE `p`()")]
    [DataRow("/*!50013 DEFINER=`app`@`10.0.%` SQL SECURITY DEFINER */", "/*!50013 SQL SECURITY DEFINER */")]
    [DataRow("/*!50003 CREATE*/ /*!50017 DEFINER=`o``dd`@`localhost`*/ /*!50003 TRIGGER t", "/*!50003 CREATE*/ /*!50017 */ /*!50003 TRIGGER t")]
    [DataRow("CREATE DEFINER='app'@'localhost' FUNCTION f()", "CREATE FUNCTION f()")]
    [DataRow("/*!50003 SET sql_mode = 'STRICT_TRANS_TABLES,NO_AUTO_CREATE_USER,NO_ENGINE_SUBSTITUTION' */",
        "/*!50003 SET sql_mode = 'STRICT_TRANS_TABLES,NO_ENGINE_SUBSTITUTION' */")]
    [DataRow("INSERT INTO `t` VALUES ('DEFINER=`a`@`b` NO_AUTO_CREATE_USER')", "INSERT INTO `t` VALUES ('DEFINER=`a`@`b` NO_AUTO_CREATE_USER')")]
    public void StripsProductionDefinersButNotRowData(string line, string expected) =>
        Assert.AreEqual(expected, DumpFilter.Line(line));

    [TestMethod]
    [DataRow(null, true)]
    [DataRow("localhost", true)]
    [DataRow("127.0.0.1", true)]
    [DataRow("127.1.2.3", true)]
    [DataRow("::1", true)]
    [DataRow("[::1]", true)]
    [DataRow("db.example.com", false)]
    [DataRow("10.0.0.5", false)]
    public void RecognizesLoopbackHosts(string? host, bool loopback) =>
        Assert.AreEqual(loopback, ServerIdentity.IsLoopback(host));
}
