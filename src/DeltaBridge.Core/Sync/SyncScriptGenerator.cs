using System.Globalization;
using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Scripting;

namespace DeltaBridge.Core.Sync;

/// <summary>
/// Turns the selected differences of a comparison into a script that makes the target match the source.
/// <para>
/// Order: create schemas, drop modules, drop foreign keys, drop tables, create tables, alter tables,
/// rebuild tables, add foreign keys, then create or alter modules in dependency order. Foreign keys are
/// dropped first and added last, so tables can change in any order.
/// </para>
/// <para>
/// Tables change in place where SQL Server allows it. Checks, indexes, computed columns and foreign keys
/// that depend on a changed column are dropped and added again around the change. Identity changes and
/// column order changes need a rebuild: copy into a new table, drop the old one, rename.
/// </para>
/// </summary>
public sealed class SyncScriptGenerator
{
    /// <param name="comparison">The full comparison, equal objects included: they show what else exists in the target.</param>
    /// <param name="selection">The differences to apply. Equal objects in it are ignored.</param>
    public SyncScript Generate(SchemaComparison comparison, IEnumerable<ObjectDiff> selection) =>
        new Planner(comparison, selection).Build();

    private enum TableAction
    {
        None,
        Create,
        Drop,
        Alter,
        Rebuild,
    }

    /// <summary>What happens to one table, and what it looks like afterwards.</summary>
    private sealed class TablePlan(ObjectDiff diff, TableAction action)
    {
        public ObjectDiff Diff { get; } = diff;

        public TableAction Action { get; } = action;

        public ObjectName Name => Diff.Name;

        public Table? Current => Diff.Target as Table;

        public Table? Source => Diff.Source as Table;

        /// <summary>The table after the script has run; <c>null</c> when it does not exist then.</summary>
        public Table? Final => Action switch
        {
            TableAction.None => Current,
            TableAction.Drop => null,
            _ => Source,
        };

        public AlterWork? Work { get; set; }
    }

    /// <summary>The statements an in-place table change needs, before ordering.</summary>
    private sealed class AlterWork(StringComparer names)
    {
        public HashSet<string> Touched { get; } = new(names);

        public List<CheckConstraint> DropChecks { get; } = [];

        public List<TableIndex> DropIndexes { get; } = [];

        public List<Column> DropDefaults { get; } = [];

        public List<string> DropColumns { get; } = [];

        public Dictionary<string, Column> AlterColumns { get; } = new(names);

        public List<Column> AddColumns { get; } = [];

        public List<Column> AddDefaults { get; } = [];

        public List<TableIndex> AddIndexes { get; } = [];

        public List<CheckConstraint> AddChecks { get; } = [];

        public List<ForeignKey> DropForeignKeys { get; } = [];

        public List<ForeignKey> AddForeignKeys { get; } = [];
    }

    private sealed class Planner
    {
        private static readonly SchemaObjectType[] ModuleCreateOrder =
            [SchemaObjectType.Function, SchemaObjectType.View, SchemaObjectType.StoredProcedure, SchemaObjectType.Trigger];

        private readonly SchemaComparison _comparison;
        private readonly StringComparer _names;
        private readonly IEqualityComparer<ObjectName> _objects;
        private readonly string? _collation;
        private readonly Dictionary<SchemaObjectType, HashSet<ObjectName>> _selected = [];
        private readonly Dictionary<ObjectName, TablePlan> _tables;
        private readonly List<SyncWarning> _warnings = [];

        public Planner(SchemaComparison comparison, IEnumerable<ObjectDiff> selection)
        {
            _comparison = comparison;
            var caseSensitive = comparison.Options.CaseSensitiveIdentifiers;
            _names = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            _objects = caseSensitive ? EqualityComparer<ObjectName>.Default : ObjectName.IgnoreCase;
            _collation = comparison.Target.Collation;

            foreach (var diff in selection.Where(d => d.Status != DiffStatus.Equal))
            {
                if (!_selected.TryGetValue(diff.Type, out var set))
                {
                    _selected[diff.Type] = set = new HashSet<ObjectName>(_objects);
                }

                set.Add(diff.Name);
            }

            _tables = comparison.Objects
                .Where(o => o.Type == SchemaObjectType.Table)
                .ToDictionary(o => o.Name, o => new TablePlan(o, Classify(o)), _objects);
        }

