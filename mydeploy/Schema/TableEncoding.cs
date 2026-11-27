using mydeploy.Schema.Deploy;
using static mydeploy.Schema.Deploy.DesiredSchema;

namespace mydeploy.Schema;

internal static class TableEncoding
{
    private readonly record struct Attribute(string Name, int Start, int End);

    public static string NormalizeExport(string ddl)
    {
        try
        {
            var statement = new SqlScript(ddl, "SHOW CREATE TABLE").Read().Single();
            var tokens = statement.Tokens;
            // SHOW CREATE uses an unqualified, quoted table name.
            if (!Match(tokens, 0, "CREATE", "TABLE") || !Match(tokens, 3, "("))
                return ddl;
            var close = SqlSyntax.ClosingParen(statement, tokens, 3);
            var options = tokens[(close + 1)..];
            var (charset, collation, _) = ReadAttributes(options);
            if (collation == null)
                return ddl;

            var removals = new List<(int Start, int End)>();
            foreach (var column in SqlSyntax.Split(statement, tokens[4..close], ","))
            {
                if (column[0].Kind != SqlTokenKind.Identifier)
                    continue;
                foreach (var attribute in RedundantAttributes(column, charset?.Name, collation.Value.Name))
                {
                    var start = column[attribute.Start].Start;
                    while (start > column[0].End && char.IsWhiteSpace(ddl[start - 1]))
                        start--;
                    removals.Add((start, column[attribute.End - 1].End));
                }
            }
            foreach (var (start, end) in removals.OrderByDescending(range => range.Start))
                ddl = ddl.Remove(start, end - start);
            return ddl;
        }
        catch (FormatException)
        {
            // The exporter also serves DDL constructs that the deploy parser does not understand.
            return ddl;
        }
    }

    public static SqlToken[] NormalizeColumn(SqlToken[] tokens, IReadOnlyDictionary<string, string> tableOptions)
    {
        if (!tableOptions.TryGetValue("COLLATE", out var collation))
            return tokens;
        var charset = tableOptions.GetValueOrDefault("CHARSET");
        var redundant = RedundantAttributes(tokens, charset?.Trim('\'', '"', '`'), collation.Trim('\'', '"', '`'));
        return redundant.Length == 0 ? tokens : tokens.Where((_, i) =>
            !redundant.Any(attribute => i >= attribute.Start && i < attribute.End)).ToArray();
    }

    private static Attribute[] RedundantAttributes(SqlToken[] column, string? tableCharset, string tableCollation)
    {
        var (charset, collation, ambiguous) = ReadAttributes(column);
        // A character set on its own may choose that charset's default collation rather than the table default.
        if (ambiguous || collation == null || !collation.Value.Name.Equals(tableCollation, StringComparison.OrdinalIgnoreCase))
            return [];
        if (charset == null)
            return [collation.Value];
        return charset.Value.Name.Equals(tableCharset, StringComparison.OrdinalIgnoreCase)
            ? [charset.Value, collation.Value] : [];
    }

    private static (Attribute? Charset, Attribute? Collation, bool Ambiguous) ReadAttributes(SqlToken[] tokens)
    {
        Attribute? charset = null;
        Attribute? collation = null;
        var depth = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Is("("))
                depth++;
            else if (tokens[i].Is(")"))
                depth--;
            if (depth != 0)
                continue;

            // BINARY can affect the effective collation even when a charset is also present.
            if (tokens[i].Is("BINARY"))
                return (null, null, true);
            var charsetLength = Match(tokens, i, "CHARACTER", "SET") ? 2 : Match(tokens, i, "CHARSET") ? 1 : 0;
            if (charsetLength == 0 && !tokens[i].Is("COLLATE"))
                continue;
            var nameIndex = i + Math.Max(1, charsetLength);
            if (Match(tokens, nameIndex, "="))
                nameIndex++;
            if (nameIndex >= tokens.Length || tokens[nameIndex].Kind == SqlTokenKind.Symbol)
                return (null, null, true);
            var attribute = new Attribute(tokens[nameIndex].Identifier.Trim('\'', '"'), i, nameIndex + 1);
            if (charsetLength != 0 && charset == null)
                charset = attribute;
            else if (charsetLength == 0 && collation == null)
                collation = attribute;
            else
                return (null, null, true);
            i = nameIndex;
        }
        return (charset, collation, false);
    }
}
