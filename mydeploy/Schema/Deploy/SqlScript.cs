using System.Globalization;

namespace mydeploy.Schema.Deploy;

internal enum SqlTokenKind { Word, Identifier, String, Symbol, VersionComment }

internal readonly record struct SqlToken(string Text, SqlTokenKind Kind, int Start, int End)
{
    public bool Is(string text) => Kind is SqlTokenKind.Word or SqlTokenKind.Symbol &&
                                     Text.Equals(text, StringComparison.OrdinalIgnoreCase);

    public string Identifier => Kind == SqlTokenKind.Identifier
        ? Text[1..^1].Replace(new string(Text[0], 2), Text[..1], StringComparison.Ordinal)
        : Text;

    public bool IsVersionedNotEnforced => Kind == SqlTokenKind.VersionComment;
}

internal sealed record SqlStatement(string Source, int Line, string Sql, SqlToken[] Tokens, SqlSettings Settings, int? TriggerOrder)
{
    public FormatException Error(string message) => new($"{Source}:{Line}: {message}");

    public string Text(SqlToken[] tokens) =>
        Sql[(tokens[0].Start - Tokens[0].Start)..(tokens[^1].End - Tokens[0].Start)].Trim();
}

internal sealed record SqlSettings(string? Mode = null, string? Collation = null)
{
    public bool HasMode(string mode) => Mode?.Split(',').Any(value => value.Equals(mode, StringComparison.OrdinalIgnoreCase) ||
        mode == "ANSI_QUOTES" && value.Equals("ANSI", StringComparison.OrdinalIgnoreCase)) == true;
}

/// Splits SQL text into statements. Schema files only allow session settings that affect parsing. A pass-through
/// script (predeploy.sql, postdeploy.sql, shadow.sql) yields every statement, including SET, for the server to run.
internal sealed class SqlScript(string text, string source, SqlSettings? initialSettings = null, bool passThrough = false)
{
    private readonly Dictionary<string, string?> _savedSettings = new(StringComparer.OrdinalIgnoreCase);
    private SqlSettings _settings = initialSettings ?? new();
    private string _delimiter = ";";
    private int _offset;
    private int _line = 1;
    private int? _triggerOrder;

    public IEnumerable<SqlStatement> Read()
    {
        var tokens = new List<SqlToken>();
        var statementLine = 1;
        while (_offset < text.Length)
        {
            if (SkipTrivia(tokens.Count == 0))
                continue;
            if (At(_delimiter))
            {
                Advance(_delimiter.Length);
                if (tokens.Count != 0)
                {
                    var statement = Finish(tokens, statementLine);
                    if (statement != null)
                        yield return statement;
                }
                continue;
            }

            if (tokens.Count == 0)
                statementLine = _line;
            var token = ReadToken();
            if (tokens.Count == 0 && token.Is("DELIMITER"))
            {
                ReadDelimiter();
                continue;
            }
            tokens.Add(token);
        }

        if (tokens.Count != 0)
        {
            if (_delimiter != ";")
                throw Error(statementLine, $"Expected '{_delimiter}' at the end of the statement.");
            var statement = Finish(tokens, statementLine);
            if (statement != null)
                yield return statement;
        }
    }

    private SqlStatement? Finish(List<SqlToken> tokens, int line)
    {
        var first = tokens[0].Start;
        var statement = new SqlStatement(source, line, text[first..tokens[^1].End], tokens.ToArray(), _settings, _triggerOrder);
        tokens.Clear();
        if (statement.Tokens[0].Is("SET"))
        {
            if (!passThrough)
            {
                ReadSettings(statement);
                return null;
            }
            // Track SQL mode changes the lexer understands. The server evaluates every other assignment.
            try { ReadSettings(statement); }
            catch (FormatException) { }
        }
        _triggerOrder = null;
        return statement;
    }