        public SyncScript Build()
        {
            foreach (var plan in _tables.Values.Where(p => p.Action == TableAction.Alter))
            {
                plan.Work = PlanAlter(plan);
            }

            var (fkDrops, fkAdds) = PlanForeignKeys();
            var (moduleDrops, moduleCreates) = PlanModules();
            AddChangeWarnings();
            CheckReferences(moduleDrops, moduleCreates);

            var steps = new List<SyncStep>();
            steps.AddRange(CreateSchemaSteps(moduleCreates));
            steps.AddRange(moduleDrops.Select(m => new SyncStep(
                $"Drop {Describe(m.Type)} {m.Name}", m.Name, m.Type, [$"DROP {Keyword(m.Type)}{(m.Type == SchemaObjectType.Trigger ? " IF EXISTS" : string.Empty)} {m.Name.Quoted};"])));

            if (fkDrops.Count > 0)
            {
                steps.Add(new SyncStep(Plural(fkDrops.Count, "Drop foreign key", "Drop {0} foreign keys"), null, null,
                    [string.Join(Environment.NewLine, fkDrops.Select(f => ObjectScripter.DropConstraint(f.Table, f.Key.Name)))]));
            }

            foreach (var plan in Ordered(TableAction.Drop))
            {
                steps.Add(new SyncStep($"Drop table {plan.Name}", plan.Name, SchemaObjectType.Table, [$"DROP TABLE {plan.Name.Quoted};"]) { Risk = plan.Diff.Risk });
            }

            foreach (var plan in Ordered(TableAction.Create))
            {
                steps.Add(new SyncStep($"Create table {plan.Name}", plan.Name, SchemaObjectType.Table,
                    [ObjectScripter.ScriptTable(plan.Source!, _collation, includeForeignKeys: false)]));
            }

            foreach (var plan in Ordered(TableAction.Alter))
            {
                var batches = AlterBatches(plan);
                if (batches.Count > 0)
                {
                    steps.Add(new SyncStep($"Alter table {plan.Name}", plan.Name, SchemaObjectType.Table, batches) { Risk = plan.Diff.Risk });
                }
            }

            foreach (var plan in Ordered(TableAction.Rebuild))
            {
                steps.Add(new SyncStep($"Rebuild table {plan.Name}", plan.Name, SchemaObjectType.Table, RebuildBatches(plan)) { Risk = plan.Diff.Risk });
            }

            if (fkAdds.Count > 0)
            {
                steps.Add(new SyncStep(Plural(fkAdds.Count, "Add foreign key", "Add {0} foreign keys"), null, null,
                    [string.Join(Environment.NewLine, fkAdds.Select(f => ObjectScripter.AddForeignKey(f.Table, f.Key)))]));
            }

            foreach (var (module, alter) in moduleCreates)
            {
                var verb = alter ? "Alter" : "Create";
                steps.Add(new SyncStep($"{verb} {Describe(module.Type)} {module.Name}", module.Name, module.Type,
                    [alter ? SqlText.ToAlter(module.Definition!.Trim()) : module.Definition!.Trim()]));
            }

            var warnings = _warnings
                .DistinctBy(w => (w.Level, w.Object, w.Title))
                .OrderByDescending(w => w.Level)
                .ToList();
            return new SyncScript(_comparison.Source, _comparison.Target, steps, warnings);
        }

        // ------------------------------------------------------------ tables

        private TableAction Classify(ObjectDiff diff)
        {
            if (!IsSelected(diff))
            {
                return TableAction.None;
            }

            return diff.Status switch
            {
                DiffStatus.OnlyInSource => TableAction.Create,
                DiffStatus.OnlyInTarget => TableAction.Drop,
                DiffStatus.Different when diff.Changes.Any(c => c.ElementType is ElementType.Identity or ElementType.ColumnOrder) => TableAction.Rebuild,
                DiffStatus.Different => TableAction.Alter,
                _ => TableAction.None,
            };
        }

        private bool IsSelected(ObjectDiff diff) =>
            diff.Status != DiffStatus.Equal && _selected.TryGetValue(diff.Type, out var set) && set.Contains(diff.Name);

        private IEnumerable<TablePlan> Ordered(TableAction action) =>
            _tables.Values.Where(p => p.Action == action).OrderBy(p => p.Name.ToString(), StringComparer.OrdinalIgnoreCase);

