using System.Text;
using System.Text.RegularExpressions;
using static mydeploy.Schema.Deploy.DesiredSchema;

namespace mydeploy.Schema.Deploy;

internal enum TablePartKind { Column, PrimaryKey, Index, ForeignKey, Check }

internal sealed record TablePart(TablePartKind Kind, string Name, string Sql, string Signature, SqlStatement Statement,
    string? ReferenceTable = null, string[]? Columns = null, string[]? ReferenceColumns = null, bool Unique = false)
{
    public bool SimpleKey { get; init; }
    public string ValueSignature { get; init; } = "";
    public bool IsNullable => Signature.StartsWith("nullable ", StringComparison.Ordinal);
    public string? OriginalSignature { get; init; }
    public string? OriginalValueSignature { get; init; }

    public TablePart WithExplicitEncoding() => OriginalSignature == null ? this :
        this with { Signature = OriginalSignature, ValueSignature = OriginalValueSignature! };
}

internal sealed class TableDeclaration
{
    private static readonly Regex NumericLiteral = new(@"^[+-]?[0-9]+(?:\.[0-9]+)?$");
    private static readonly Regex DefaultNumber = new(@"\A[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:e[+-]?[0-9]+)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RadixNumber = new(@"\A(?:0x[0-9a-f]+|0b[01]+)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] NumericDefaultTypes =
    [
        "TINYINT", "SMALLINT", "MEDIUMINT", "INT", "INTEGER", "BIGINT", "DECIMAL", "NUMERIC", "DEC", "FIXED",
        "FLOAT", "DOUBLE", "REAL", "BOOL", "BOOLEAN"
    ];
    private static readonly string[] IntegerTypes = ["TINYINT", "SMALLINT", "MEDIUMINT", "INT", "INTEGER", "BIGINT"];
    private static readonly string[] ColumnTypes =
    [
        "BIT", "TINYINT", "SMALLINT", "MEDIUMINT", "INT", "INTEGER", "BIGINT", "DECIMAL", "NUMERIC", "DEC", "FIXED",
        "FLOAT", "DOUBLE", "REAL", "BOOL", "BOOLEAN", "DATE", "DATETIME", "TIMESTAMP", "TIME", "YEAR",
        "CHAR", "VARCHAR", "BINARY", "VARBINARY", "TINYBLOB", "BLOB", "MEDIUMBLOB", "LONGBLOB",
        "TINYTEXT", "TEXT", "MEDIUMTEXT", "LONGTEXT", "ENUM", "SET", "JSON",
        "GEOMETRY", "POINT", "LINESTRING", "POLYGON", "MULTIPOINT", "MULTILINESTRING", "MULTIPOLYGON", "GEOMETRYCOLLECTION"
    ];
    private static readonly string[] TableOptions =
    [
        "ENGINE", "CHARSET", "COLLATE", "COMMENT", "AUTO_INCREMENT", "ROW_FORMAT", "KEY_BLOCK_SIZE",
        "STATS_PERSISTENT", "STATS_AUTO_RECALC", "STATS_SAMPLE_PAGES", "CHECKSUM", "COMPRESSION", "ENCRYPTION",
        "AVG_ROW_LENGTH", "MAX_ROWS", "MIN_ROWS", "PACK_KEYS"
    ];

    private readonly SchemaDeclaration _owner;
    private readonly string _database;
    private readonly bool _foldTables;
    private readonly Dictionary<(TablePartKind Kind, string Name), TablePart> _parts = new();
    private readonly Dictionary<string, string> _options = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _optionsSql;
    private int _foreignKeys;
    private int _checks;

    public IEnumerable<TablePart> Parts => _parts.Values;
    public IReadOnlyDictionary<string, string> Options => _options;

    public TableDeclaration(SchemaDeclaration owner, string database, bool foldTables)
    {
        _owner = owner;
        _database = database;
        _foldTables = foldTables;
        var tokens = owner.Statement.Tokens;
        var close = SqlSyntax.ClosingParen(owner.Statement, tokens, owner.BodyIndex);
        var options = tokens[(close + 1)..];
        _optionsSql = options.Length == 0 ? "" : " " + owner.Statement.Text(options);
        ReadOptions(owner.Statement, options);

        foreach (var part in SqlSyntax.Split(owner.Statement, tokens[(owner.BodyIndex + 1)..close], ","))
            Add(owner.Statement, part);
        if (!Parts.Any(part => part.Kind == TablePartKind.Column))
            throw owner.Statement.Error("A table declaration must contain a column.");

    }

