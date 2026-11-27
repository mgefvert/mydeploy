using System.Text.RegularExpressions;
using static mydeploy.Schema.Deploy.DesiredSchema;

namespace mydeploy.Schema.Deploy;

internal sealed record DeploymentStep(string Sql, string? Risk = null)
{
    public SqlSettings Settings { get; init; } = new();
    public bool UseDelimiter { get; init; }
    public bool IsTableDdl { get; init; }
    public string? EmptyTableGuard { get; init; }
    public DeploymentTableChecks? RowChecks { get; init; }

    public string Render() => SchemaSql.FormatDeploymentObject(Sql, Settings.Collation, Settings.Mode, UseDelimiter).TrimEnd();
}

internal sealed record DeploymentCheck(string Sql, string Failure);
internal sealed record DeploymentTableChecks(string Table, IReadOnlyList<DeploymentCheck> Checks);

internal sealed class DeploymentPlan
{
    private static readonly Regex Varchar = new(@"^(varchar|varbinary) \( ([0-9]+) \)(.*)$");
    private static readonly Regex Integer = new(@"^(tinyint|smallint|mediumint|int|bigint)(?: \( [0-9]+ \))?(.*)$");
    private static readonly Regex Decimal = new(@"^decimal \( ([0-9]+) , ([0-9]+) \)(.*)$");
    private static readonly string[] IntegerTypes = ["tinyint", "smallint", "mediumint", "int", "bigint"];
    private readonly List<DeploymentStep> _steps = [];
    private readonly List<DeploymentCheck> _checks = [];

    public IReadOnlyList<DeploymentStep> Steps => _steps;
    public IReadOnlyList<DeploymentCheck> Checks => _checks;