        private AlterWork PlanAlter(TablePlan plan)
        {
            var work = new AlterWork(_names);
            var current = plan.Current!;
            var source = plan.Source!;

            foreach (var change in plan.Diff.Changes)
            {
                var s = change.SourceElement;
                var t = change.TargetElement;
                switch (change.ElementType)
                {
                    case ElementType.Column when t is Column removed:
                        work.DropColumns.Add(removed.Name);
                        work.Touched.Add(removed.Name);
                        if (removed.Default is not null) work.DropDefaults.Add(removed);
                        break;
                    case ElementType.Column when s is Column added:
                        work.AddColumns.Add(added);
                        break;
                    case ElementType.DataType or ElementType.Nullability or ElementType.Collation when s is Column altered && t is Column before:
                        work.AlterColumns[altered.Name] = altered;
                        work.Touched.Add(before.Name);
                        break;
                    case ElementType.ComputedColumn when s is Column after && t is Column before:
                        work.DropColumns.Add(before.Name);
                        work.Touched.Add(before.Name);
                        if (before.Default is not null) work.DropDefaults.Add(before);
                        work.AddColumns.Add(after);
                        break;
                    case ElementType.Default when s is Column after && t is Column before:
                        if (before.Default is not null) work.DropDefaults.Add(before);
                        if (after.Default is not null) work.AddDefaults.Add(after);
                        break;
                    case ElementType.PrimaryKey or ElementType.Index:
                        if (t is TableIndex oldIndex) work.DropIndexes.Add(oldIndex);
                        if (s is TableIndex newIndex) work.AddIndexes.Add(newIndex);
                        break;
                    case ElementType.ForeignKey:
                        if (t is ForeignKey oldKey) work.DropForeignKeys.Add(oldKey);
                        if (s is ForeignKey newKey) work.AddForeignKeys.Add(newKey);
                        break;
                    case ElementType.CheckConstraint:
                        if (t is CheckConstraint oldCheck) work.DropChecks.Add(oldCheck);
                        if (s is CheckConstraint newCheck) work.AddChecks.Add(newCheck);
                        break;
                }
            }

            // SQL Server refuses to alter or drop a column while a computed column, check, index or
            // foreign key uses it. Those are dropped first and added again, unchanged, afterwards.
            foreach (var computed in current.Columns.Where(c => c.Computed is not null && !work.DropColumns.Contains(c.Name, _names)))
            {
                if (Uses(SqlText.Identifiers(computed.Computed!.Definition), work.Touched)
                    && source.Columns.FirstOrDefault(c => _names.Equals(c.Name, computed.Name)) is { } again)
                {
                    work.DropColumns.Add(computed.Name);
                    work.Touched.Add(computed.Name);
                    work.AddColumns.Add(again);
                }
            }

            foreach (var index in current.Indexes.Where(i => !work.DropIndexes.Any(d => SameIndexSlot(d, i)) && Uses(IndexColumns(i), work.Touched)))
            {
                work.DropIndexes.Add(index);
                work.AddIndexes.Add(index);
            }

            foreach (var check in current.CheckConstraints.Where(c => !work.DropChecks.Any(d => _names.Equals(d.Name, c.Name)) && Uses(SqlText.Identifiers(c.Definition), work.Touched)))
            {
                work.DropChecks.Add(check);
                work.AddChecks.Add(check);
            }

            foreach (var fk in current.ForeignKeys.Where(f => !work.DropForeignKeys.Any(d => _names.Equals(d.Name, f.Name)) && Uses(f.Columns, work.Touched)))
            {
                work.DropForeignKeys.Add(fk);
                work.AddForeignKeys.Add(fk);
            }

            return work;
        }

        /// <summary>
        /// Three batches, because SQL Server compiles a whole batch against the table as it was when
        /// the batch started: a filtered index or check re-created in the same batch as an
        /// <c>ALTER COLUMN</c> would be checked against the column's old type.
        /// </summary>
        private List<string> AlterBatches(TablePlan plan)
        {
            var work = plan.Work!;
            var table = plan.Name;

            var change = new List<string>();
            change.AddRange(work.DropChecks.Select(c => ObjectScripter.DropConstraint(table, c.Name)));
            change.AddRange(work.DropIndexes.OrderBy(i => i.IsPrimaryKey).Select(i => ObjectScripter.DropIndex(table, i)));
            change.AddRange(work.DropDefaults.Select(c => ObjectScripter.DropConstraint(table, c.Default!.Name)));
            if (work.DropColumns.Count > 0)
            {
                change.Add(ObjectScripter.DropColumns(table, work.DropColumns));
            }

            change.AddRange(work.AlterColumns.Values.OrderBy(c => c.Ordinal).Select(c => ObjectScripter.AlterColumn(table, c, _collation)));

            // Stored columns first: a computed column may use a column added in the same step.
            var add = new List<string>();
            var stored = work.AddColumns.Where(c => c.Computed is null).OrderBy(c => c.Ordinal).ToList();
            var computed = work.AddColumns.Where(c => c.Computed is not null).OrderBy(c => c.Ordinal).ToList();
            if (stored.Count > 0) add.Add(ObjectScripter.AddColumns(table, stored, _collation));
            if (computed.Count > 0) add.Add(ObjectScripter.AddColumns(table, computed, _collation));

            var constrain = new List<string>();
            constrain.AddRange(work.AddDefaults.Select(c => ObjectScripter.AddDefault(table, c)));
            constrain.AddRange(work.AddIndexes.OrderByDescending(i => i.IsPrimaryKey).ThenByDescending(i => i.IsClustered)
                .Select(i => ObjectScripter.CreateIndex(table, i)));
            constrain.AddRange(work.AddChecks.Select(c => ObjectScripter.AddCheck(table, c)));

            return [.. new[] { change, add, constrain }.Where(b => b.Count > 0).Select(b => string.Join(Environment.NewLine, b))];
        }

