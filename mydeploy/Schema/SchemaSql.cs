using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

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

        return TableEncoding.NormalizeExport(ddl).TrimEnd() + ";\n";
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