    private bool SkipTrivia(bool beforeStatement)
    {
        if (char.IsWhiteSpace(text[_offset]) || (_offset == 0 && text[_offset] == '\uFEFF'))
        {
            Advance(1);
            return true;
        }
        if (At("/*"))
        {
            var end = text.IndexOf("*/", _offset + 2, StringComparison.Ordinal);
            if (end < 0)
                throw Error(_line, "Unterminated block comment.");
            if (At("/*!") && passThrough)
                return false;
            if (At("/*!"))
            {
                var directive = text[(_offset + 3)..end].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (beforeStatement || directive.Length != 3 || directive[0] != "80016" ||
                    !directive[1].Equals("NOT", StringComparison.OrdinalIgnoreCase) ||
                    !directive[2].Equals("ENFORCED", StringComparison.OrdinalIgnoreCase))
                    throw Error(_line, "Unsupported executable MySQL comment.");
                return false;
            }
            Advance(end + 2 - _offset);
            return true;
        }
        if (text[_offset] == '#' || (At("--") && (_offset + 2 == text.Length || char.IsWhiteSpace(text[_offset + 2]))))
        {
            var end = LineEnd();
            const string orderPrefix = "-- Trigger action order = ";
            if (beforeStatement && At(orderPrefix))
            {
                var value = text.AsSpan(_offset + orderPrefix.Length, end - _offset - orderPrefix.Length).Trim();
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var order) || order < 1)
                    throw Error(_line, "Trigger action order must be a positive integer.");
                _triggerOrder = order;
            }
            Advance(end - _offset);
            return true;
        }
        return false;
    }

    private SqlToken ReadToken()
    {
        var start = _offset;
        var c = text[_offset];
        if (At("/*!"))
        {
            Advance(text.IndexOf("*/", _offset + 3, StringComparison.Ordinal) + 2 - _offset);
            return Token(SqlTokenKind.VersionComment);
        }
        if (c is '\'' or '"' or '`')
        {
            var kind = c == '`' || (c == '"' && _settings.HasMode("ANSI_QUOTES")) ? SqlTokenKind.Identifier : SqlTokenKind.String;
            var startLine = _line;
            Advance(1);
            while (_offset < text.Length)
            {
                if (text[_offset] == '\\' && kind == SqlTokenKind.String && !_settings.HasMode("NO_BACKSLASH_ESCAPES"))
                {
                    Advance(Math.Min(2, text.Length - _offset));
                    continue;
                }
                if (text[_offset] == c)
                {
                    Advance(1);
                    if (_offset == text.Length || text[_offset] != c)
                        return Token(kind);
                }
                Advance(1);
            }
            throw Error(startLine, "Unterminated quoted SQL token.");
        }
        if (IsWord(c))
        {
            do { Advance(1); }
            while (_offset < text.Length && IsWord(text[_offset]) && !At(_delimiter));
            return Token(SqlTokenKind.Word);
        }
        Advance(1);
        return Token(SqlTokenKind.Symbol);

        SqlToken Token(SqlTokenKind kind) => new(text[start.._offset], kind, start, _offset);
    }

    private void ReadDelimiter()
    {
        var end = LineEnd();
        var delimiter = text[_offset..end].Trim();
        if (delimiter.Length == 0 || delimiter.Any(c => char.IsWhiteSpace(c) || c is '\\' or '\'' or '"' or '`') ||
            delimiter.StartsWith('#') || delimiter.StartsWith("--", StringComparison.Ordinal) || delimiter.StartsWith("/*", StringComparison.Ordinal))
            throw Error(_line, "Invalid DELIMITER directive.");
        _delimiter = delimiter;
        Advance(end - _offset);
    }

    private void ReadSettings(SqlStatement statement)
    {
        var tokens = statement.Tokens;
        if (DesiredSchema.Match(tokens, 1, "NAMES"))
        {
            if (!DesiredSchema.Match(tokens, 2, "utf8mb4") ||
                tokens.Length != 3 && (!DesiredSchema.Match(tokens, 3, "COLLATE") || tokens.Length != 5))
                throw statement.Error("Expected SET NAMES utf8mb4 with an optional COLLATE clause.");
            _settings = _settings with { Collation = tokens.Length == 5 ? ReadSettingValue(statement, "collation_connection", tokens[4]) : null };
            return;
        }
        foreach (var assignment in SqlSyntax.Split(statement, statement.Tokens[1..], ","))
        {
            var equals = Array.FindIndex(assignment, token => token.Is("="));
            if (equals <= 0 || equals == assignment.Length - 1)
                throw statement.Error("Expected a supported SET SESSION assignment.");
            var lhs = string.Concat(assignment[..equals].Select(token => token.Text)).ToLowerInvariant();
            var rhs = assignment[(equals + 1)..];
            if (lhs.StartsWith("@mydeploy_", StringComparison.Ordinal) && !lhs.StartsWith("@@", StringComparison.Ordinal))
            {
                var variable = lhs[10..];
                var reference = string.Concat(rhs.Select(token => token.Text));
                if (variable is not ("sql_mode" or "character_set_client" or "collation_connection") ||
                    !reference.Equals("@@SESSION." + variable, StringComparison.OrdinalIgnoreCase))
                    throw statement.Error("Unsupported saved session setting.");
                _savedSettings[variable] = variable == "sql_mode" ? _settings.Mode : variable == "collation_connection" ? _settings.Collation : null;
                continue;
            }

            var setting = lhs.StartsWith("session", StringComparison.Ordinal) ? lhs[7..] :
                lhs.StartsWith("@@session.", StringComparison.Ordinal) ? lhs[10..] : lhs;
            if (setting is not ("sql_mode" or "character_set_client" or "collation_connection"))
                throw statement.Error("Only SQL mode, client character set, and connection collation can be set in schema files.");
            string? value;
            if (rhs.Length == 1 && (rhs[0].Kind == SqlTokenKind.String || setting != "sql_mode" && rhs[0].Kind == SqlTokenKind.Word))
                value = ReadSettingValue(statement, setting, rhs[0]);
            else if (string.Concat(rhs.Select(token => token.Text)).Equals("@mydeploy_" + setting, StringComparison.OrdinalIgnoreCase) &&
                     _savedSettings.TryGetValue(setting, out var saved))
                value = saved;
            else
                throw statement.Error($"Expected a literal or a saved value for {setting}.");

            _settings = setting switch
            {
                "sql_mode" => _settings with { Mode = value },
                "collation_connection" => _settings with { Collation = value },
                _ when value is null or "utf8mb4" => _settings,
                _ => throw statement.Error("Schema files are UTF-8. Use utf8mb4 as the client character set.")
            };
        }
    }

    private static string ReadSettingValue(SqlStatement statement, string setting, SqlToken token)
    {
        if (token.Kind is not (SqlTokenKind.String or SqlTokenKind.Word))
            throw statement.Error($"Invalid value for {setting}.");
        var value = token.Kind == SqlTokenKind.String ? token.Text[1..^1] : token.Text.ToLowerInvariant();
        if (setting == "sql_mode")
            value = string.Join(',', value.Split(',', StringSplitOptions.TrimEntries));
        if (!value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_' || setting == "sql_mode" && c == ','))
            throw statement.Error($"Invalid value for {setting}.");
        return value;
    }

    private int LineEnd()
    {
        var end = text.IndexOf('\n', _offset);
        return end < 0 ? text.Length : end;
    }

    private bool At(string value) => text.AsSpan(_offset).StartsWith(value, StringComparison.Ordinal);
    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' || c >= '\u0080' && !char.IsWhiteSpace(c);
    private FormatException Error(int line, string message) => new($"{source}:{line}: {message}");

    private void Advance(int length)
    {
        var end = _offset + length;
        while (_offset < end)
        {
            if (text[_offset++] == '\n')
                _line++;
        }
    }
}