    public static DeploymentPlan Build(DesiredSchema desired, DesiredSchema live)
    {
        var plan = new DeploymentPlan();
        var desiredTables = Ordered(desired, SchemaObjectType.Table);
        var liveTables = Ordered(live, SchemaObjectType.Table);
        ValidateReferences(desired, desiredTables);
        var existingChanges = new Dictionary<ObjectKey, DeploymentStep>();
        foreach (var table in desiredTables)
        {
            var current = live.Find(SchemaObjectType.Table, table.Name);
            if (current != null && CompareTable(table, current) is { } change)
            {
                existingChanges.Add(desired.Key(table.Type, table.Name), change);
                if (change.RowChecks != null)
                    plan._checks.AddRange(change.RowChecks.Checks);
                plan.CheckTableData(table, current);
            }
        }

        bool TableChanges(string name) =>
            desired.Find(SchemaObjectType.Table, name) == null ||
            live.Find(SchemaObjectType.Table, name) == null ||
            existingChanges.ContainsKey(desired.Key(SchemaObjectType.Table, name));

        var desiredViews = OrderViews(desired);
        var liveViews = OrderViews(live);
        var replaceViews = new HashSet<ObjectKey>();
        foreach (var view in desiredViews)
        {
            var current = live.Find(view.Type, view.Name);
            if (current == null || !Equivalent(view, current) || ViewRelations(desired, view).Any(name =>
                    replaceViews.Contains(desired.Key(SchemaObjectType.View, name)) ||
                    (desired.Find(SchemaObjectType.Table, name) != null || live.Find(SchemaObjectType.Table, name) != null) && TableChanges(name)))
                replaceViews.Add(desired.Key(view.Type, view.Name));
        }

        var affectedLiveViews = new HashSet<ObjectKey>();
        foreach (var view in liveViews)
        {
            if (desired.Find(view.Type, view.Name) == null || ViewRelations(live, view).Any(name =>
                    affectedLiveViews.Contains(live.Key(SchemaObjectType.View, name)) ||
                    live.Find(SchemaObjectType.Table, name) != null && TableChanges(name)))
                affectedLiveViews.Add(live.Key(view.Type, view.Name));
        }
        foreach (var view in liveViews.Reverse())
        {
            if (desired.Find(view.Type, view.Name) == null)
                plan.Drop(view);
            else if (affectedLiveViews.Contains(live.Key(view.Type, view.Name)))
            {
                plan.Drop(view);
                replaceViews.Add(desired.Key(view.Type, view.Name));
            }
        }

        var targetTriggerGroups = TriggerGroups(desired);
        var liveTriggerGroups = TriggerGroups(live);
        var changedTriggerGroups = liveTriggerGroups.Keys.Union(targetTriggerGroups.Keys).Where(group =>
        {
            var wanted = targetTriggerGroups.GetValueOrDefault(group, []);
            var current = liveTriggerGroups.GetValueOrDefault(group, []);
            return wanted.Length != current.Length || wanted.Length != 0 && TableChanges(wanted[0].TriggerTable!) ||
                   !wanted.Zip(current).All(pair =>
                       desired.Key(SchemaObjectType.Trigger, pair.First.Name) == desired.Key(SchemaObjectType.Trigger, pair.Second.Name) &&
                       Equivalent(pair.First, pair.Second));
        }).OrderBy(group => group.Table, StringComparer.Ordinal).ThenBy(group => group.Event, StringComparer.Ordinal).ToArray();

        foreach (var group in changedTriggerGroups)
        {
            foreach (var trigger in liveTriggerGroups.GetValueOrDefault(group, []).Reverse())
                plan.Drop(trigger);
        }

        var droppedKeys = new HashSet<(ObjectKey Table, string Key)>();
        foreach (var table in liveTables)
        {
            foreach (var key in Parts(table, TablePartKind.ForeignKey))
            {
                var wanted = desired.Find(table.Type, table.Name)?.Table?.Find(key.Kind, key.Name);
                if (TableChanges(table.Name) || TableChanges(key.ReferenceTable!) || wanted?.Signature != key.Signature)
                {
                    droppedKeys.Add((desired.Key(table.Type, table.Name), key.Name.ToUpperInvariant()));
                    plan.Add($"ALTER TABLE {SqlSyntax.Quote(table.Name)} DROP FOREIGN KEY {SqlSyntax.Quote(key.Name)}", tableDdl: true);
                }
            }
        }

        foreach (var table in liveTables.Where(table => desired.Find(table.Type, table.Name) == null))
            plan.Drop(table, "Drops a table and its data.");

        foreach (var table in desiredTables)
        {
            if (live.Find(table.Type, table.Name) == null)
                plan._steps.Add(new DeploymentStep(table.Table!.CreateSql()) { Settings = table.Statement.Settings, IsTableDdl = true });
            else if (existingChanges.TryGetValue(desired.Key(table.Type, table.Name), out var change))
                plan._steps.Add(change);
        }

        // Both sides (and supporting indexes) exist before adding any FK, even for a cycle or self-reference.
        foreach (var table in desiredTables)
        {
            foreach (var key in Parts(table, TablePartKind.ForeignKey))
            {
                if (droppedKeys.Contains((desired.Key(table.Type, table.Name), key.Name.ToUpperInvariant())) ||
                    live.Find(table.Type, table.Name)?.Table?.Find(key.Kind, key.Name) == null)
                {
                    plan.CheckForeignKeyData(table, key, desired, live);
                    plan.Add($"ALTER TABLE {SqlSyntax.Quote(table.Name)} ADD {key.Sql}", tableDdl: true);
                }
            }
        }

        foreach (var type in new[] { SchemaObjectType.Function, SchemaObjectType.Procedure })
        {
            foreach (var routine in Ordered(live, type).Where(routine => desired.Find(type, routine.Name) == null))
                plan.Drop(routine);
            foreach (var routine in Ordered(desired, type))
            {
                var current = live.Find(type, routine.Name);
                if (current != null && Equivalent(routine, current))
                    continue;
                if (current != null)
                    plan.Drop(current);
                plan.Create(routine);
            }
        }

        foreach (var view in desiredViews.Where(view => replaceViews.Contains(desired.Key(view.Type, view.Name))))
            plan.Create(view, replaceView: live.Find(view.Type, view.Name) != null &&
                                           !affectedLiveViews.Contains(live.Key(view.Type, view.Name)));

        foreach (var group in changedTriggerGroups)
        {
            foreach (var trigger in targetTriggerGroups.GetValueOrDefault(group, []))
                plan.Create(trigger);
        }
        return plan;
    }

