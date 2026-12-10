using System.Text.RegularExpressions;

namespace mydeploy.Shadow;

/// Adjusts mysqldump output for a local server while it streams into mysql.
/// <remarks>
/// DEFINER clauses name production accounts that rarely exist locally, so the loading account becomes the definer.
/// NO_AUTO_CREATE_USER comes from MySQL 5.7 dumps and is rejected by MySQL 8.0 and later. Row data is never changed:
/// lines that start with INSERT pass through untouched.
/// </remarks>
internal static partial class DumpFilter
{
    public static string Line(string line)
    {
        if (line.StartsWith("INSERT ", StringComparison.Ordinal))
            return line;
        if (line.Contains("DEFINER", StringComparison.OrdinalIgnoreCase))
            line = Definer().Replace(line, "");
        if (line.Contains("NO_AUTO_CREATE_USER", StringComparison.Ordinal))
            line = line.Replace("NO_AUTO_CREATE_USER,", "", StringComparison.Ordinal)
                .Replace(",NO_AUTO_CREATE_USER", "", StringComparison.Ordinal)
                .Replace("NO_AUTO_CREATE_USER", "", StringComparison.Ordinal);
        return line;
    }

    private const string Part = @"(?:`(?:[^`]|``)*`|'(?:[^'\\]|\\.|'')*'|""(?:[^""\\]|\\.)*""|[A-Za-z0-9_$.%:-]+)";

    [GeneratedRegex(@"DEFINER\s*=\s*" + Part + @"\s*@\s*" + Part + @"\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Definer();
}
