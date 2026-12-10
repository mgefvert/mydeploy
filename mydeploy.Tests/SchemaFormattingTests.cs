using mydeploy.Schema;

namespace mydeploy.Tests;

[TestClass]
public class SchemaFormattingTests
{
    private static readonly string Lf = new((char)10, 1);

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

        const string expected = """
            CREATE TABLE `accounts` (
                `id`   int          NOT NULL AUTO_INCREMENT,
                `name` varchar(100) COMMENT 'column (AUTO_INCREMENT=999)'
            ) ENGINE=InnoDB COMMENT='keep AUTO_INCREMENT=987';

            """;
        Assert.AreEqual(expected.ReplaceLineEndings(Lf), sql);
    }

    [TestMethod]
    public void TableFormattingAlignsColumnsAndIndentsEverythingElse()
    {
        const string definition = """
            CREATE TABLE `people` (
              `id` bigint unsigned NOT NULL AUTO_INCREMENT,
              `firstName` varchar(255) NOT NULL,
              `ssn` varchar(20) DEFAULT NULL,
              `kind` enum('a,b','c)') NOT NULL DEFAULT 'a,b',
              `size` enum('s','m') NOT NULL,
              `flag` bit(1) NOT NULL,
              `plain` int,
              PRIMARY KEY (`id`),
              UNIQUE KEY `ixSSN` (`ssn`),
              CONSTRAINT `fk` FOREIGN KEY (`id`) REFERENCES `other` (`id`)
            ) ENGINE=InnoDB
            """;

        var sql = SchemaSql.FormatTable(definition);

        const string expected = """
            CREATE TABLE `people` (
                `id`        bigint unsigned NOT NULL AUTO_INCREMENT,
                `firstName` varchar(255)    NOT NULL,
                `ssn`       varchar(20)     DEFAULT NULL,
                `kind`      enum('a,b','c)') NOT NULL DEFAULT 'a,b',
                `size`      enum('s','m')   NOT NULL,
                `flag`      bit(1)          NOT NULL,
                `plain`     int,
                PRIMARY KEY (`id`),
                UNIQUE KEY `ixSSN` (`ssn`),
                CONSTRAINT `fk` FOREIGN KEY (`id`) REFERENCES `other` (`id`)
            ) ENGINE=InnoDB;

            """;
        Assert.AreEqual(expected.ReplaceLineEndings(Lf), sql);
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
