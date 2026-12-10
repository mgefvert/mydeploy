using System.Text;

namespace mydeploy.Schema.Deploy;

internal readonly record struct ObjectKey(SchemaObjectType Type, string Name);

internal sealed record SchemaDeclaration(SchemaObjectType Type, string Name, SqlStatement Statement, int NameIndex, int BodyIndex)
{
    public TableDeclaration? Table { get; init; }
    public string? TriggerTable { get; init; }
    public string? TriggerEvent { get; init; }
    public string? RelativeTrigger { get; init; }
    public bool PrecedesTrigger { get; init; }
    public int? TriggerOrderIndex { get; init; }
    public int? TriggerBodyIndex { get; init; }
    public SqlToken[] BodyTokens => TriggerOrderIndex is { } start && TriggerBodyIndex is { } end
        ? [.. Statement.Tokens[BodyIndex..start], .. Statement.Tokens[end..]]
        : Statement.Tokens[BodyIndex..];
    private int PrefixIndex => DesiredSchema.Match(Statement.Tokens, 1, "OR", "REPLACE") ? 3 : 1;
    public string CreateSql => "CREATE " + Statement.Text(Statement.Tokens[PrefixIndex..NameIndex]) + " " +
                               SqlSyntax.Quote(Name) + " " + (TriggerOrderIndex is { } start && TriggerBodyIndex is { } end
                                   ? Statement.Text(Statement.Tokens[BodyIndex..start]) + " " + Statement.Text(Statement.Tokens[end..])
                                   : Statement.Text(BodyTokens));

    public string CreateOrderedTriggerSql(string orderClause)
    {
        var body = TriggerBodyIndex!.Value;
        return "CREATE " + Statement.Text(Statement.Tokens[PrefixIndex..NameIndex]) + " " + SqlSyntax.Quote(Name) + " " +
               Statement.Text(Statement.Tokens[BodyIndex..(TriggerOrderIndex ?? body)]) + " " + orderClause + " " +
               Statement.Text(Statement.Tokens[body..]);
    }
}