        /// <summary>Copy into a new table, swap it in, then add keys, defaults, indexes and checks under their real names.</summary>
        private List<string> RebuildBatches(TablePlan plan)
        {
            var current = plan.Current!;
            var final = plan.Source!;
            var temp = new ObjectName(plan.Name.Schema, Truncate("tmp_db_" + plan.Name.Name));

            var columns = final.Columns.OrderBy(c => c.Ordinal).Select(c => c with { Default = null }).ToList();
            var create = new Table(temp, columns, [], [], []);

            var copy = new List<(string Column, string Value)>();
            foreach (var column in final.Columns.Where(c => c.Computed is null).OrderBy(c => c.Ordinal))
            {
                var old = current.Columns.FirstOrDefault(c => c.Computed is null && _names.Equals(c.Name, column.Name));
                if (old is not null)
                {
                    copy.Add((SqlIdentifier.Quote(column.Name), SqlIdentifier.Quote(old.Name)));
                }
                else if (column.Default is not null && column.Identity is null)
                {
                    copy.Add((SqlIdentifier.Quote(column.Name), column.Default.Definition));
                }
            }

            var batches = new List<string> { ObjectScripter.ScriptTable(create, _collation, includeForeignKeys: false) };
            if (copy.Count > 0)
            {
                var identityInsert = final.Columns.Any(c => c.Identity is not null && current.Columns.Any(o => o.Computed is null && _names.Equals(o.Name, c.Name)));
                var insert = $"""
                    INSERT INTO {temp.Quoted} WITH (TABLOCK) ({string.Join(", ", copy.Select(c => c.Column))})
                    SELECT {string.Join(", ", copy.Select(c => c.Value))}
                    FROM {plan.Name.Quoted} WITH (TABLOCKX);
                    """;
                batches.Add(identityInsert
                    ? $"SET IDENTITY_INSERT {temp.Quoted} ON;{Environment.NewLine}{insert}{Environment.NewLine}SET IDENTITY_INSERT {temp.Quoted} OFF;"
                    : insert);
            }

            batches.Add($"DROP TABLE {plan.Name.Quoted};{Environment.NewLine}EXEC sp_rename {SqlText.Literal(temp.Quoted)}, {SqlText.Literal(plan.Name.Name)};");

            var finish = new List<string>();
            if (final.PrimaryKey is { } pk) finish.Add(ObjectScripter.AddPrimaryKey(plan.Name, pk));
            finish.AddRange(final.Columns.Where(c => c.Default is not null).OrderBy(c => c.Ordinal).Select(c => ObjectScripter.AddDefault(plan.Name, c)));
            finish.AddRange(final.Indexes.Where(i => !i.IsPrimaryKey).OrderByDescending(i => i.IsClustered).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .Select(i => ObjectScripter.CreateIndex(plan.Name, i)));
            finish.AddRange(final.CheckConstraints.Select(c => ObjectScripter.AddCheck(plan.Name, c)));
            if (finish.Count > 0)
            {
                batches.Add(string.Join(Environment.NewLine, finish));
            }

            return batches;
        }

        // ------------------------------------------------------ foreign keys