    public TablePart? Find(TablePartKind kind, string name) => _parts.GetValueOrDefault((kind, name.ToUpperInvariant()));

    public void Finish()
    {
        var primary = Find(TablePartKind.PrimaryKey, "PRIMARY");
        foreach (var name in primary?.Columns ?? [])
        {
            var column = Find(TablePartKind.Column, name) ??
                         throw primary!.Statement.Error($"Primary key column '{name}' is undeclared.");
            if (column.IsNullable)
                _parts[(TablePartKind.Column, name.ToUpperInvariant())] = column with
                {
                    Signature = "required " + column.Signature[9..],
                    OriginalSignature = column.OriginalSignature == null ? null : "required " + column.OriginalSignature[9..]
                };
        }

        foreach (var foreignKey in Parts.Where(part => part.Kind == TablePartKind.ForeignKey).ToArray())
        {
            var columns = foreignKey.Columns!;
            if (Parts.Any(part => part.Kind is TablePartKind.PrimaryKey or TablePartKind.Index &&
                                  part.Columns!.Take(columns.Length).SequenceEqual(columns, StringComparer.OrdinalIgnoreCase)))
                continue;
            var name = foreignKey.Name;
            if (Find(TablePartKind.Index, name) != null)
                throw foreignKey.Statement.Error($"Declare a supporting index for foreign key '{name}'.");
            var index = new SqlScript($"KEY {SqlSyntax.Quote(name)} ({Names(columns)})", foreignKey.Statement.Source, _owner.Statement.Settings)
                .Read().Single() with { Line = foreignKey.Statement.Line };
            Add(index, index.Tokens);
        }
    }

    public string CreateSql() => $"CREATE TABLE {SqlSyntax.Quote(_owner.Name)} (\n  " +
                                 string.Join(",\n  ", Parts.Where(part => part.Kind != TablePartKind.ForeignKey).Select(part => part.Sql)) +
                                 $"\n){_optionsSql}";

    public void Add(SqlStatement statement, SqlToken[] tokens)
    {
        if (statement.Settings != _owner.Statement.Settings)
            throw statement.Error("Table additions must use the same session settings as the table declaration.");
        var i = 0;
        string? constraint = null;
        if (Match(tokens, i, "CONSTRAINT"))
        {
            i++;
            if (!Match(tokens, i, "FOREIGN") && !Match(tokens, i, "CHECK") && !Match(tokens, i, "UNIQUE") &&
                !Match(tokens, i, "PRIMARY"))
                constraint = ReadIdentifier(statement, tokens, ref i);
        }

        if (Match(tokens, i, "FOREIGN", "KEY"))
        {
            ReadForeignKey(statement, tokens, i + 2, constraint);
            return;
        }
        if (Match(tokens, i, "CHECK"))
        {
            var close = SqlSyntax.ClosingParen(statement, tokens, i + 1);
            var notEnforced = Match(tokens, close + 1, "NOT", "ENFORCED") && close + 3 == tokens.Length ||
                              close + 2 == tokens.Length && tokens[close + 1].IsVersionedNotEnforced;
            if (close + 1 < tokens.Length &&
                !(Match(tokens, close + 1, "ENFORCED") && close + 2 == tokens.Length) &&
                !notEnforced)
                throw statement.Error("Unsupported CHECK constraint option.");
            var name = constraint ?? $"{_owner.Name}_chk_{++_checks}";
            var definition = statement.Text(tokens[i..(close + 1)]) + (notEnforced ? " NOT ENFORCED" : "");
            var signature = SqlSyntax.Canonical(tokens[i..(close + 1)], foldIdentifiers: true) +
                            (notEnforced ? " NOT ENFORCED" : "");
            Add(new TablePart(TablePartKind.Check, name, $"CONSTRAINT {SqlSyntax.Quote(name)} {definition}", signature, statement));
            return;
        }
        if (Match(tokens, i, "PRIMARY", "KEY"))
        {
            var open = FindOpeningParen(statement, tokens, i + 2);
            var parts = ReadIndexParts(statement, tokens, open, out _, out var simple);
            Add(new TablePart(TablePartKind.PrimaryKey, "PRIMARY", statement.Text(tokens[i..]),
                IndexSignature("primary", tokens, i + 2, open), statement, Columns: parts, Unique: true) { SimpleKey = simple });
            return;
        }
        if (Match(tokens, i, "UNIQUE") || Match(tokens, i, "FULLTEXT") || Match(tokens, i, "SPATIAL") ||
            Match(tokens, i, "INDEX") || Match(tokens, i, "KEY"))
        {
            ReadIndex(statement, tokens, i, constraint);
            return;
        }
        if (i != 0)
            throw statement.Error("Unsupported table constraint.");
        ReadColumn(statement, tokens);
    }

