using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using mydeploy.Schema.Deploy;

namespace mydeploy.Schema;

internal static class SchemaSql
{
    private static readonly Regex TableTokens = new(
        """'(?:''|\\[\s\S]|[^'\\])*'|"(?:""|\\[\s\S]|[^"\\])*"|`(?:``|[^`])*`|/\*[\s\S]*?\*/|--(?=\s)[^\n]*|#[^\n]*|[a-zA-Z_][a-zA-Z_0-9]*|[()]""");
    private static readonly Regex CounterValue = new(@"\G\s*=\s*[0-9]+\b");

    public static string FormatTable(string ddl)
    {
        var depth = 0;
        foreach (Match token in TableTokens.Matches(ddl))
        {
            if (token.ValueSpan is "(")
                depth++;
            else if (token.ValueSpan is ")")
                depth--;
            else if (depth == 0 && token.ValueSpan.Equals("AUTO_INCREMENT", StringComparison.OrdinalIgnoreCase))
            {
                var value = CounterValue.Match(ddl, token.Index + token.Length);
                if (!value.Success)
                    continue;

                // Remove the current table counter and leave column attributes and quoted text intact.
                var start = token.Index;
                while (start > 0 && char.IsWhiteSpace(ddl[start - 1]))
                    start--;
                ddl = ddl.Remove(start, value.Index + value.Length - start);
                break;
            }
        }

        return LayoutTable(TableEncoding.NormalizeExport(ddl).TrimEnd()) + ";\n";
    }

    private static bool IsValueList(string type) =>
        type.StartsWith("ENUM(", StringComparison.OrdinalIgnoreCase) || type.StartsWith("SET(", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] TypeModifiers = ["UNSIGNED", "SIGNED", "ZEROFILL"];

    /// <summary>
    /// Lays out a CREATE TABLE statement with one definition per line. Column names, types and the remaining column
    /// attributes are aligned in three columns; keys, constraints and table options are only indented.
    /// Falls back to the unchanged statement for DDL that cannot be parsed.
    /// </summary>
    private static string LayoutTable(string ddl)
    {
        try
        {
            var statement = new SqlScript(ddl, "SHOW CREATE TABLE").Read().Single();
            var tokens = statement.Tokens;
            if (tokens.Length < 5 || !tokens[0].Is("CREATE") || tokens[0].Start != 0)
                return ddl;
            var open = Array.FindIndex(tokens, token => token.Is("("));
            if (open < 0)
                return ddl;
            var close = SqlSyntax.ClosingParen(statement, tokens, open);
            if (close == open + 1)
                return ddl;

            var rows = new List<(string Name, string Type, string Tail, string Text)>();
            foreach (var item in SqlSyntax.Split(statement, tokens[(open + 1)..close], ","))
            {
                var text = ddl[item[0].Start..item[^1].End];
                if (item[0].Kind != SqlTokenKind.Identifier || item.Length < 2)
                {
                    rows.Add(("", "", "", text));
                    continue;
                }

                var typeEnd = 2;
                if (typeEnd < item.Length && item[typeEnd].Is("("))
                    typeEnd = SqlSyntax.ClosingParen(statement, item, typeEnd) + 1;
                while (typeEnd < item.Length && item[typeEnd].Kind == SqlTokenKind.Word &&
                       TypeModifiers.Contains(item[typeEnd].Text, StringComparer.OrdinalIgnoreCase))
                    typeEnd++;

                rows.Add((item[0].Text, ddl[item[1].Start..item[typeEnd - 1].End],
                    typeEnd < item.Length ? ddl[item[typeEnd].Start..item[^1].End] : "", text));
            }

            var columns = rows.Where(row => row.Name != "").ToList();
            var nameWidth = columns.Count == 0 ? 0 : columns.Max(row => row.Name.Length);
            // ENUM and SET lists can be arbitrarily long, so they never widen the type column; they only
            // line up with the others when they happen to fit.
            var typeWidth = columns.Where(row => !IsValueList(row.Type)).Select(row => row.Type.Length).DefaultIfEmpty(0).Max();

            var sql = new StringBuilder(ddl[..tokens[open].End]).Append('\n');
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                sql.Append("    ");
                if (row.Name == "")
                    sql.Append(row.Text);
                else
                {
                    sql.Append(row.Name.PadRight(nameWidth)).Append(' ');
                    sql.Append(row.Tail == "" ? row.Type : row.Type.PadRight(typeWidth) + " " + row.Tail);
                }
                sql.Append(i < rows.Count - 1 ? ",\n" : "\n");
            }

            return sql.Append(ddl[tokens[close].Start..]).ToString();
        }
        catch (FormatException)
        {
            // The exporter also serves DDL constructs that the deploy parser does not understand.
            return ddl;
        }
    }

    public static string FormatStoredObject(string ddl, string charset, string collation, string? sqlMode,
        string? databaseCollation, int? triggerOrder)
    {
        var sql = new StringBuilder();
        sql.Append("-- Source character_set_client = ").Append(charset).Append('\n');
        if (databaseCollation != null)
            sql.Append("-- Source database collation = ").Append(databaseCollation).Append('\n');
        if (triggerOrder.HasValue)
            sql.Append("-- Trigger action order = ").Append(triggerOrder.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');

        return sql.Append(FormatDeploymentObject(ddl, collation, sqlMode, useDelimiter: sqlMode != null)).ToString();
    }

    public static string FormatDeploymentObject(string ddl, string? collation, string? sqlMode, bool useDelimiter)
    {
        var sql = new StringBuilder();
        if (collation != null)
        {
            sql.Append("SET @mydeploy_character_set_client = @@SESSION.character_set_client, ")
                .Append("@mydeploy_collation_connection = @@SESSION.collation_connection;\n");
            // Project files contain UTF-8 regardless of the original client encoding.
            sql.Append("SET SESSION character_set_client = 'utf8mb4', SESSION collation_connection = ")
                .Append(QuoteSetting(collation)).Append(";\n");
        }
        if (sqlMode != null)
            sql.Append("SET @mydeploy_sql_mode = @@SESSION.sql_mode;\n")
                .Append("SET SESSION sql_mode = ").Append(QuoteSetting(sqlMode)).Append(";\n");

        ddl = ddl.TrimEnd();
        if (useDelimiter)
        {
            var delimiter = "$$";
            while (ddl.Contains(delimiter, StringComparison.Ordinal))
                delimiter += "$";

            sql.Append("DELIMITER ").Append(delimiter).Append('\n')
                .Append(ddl).Append('\n').Append(delimiter).Append('\n')
                .Append("DELIMITER ;\n");
        }
        else
            sql.Append(ddl).Append(";\n");
        if (sqlMode != null)
            sql.Append("SET SESSION sql_mode = @mydeploy_sql_mode;\n");
        if (collation != null)
            sql.Append("SET SESSION character_set_client = @mydeploy_character_set_client, ")
                .Append("SESSION collation_connection = @mydeploy_collation_connection;\n");

        return sql.ToString();
    }

    private static string QuoteSetting(string value) => $"'{value.Replace("'", "''")}'";
}