        private (List<(ObjectName Table, ForeignKey Key)> Drops, List<(ObjectName Table, ForeignKey Key)> Adds) PlanForeignKeys()
        {
            var drops = new List<(ObjectName Table, ForeignKey Key)>();
            var adds = new List<(ObjectName Table, ForeignKey Key)>();

            void Drop(ObjectName table, ForeignKey key)
            {
                if (!drops.Any(d => _objects.Equals(d.Table, table) && _names.Equals(d.Key.Name, key.Name))) drops.Add((table, key));
            }

            void Add(ObjectName table, ForeignKey key)
            {
                if (!adds.Any(a => _objects.Equals(a.Table, table) && _names.Equals(a.Key.Name, key.Name))) adds.Add((table, key));
            }

            foreach (var plan in _tables.Values)
            {
                switch (plan.Action)
                {
                    case TableAction.Drop:
                        plan.Current!.ForeignKeys.ToList().ForEach(k => Drop(plan.Name, k));
                        break;
                    case TableAction.Rebuild:
                        plan.Current!.ForeignKeys.ToList().ForEach(k => Drop(plan.Name, k));
                        plan.Source!.ForeignKeys.ToList().ForEach(k => Add(plan.Name, k));
                        break;
                    case TableAction.Create:
                        plan.Source!.ForeignKeys.ToList().ForEach(k => Add(plan.Name, k));
                        break;
                    case TableAction.Alter:
                        plan.Work!.DropForeignKeys.ForEach(k => Drop(plan.Name, k));
                        plan.Work!.AddForeignKeys.ForEach(k => Add(plan.Name, k));
                        break;
                }
            }

            // Keys in other tables that point at a table being dropped, rebuilt or re-keyed.
            foreach (var plan in _tables.Values.Where(p => p.Current is not null && p.Action != TableAction.Drop))
            {
                foreach (var key in plan.Current!.ForeignKeys)
                {
                    if (!_tables.TryGetValue(key.ReferencedTable, out var referenced) || !BreaksIncomingKey(referenced, key))
                    {
                        continue;
                    }

                    Drop(plan.Name, key);
                    var again = plan.Action == TableAction.None
                        ? key
                        : plan.Final?.ForeignKeys.FirstOrDefault(k => _names.Equals(k.Name, key.Name));
                    if (again is not null)
                    {
                        Add(plan.Name, again);
                    }
                }
            }

            foreach (var (table, key) in adds.ToList())
            {
                if (_tables.TryGetValue(key.ReferencedTable, out var referenced) && referenced.Final is null)
                {
                    adds.Remove((table, key));
                    _warnings.Add(referenced.Action == TableAction.Drop
                        ? new SyncWarning(WarningLevel.Blocker, table, $"{table} still references {key.ReferencedTable}",
                            $"Foreign key {key.Name} points at a table this script drops. Also select {table}, or keep {key.ReferencedTable}.")
                        : new SyncWarning(WarningLevel.Blocker, table, $"{key.ReferencedTable} is missing",
                            $"Foreign key {key.Name} on {table} needs {key.ReferencedTable}, which the target does not have. Select {key.ReferencedTable} too."));
                }
            }

            drops.Sort((a, b) => string.Compare($"{a.Table}.{a.Key.Name}", $"{b.Table}.{b.Key.Name}", StringComparison.OrdinalIgnoreCase));
            adds.Sort((a, b) => string.Compare($"{a.Table}.{a.Key.Name}", $"{b.Table}.{b.Key.Name}", StringComparison.OrdinalIgnoreCase));
            return (drops, adds);
        }

        private bool BreaksIncomingKey(TablePlan referenced, ForeignKey key)
        {
            if (referenced.Action is TableAction.Drop or TableAction.Rebuild)
            {
                return true;
            }

            if (referenced.Work is not { } work)
            {
                return false;
            }

            var columns = new HashSet<string>(key.ReferencedColumns, _names);
            return Uses(key.ReferencedColumns, work.Touched)
                || work.DropIndexes.Any(i => i.IsUnique && columns.SetEquals(i.KeyColumns.Select(c => c.Name)));
        }

        // ----------------------------------------------------------- modules

        private (List<SqlModule> Drops, List<(SqlModule Module, bool Alter)> Creates) PlanModules()
        {
            var drops = new List<SqlModule>();
            var creates = new List<(SqlModule Module, bool Alter)>();
            var rebuilt = _tables.Values.Where(p => p.Action == TableAction.Rebuild).Select(p => p.Name).ToHashSet(_objects);
            var handled = new HashSet<ObjectName>(_objects);

            foreach (var diff in _comparison.Objects.Where(o => o.Type != SchemaObjectType.Table && IsSelected(o)))
            {
                var source = diff.Source as SqlModule;
                var target = diff.Target as SqlModule;
                if (source is { IsEncrypted: true })
                {
                    _warnings.Add(new SyncWarning(WarningLevel.Blocker, diff.Name, $"{diff.Name} is encrypted",
                        "Its definition cannot be read from the source, so it cannot be scripted. Clear its selection."));
                    continue;
                }

                handled.Add(diff.Name);
                switch (diff.Status)
                {
                    case DiffStatus.OnlyInTarget:
                        drops.Add(target!);
                        break;
                    case DiffStatus.OnlyInSource:
                        creates.Add((source!, false));
                        break;
                    case DiffStatus.Different when source!.Type != target!.Type:
                        drops.Add(target);
                        creates.Add((source, false));
                        break;
                    case DiffStatus.Different:
                        // A rebuild drops the table's triggers with it, so they are created, not altered.
                        var lost = target.Type == SchemaObjectType.Trigger && target.Parent is { } parent && rebuilt.Contains(parent);
                        creates.Add((source, !lost));
                        break;
                }
            }

            foreach (var table in rebuilt)
            {
                if (!_comparison.Options.Types.Includes(SchemaObjectType.Trigger))
                {
                    _warnings.Add(new SyncWarning(WarningLevel.Blocker, table, $"Triggers on {table} were not compared",
                        "Rebuilding the table removes its triggers, and they cannot be added back without comparing them. Compare again with triggers included."));
                    continue;
                }

                // Triggers the user did not touch still have to survive the rebuild.
                foreach (var trigger in _comparison.Objects
                    .Where(o => o.Type == SchemaObjectType.Trigger && !handled.Contains(o.Name) && o.Target is SqlModule { Parent: { } p } && _objects.Equals(p, table))
                    .Select(o => (SqlModule)o.Target!))
                {
                    if (trigger.IsEncrypted)
                    {
                        _warnings.Add(new SyncWarning(WarningLevel.Blocker, trigger.Name, $"Trigger {trigger.Name} is encrypted",
                            $"Rebuilding {table} removes it, and an encrypted trigger cannot be created again."));
                        continue;
                    }

                    creates.Add((trigger, false));
                }
            }

            return (OrderForDrop(drops), OrderForCreate(creates));
        }