    private void ReadOptions(SqlStatement statement, SqlToken[] tokens)
    {
        for (var i = 0; i < tokens.Length;)
        {
            if (Match(tokens, i, ","))
                i++;
            var start = i;
            if (Match(tokens, i, "DEFAULT"))
                i++;
            string option;
            if (Match(tokens, i, "CHARACTER", "SET"))
            {
                option = "CHARSET";
                i += 2;
            }
            else if (i < tokens.Length)
                option = tokens[i++].Text.ToUpperInvariant();
            else
                throw statement.Error("Expected a table option.");
            if (!TableOptions.Contains(option))
                throw statement.Error($"Unsupported table option '{tokens[start].Text}'.");
            if (Match(tokens, i, "="))
                i++;
            if (i >= tokens.Length || tokens[i].Kind == SqlTokenKind.Symbol)
                throw statement.Error($"Expected a value for table option '{option}'.");
            if (!_options.TryAdd(option, statement.Text(tokens[i..(i + 1)])))
                throw statement.Error($"Duplicate table option '{option}'.");
            i++;
        }
    }

    private void ReadColumn(SqlStatement statement, SqlToken[] tokens)
    {
        var i = 0;
        var name = ReadIdentifier(statement, tokens, ref i);
        if (i == tokens.Length || !ColumnTypes.Any(tokens[i].Is))
            throw statement.Error($"Unsupported or missing type for column '{name}'.");
        var attributes = new List<SqlToken>();
        var depth = 0;
        var primary = false;
        var unique = false;
        for (; i < tokens.Length; i++)
        {
            if (depth == 0)
            {
                if (Match(tokens, i, "PRIMARY", "KEY"))
                {
                    primary = true;
                    i++;
                    continue;
                }
                if (Match(tokens, i, "UNIQUE"))
                {
                    unique = true;
                    if (Match(tokens, i + 1, "KEY"))
                        i++;
                    continue;
                }
                if (Match(tokens, i, "REFERENCES") || Match(tokens, i, "CHECK") || Match(tokens, i, "FIRST") || Match(tokens, i, "AFTER"))
                    throw statement.Error("Use a table-level constraint and declare columns in their intended order.");
                if (tokens[i].Is(";"))
                    throw statement.Error("Unexpected semicolon in column definition.");
            }
            if (tokens[i].Is("("))
                depth++;
            if (tokens[i].Is(")"))
                depth--;
            attributes.Add(tokens[i]);
        }
        // Preserve punctuation adjacency in expressions, e.g. introduced string literals and decimal constants.
        var parts = attributes.ToArray();
        var definition = primary || unique ? JoinTokens(parts) : statement.Text(parts);
        if (primary && !ContainsTopLevel(parts, "NOT", "NULL"))
        {
            if (ContainsTopLevel(parts, "NULL") && !ContainsTopLevel(parts, "DEFAULT", "NULL"))
                throw statement.Error("A primary key column cannot be NULL.");
            definition += " NOT NULL";
            parts = new SqlScript(definition, statement.Source, statement.Settings).Read().Single().Tokens;
        }
        var normalized = TableEncoding.NormalizeColumn(parts, Options);
        var (signature, valueSignature) = ColumnSignatures(statement, normalized);
        (string? Signature, string? ValueSignature) original =
            ReferenceEquals(normalized, parts) ? default : ColumnSignatures(statement, parts);
        Add(new TablePart(TablePartKind.Column, name, $"{SqlSyntax.Quote(name)} {definition}", signature, statement)
        {
            ValueSignature = valueSignature,
            OriginalSignature = original.Signature,
            OriginalValueSignature = original.ValueSignature
        });
        if (primary || unique)
        {
            var kind = primary ? TablePartKind.PrimaryKey : TablePartKind.Index;
            var indexName = primary ? "PRIMARY" : name;
            var indexSql = primary ? $"PRIMARY KEY ({SqlSyntax.Quote(name)})" :
                $"UNIQUE KEY {SqlSyntax.Quote(name)} ({SqlSyntax.Quote(name)})";
            var index = new SqlScript(indexSql, statement.Source, statement.Settings).Read().Single() with { Line = statement.Line };
            Add(index, index.Tokens);
        }
    }