internal sealed class DesiredSchema(string database, bool foldTables)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<ObjectKey, SchemaDeclaration> _objects = new();
    private readonly List<(string Table, SqlStatement Statement, SqlToken[] Tokens)> _additions = [];

    public IEnumerable<SchemaDeclaration> Objects => _objects.Values;

    public static async Task<DesiredSchema> ReadProjectAsync(string project, string database, bool foldTables, CancellationToken ct)
    {
        var root = Path.GetFullPath(project);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Schema project directory '{root}' does not exist.");
        var schema = new DesiredSchema(database, foldTables);
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var paths = Directory.EnumerateFiles(root, "*", options)
            .Where(path => Path.GetExtension(path).Equals(".sql", StringComparison.OrdinalIgnoreCase))
            .Where(path => !DeployScript.IsReserved(root, path))
            .Order(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            schema.Read(await File.ReadAllTextAsync(path, Utf8, ct), Path.GetRelativePath(root, path));
        }
        schema.Finish();
        if (!schema.Objects.Any())
            throw new InvalidOperationException("The project contains no schema object declarations.");
        return schema;
    }

    public static DesiredSchema ReadLive(IEnumerable<SchemaDefinition> definitions, string database, bool foldTables)
    {
        var schema = new DesiredSchema(database, foldTables);
        foreach (var definition in definitions)
            schema.Read(definition.Sql, $"live {definition.Type} {definition.Name}");
        schema.Finish();
        return schema;
    }

    public ObjectKey Key(SchemaObjectType type, string name) =>
        new(type, type is SchemaObjectType.Procedure or SchemaObjectType.Function || foldTables ? name.ToUpperInvariant() : name);

    public SchemaDeclaration? Find(SchemaObjectType type, string name) => _objects.GetValueOrDefault(Key(type, name));
    public bool IsDatabase(string name) =>
        name.Equals(database, foldTables ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public void Read(string text, string source)
    {
        foreach (var statement in new SqlScript(text, source).Read())
        {
            var tokens = statement.Tokens;
            if (tokens[0].Is("ALTER"))
            {
                RejectExtraStatements(statement);
                ReadAlter(statement);
                continue;
            }
            if (!tokens[0].Is("CREATE"))
                throw statement.Error($"Unsupported top-level statement '{tokens[0].Text}'. Expected a schema declaration.");
            var typeIndex = FindCreateType(statement);
            if (tokens[typeIndex].Is("INDEX"))
            {
                RejectExtraStatements(statement);
                ReadIndex(statement, typeIndex);
                continue;
            }

            var type = Enum.Parse<SchemaObjectType>(tokens[typeIndex].Text, ignoreCase: true);
            if (type is SchemaObjectType.Table or SchemaObjectType.View)
                RejectExtraStatements(statement);
            if (type != SchemaObjectType.View && Match(tokens, 1, "OR", "REPLACE"))
                throw statement.Error("CREATE OR REPLACE is supported for views.");
            var index = typeIndex + 1;
            if (Match(tokens, index, "IF", "NOT", "EXISTS"))
                index += 3;
            var name = ReadName(statement, tokens, ref index);
            // The CREATE prefix ends at the type keyword. Optional existence clauses and source qualification
            // are consumed by the parser and do not appear in the migration plan.
            var declaration = new SchemaDeclaration(type, name, statement, typeIndex + 1, index);
            if (index == tokens.Length)
                throw statement.Error($"Missing definition for {type} '{name}'.");
            if (type == SchemaObjectType.Table)
                declaration = declaration with { Table = new TableDeclaration(declaration, database, foldTables) };
            else if (type == SchemaObjectType.Trigger)
                declaration = ReadTrigger(declaration);
            else if (type is SchemaObjectType.Procedure or SchemaObjectType.Function)
                ValidateRoutine(declaration);
            else if (!tokens[index..].Any(token => token.Is("SELECT")))
                throw statement.Error("A view declaration must contain a SELECT.");

            var key = Key(type, name);
            var otherType = type == SchemaObjectType.Table ? SchemaObjectType.View : SchemaObjectType.Table;
            var existing = _objects.GetValueOrDefault(key) ??
                           (type is SchemaObjectType.Table or SchemaObjectType.View ? Find(otherType, name) : null);
            if (existing != null)
                throw statement.Error($"Duplicate definition of '{name}'. First declared in {existing.Statement.Source}:{existing.Statement.Line}.");
            _objects.Add(key, declaration);
        }
    }

    public void Finish()
    {
        foreach (var (table, statement, tokens) in _additions)
        {
            var owner = Find(SchemaObjectType.Table, table)?.Table ??
                        throw statement.Error($"'{table}' must be declared in the project before it can be augmented.");
            owner.Add(statement, tokens);
        }
        _additions.Clear();
        foreach (var table in Objects.Select(declaration => declaration.Table).OfType<TableDeclaration>())
            table.Finish();
    }

    private static int FindCreateType(SqlStatement statement)
    {
        var tokens = statement.Tokens;
        var i = Match(tokens, 1, "OR", "REPLACE") ? 3 : 1;
        while (i < tokens.Length)
        {
            if (tokens[i].Is("ALGORITHM") && Match(tokens, i + 1, "=") && i + 2 < tokens.Length)
                i += 3;
            else if (tokens[i].Is("DEFINER") && Match(tokens, i + 1, "=") && i + 2 < tokens.Length)
            {
                i += 3;
                if (Match(tokens, i, "@") && i + 1 < tokens.Length)
                    i += 2;
                else if (Match(tokens, i, "(", ")"))
                    i += 2;
            }
            else if (Match(tokens, i, "SQL", "SECURITY") && i + 2 < tokens.Length)
                i += 3;
            else
                break;
        }
        if (i < tokens.Length && (tokens[i].Is("UNIQUE") || tokens[i].Is("FULLTEXT") || tokens[i].Is("SPATIAL")))
            i++;
        if (i < tokens.Length && new[] { "TABLE", "VIEW", "PROCEDURE", "FUNCTION", "TRIGGER", "INDEX" }.Any(tokens[i].Is))
            return i;
        throw statement.Error("Unsupported CREATE statement.");
    }

    private void ReadAlter(SqlStatement statement)
    {
        var tokens = statement.Tokens;
        if (!Match(tokens, 1, "TABLE"))
            throw statement.Error("Only ALTER TABLE ADD is supported in desired schema files.");
        var i = 2;
        var table = ReadName(statement, tokens, ref i);
        foreach (var clause in SqlSyntax.Split(statement, tokens[i..], ","))
        {
            if (!Match(clause, 0, "ADD"))
                throw statement.Error("Only ALTER TABLE ADD is supported in desired schema files.");
            var start = Match(clause, 1, "COLUMN") ? 2 : 1;
            if (clause.Length <= start)
                throw statement.Error("Missing ALTER TABLE ADD definition.");
            _additions.Add((table, statement, clause[start..]));
        }
    }

    private void ReadIndex(SqlStatement statement, int typeIndex)
    {
        var tokens = statement.Tokens;
        var on = Array.FindIndex(tokens, typeIndex + 1, token => token.Is("ON"));
        if (on <= typeIndex + 1)
            throw statement.Error("Expected CREATE INDEX name ON table (columns).");
        var endOfOwner = on + 1;
        var table = ReadName(statement, tokens, ref endOfOwner);
        SqlSyntax.ClosingParen(statement, tokens, endOfOwner);
        var sql = statement.Text(tokens[1..on]) + " " + statement.Text(tokens[endOfOwner..]);
        var synthetic = new SqlScript(sql, statement.Source, statement.Settings).Read().Single() with { Line = statement.Line };
        _additions.Add((table, synthetic, synthetic.Tokens));
    }

    private SchemaDeclaration ReadTrigger(SchemaDeclaration declaration)
    {
        var tokens = declaration.Statement.Tokens;
        var i = declaration.BodyIndex;
        if (i + 4 >= tokens.Length ||
            !(tokens[i].Is("BEFORE") || tokens[i].Is("AFTER")) ||
            !(tokens[i + 1].Is("INSERT") || tokens[i + 1].Is("UPDATE") || tokens[i + 1].Is("DELETE")) ||
            !tokens[i + 2].Is("ON"))
            throw declaration.Statement.Error("Expected a trigger timing, event, and ON table.");
        var triggerEvent = $"{tokens[i].Text.ToUpperInvariant()} {tokens[i + 1].Text.ToUpperInvariant()}";
        i += 3;
        var table = ReadName(declaration.Statement, tokens, ref i);
        if (!Match(tokens, i, "FOR", "EACH", "ROW"))
            throw declaration.Statement.Error("Expected FOR EACH ROW in trigger definition.");
        i += 3;
        var orderIndex = i;
        string? relative = null;
        var precedes = Match(tokens, i, "PRECEDES");
        if (precedes || Match(tokens, i, "FOLLOWS"))
        {
            i++;
            relative = ReadName(declaration.Statement, tokens, ref i);
        }
        ValidateBody(declaration.Statement, i);
        return declaration with
        {
            TriggerTable = table, TriggerEvent = triggerEvent, RelativeTrigger = relative, PrecedesTrigger = precedes,
            TriggerOrderIndex = relative == null ? null : orderIndex, TriggerBodyIndex = i
        };
    }

    private static void ValidateRoutine(SchemaDeclaration declaration)
    {
        var statement = declaration.Statement;
        var i = SqlSyntax.ClosingParen(statement, statement.Tokens, declaration.BodyIndex) + 1;
        ValidateBody(statement, i);
    }

    private static void ValidateBody(SqlStatement statement, int start)
    {
        if (start >= statement.Tokens.Length)
            throw statement.Error("Missing stored program body.");
        var body = statement.Tokens[start..];
        var end = body.Length - 1;
        if (body[end].Is(";"))
            end--;
        var begin = Array.FindIndex(body, token => token.Is("BEGIN"));
        if (begin >= 0)
        {
            var labeled = begin >= 2 && body[begin - 1].Is(":") && end > begin &&
                          body[end - 1].Is("END") &&
                          body[end].Identifier.Equals(body[begin - 2].Identifier, StringComparison.OrdinalIgnoreCase);
            var closing = EndOfBlock(body, begin);
            if (closing != (labeled ? end - 1 : end))
                throw statement.Error("Unterminated compound body. Use DELIMITER to enclose the whole definition.");
        }
        else if (end < 0 || body[..(end + 1)].Any(token => token.Is(";")))
            throw statement.Error("Expected one stored program body.");
    }

    private static int EndOfBlock(SqlToken[] body, int start)
    {
        var depth = 0;
        for (var i = start; i < body.Length; i++)
        {
            if (body[i].Is("BEGIN") || body[i].Is("CASE"))
                depth++;
            if (!body[i].Is("END"))
                continue;
            if (Match(body, i + 1, "IF") || Match(body, i + 1, "LOOP") ||
                Match(body, i + 1, "REPEAT") || Match(body, i + 1, "WHILE"))
            {
                i++;
                continue;
            }
            if (--depth == 0)
                return i;
            if (Match(body, i + 1, "CASE"))
                i++;
        }
        return -1;
    }

    private static void RejectExtraStatements(SqlStatement statement)
    {
        if (statement.Tokens.Any(token => token.Is(";")))
            throw statement.Error("Expected one schema declaration per statement.");
    }

    private string ReadName(SqlStatement statement, SqlToken[] tokens, ref int i) =>
        ReadName(statement, tokens, ref i, database, foldTables);

    internal static string ReadName(SqlStatement statement, SqlToken[] tokens, ref int i, string database, bool foldTables)
    {
        var name = ReadIdentifier(statement, tokens, ref i);
        if (!Match(tokens, i, "."))
            return name;
        if (!name.Equals(database, foldTables ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw statement.Error($"Schema qualifier '{name}' does not match the deployment database '{database}'.");
        i++;
        return ReadIdentifier(statement, tokens, ref i);
    }

    internal static string ReadIdentifier(SqlStatement statement, SqlToken[] tokens, ref int i)
    {
        if (i >= tokens.Length || tokens[i].Kind is not (SqlTokenKind.Word or SqlTokenKind.Identifier) ||
            tokens[i].Identifier.Length == 0)
            throw statement.Error("Expected a MySQL identifier.");
        return tokens[i++].Identifier;
    }

    internal static bool Match(SqlToken[] tokens, int start, params string[] expected) =>
        start >= 0 && start + expected.Length <= tokens.Length && expected.Select((text, i) => tokens[start + i].Is(text)).All(match => match);
}