        /// <summary>Referenced modules first; functions, then views, procedures and triggers when nothing else decides.</summary>
        private List<(SqlModule Module, bool Alter)> OrderForCreate(List<(SqlModule Module, bool Alter)> creates)
        {
            var pending = creates.ToList();
            var ordered = new List<(SqlModule Module, bool Alter)>();
            while (pending.Count > 0)
            {
                var candidates = pending.Where(c => !c.Module.References.Any(r => pending.Any(o => o.Module != c.Module && _objects.Equals(o.Module.Name, r)))).ToList();
                var next = (candidates.Count > 0 ? candidates : pending) // a cycle: fall back to type order
                    .OrderBy(c => Array.IndexOf(ModuleCreateOrder, c.Module.Type))
                    .ThenBy(c => c.Module.Name.ToString(), StringComparer.OrdinalIgnoreCase)
                    .First();
                pending.Remove(next);
                ordered.Add(next);
            }

            return ordered;
        }

        private List<SqlModule> OrderForDrop(List<SqlModule> drops)
        {
            var asCreates = OrderForCreate([.. drops.Select(d => (d, false))]);
            asCreates.Reverse();
            return [.. asCreates.Select(c => c.Module)];
        }

        // ---------------------------------------------------------- warnings

        private void AddChangeWarnings()
        {
            foreach (var plan in _tables.Values.Where(p => p.Action != TableAction.None))
            {
                var name = plan.Name;
                switch (plan.Action)
                {
                    case TableAction.Drop:
                        _warnings.Add(new SyncWarning(WarningLevel.DataLoss, name, $"Drop table {name}", "The table and all its rows are deleted.")
                        {
                            CountQuery = $"SELECT COUNT_BIG(*) FROM {name.Quoted};",
                            CountLabel = "rows will be deleted",
                        });
                        continue;
                    case TableAction.Create:
                        continue;
                    case TableAction.Rebuild:
                        var reasons = string.Join("; ", plan.Diff.Changes.Where(c => c.ElementType is ElementType.Identity or ElementType.ColumnOrder).Select(c => c.Description));
                        _warnings.Add(new SyncWarning(WarningLevel.Caution, name, $"Table rebuild · {name}",
                            $"{reasons}. The rows are copied into a new table, which locks the table until the script commits.")
                        {
                            CountQuery = $"SELECT COUNT_BIG(*) FROM {name.Quoted};",
                            CountLabel = "rows to copy",
                        });
                        break;
                }

                foreach (var change in plan.Diff.Changes.Where(c => c.Risk is ChangeRisk.DataLoss or ChangeRisk.MayFail))
                {
                    if (ChangeWarning(plan, change) is { } warning)
                    {
                        _warnings.Add(warning);
                    }
                }
            }
        }