    private static string JoinTokens(SqlToken[] tokens)
    {
        var result = new StringBuilder(tokens[0].Text);
        for (var i = 1; i < tokens.Length; i++)
        {
            if (tokens[i - 1].End != tokens[i].Start)
                result.Append(' ');
            result.Append(tokens[i].Text);
        }
        return result.ToString();
    }

    private static string ColumnSignature(SqlToken[] tokens)
    {
        var result = new List<SqlToken>(tokens.Length);
        var numeric = NumericDefaultTypes.Any(tokens[0].Is);
        var nullable = true;
        var depth = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (i == 1 && IntegerTypes.Any(tokens[0].Is) &&
                Match(tokens, i, "(") && Match(tokens, i + 2, ")") &&
                tokens[i + 1].Text.All(char.IsAsciiDigit) &&
                !(tokens[0].Is("TINYINT") && tokens[i + 1].Is("1")) &&
                !ContainsTopLevel(tokens, "ZEROFILL"))
            {
                // Integer display widths do not change the range. Preserve boolean-like and zero-filled definitions.
                i += 2;
                continue;
            }
            if (i == 0 && (tokens[i].Is("INTEGER") || tokens[i].Is("BOOL") || tokens[i].Is("BOOLEAN")))
            {
                result.Add(tokens[i] with { Text = tokens[i].Is("INTEGER") ? "INT" : "TINYINT" });
                if (!tokens[i].Is("INTEGER"))
                    result.AddRange(new SqlScript("(1)", "").Read().Single().Tokens);
                continue;
            }
            if (depth == 0)
            {
                if (Match(tokens, i, "NOT", "NULL"))
                {
                    nullable = false;
                    i++;
                    continue;
                }
                if (Match(tokens, i, "DEFAULT", "NULL"))
                {
                    i++;
                    continue;
                }
                if (Match(tokens, i, "NULL"))
                    continue;
                if (numeric && Match(tokens, i, "DEFAULT") && i + 1 < tokens.Length &&
                    tokens[i + 1].Kind == SqlTokenKind.String && NumericLiteral.IsMatch(tokens[i + 1].Text[1..^1]))
                {
                    // SHOW CREATE commonly quotes numeric defaults even when the source used a numeric literal.
                    result.Add(tokens[i]);
                    result.AddRange(new SqlScript(tokens[++i].Text[1..^1], "").Read().Single().Tokens);
                    continue;
                }
            }
            if (tokens[i].Is("("))
                depth++;
            if (tokens[i].Is(")"))
                depth--;
            result.Add(tokens[i]);
        }
        return (nullable ? "nullable " : "required ") + SqlSyntax.Canonical(result, foldIdentifiers: true);
    }

    private static (string Signature, string ValueSignature) ColumnSignatures(SqlStatement statement, SqlToken[] tokens)
    {
        var valueTokens = new List<SqlToken>(tokens.Length);
        var defaults = new List<SqlToken>();
        var comments = new List<SqlToken>();
        var depth = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (depth == 0 && i + 1 < tokens.Length)
            {
                if (tokens[i].Is("COMMENT") && tokens[i + 1].Kind == SqlTokenKind.String)
                {
                    var comment = NormalizeLiteral(statement.Settings, tokens[i + 1]);
                    if (comment.Text != "''")
                    {
                        comments.Add(tokens[i]);
                        comments.Add(comment);
                    }
                    i++;
                    continue;
                }
                if (tokens[i].Is("DEFAULT") && DefaultValueEnd(statement, tokens, i + 1) is { } end)
                {
                    defaults.Add(tokens[i]);
                    for (var j = i + 1; j <= end; j++)
                        defaults.Add(end == i + 1 && tokens[j].Kind == SqlTokenKind.String
                            ? NormalizeLiteral(statement.Settings, tokens[j]) : tokens[j]);
                    i = end;
                    continue;
                }
            }
            if (tokens[i].Is("("))
                depth++;
            if (tokens[i].Is(")"))
                depth--;
            valueTokens.Add(tokens[i]);
        }
        var value = ColumnSignature(valueTokens.ToArray());
        return (ColumnSignature([.. valueTokens, .. defaults, .. comments]), value[(value.IndexOf(' ') + 1)..]);
    }

    private static SqlToken NormalizeLiteral(SqlSettings settings, SqlToken token)
    {
        var text = token.Text;
        var backslashEscapes = !settings.HasMode("NO_BACKSLASH_ESCAPES");
        var value = new StringBuilder(text.Length).Append('\'');
        for (var i = 1; i < text.Length - 1; i++)
        {
            var c = text[i];
            if (c == text[0] && text[i + 1] == c)
                i++;
            else if (c == '\\' && backslashEscapes)
            {
                c = text[++i];
                if (c is '%' or '_')
                    value.Append(@"\\");
                c = c switch
                {
                    '0' => '\0', 'b' => '\b', 'n' => '\n', 'r' => '\r', 't' => '\t', 'Z' => '\x1a', _ => c
                };
            }
            if (c is '\'' or '\\')
                value.Append(c);
            value.Append(c);
        }
        return token with { Text = value.Append('\'').ToString() };
    }

    private static int? DefaultValueEnd(SqlStatement statement, SqlToken[] tokens, int start)
    {
        var token = tokens[start];
        if (token.Is("("))
            return SqlSyntax.ClosingParen(statement, tokens, start);
        if (token.Kind == SqlTokenKind.String || token.Is("NULL") || token.Is("TRUE") || token.Is("FALSE"))
            return start;
        if (token.Kind == SqlTokenKind.Word)
        {
            if (token.Is("CURRENT_TIMESTAMP") || token.Is("NOW") || token.Is("LOCALTIME") ||
                token.Is("LOCALTIMESTAMP"))
                return Match(tokens, start + 1, "(") ? SqlSyntax.ClosingParen(statement, tokens, start + 1) : start;
            if (start + 1 < tokens.Length && tokens[start + 1].Kind == SqlTokenKind.String &&
                (token.Text.StartsWith('_') || token.Is("B") || token.Is("X")))
                return start + 1;
            if (RadixNumber.IsMatch(token.Text))
                return start;
        }
        // A sign, decimal point, or exponent sign can span tokens. Exact matching leaves other attributes intact.
        int? last = null;
        var number = "";
        for (var i = start; i < tokens.Length && i < start + 6; i++)
        {
            if (tokens[i].Kind is not (SqlTokenKind.Word or SqlTokenKind.Symbol) ||
                !tokens[i].Text.All(c => char.IsAsciiDigit(c) || c is '.' or '+' or '-' or 'e' or 'E'))
                break;
            number += tokens[i].Text;
            if (DefaultNumber.IsMatch(number))
                last = i;
        }
        return last;
    }

    private static bool ContainsTopLevel(SqlToken[] tokens, params string[] words)
    {
        var depth = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (depth == 0 && Match(tokens, i, words))
                return true;
            if (tokens[i].Is("("))
                depth++;
            if (tokens[i].Is(")"))
                depth--;
        }
        return false;
    }

    private void ReadIndex(SqlStatement statement, SqlToken[] tokens, int start, string? constraint)
    {
        var i = start;
        var category = Match(tokens, i, "UNIQUE") || Match(tokens, i, "FULLTEXT") || Match(tokens, i, "SPATIAL")
            ? tokens[i++].Text.ToLowerInvariant() : "index";
        if (Match(tokens, i, "INDEX") || Match(tokens, i, "KEY"))
            i++;
        var name = Match(tokens, i, "(") || Match(tokens, i, "USING") ? constraint : ReadIdentifier(statement, tokens, ref i);
        var open = FindOpeningParen(statement, tokens, i);
        var columns = ReadIndexParts(statement, tokens, open, out _, out var simple);
        name ??= columns.FirstOrDefault() ?? throw statement.Error("An expression index requires an explicit name.");
        var prefix = category == "index" ? "KEY" : category.ToUpperInvariant() + " KEY";
        var definition = $"{prefix} {SqlSyntax.Quote(name)} {statement.Text(tokens[i..])}";
        Add(new TablePart(TablePartKind.Index, name, definition, IndexSignature(category, tokens, i, open), statement,
            Columns: columns, Unique: category == "unique") { SimpleKey = simple });
    }

    private static int FindOpeningParen(SqlStatement statement, SqlToken[] tokens, int start)
    {
        var open = Array.FindIndex(tokens, start, token => token.Is("("));
        if (open < 0 || (open != start && !(open == start + 2 && Match(tokens, start, "USING"))))
            throw statement.Error("Expected an index column list.");
        return open;
    }

    private static string[] ReadIndexParts(SqlStatement statement, SqlToken[] tokens, int open, out int close, out bool simple)
    {
        close = SqlSyntax.ClosingParen(statement, tokens, open);
        var parts = SqlSyntax.Split(statement, tokens[(open + 1)..close], ",").ToArray();
        simple = parts.All(part => part[0].Kind is SqlTokenKind.Word or SqlTokenKind.Identifier &&
            (part.Length == 1 || part.Length == 2 && (part[1].Is("ASC") || part[1].Is("DESC"))));
        return parts.Select(part => part[0].Is("(") ? "" : part[0].Identifier).ToArray();
    }

    private static string IndexSignature(string category, SqlToken[] tokens, int start, int open)
    {
        var normalized = tokens[start..].Where((token, i) =>
            !(token.Is("USING") && Match(tokens, i + start + 1, "BTREE")) &&
            !(token.Is("BTREE") && i > 0 && Match(tokens, i + start - 1, "USING")) &&
            !(i + start > open && token.Is("ASC")));
        return category + " " + SqlSyntax.Canonical(normalized, foldIdentifiers: true);
    }

    private void ReadForeignKey(SqlStatement statement, SqlToken[] tokens, int i, string? name)
    {
        if (!Match(tokens, i, "("))
            ReadIdentifier(statement, tokens, ref i); // MySQL ignores the optional index name in ADD FOREIGN KEY.
        var columns = ReadNameList(statement, tokens, ref i);
        if (!Match(tokens, i, "REFERENCES"))
            throw statement.Error("Expected REFERENCES in foreign key declaration.");
        i++;
        var reference = ReadName(statement, tokens, ref i, _database, _foldTables);
        var referencedColumns = ReadNameList(statement, tokens, ref i);
        if (columns.Length != referencedColumns.Length)
            throw statement.Error("Foreign key column lists must be the same length.");
        name ??= $"{_owner.Name}_ibfk_{++_foreignKeys}";

        var actions = new SortedDictionary<string, string>(StringComparer.Ordinal);
        while (i < tokens.Length)
        {
            if (!Match(tokens, i, "ON") || !(Match(tokens, i + 1, "UPDATE") || Match(tokens, i + 1, "DELETE")))
                throw statement.Error("Unsupported foreign key option.");
            var operation = tokens[i + 1].Text.ToUpperInvariant();
            i += 2;
            var length = Match(tokens, i, "SET", "NULL") || Match(tokens, i, "NO", "ACTION") ? 2 :
                Match(tokens, i, "RESTRICT") || Match(tokens, i, "CASCADE") ? 1 : 0;
            if (length == 0)
                throw statement.Error($"Unsupported ON {operation} action.");
            var value = string.Join(" ", tokens[i..(i + length)].Select(token => token.Text.ToUpperInvariant()));
            if (!actions.TryAdd(operation, value is "NO ACTION" ? "RESTRICT" : value))
                throw statement.Error($"Duplicate ON {operation} clause.");
            i += length;
        }

        var suffix = string.Concat(actions.Where(action => action.Value != "RESTRICT")
            .Select(action => $" ON {action.Key} {action.Value}"));
        var sql = $"CONSTRAINT {SqlSyntax.Quote(name)} FOREIGN KEY ({Names(columns)}) REFERENCES " +
                  $"{SqlSyntax.Quote(reference)} ({Names(referencedColumns)}){suffix}";
        var table = _foldTables ? reference.ToLowerInvariant() : reference;
        var signature = $"{Names(columns.Select(n => n.ToLowerInvariant()))} REFERENCES {SqlSyntax.Quote(table)} " +
                        $"({Names(referencedColumns.Select(n => n.ToLowerInvariant()))}){suffix}";
        Add(new TablePart(TablePartKind.ForeignKey, name, sql, signature, statement, reference, columns, referencedColumns));
    }

    private static string Names(IEnumerable<string> names) => string.Join(", ", names.Select(SqlSyntax.Quote));

    private static string[] ReadNameList(SqlStatement statement, SqlToken[] tokens, ref int i)
    {
        var end = SqlSyntax.ClosingParen(statement, tokens, i);
        var names = SqlSyntax.Split(statement, tokens[(i + 1)..end], ",").Select(part =>
        {
            var start = 0;
            var name = ReadIdentifier(statement, part, ref start);
            if (part.Length != 1)
                throw statement.Error("Expected a list of column names.");
            return name;
        }).ToArray();
        i = end + 1;
        return names;
    }

    private void Add(TablePart part)
    {
        if (!_parts.TryAdd((part.Kind, part.Name.ToUpperInvariant()), part))
            throw part.Statement.Error($"Duplicate {part.Kind} '{part.Name}' on table '{_owner.Name}'.");
    }
}
