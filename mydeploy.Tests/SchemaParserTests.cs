using mydeploy.Schema.Deploy;

namespace mydeploy.Tests;

[TestClass]
public class SchemaParserTests
{
    [TestMethod]
    [DataRow("CREATE TABLE t (id INT);", "CREATE TABLE t (id INT);", "Duplicate definition")]
    [DataRow("", "/*!80020 DROP TABLE t */;", "Unsupported executable MySQL comment")]
    [DataRow("", "DELIMITER //\nCREATE VIEW v AS SELECT 1; DROP TABLE t//", "one schema declaration per statement")]
    [DataRow("", "DELIMITER //\nCREATE PROCEDURE p() BEGIN SELECT 1; END; CREATE PROCEDURE q() BEGIN SELECT 1; END//", "Unterminated compound body")]
    [DataRow("", "CREATE PROCEDURE p() BEGIN SELECT 1; END;", "Use DELIMITER")]
    [DataRow("", "CREATE TABLE other.t (id INT);", "does not match")]
    public void ReportsInvalidSqlWithItsSource(string initial, string input, string diagnostic)
    {
        var schema = new DesiredSchema("app", foldTables: false);
        schema.Read(initial, "first.sql");
        var ex = Assert.ThrowsExactly<FormatException>(() => schema.Read("\n" + input, "nested/input.sql"));

        StringAssert.Contains(ex.Message, "nested/input.sql:");
        StringAssert.Contains(ex.Message, diagnostic);
    }

    [TestMethod]
    public void HandlesSqlModeDelimitersAndCheckOptionsFromMysql()
    {
        var desired = new DesiredSchema("app", foldTables: false);
        desired.Read("""
            CREATE TABLE t (id INT, CONSTRAINT valid CHECK (id > 0) /*!80016 NOT ENFORCED */);
            SET SESSION sql_mode = 'ANSI_QUOTES, NO_BACKSLASH_ESCAPES';
            DELIMITER $$
            CREATE PROCEDURE "choose"()
            BEGIN
                IF 1 THEN
                    SELECT 'literal\;$$', CASE WHEN 1 THEN 'yes' END AS "answer";
                END IF;
            END$$
            DELIMITER ;
            """, "schema.sql");
        desired.Finish();

        var plan = DeploymentPlan.Build(desired, DesiredSchema.ReadLive([], "app", foldTables: false));
        Assert.AreEqual(2, plan.Steps.Count);
        StringAssert.Contains(plan.Steps[0].Sql, "CHECK (id > 0) NOT ENFORCED");
        StringAssert.Contains(plan.Steps[1].Render(), "SQL_MODE", StringComparison.OrdinalIgnoreCase);
        StringAssert.Contains(plan.Steps[1].Render(), "DELIMITER $$$");
        StringAssert.Contains(plan.Steps[1].Sql, "PROCEDURE `choose`");
    }
}