        private SyncWarning? ChangeWarning(TablePlan plan, Change change)
        {
            var table = plan.Name;
            switch (change.ElementType)
            {
                case ElementType.Column when change.TargetElement is Column dropped:
                    return new SyncWarning(WarningLevel.DataLoss, table, $"Drop column {table}.{dropped.Name}", "The values in this column are lost.")
                    {
                        CountQuery = dropped.Computed is null ? $"SELECT COUNT_BIG(*) FROM {table.Quoted} WHERE {SqlIdentifier.Quote(dropped.Name)} IS NOT NULL;" : null,
                        CountLabel = "rows hold values",
                    };
                case ElementType.Column when change.SourceElement is Column added:
                    return new SyncWarning(WarningLevel.Caution, table, $"Add {table}.{added.Name} NOT NULL without a default", "Fails if the table has any rows.")
                    {
                        CountQuery = $"SELECT COUNT_BIG(*) FROM {table.Quoted};",
                        CountLabel = "rows in the table",
                    };
                case ElementType.DataType when change.SourceElement is Column to && change.TargetElement is Column from:
                    return new SyncWarning(WarningLevel.DataLoss, table, $"Convert {table}.{from.Name}: {from.DataType} → {to.DataType}",
                        "Values that do not fit the new type make the deploy fail; review how existing values convert.")
                    {
                        CountQuery = UnfitValuesQuery(table, from, to),
                        CountLabel = "rows do not fit the new type",
                    };
                case ElementType.Nullability when change.TargetElement is Column column:
                    return new SyncWarning(WarningLevel.Caution, table, $"{table}.{column.Name} becomes NOT NULL", "Fails if any row holds NULL.")
                    {
                        CountQuery = $"SELECT COUNT_BIG(*) FROM {table.Quoted} WHERE {SqlIdentifier.Quote(column.Name)} IS NULL;",
                        CountLabel = "rows are NULL",
                    };
                case ElementType.Collation when change.SourceElement is Column column:
                    return new SyncWarning(WarningLevel.Caution, table, $"Collation of {table}.{column.Name} changes", change.Description);
                case ElementType.ComputedColumn when change.TargetElement is Column column:
                    return new SyncWarning(change.Risk == ChangeRisk.DataLoss ? WarningLevel.DataLoss : WarningLevel.Caution, table,
                        $"Recreate column {table}.{column.Name}", change.Description);
                case ElementType.ForeignKey when change.SourceElement is ForeignKey key:
                    return new SyncWarning(WarningLevel.Caution, table, $"Add foreign key {key.Name}",
                        "Existing rows are checked; the deploy fails if any row has no match.")
                    {
                        CountQuery = _tables.TryGetValue(key.ReferencedTable, out var parent) && parent.Current is not null ? OrphanQuery(table, key) : null,
                        CountLabel = "rows have no match",
                    };
                case ElementType.CheckConstraint when change.SourceElement is CheckConstraint check:
                    return new SyncWarning(WarningLevel.Caution, table, $"Add check {check.Definition} on {table}",
                        "Existing rows are checked; the deploy fails if any row breaks the rule.")
                    {
                        CountQuery = $"SELECT COUNT_BIG(*) FROM {table.Quoted} WHERE NOT {check.Definition};",
                        CountLabel = "rows break the rule",
                    };
                default:
                    return change.Risk == ChangeRisk.DataLoss
                        ? new SyncWarning(WarningLevel.DataLoss, table, change.Description, "Data in the target may be lost.")
                        : new SyncWarning(WarningLevel.Caution, table, change.Description, "May fail on existing data.");
            }
        }

        /// <summary>Warns about modules that refer to objects missing once the script has run.</summary>
        private void CheckReferences(List<SqlModule> moduleDrops, List<(SqlModule Module, bool Alter)> moduleCreates)
        {
            var dropped = moduleDrops.Select(m => m.Name).Except(moduleCreates.Select(c => c.Module.Name), _objects).ToHashSet(_objects);
            var created = moduleCreates.Select(c => c.Module.Name).ToHashSet(_objects);
            var modules = _comparison.Objects.Where(o => o.Type != SchemaObjectType.Table).ToDictionary(o => o.Name, _objects);

            bool ExistsAfter(ObjectName name, out bool known)
            {
                known = true;
                if (_tables.TryGetValue(name, out var table)) return table.Final is not null;
                if (created.Contains(name)) return true;
                if (dropped.Contains(name)) return false;
                if (modules.TryGetValue(name, out var module)) return module.Target is not null;
                known = false;
                return true;
            }

            // Modules this script creates or alters.
            foreach (var (module, _) in moduleCreates)
            {
                foreach (var reference in module.References)
                {
                    if (!ExistsAfter(reference, out var known) && known)
                    {
                        _warnings.Add(new SyncWarning(WarningLevel.Caution, module.Name, $"{module.Name} needs {reference}",
                            $"{reference} is not in the target and not selected. Select it too, or the {Describe(module.Type)} fails when it runs."));
                    }
                }
            }

            // Modules left alone in the target that use something this script removes.
            foreach (var module in _comparison.Objects.Where(o => o.Target is SqlModule && !created.Contains(o.Name) && !dropped.Contains(o.Name)).Select(o => (SqlModule)o.Target!))
            {
                foreach (var reference in module.References)
                {
                    var table = _tables.GetValueOrDefault(reference);
                    if (module.IsSchemaBound && table is { Action: TableAction.Drop or TableAction.Rebuild })
                    {
                        _warnings.Add(new SyncWarning(WarningLevel.Blocker, module.Name, $"{module.Name} is schema-bound to {reference}",
                            $"SQL Server does not allow dropping {reference} while {module.Name} is bound to it. Select {module.Name} so it is dropped or changed first."));
                    }
                    else if (module.IsSchemaBound && table is { Work.Touched.Count: > 0 })
                    {
                        _warnings.Add(new SyncWarning(WarningLevel.Caution, module.Name, $"{module.Name} is schema-bound to {reference}",
                            $"Changing columns of {reference} fails if {module.Name} uses them."));
                    }
                    else if (!ExistsAfter(reference, out var known) && known)
                    {
                        _warnings.Add(new SyncWarning(WarningLevel.Caution, module.Name, $"{module.Name} uses {reference}",
                            $"This script drops {reference}, so {module.Name} will fail when it runs."));
                    }
                }
            }
        }