    private static DeploymentStep? CompareTable(SchemaDeclaration wanted, SchemaDeclaration current)
    {
        var planned = new List<string>();
        var risks = new SortedSet<string>(StringComparer.Ordinal);
        var nullChecks = new List<DeploymentCheck>();
        var columns = Parts(wanted, TablePartKind.Column);
        var currentColumns = Parts(current, TablePartKind.Column);
        var desiredTable = wanted.Table!;
        var liveTable = current.Table!;
        var modifiesExistingColumns = false;

        foreach (var part in current.Table!.Parts.Where(part => part.Kind != TablePartKind.ForeignKey))
        {
            var replacement = desiredTable.Find(part.Kind, part.Name);
            if (replacement != null && (part.Kind == TablePartKind.Column || part.Signature == replacement.Signature))
                continue;
            var name = SqlSyntax.Quote(part.Name);
            planned.Add(part.Kind switch
            {
                TablePartKind.Column => $"DROP COLUMN {name}",
                TablePartKind.PrimaryKey => "DROP PRIMARY KEY",
                TablePartKind.Check => $"DROP CHECK {name}",
                _ => $"DROP INDEX {name}"
            });
            if (part.Kind == TablePartKind.Column)
                risks.Add($"Drops column {name} and its data.");
        }

        var remainingOrder = currentColumns.Where(column => desiredTable.Find(column.Kind, column.Name) != null)
            .Select(column => column.Name).ToList();
        for (var i = 0; i < columns.Length; i++)
        {
            var column = columns[i];
            var before = liveTable.Find(column.Kind, column.Name);
            var position = i == 0 ? " FIRST" : $" AFTER {SqlSyntax.Quote(columns[i - 1].Name)}";
            var oldPosition = remainingOrder.FindIndex(name => name.Equals(column.Name, StringComparison.OrdinalIgnoreCase));
            var moved = oldPosition != i;
            if (before == null)
                planned.Add("ADD COLUMN " + column.Sql + position);
            else if (moved || before.Signature != column.Signature)
            {
                modifiesExistingColumns = true;
                planned.Add("MODIFY COLUMN " + column.Sql + (moved ? position : ""));
                if (before.ValueSignature != column.ValueSignature && !ProvenWidening(before, column))
                    risks.Add($"Changes column {SqlSyntax.Quote(column.Name)} with a possible loss or conversion of data.");
                if (before.IsNullable && !column.IsNullable)
                {
                    var table = SqlSyntax.Quote(current.Name);
                    var name = SqlSyntax.Quote(column.Name);
                    nullChecks.Add(new DeploymentCheck($"SELECT 1 FROM {table} WHERE {name} IS NULL LIMIT 1",
                        $"Column {table}.{name} contains NULL values."));
                }
            }
            if (oldPosition >= 0)
                remainingOrder.RemoveAt(oldPosition);
            remainingOrder.Insert(i, column.Name);
        }

        foreach (var part in desiredTable.Parts.Where(part => part.Kind is not (TablePartKind.Column or TablePartKind.ForeignKey)))
        {
            if (liveTable.Find(part.Kind, part.Name)?.Signature != part.Signature)
                planned.Add("ADD " + part.Sql);
        }

        foreach (var (option, value) in desiredTable.Options.OrderBy(option => option.Key, StringComparer.Ordinal))
        {
            if (option == "AUTO_INCREMENT")
                continue; // An explicit seed is meaningful when creating a fresh table.
            var comparison = option == "COMMENT" ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (value.Equals(liveTable.Options.GetValueOrDefault(option), comparison))
                continue;
            if (option is "CHARSET" or "COLLATE")
            {
                planned.Add($"{(option == "CHARSET" ? "DEFAULT CHARACTER SET" : "DEFAULT COLLATE")} = {value}");
                if (modifiesExistingColumns)
                    risks.Add($"Changes the table's {option} setting while modifying existing columns.");
            }
            else
            {
                planned.Add($"{option} = {value}");
                if (option == "ENGINE")
                    risks.Add($"Changes the table's {option} setting.");
            }
        }
        if (planned.Count == 0)
            return null;
        return new DeploymentStep($"ALTER TABLE {SqlSyntax.Quote(wanted.Name)}\n  {string.Join(",\n  ", planned)}",
            risks.Count == 0 ? null : string.Join(" ", risks))
        {
            Settings = wanted.Statement.Settings,
            IsTableDdl = true,
            EmptyTableGuard = risks.Count == 0 ? null : current.Name,
            RowChecks = nullChecks.Count == 0 ? null : new DeploymentTableChecks(current.Name, nullChecks)
        };
    }