internal static class SqlSyntax
{
    public static string Quote(string name) => $"`{name.Replace("`", "``", StringComparison.Ordinal)}`";

    public static IEnumerable<SqlToken[]> Split(SqlStatement statement, SqlToken[] tokens, string separator)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Is("("))
                depth++;
            else if (tokens[i].Is(")") && --depth < 0)
                throw statement.Error("Unexpected closing parenthesis.");
            else if (depth == 0 && tokens[i].Is(separator))
            {
                if (i == start)
                    throw statement.Error("Expected a SQL definition.");
                yield return tokens[start..i];
                start = i + 1;
            }
        }
        if (depth != 0)
            throw statement.Error("Unbalanced parentheses.");
        if (start == tokens.Length)
            throw statement.Error("Expected a SQL definition.");
        yield return tokens[start..];
    }

    public static int ClosingParen(SqlStatement statement, SqlToken[] tokens, int open)
    {
        if (open >= tokens.Length || !tokens[open].Is("("))
            throw statement.Error("Expected an opening parenthesis.");
        var depth = 1;
        for (var i = open + 1; i < tokens.Length; i++)
        {
            if (tokens[i].Is("("))
                depth++;
            else if (tokens[i].Is(")") && --depth == 0)
                return i;
        }
        throw statement.Error("Unbalanced parentheses.");
    }

    public static string Canonical(IEnumerable<SqlToken> tokens, bool foldIdentifiers = false) =>
        string.Join(" ", tokens.Select(token => token.Kind switch
        {
            SqlTokenKind.Identifier => CanonicalIdentifier(token.Identifier, foldIdentifiers),
            SqlTokenKind.Word when foldIdentifiers => token.Identifier.ToLowerInvariant(),
            _ => token.Text
        }));

    private static string CanonicalIdentifier(string name, bool foldIdentifiers)
    {
        if (foldIdentifiers)
            name = name.ToLowerInvariant();
        return name.All(c => char.IsLetterOrDigit(c) || c is '_' or '$') && !char.IsAsciiDigit(name[0]) ? name : Quote(name);
    }
}