        // ----------------------------------------------------------- helpers

        private IEnumerable<SyncStep> CreateSchemaSteps(List<(SqlModule Module, bool Alter)> moduleCreates)
        {
            var existing = _comparison.Objects.Where(o => o.Target is not null).Select(o => o.Name.Schema).ToHashSet(_names);
            existing.Add("dbo");
            return _tables.Values.Where(p => p.Action == TableAction.Create).Select(p => p.Name.Schema)
                .Concat(moduleCreates.Select(c => c.Module.Name.Schema))
                .Where(s => !existing.Contains(s))
                .Distinct(_names)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Select(schema => new SyncStep($"Create schema {schema}", null, null,
                    [$"IF SCHEMA_ID({SqlText.Literal(schema)}) IS NULL EXEC (N'CREATE SCHEMA {SqlIdentifier.Quote(schema).Replace("'", "''", StringComparison.Ordinal)} AUTHORIZATION [dbo]');"]));
        }

        private bool Uses(IEnumerable<string> columns, HashSet<string> touched) => columns.Any(touched.Contains);

        private static IEnumerable<string> IndexColumns(TableIndex index) =>
            index.KeyColumns.Select(c => c.Name).Concat(index.IncludedColumns).Concat(SqlText.Identifiers(index.Filter));

        private bool SameIndexSlot(TableIndex a, TableIndex b) =>
            a.IsPrimaryKey && b.IsPrimaryKey || _names.Equals(a.Name, b.Name);

        private static string? UnfitValuesQuery(ObjectName table, Column from, Column to)
        {
            var column = SqlIdentifier.Quote(from.Name);
            var type = to.DataType;
            var name = type.Name.ToLowerInvariant();
            var fromName = from.DataType.Name.ToLowerInvariant();
            if (type.IsUserDefined)
            {
                return null;
            }

            var isText = (string n) => n is "char" or "varchar" or "nchar" or "nvarchar";
            if (isText(name) && isText(fromName))
            {
                return type.MaxLength == -1
                    ? null
                    : string.Create(CultureInfo.InvariantCulture, $"SELECT COUNT_BIG(*) FROM {table.Quoted} WHERE LEN({column}) > {(name.StartsWith('n') ? type.MaxLength / 2 : type.MaxLength)};");
            }

            if (name is "binary" or "varbinary" && fromName is "binary" or "varbinary")
            {
                return type.MaxLength == -1
                    ? null
                    : string.Create(CultureInfo.InvariantCulture, $"SELECT COUNT_BIG(*) FROM {table.Quoted} WHERE DATALENGTH({column}) > {type.MaxLength};");
            }

            return $"SELECT COUNT_BIG(*) FROM {table.Quoted} WHERE {column} IS NOT NULL AND TRY_CONVERT({type}, {column}) IS NULL;";
        }

        private static string OrphanQuery(ObjectName table, ForeignKey key)
        {
            var notNull = string.Join(" AND ", key.Columns.Select(c => $"c.{SqlIdentifier.Quote(c)} IS NOT NULL"));
            var match = string.Join(" AND ", key.Columns.Zip(key.ReferencedColumns).Select(p => $"p.{SqlIdentifier.Quote(p.Second)} = c.{SqlIdentifier.Quote(p.First)}"));
            return $"SELECT COUNT_BIG(*) FROM {table.Quoted} AS c WHERE {notNull} AND NOT EXISTS (SELECT 1 FROM {key.ReferencedTable.Quoted} AS p WHERE {match});";
        }

        private static string Keyword(SchemaObjectType type) => type switch
        {
            SchemaObjectType.View => "VIEW",
            SchemaObjectType.StoredProcedure => "PROCEDURE",
            SchemaObjectType.Function => "FUNCTION",
            SchemaObjectType.Trigger => "TRIGGER",
            _ => "TABLE",
        };

        private static string Describe(SchemaObjectType type) => type.ToDisplayName().ToLowerInvariant();

        private static string Plural(int count, string one, string many) =>
            count == 1 ? one : string.Format(CultureInfo.InvariantCulture, many, count);

        private static string Truncate(string name) => name.Length <= 128 ? name : name[..128];
    }
}