    private void CheckTableData(SchemaDeclaration wanted, SchemaDeclaration current)
    {
        var table = SqlSyntax.Quote(current.Name);
        foreach (var key in wanted.Table!.Parts.Where(part => part.Unique && part.SimpleKey))
        {
            if (key.Signature == current.Table!.Find(key.Kind, key.Name)?.Signature ||
                !UnchangedValueColumns(key.Columns!, wanted.Table, current.Table))
                continue;
            var columns = key.Columns!.Select(SqlSyntax.Quote).ToArray();
            var nonNull = string.Join(" AND ", columns.Select(column => $"{column} IS NOT NULL"));
            var keyColumns = string.Join(", ", columns);
            _checks.Add(new DeploymentCheck(
                $"SELECT 1 FROM {table} WHERE {nonNull} GROUP BY {keyColumns} HAVING COUNT(*) > 1 LIMIT 1",
                $"Table {table} contains duplicate values for key {SqlSyntax.Quote(key.Name)}."));
        }
    }

    private void CheckForeignKeyData(SchemaDeclaration child, TablePart key, DesiredSchema desired, DesiredSchema live)
    {
        var parent = desired.Find(SchemaObjectType.Table, key.ReferenceTable!)!;
        var sourceChild = live.Find(child.Type, child.Name);
        var sourceParent = live.Find(parent.Type, parent.Name);
        if (sourceChild == null || sourceParent == null ||
            !UnchangedValueColumns(key.Columns!, child.Table!, sourceChild.Table!) ||
            !UnchangedValueColumns(key.ReferenceColumns!, parent.Table!, sourceParent.Table!))
            return;

        var childTable = SqlSyntax.Quote(sourceChild.Name);
        var parentTable = SqlSyntax.Quote(sourceParent.Name);
        var childColumns = key.Columns!.Select(name => $"c.{SqlSyntax.Quote(name)}").ToArray();
        var parentColumns = key.ReferenceColumns!.Select(name => $"p.{SqlSyntax.Quote(name)}");
        var nonNull = string.Join(" AND ", childColumns.Select(name => $"{name} IS NOT NULL"));
        var match = string.Join(" AND ", childColumns.Zip(parentColumns, (local, remote) => $"{local} = {remote}"));
        _checks.Add(new DeploymentCheck($"SELECT 1 FROM {childTable} AS c WHERE {nonNull} AND " +
            $"NOT EXISTS (SELECT 1 FROM {parentTable} AS p WHERE {match}) LIMIT 1",
            $"Table {childTable} contains rows that violate foreign key {SqlSyntax.Quote(key.Name)}."));
    }

    private static bool UnchangedValueColumns(IEnumerable<string> names, TableDeclaration desired, TableDeclaration live) =>
        names.All(name => desired.Find(TablePartKind.Column, name) is { } wanted &&
                          live.Find(TablePartKind.Column, name) is { } current &&
                          wanted.ValueSignature == current.ValueSignature);

    private static bool ProvenWidening(TablePart before, TablePart after)
    {
        var oldType = before.ValueSignature;
        var newType = after.ValueSignature;
        var oldInteger = Integer.Match(oldType);
        var newInteger = Integer.Match(newType);
        if (oldInteger.Success && newInteger.Success && oldInteger.Groups[2].Value == newInteger.Groups[2].Value &&
            oldInteger.Groups[2].Value is "" or " unsigned")
            return Array.IndexOf(IntegerTypes, newInteger.Groups[1].Value) > Array.IndexOf(IntegerTypes, oldInteger.Groups[1].Value);

        var oldSize = Varchar.Match(oldType);
        var newSize = Varchar.Match(newType);
        if (oldSize.Success && newSize.Success && oldSize.Groups[1].Value == newSize.Groups[1].Value &&
            oldSize.Groups[3].Value == newSize.Groups[3].Value &&
            int.TryParse(oldSize.Groups[2].Value, out var oldLength) && int.TryParse(newSize.Groups[2].Value, out var newLength))
            return newLength > oldLength;

        var oldDecimal = Decimal.Match(oldType);
        var newDecimal = Decimal.Match(newType);
        return oldDecimal.Success && newDecimal.Success && oldDecimal.Groups[3].Value == newDecimal.Groups[3].Value &&
               oldDecimal.Groups[3].Value is "" or " unsigned" &&
               int.TryParse(oldDecimal.Groups[1].Value, out var oldPrecision) &&
               int.TryParse(newDecimal.Groups[1].Value, out var newPrecision) &&
               int.TryParse(oldDecimal.Groups[2].Value, out var oldScale) &&
               int.TryParse(newDecimal.Groups[2].Value, out var newScale) &&
               newScale >= oldScale && newPrecision - newScale >= oldPrecision - oldScale;
    }

