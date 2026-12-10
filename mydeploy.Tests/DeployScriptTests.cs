using mydeploy.Schema.Deploy;

namespace mydeploy.Tests;

[TestClass]
public class DeployScriptTests
{
    [TestMethod]
    public void PassesSessionStatementsAndExecutableCommentsToTheServer()
    {
        var script = DeployScript.Parse("""
            -- Data fixes
            SET @batch = 1000, foreign_key_checks = 0;
            /*!40101 SET NAMES utf8mb4 */;
            UPDATE accounts SET name = 'a;b' WHERE id < @batch;
            DELIMITER $$
            CREATE PROCEDURE p() BEGIN SELECT 1; SELECT 2; END$$
            DELIMITER ;
            SET sql_mode = 'ANSI_QUOTES';
            UPDATE "accounts" SET name = 'x';
            """, "predeploy.sql");

        CollectionAssert.AreEqual(new[]
        {
            "SET @batch = 1000, foreign_key_checks = 0",
            "/*!40101 SET NAMES utf8mb4 */",
            "UPDATE accounts SET name = 'a;b' WHERE id < @batch",
            "CREATE PROCEDURE p() BEGIN SELECT 1; SELECT 2; END",
            "SET sql_mode = 'ANSI_QUOTES'",
            "UPDATE \"accounts\" SET name = 'x'"
        }, script.Statements.Select(statement => statement.Sql).ToArray());
        Assert.AreEqual(2, script.Statements[0].Line);
        Assert.AreEqual(SqlTokenKind.Identifier, script.Statements[5].Tokens[1].Kind, "ANSI_QUOTES is tracked by the lexer.");
    }

    [TestMethod]
    public void ReportsUnterminatedScriptStatementsWithTheirSource()
    {
        var error = Assert.ThrowsExactly<FormatException>(() => DeployScript.Parse("DELIMITER $$\nUPDATE t SET a = 1;", "postdeploy.sql"));
        StringAssert.StartsWith(error.Message, "postdeploy.sql:2:");
    }

    [TestMethod]
    public void ReservesOnlyRootDeployScripts()
    {
        var root = Path.Combine(Path.GetTempPath(), "project");
        Assert.IsTrue(DeployScript.IsReserved(root, Path.Combine(root, "predeploy.sql")));
        Assert.IsTrue(DeployScript.IsReserved(root + Path.DirectorySeparatorChar, Path.Combine(root, "PostDeploy.sql")));
        Assert.IsFalse(DeployScript.IsReserved(root, Path.Combine(root, "tables", "predeploy.sql")));
        Assert.IsFalse(DeployScript.IsReserved(root, Path.Combine(root, "shadow.sql")));
    }
}
