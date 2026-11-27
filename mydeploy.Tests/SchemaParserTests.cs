using mydeploy.Schema;
using mydeploy.Schema.Deploy;

namespace mydeploy.Tests;

[TestClass]
public class SchemaParserTests
{
    [TestMethod]
    [DataRow("INT", "BIGINT UNSIGNED DEFAULT 0", true)]
    [DataRow("SMALLINT UNSIGNED", "BIGINT UNSIGNED DEFAULT 0", false)]
    [DataRow("DECIMAL(6,2)", "DECIMAL(8,5)", true)]
    [DataRow("DECIMAL(6,2)", "DECIMAL(9,3)", false)]
    [DataRow("VARCHAR(20) CHARACTER SET utf8mb4", "VARCHAR(40) CHARACTER SET ascii COMMENT 'updated'", true)]
    [DataRow("VARCHAR(20) DEFAULT 'old' COMMENT 'before'", "VARCHAR(40) COMMENT 'after' DEFAULT 'new'", false)]
    [DataRow("INT DEFAULT (1 + 2)", "INT DEFAULT (4 + 5)", false)]
    [DataRow("INT GENERATED ALWAYS AS (id * 2) STORED", "INT GENERATED ALWAYS AS (id * 3) STORED", true)]
    public void DistinguishesValueConversionsFromSafeColumnChanges(string before, string after, bool destructive)
    {
        var live = DesiredSchema.ReadLive([new(SchemaObjectType.Table, "t", $"CREATE TABLE t (id INT, value {before});")],
            "app", foldTables: false);
        var desired = new DesiredSchema("app", foldTables: false);
        desired.Read($"CREATE TABLE t (id INT, value {after});", "schema.sql");
        desired.Finish();

        var step = DeploymentPlan.Build(desired, live).Steps.Single();
        Assert.AreEqual(destructive, step.Risk != null, step.Sql);
    }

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
