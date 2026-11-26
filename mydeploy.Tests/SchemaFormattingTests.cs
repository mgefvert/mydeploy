using mydeploy.Schema;

namespace mydeploy.Tests;

[TestClass]
public class SchemaFormattingTests
{
    [TestMethod]
    public void TableFormattingOmitsOnlyTheLiveCounter()
    {
        const string definition = """
            CREATE TABLE `accounts` (
              `id` int NOT NULL AUTO_INCREMENT,
              `name` varchar(100) COMMENT 'column (AUTO_INCREMENT=999)'
            ) ENGINE=InnoDB AUTO_INCREMENT=700 COMMENT='keep AUTO_INCREMENT=987'
            """;

        var sql = SchemaSql.FormatTable(definition);

        Assert.AreEqual(definition.Replace(" AUTO_INCREMENT=700", "") + ";\n", sql);
    }

    [TestMethod]
    public void RoutineDelimiterAvoidsTextAlreadyInTheBody()
    {
        const string definition = "CREATE PROCEDURE p() BEGIN SELECT '$$$'; END";

        var sql = SchemaSql.FormatStoredObject(definition, "utf8mb4", "utf8mb4_0900_ai_ci", "", null, null);

        StringAssert.Contains(sql, $"DELIMITER $$$$\n{definition}\n$$$$\nDELIMITER ;\n");
    }

    [TestMethod]
    [DataRow(true, "tables")]
    [DataRow(false, "")]
    public async Task ProjectWritesDistinctFilesForEscapedNames(bool groupObjects, string directoryName)
    {
        var directory = Directory.CreateTempSubdirectory("mydeploy-test-");
        try
        {
            var project = new SchemaProject(directory.FullName, groupObjects);
            SchemaDefinition[] definitions =
            [
                new(SchemaObjectType.Table, "CONOUT$", "device"),
                new(SchemaObjectType.Table, "../orders", "path"),
                new(SchemaObjectType.Table, "..%2Forders", "literal percent")
            ];

            var result = await project.WriteAsync(definitions, CancellationToken.None);
            var root = Path.Combine(directory.FullName, directoryName);
            var prefix = groupObjects ? "" : "table.";

            Assert.AreEqual(3, result.Written);
            Assert.AreEqual("device", await File.ReadAllTextAsync(Path.Combine(root, prefix + "%43ONOUT$.sql")));
            Assert.AreEqual("path", await File.ReadAllTextAsync(Path.Combine(root, prefix + "..%2Forders.sql")));
            Assert.AreEqual("literal percent", await File.ReadAllTextAsync(Path.Combine(root, prefix + "..%252Forders.sql")));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task ProjectRejectsCaseOnlyFilenameCollisionsBeforeWriting()
    {
        var directory = Directory.CreateTempSubdirectory("mydeploy-test-");
        try
        {
            var output = Path.Combine(directory.FullName, "project");
            var project = new SchemaProject(output, groupObjects: true);
            SchemaDefinition[] definitions =
            [
                new(SchemaObjectType.Table, "Orders", "CREATE TABLE `Orders` (id INT);"),
                new(SchemaObjectType.Table, "orders", "CREATE TABLE `orders` (id INT);")
            ];

            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => project.WriteAsync(definitions, CancellationToken.None));

            StringAssert.Contains(error.Message, Path.Combine("tables", "orders.sql"));
            Assert.IsFalse(Directory.Exists(output));
        }
        finally
        {
            directory.Delete();
        }
    }
}
