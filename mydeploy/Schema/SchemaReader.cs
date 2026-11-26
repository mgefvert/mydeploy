using MySql.Data.MySqlClient;

namespace mydeploy.Schema;

internal enum SchemaObjectType
{
    Table,
    View,
    Procedure,
    Function,
    Trigger
}

internal record SchemaDefinition(SchemaObjectType Type, string Name, string Sql);

internal static class SchemaReader
{
    private const string DiscoverObjects = """
        SELECT CONVERT(TABLE_NAME USING utf8mb4) COLLATE utf8mb4_bin,
               IF(TABLE_TYPE = 'BASE TABLE', 'Table', 'View'), NULL
        FROM INFORMATION_SCHEMA.TABLES
        WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE IN ('BASE TABLE', 'VIEW')
        UNION ALL
        SELECT CONVERT(ROUTINE_NAME USING utf8mb4) COLLATE utf8mb4_bin, ROUTINE_TYPE, NULL
        FROM INFORMATION_SCHEMA.ROUTINES
        WHERE ROUTINE_SCHEMA = DATABASE()
        UNION ALL
        SELECT CONVERT(TRIGGER_NAME USING utf8mb4) COLLATE utf8mb4_bin, 'Trigger', ACTION_ORDER
        FROM INFORMATION_SCHEMA.TRIGGERS
        WHERE TRIGGER_SCHEMA = DATABASE()
        ORDER BY 2, 1
        """;

    public static async Task<IReadOnlyList<SchemaDefinition>> ReadAsync(MySqlConnection connection, CancellationToken ct)
    {
        // Render SHOW CREATE consistently across servers, with quoted identifiers and backslash escapes.
        await using (var command = new MySqlCommand(
            "SET SESSION sql_quote_show_create = 1, SESSION sql_mode = 'NO_ENGINE_SUBSTITUTION'", connection))
            await command.ExecuteNonQueryAsync(ct);

        var objects = new List<(SchemaObjectType Type, string Name, int? TriggerOrder)>();
        await using (var command = new MySqlCommand(DiscoverObjects, connection))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var type = Enum.Parse<SchemaObjectType>(reader.GetString(1), ignoreCase: true);
                var triggerOrder = reader.IsDBNull(2) ? (int?)null : reader.GetInt32(2);
                objects.Add((type, reader.GetString(0), triggerOrder));
            }
        }

        var definitions = new List<SchemaDefinition>(objects.Count);
        foreach (var (type, name, triggerOrder) in objects)
            definitions.Add(await ReadDefinitionAsync(connection, type, name, triggerOrder, ct));
        return definitions;
    }

    private static async Task<SchemaDefinition> ReadDefinitionAsync(MySqlConnection connection, SchemaObjectType type,
        string name, int? triggerOrder, CancellationToken ct)
    {
        var qualifiedName = $"{QuoteIdentifier(connection.Database)}.{QuoteIdentifier(name)}";
        try
        {
            await using var command = new MySqlCommand($"SHOW CREATE {type.ToString().ToUpperInvariant()} {qualifiedName}", connection);
            await using var reader = await command.ExecuteReaderAsync(ct);
            var column = type == SchemaObjectType.Trigger ? "SQL Original Statement" : $"Create {type}";
            var ordinal = reader.GetOrdinal(column);
            if (!await reader.ReadAsync(ct) || reader.IsDBNull(ordinal))
                throw new InvalidOperationException($"The definition of {type} {qualifiedName} is unavailable. Check the exporting account's privileges.");

            var ddl = reader.GetString(ordinal);
            if (type == SchemaObjectType.Table)
                return new SchemaDefinition(type, name, SchemaSql.FormatTable(ddl));

            var charset = reader.GetString(reader.GetOrdinal("character_set_client"));
            var collation = reader.GetString(reader.GetOrdinal("collation_connection"));
            var sqlMode = type == SchemaObjectType.View ? null : reader.GetString(reader.GetOrdinal("sql_mode"));
            var databaseCollation = type == SchemaObjectType.View ? null : reader.GetString(reader.GetOrdinal("Database Collation"));
            return new SchemaDefinition(type, name, SchemaSql.FormatStoredObject(
                ddl, charset, collation, sqlMode, databaseCollation, triggerOrder));
        }
        catch (MySqlException ex) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Could not read the definition of {type} {qualifiedName}. {ex.Message}", ex);
        }
    }

    private static string QuoteIdentifier(string name) => $"`{name.Replace("`", "``")}`";
}