    private static void ValidateReferences(DesiredSchema desired, SchemaDeclaration[] tables)
    {
        var namedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in tables)
        {
            foreach (var part in table.Table!.Parts.Where(part => part.Columns != null))
            {
                foreach (var name in part.Columns!.Where(name => name.Length != 0))
                    if (table.Table.Find(TablePartKind.Column, name) == null)
                        throw part.Statement.Error($"'{table.Name}' has no column '{name}' for {part.Kind} '{part.Name}'.");
                if (part.Kind != TablePartKind.ForeignKey)
                    continue;
                if (!namedKeys.Add(part.Name))
                    throw part.Statement.Error($"Duplicate foreign key name '{part.Name}' in the database.");
                var parent = desired.Find(SchemaObjectType.Table, part.ReferenceTable!)?.Table ??
                             throw part.Statement.Error($"Referenced table '{part.ReferenceTable}' is undeclared.");
                foreach (var name in part.ReferenceColumns!)
                    if (parent.Find(TablePartKind.Column, name) == null)
                        throw part.Statement.Error($"Referenced table '{part.ReferenceTable}' has no column '{name}'.");
                if (!parent.Parts.Any(index => index.Kind is TablePartKind.PrimaryKey or TablePartKind.Index &&
                        index.Columns!.Take(part.ReferenceColumns!.Length)
                            .SequenceEqual(part.ReferenceColumns!, StringComparer.OrdinalIgnoreCase)))
                    throw part.Statement.Error($"Referenced columns of '{part.ReferenceTable}' need a supporting index.");
            }
        }
    }

    private void Add(string sql, string? risk = null, bool tableDdl = false) =>
        _steps.Add(new DeploymentStep(sql, risk) { IsTableDdl = tableDdl });

    private void Drop(SchemaDeclaration declaration, string? risk = null) =>
        _steps.Add(new DeploymentStep($"DROP {declaration.Type.ToString().ToUpperInvariant()} {SqlSyntax.Quote(declaration.Name)}", risk)
        {
            IsTableDdl = declaration.Type == SchemaObjectType.Table,
            EmptyTableGuard = declaration.Type == SchemaObjectType.Table && risk != null ? declaration.Name : null
        });

    private void Create(SchemaDeclaration declaration, bool replaceView = false)
    {
        var sql = declaration.CreateSql;
        if (replaceView)
            sql = "CREATE OR REPLACE " + sql[7..];
        _steps.Add(new DeploymentStep(sql)
        {
            Settings = declaration.Statement.Settings,
            UseDelimiter = declaration.Type != SchemaObjectType.View
        });
    }

    private static bool Equivalent(SchemaDeclaration wanted, SchemaDeclaration live)
    {
        var desiredSettings = wanted.Statement.Settings;
        var liveSettings = live.Statement.Settings;
        return ComparableBody(wanted) == ComparableBody(live) &&
               ComparablePrefix(wanted, includeDefiner: true) == ComparablePrefix(live, HasDefiner(wanted)) &&
               (desiredSettings.Mode == null || CanonicalMode(desiredSettings.Mode) == CanonicalMode(liveSettings.Mode)) &&
               (desiredSettings.Collation == null || desiredSettings.Collation.Equals(liveSettings.Collation, StringComparison.OrdinalIgnoreCase));
    }

    private static string CanonicalMode(string? mode) =>
        string.Join(',', (mode ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.OrdinalIgnoreCase)).ToUpperInvariant();

    private static bool HasDefiner(SchemaDeclaration declaration)
    {
        var tokens = declaration.Statement.Tokens;
        for (var i = 1; i < declaration.NameIndex - 2; i++)
            if (Match(tokens, i, "DEFINER", "="))
                return true;
        return false;
    }

    private static string ComparablePrefix(SchemaDeclaration declaration, bool includeDefiner)
    {
        var tokens = declaration.Statement.Tokens;
        var index = Match(tokens, 1, "OR", "REPLACE") ? 3 : 1;
        var parts = new List<string>();
        for (; index < declaration.NameIndex - 1;)
        {
            if (Match(tokens, index, "ALGORITHM", "=", "UNDEFINED") || Match(tokens, index, "SQL", "SECURITY", "DEFINER"))
            {
                index += 3;
                continue;
            }
            if (!includeDefiner && Match(tokens, index, "DEFINER", "="))
            {
                index += 3;
                if (Match(tokens, index, "@") || Match(tokens, index, "(", ")"))
                    index += 2;
                continue;
            }
            parts.Add(SqlSyntax.Canonical([tokens[index++]]));
        }
        return string.Join(" ", parts);
    }

    private static string ComparableBody(SchemaDeclaration declaration)
    {
        var tokens = declaration.BodyTokens;
        if (tokens[^1].Is(";"))
            tokens = tokens[..^1];
        if (declaration.Type == SchemaObjectType.View)
            tokens = NormalizeSimpleView(tokens);
        return SqlSyntax.Canonical(tokens);
    }

    private static SqlToken[] NormalizeSimpleView(SqlToken[] tokens)
    {
        // SHOW CREATE expands simple projections to relation.column AS column.
        // Keep more complex SELECTs intact rather than assuming two different query forms are equivalent.
        var from = Array.FindIndex(tokens, token => token.Is("FROM"));
        if (from < 2 || from + 2 != tokens.Length || !tokens[0].Is("AS") || !tokens[1].Is("SELECT"))
            return tokens;
        var relation = tokens[from + 1].Identifier;
        var columns = new List<SqlToken>();
        for (var i = 2; i < from; i++)
        {
            if (Match(tokens, i + 1, ".") && tokens[i].Identifier == relation && i + 2 < from)
                i += 2;
            var column = tokens[i];
            if (column.Kind is not (SqlTokenKind.Word or SqlTokenKind.Identifier))
                return tokens;
            columns.Add(column);
            if (i + 2 < from && Match(tokens, i + 1, "AS") && tokens[i + 2].Identifier == column.Identifier)
                i += 2;
            if (i + 1 == from)
                break;
            if (!Match(tokens, ++i, ","))
                return tokens;
            columns.Add(tokens[i]);
        }
        return [tokens[0] with { Text = "AS" }, tokens[1] with { Text = "SELECT" }, .. columns,
            tokens[from] with { Text = "FROM" }, tokens[from + 1]];
    }

    private static SchemaDeclaration[] Ordered(DesiredSchema schema, SchemaObjectType type) =>
        schema.Objects.Where(declaration => declaration.Type == type).OrderBy(declaration => declaration.Name, StringComparer.Ordinal).ToArray();

    private static TablePart[] Parts(SchemaDeclaration declaration, TablePartKind kind) =>
        declaration.Table!.Parts.Where(part => part.Kind == kind).ToArray();

    private static SchemaDeclaration[] OrderViews(DesiredSchema schema)
    {
        var views = Ordered(schema, SchemaObjectType.View);
        return DependencyOrder(views, view => ViewRelations(schema, view)
            .Select(name => schema.Find(SchemaObjectType.View, name)).OfType<SchemaDeclaration>());
    }

    private static IEnumerable<string> ViewRelations(DesiredSchema schema, SchemaDeclaration view)
    {
        var tokens = view.Statement.Tokens;
        var ctes = ReadViewCtes(view);
        var depth = 0;
        var fromDepth = new HashSet<int>();
        for (var i = view.BodyIndex; i < tokens.Length - 1; i++)
        {
            var token = tokens[i];
            if (token.Is("("))
                depth++;
            if (token.Is(")"))
                fromDepth.Remove(depth--);
            if (token.Is("WHERE") || token.Is("GROUP") || token.Is("HAVING") || token.Is("ORDER") || token.Is("UNION") || token.Is("LIMIT"))
                fromDepth.Remove(depth);
            if (token.Is("FROM"))
                fromDepth.Add(depth);
            if (!token.Is("FROM") && !token.Is("JOIN") && !(token.Is(",") && fromDepth.Contains(depth)))
                continue;
            var next = i + 1;
            if (tokens[next].Kind is not (SqlTokenKind.Word or SqlTokenKind.Identifier))
                continue;
            if (Match(tokens, next + 1, ".") && next + 2 < tokens.Length)
            {
                if (!schema.IsDatabase(tokens[next].Identifier))
                    continue;
                next += 2;
            }
            else if (ctes.Contains(tokens[next].Identifier))
                continue;
            yield return tokens[next].Identifier;
        }
    }

    private static HashSet<string> ReadViewCtes(SchemaDeclaration view)
    {
        var tokens = view.Statement.Tokens;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = Array.FindIndex(tokens, view.BodyIndex, token => token.Is("AS"));
        if (index < 0 || !Match(tokens, index + 1, "WITH"))
            return names;
        index += 2;
        if (Match(tokens, index, "RECURSIVE"))
            index++;
        do
        {
            names.Add(ReadIdentifier(view.Statement, tokens, ref index));
            if (Match(tokens, index, "("))
                index = SqlSyntax.ClosingParen(view.Statement, tokens, index) + 1;
            if (!Match(tokens, index, "AS"))
                throw view.Statement.Error("Expected AS in common table expression.");
            index = SqlSyntax.ClosingParen(view.Statement, tokens, index + 1) + 1;
        } while (Match(tokens, index++, ","));
        return names;
    }

    private static Dictionary<(string Table, string Event), SchemaDeclaration[]> TriggerGroups(DesiredSchema schema)
    {
        var result = new Dictionary<(string Table, string Event), SchemaDeclaration[]>();
        foreach (var group in Ordered(schema, SchemaObjectType.Trigger)
                     .GroupBy(trigger => (schema.Key(SchemaObjectType.Table, trigger.TriggerTable!).Name, trigger.TriggerEvent!)))
        {
            var triggers = group.OrderBy(trigger => trigger.Statement.TriggerOrder ?? int.MaxValue)
                .ThenBy(trigger => trigger.Statement.Source, StringComparer.Ordinal)
                .ThenBy(trigger => trigger.Statement.Line)
                .ToArray();
            if (schema.Find(SchemaObjectType.Table, triggers[0].TriggerTable!) == null)
                throw triggers[0].Statement.Error($"Trigger table '{triggers[0].TriggerTable}' is undeclared.");
            var prerequisites = triggers.ToDictionary(trigger => trigger, _ => new List<SchemaDeclaration>());
            SchemaDeclaration? previous = null;
            foreach (var trigger in triggers)
            {
                if (trigger.Statement.TriggerOrder != null)
                {
                    if (previous?.Statement.TriggerOrder == trigger.Statement.TriggerOrder)
                        throw trigger.Statement.Error($"Duplicate trigger action order {trigger.Statement.TriggerOrder}.");
                    if (previous != null)
                        prerequisites[trigger].Add(previous);
                    previous = trigger;
                }
                if (trigger.RelativeTrigger == null)
                    continue;
                var anchor = schema.Find(SchemaObjectType.Trigger, trigger.RelativeTrigger);
                if (anchor == null || !prerequisites.ContainsKey(anchor))
                    throw trigger.Statement.Error($"Trigger '{trigger.RelativeTrigger}' must be declared for the same table, timing, and event.");
                if (trigger.PrecedesTrigger)
                    prerequisites[anchor].Add(trigger);
                else
                    prerequisites[trigger].Add(anchor);
            }
            result.Add(group.Key, DependencyOrder(triggers, trigger => prerequisites[trigger]));
        }
        return result;
    }

    private static SchemaDeclaration[] DependencyOrder(SchemaDeclaration[] items,
        Func<SchemaDeclaration, IEnumerable<SchemaDeclaration>> prerequisites)
    {
        var pending = items.ToList();
        var complete = new HashSet<SchemaDeclaration>();
        var ordered = new List<SchemaDeclaration>(items.Length);
        while (pending.Count != 0)
        {
            var index = pending.FindIndex(item => prerequisites(item).All(complete.Contains));
            if (index < 0)
                throw pending[0].Statement.Error($"Dependency cycle involving {pending[0].Type} '{pending[0].Name}'.");
            var next = pending[index];
            complete.Add(next);
            ordered.Add(next);
            pending.RemoveAt(index);
        }
        return ordered.ToArray();
    }
}
