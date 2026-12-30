// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.Delivery;
using Schema.Domain;
using Schema.Utility;
using Schema.Domain.MariaDb;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Index = Schema.Domain.Index;

namespace Schema.Validation.Checks;

/// <summary>
/// Structural cross-object reference checks the JSON schema can't express: FK local/related
/// columns, related-table resolution (incl. schema defaulting), FK column-count cardinality, and
/// index-column existence. Deliberately NO type-agreement checks and NO DeleteAction/UpdateAction
/// checks — those are out of scope for this check (see task brief); they belong to JSON-schema
/// lint or a future slice.
/// </summary>
public sealed class CoherenceCheck : ISchemaCheck
{
    private const string LocalColumnCode = "SS-FK-001";
    private const string RelatedTableCode = "SS-FK-002";
    private const string RelatedColumnCode = "SS-FK-004";
    private const string CardinalityCode = "SS-FK-005";
    private const string ForeignKeyNameReusedCode = "SS-FK-006";
    private const string SetNullColumnsCode = "SS-FK-007";
    private const string NonStandardKeyReferenceCode = "SS-FK-008";
    private const string SetDefaultActionCode = "SS-FK-009";
    private const string RelatedTableInOtherTemplateCode = "SS-FK-010";
    private const string IndexColumnCode = "SS-IDX-001";
    private const string TemporalKeyShapeCode = "SS-IDX-002";
    private const string TemporalKeyPeriodCode = "SS-IDX-003";
    private const string NullsNotDistinctOnKeyCode = "SS-IDX-004";
    private const string VectorIndexColumnCode = "SS-IDX-005";
    private const string VectorIndexCountCode = "SS-IDX-006";
    private const string PrimaryKeyCountCode = "SS-IDX-007";
    private const string VectorIndexLimitCode = "SS-IDX-008";
    private const int VectorIndexCurrentMaxM = 127;
    private const string PeriodPairIncompleteCode = "SS-TMP-001";
    private const string PeriodRoleRepeatedCode = "SS-TMP-002";
    private const string PeriodWithoutTemporalCode = "SS-TMP-003";
    private const string PeriodTypeCode = "SS-TMP-004";
    private const string LedgerColumnWithoutLedgerCode = "SS-LDG-001";
    private const string LedgerEndOnAppendOnlyCode = "SS-LDG-002";
    private const string LedgerRoleRepeatedCode = "SS-LDG-003";
    private const string LedgerViewWithoutLedgerCode = "SS-LDG-004";
    private const string LedgerColumnTypeCode = "SS-LDG-005";
    private const string SpatialColumnCode = "SS-SPX-001";
    private const string SpatialFamilyCode = "SS-SPX-002";
    private const string SpatialBoundingBoxCode = "SS-SPX-003";
    private const string SpatialGridsCode = "SS-SPX-004";
    private const string JsonIndexColumnCode = "SS-JSX-001";
    private const string JsonIndexSameColumnCode = "SS-JSX-002";
    private const string JsonIndexPathCode = "SS-JSX-003";
    private const string JsonIndexKeyCode = "SS-JSX-004";
    private const string SelectiveXmlNoPathsCode = "SS-XML-001";
    private const string XmlSecondaryWithoutPrimaryCode = "SS-XML-002";
    private const string BackfillWithoutDefaultCode = "SS-COL-001";
    private const string CharsetWithoutCollationCode = "SS-COL-002";
    private const string RemovedFunctionCode = "SS-COL-004";
    private const string NationalCharacterTypeCode = "SS-COL-005";
    private const string DeprecatedNumericFormCode = "SS-COL-006";
    private const string QuotedExpressionDefaultCode = "SS-COL-007";
    private const string NullableKeyColumnCode = "SS-COL-008";
    private const string IdentityRepeatedCode = "SS-COL-009";
    private const string WrappedPostgreSqlNameCode = "SS-IDENT-003";
    private const string RebuildThresholdCode = "SS-TBL-001";
    private const string IgnoredThresholdCode = "SS-TBL-002";
    private const string EdgeConstraintTableKindCode = "SS-TBL-003";
    private const string EdgeConstraintNodeCode = "SS-TBL-004";
    private const string NoColumnsCode = "SS-TBL-005";
    private const string RlsWithoutPoliciesCode = "SS-RLS-001";
    private const string PoliciesWithoutRlsCode = "SS-RLS-002";
    private const string ReplicaIdentityIndexMissingCode = "SS-RI-001";
    private const string IdentifierTooLongCode = "SS-IDENT-002";
    private const int PostgreSqlMaxIdentifierBytes = 63;
    private const int MySqlMaxIdentifierLength = 64;
    private const int SqlServerMaxIdentifierLength = 128;
    private const string ReplicaIdentityIndexUnknownCode = "SS-RI-002";
    private const string ReplicaIdentityIndexNotUniqueCode = "SS-RI-003";
    private const string ReplicaIdentityIndexIgnoredCode = "SS-RI-004";
    private const string VersioningExclusionInertCode = "SS-SV-001";
    private const string MinimumVersionUnresolvableCode = "SS-VER-001";
    private const string CdcFilegroupInertCode = "SS-CDC-001";
    private const string CdcIndexNameInvalidCode = "SS-CDC-002";
    private const string FullTextKeyIndexInvalidCode = "SS-FT-001";
    private const string CompressionConflictCode = "SS-CO-001";
    private const string CompressionLevelInertCode = "SS-CO-002";
    private const string DuplicateEventCode = "SS-EVT-001";
    private const string EventCommentTruncatedCode = "SS-EVT-002";
    private const string DuplicateEnumTypeCode = "SS-ENUM-001";
    private const string DuplicateSequenceCode = "SS-SEQ-001";
    private const string DuplicateDomainTypeCode = "SS-DOM-001";
    private const string PartitionHalfDeclaredCode = "SS-PART-001";
    private const string PartitionAndFileGroupCode = "SS-PART-002";
    private const string MyPartitionRangeListNoPartitionsCode = "SS-PART-003";
    private const string MyPartitionHashBoundaryCode = "SS-PART-004";
    private const string MyPartitionKeyMissesColumnCode = "SS-PART-005";
    private const string SystemTimePartitioningCode = "SS-PART-006";
    private const string PartitionExpressionMissingCode = "SS-PART-007";
    private const string PartitionedForeignKeyCode = "SS-PART-008";
    private const string PartitionColumnRenamedCode = "SS-PART-009";
    private const string PartitionCountMismatchCode = "SS-PART-010";
    private const string MyPartitionValuesClauseCode = "SS-PART-011";
    private const string SubpartitioningMethodCode = "SS-PART-012";
    private const string SystemTimeIntervalAndLimitCode = "SS-PART-013";
    private const string SystemTimeAutoAloneCode = "SS-PART-014";
    private const string SystemTimePartitionShapeCode = "SS-PART-015";
    private const string PartitioningValueInertCode = "SS-PART-016";
    private const string PgPartitionBoundShapeCode = "SS-PART-017";
    private const string PgPartitionDefaultTwiceCode = "SS-PART-018";
    private const string PgPartitionHashCode = "SS-PART-019";
    private const string PgPartitionNameCode = "SS-PART-020";
    private const string PgPartitionKeyColumnCode = "SS-PART-021";
    private const string PgPartitionedTableUnsupportedCode = "SS-PART-022";
    private const string PgPartitionNoPartitionsCode = "SS-PART-023";
    private const string PeriodColumnMissingCode = "SS-PER-001";
    private const string SecondPeriodCode = "SS-PER-002";
    private const string MemoryOptimizedPlacementCode = "SS-XTP-001";
    private const string Category = "Coherence";

    private static readonly IReadOnlyList<Severity> ErrorLevel = [Severity.Error];
    private static readonly IReadOnlyList<Severity> WarningLevel = [Severity.Warning];
    private static readonly IReadOnlyList<Severity> ErrorOrWarningLevel = [Severity.Error, Severity.Warning];

    /// <summary>
    /// Every code this check reports, with the levels it can carry. A code with two levels picks one from the product
    /// (<c>SS-FK-006</c> is a warning on MariaDB below 12.1). A caller that refuses an Error and warns on a Warning reads
    /// the levels from here rather than keeping its own copy.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<Severity>> Codes { get; } = new Dictionary<string, IReadOnlyList<Severity>>
    {
        [LocalColumnCode] = ErrorLevel,
        [RelatedTableCode] = WarningLevel,
        [RelatedColumnCode] = ErrorLevel,
        [CardinalityCode] = ErrorLevel,
        [ForeignKeyNameReusedCode] = ErrorOrWarningLevel,
        [SetNullColumnsCode] = ErrorLevel,
        [NonStandardKeyReferenceCode] = WarningLevel,
        [SetDefaultActionCode] = WarningLevel,
        [RelatedTableInOtherTemplateCode] = WarningLevel,
        [IndexColumnCode] = ErrorLevel,
        [TemporalKeyShapeCode] = ErrorLevel,
        [TemporalKeyPeriodCode] = ErrorLevel,
        [NullsNotDistinctOnKeyCode] = WarningLevel,
        [VectorIndexColumnCode] = ErrorLevel,
        [VectorIndexCountCode] = ErrorLevel,
        [PrimaryKeyCountCode] = ErrorLevel,
        [VectorIndexLimitCode] = WarningLevel,
        [PeriodPairIncompleteCode] = ErrorLevel,
        [PeriodRoleRepeatedCode] = ErrorLevel,
        [PeriodWithoutTemporalCode] = ErrorLevel,
        [PeriodTypeCode] = ErrorLevel,
        [LedgerColumnWithoutLedgerCode] = ErrorLevel,
        [LedgerEndOnAppendOnlyCode] = ErrorLevel,
        [LedgerRoleRepeatedCode] = ErrorLevel,
        [LedgerViewWithoutLedgerCode] = ErrorLevel,
        [LedgerColumnTypeCode] = ErrorLevel,
        [SpatialColumnCode] = ErrorLevel,
        [SpatialFamilyCode] = ErrorLevel,
        [SpatialBoundingBoxCode] = ErrorLevel,
        [SpatialGridsCode] = ErrorLevel,
        [JsonIndexColumnCode] = ErrorLevel,
        [JsonIndexSameColumnCode] = ErrorLevel,
        [JsonIndexPathCode] = ErrorLevel,
        [SelectiveXmlNoPathsCode] = ErrorLevel,
        [XmlSecondaryWithoutPrimaryCode] = ErrorLevel,
        [JsonIndexKeyCode] = ErrorLevel,
        [BackfillWithoutDefaultCode] = WarningLevel,
        [CharsetWithoutCollationCode] = WarningLevel,
        [RemovedFunctionCode] = WarningLevel,
        [NationalCharacterTypeCode] = WarningLevel,
        [DeprecatedNumericFormCode] = WarningLevel,
        [QuotedExpressionDefaultCode] = WarningLevel,
        [NullableKeyColumnCode] = WarningLevel,
        [IdentityRepeatedCode] = ErrorLevel,
        [RebuildThresholdCode] = ErrorLevel,
        [IgnoredThresholdCode] = WarningLevel,
        [EdgeConstraintTableKindCode] = ErrorLevel,
        [EdgeConstraintNodeCode] = WarningLevel,
        [NoColumnsCode] = ErrorLevel,
        [RlsWithoutPoliciesCode] = WarningLevel,
        [PoliciesWithoutRlsCode] = WarningLevel,
        [ReplicaIdentityIndexMissingCode] = ErrorLevel,
        [IdentifierTooLongCode] = ErrorLevel,
        [WrappedPostgreSqlNameCode] = WarningLevel,
        [ReplicaIdentityIndexUnknownCode] = ErrorLevel,
        [ReplicaIdentityIndexNotUniqueCode] = ErrorLevel,
        [ReplicaIdentityIndexIgnoredCode] = WarningLevel,
        [VersioningExclusionInertCode] = WarningLevel,
        [MinimumVersionUnresolvableCode] = ErrorLevel,
        [CdcFilegroupInertCode] = WarningLevel,
        [CdcIndexNameInvalidCode] = ErrorLevel,
        [FullTextKeyIndexInvalidCode] = ErrorLevel,
        [CompressionConflictCode] = ErrorLevel,
        [CompressionLevelInertCode] = WarningLevel,
        [DuplicateEventCode] = ErrorLevel,
        [EventCommentTruncatedCode] = WarningLevel,
        [DuplicateEnumTypeCode] = ErrorLevel,
        [DuplicateSequenceCode] = ErrorLevel,
        [DuplicateDomainTypeCode] = ErrorLevel,
        [PartitionHalfDeclaredCode] = ErrorLevel,
        [PartitionAndFileGroupCode] = ErrorLevel,
        [MyPartitionRangeListNoPartitionsCode] = ErrorLevel,
        [MyPartitionHashBoundaryCode] = ErrorLevel,
        [MyPartitionKeyMissesColumnCode] = ErrorLevel,
        [SystemTimePartitioningCode] = ErrorLevel,
        [PartitionExpressionMissingCode] = ErrorLevel,
        [PartitionedForeignKeyCode] = ErrorLevel,
        [PartitionColumnRenamedCode] = ErrorOrWarningLevel,
        [PartitionCountMismatchCode] = ErrorLevel,
        [MyPartitionValuesClauseCode] = ErrorLevel,
        [SubpartitioningMethodCode] = ErrorLevel,
        [SystemTimeIntervalAndLimitCode] = ErrorLevel,
        [SystemTimeAutoAloneCode] = ErrorLevel,
        [SystemTimePartitionShapeCode] = ErrorLevel,
        [PartitioningValueInertCode] = WarningLevel,
        [PgPartitionBoundShapeCode] = ErrorLevel,
        [PgPartitionDefaultTwiceCode] = ErrorLevel,
        [PgPartitionHashCode] = ErrorLevel,
        [PgPartitionNameCode] = ErrorLevel,
        [PgPartitionKeyColumnCode] = ErrorLevel,
        [PgPartitionedTableUnsupportedCode] = ErrorOrWarningLevel,
        [PgPartitionNoPartitionsCode] = WarningLevel,
        [PeriodColumnMissingCode] = ErrorLevel,
        [SecondPeriodCode] = ErrorLevel,
        [MemoryOptimizedPlacementCode] = ErrorLevel,
    };

    public IEnumerable<Finding> Run(ValidationContext ctx)
    {
        // (schema, name) identity groups multiple GATED variants of the same logical table
        // together (DuplicationCheck already established this is one logical table, not a
        // collision) — union their columns so a column that exists only on one variant still
        // counts as present on "the table".
        var tablesByKey = ctx.AllTables
            .GroupBy(t => TableKey(t))
            .ToDictionary(g => g.Key, g => g.ToList());

        // A foreign key resolves within its own template: each template deploys to the databases its
        // DatabaseIdentificationScript names, so a table in another template is on this one's target only when
        // both identify the same databases.
        var tablesByTemplate = ctx.Templates.ToDictionary(t => t,
            t => t.Tables.GroupBy(TableKey).ToDictionary(g => g.Key, g => g.ToList()));

        var findings = new List<Finding>();
        findings.AddRange(CheckMinimumVersion(ctx.Product));
        // A policy is resolved as a WHOLE object from the nearest level that declares one, so an unusable
        // policy at the product or template tier replaces an inherited one exactly as a table's does.
        findings.AddRange(CheckRebuildPolicy(ctx.Product.RebuildPolicy, $"Product '{ctx.Product.Name}'",
            $"Product '{ctx.Product.Name}'"));
        foreach (var template in ctx.Templates)
            findings.AddRange(CheckRebuildPolicy(template.RebuildPolicy, $"Template '{template.Name}'",
                $"Template '{template.Name}'"));
        foreach (var template in ctx.Templates)
            findings.AddRange(CheckScheduledEvents(template));
        foreach (var template in ctx.Templates)
            findings.AddRange(CheckEventCommentLength(template, ctx.Platform));

        // Load already changed each of these so it deploys: the declaration is wrong, the package is not.
        foreach (var template in ctx.Templates)
            findings.AddRange(template.LoadNotices.Select(n => new Finding(Severity.Warning, n.Code, Category, n.Location, n.Message)));

        foreach (var template in ctx.Templates)
            findings.AddRange(TablesWithoutColumns(template).Select(t => new Finding(Severity.Error, NoColumnsCode, Category,
                $"Template '{template.Name}' / Table '{t.Name}'", $"Table '{t.Name}' declares no columns. {NoColumnsRemedy}")));

        foreach (var template in ctx.Templates)
            findings.AddRange(CheckForeignKeyNameReuse(template, ctx.Product));

        foreach (var template in ctx.Templates)
            findings.AddRange(CheckModeledFolderObjectCoexistence(template, ctx.Product.Platform));

        foreach (var template in ctx.Templates)
            findings.AddRange(IdentifierLengthFindings(ModeledObjectNamedParts(template), $"Template '{template.Name}'", ctx.Product.Platform));

        foreach (var template in ctx.Templates)
        foreach (var table in template.Tables.Where(t => t.Columns != null))
        {
            var location = $"Template '{template.Name}' / Table '{table.Name}'";

            // Under IndexOnlyTableQuenches the package does not own the table's columns -- the table is
            // created outside it (a vendor product, a replicated copy) and the template manages only its
            // indexes and statistics. So there is no authoritative local column list to check anything
            // against, and the checks that need one cannot be evaluated rather than merely passing.
            // Suppressed on the FLAG, not on "the table declared no columns": columns authored under this
            // flag are ignored by the deploy, so validating against them would be validating against a
            // list the deploy does not use -- the same false error in a less obvious costume.
            var columnsAreOwnedElsewhere = template.IndexOnlyTableQuenches;

            foreach (var fk in table.ForeignKeys)
                findings.AddRange(CheckForeignKey(table, fk, location, template, tablesByTemplate, columnsAreOwnedElsewhere));
            findings.AddRange(CheckMySqlFamilyForeignKeys(table, location, tablesByKey, ctx.Product.Platform));
            findings.AddRange(CheckMySqlFamilyColumnTypes(table, location, ctx.Product.Platform));
            findings.AddRange(CheckQuotedExpressionDefaults(table, location, ctx.Product.Platform));
            findings.AddRange(CheckSqlServerIdentityClauses(table, location, ctx.Product.Platform));

            foreach (var index in table.Indexes)
                findings.AddRange(CheckIndex(table, index, location, columnsAreOwnedElsewhere));

            findings.AddRange(CheckBackfill(table, location));
            findings.AddRange(CheckPeriodColumns(table, location));
            findings.AddRange(CheckLedgerColumns(table, location));
            findings.AddRange(CheckMariaDbPeriodColumns(table, location));
            findings.AddRange(CheckSpatialIndexes(table, location, columnsAreOwnedElsewhere));
            findings.AddRange(CheckJsonIndexes(table, location, columnsAreOwnedElsewhere));
            findings.AddRange(CheckSelectiveXmlIndexes(table, location));
            findings.AddRange(CheckXmlSecondaryIndexes(table, location));
            findings.AddRange(CheckEdgeConstraints(table, location, tablesByKey));
            findings.AddRange(CheckCharsetWithoutCollation(table, location));
            findings.AddRange(CheckRebuildPolicy(table.RebuildPolicy, $"Table '{table.Name}'", location));
            findings.AddRange(CheckRowLevelSecurity(table, location));
            findings.AddRange(CheckReplicaIdentity(table, location));
            findings.AddRange(IdentifierLengthFindings(NamedParts(table), location, ctx.Product.Platform));
            findings.AddRange(CheckSystemVersioningExclusions(table, location));
            findings.AddRange(CheckCdcFilegroup(table, location));
            findings.AddRange(CheckCdcSupportsNetChanges(table, location));
            findings.AddRange(CheckCdcIndexName(table, location));
            findings.AddRange(CheckFullTextKeyIndex(table, location));
            findings.AddRange(CheckCompressionOptions(table, location));
            findings.AddRange(CheckPartitionPlacement(table, location));
            findings.AddRange(CheckMyPartitioning(table, location, ctx.Product));
            findings.AddRange(CheckPgPartitioning(table, location, template));
            findings.AddRange(CheckMariaDbPeriods(table, location));
            findings.AddRange(CheckPartitionedForeignKeys(table, location, tablesByKey));
            findings.AddRange(CheckMemoryOptimizedPlacement(table, location));
            findings.AddRange(CheckPrimaryKeyCount(table, location));
        }

        return findings;
    }

    public const string NoColumnsRemedy = "A deploy would read that as every column removed. Give the file its Columns, or remove the file if the table should go.";

    /// <summary>
    /// The tables of <paramref name="template"/> whose file has no Columns, or an empty list. A graph table may have none of
    /// its own, and under IndexOnlyTableQuenches the columns belong to someone else.
    /// </summary>
    public static IEnumerable<Table> TablesWithoutColumns(Template template) =>
        template.Tables.Where(t => !template.IndexOnlyTableQuenches && t.Columns is not { Count: > 0 } && !IsGraphTable(t));

    private static bool IsGraphTable(Table table) => table is SqlServerTable { GraphType: { } type }
        && (type.Equals("Node", StringComparison.OrdinalIgnoreCase) || type.Equals("Edge", StringComparison.OrdinalIgnoreCase));

    // MariaDB names foreign keys per table from 12.1 and per database before it.
    private const int MariaDbPerTableForeignKeyNames = 1201;

    /// <summary>
    /// The same foreign-key name on two tables in one template. Where the engine names foreign keys per database
    /// (MySQL) or per schema (SQL Server) the second one fails the deploy. MariaDB names them per table from 12.1,
    /// so there the reuse fails only on an older server: a warning, unless MinimumVersion already excludes those.
    /// PostgreSQL names them per table on every version.
    /// </summary>
    private static IEnumerable<Finding> CheckForeignKeyNameReuse(Template template, Product product)
    {
        if (product.Platform == Platform.PostgreSQL) yield break;
        var severity = Severity.Error;
        if (product.Platform == Platform.MariaDb)
        {
            if (VersionHelper.ParseDeclaredVersion(product.MinimumVersion, product.Platform) >= MariaDbPerTableForeignKeyNames)
                yield break;
            severity = Severity.Warning;
        }

        var scopeBySchema = product.Platform == Platform.SqlServer;
        var reused = template.Tables
            .SelectMany(t => t.ForeignKeys.Select(fk => (Table: t, Fk: fk)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Fk.Name))
            .GroupBy(x => (Schema: scopeBySchema ? NormalizedSchema(x.Table) : "", Name: IdentityKey(x.Fk.Name)))
            .Where(g => g.Select(x => TableKey(x.Table)).Distinct().Count() > 1);

        foreach (var group in reused)
        {
            var name = NormalizeIdentifier(group.First().Fk.Name);
            var tables = string.Join(", ", group.Select(x => $"'{x.Table.Name}'").Distinct());
            yield return new Finding(severity, ForeignKeyNameReusedCode, Category, $"Template '{template.Name}'",
                product.Platform == Platform.MariaDb
                    ? $"Foreign key '{name}' is declared on tables {tables}. MariaDB names foreign keys per database " +
                      "before 12.1, so the deploy fails on an older server. Rename one, or set the product's " +
                      "MinimumVersion to 12.1 or later."
                    : $"Foreign key '{name}' is declared on tables {tables}. {product.Platform.ToDisplayName()} names foreign keys per " +
                      (scopeBySchema ? "schema" : "database") + ", so the second one fails the deploy. Rename one.");
        }
    }

    private static IEnumerable<Finding> CheckForeignKey(
        Table table,
        ForeignKey fk,
        string tableLocation,
        Template owningTemplate,
        IReadOnlyDictionary<Template, Dictionary<(string Schema, string Name), List<Table>>> tablesByTemplate,
        bool columnsAreOwnedElsewhere)
    {
        var location = $"{tableLocation} / FK '{fk.Name}'";
        var localColumnNames = ColumnNames(table);
        var fkColumns = SplitNames(fk.Columns);
        var fkRelatedColumns = SplitNames(fk.RelatedColumns);

        // Only the LOCAL half is suppressed under IndexOnlyTableQuenches. The related table is a
        // different table, usually one the package does declare in full, so its column list stays
        // authoritative -- and the cardinality check below is a pure string-count comparison that
        // never needed a column list at all.
        if (!columnsAreOwnedElsewhere)
            foreach (var column in fkColumns.Where(column => !localColumnNames.Contains(NormalizeIdentifier(column))))
                yield return new Finding(Severity.Error, LocalColumnCode, Category, location,
                    $"Local column '{column}' referenced in Columns does not exist on table '{table.Name}'.");

        // Cardinality is a pure string-count comparison — independent of whether the related
        // table resolves, so it always runs.
        if (fkColumns.Count != fkRelatedColumns.Count)
            yield return new Finding(Severity.Error, CardinalityCode, Category, location,
                $"Columns has {fkColumns.Count} entries but RelatedColumns has {fkRelatedColumns.Count} — FK column lists must be the same length.");

        // SetNullColumns is the subset ON DELETE SET NULL or SET DEFAULT applies to: it needs one of those actions, and
        // names only key columns.
        if (fk is PostgreSqlForeignKey { SetNullColumns: not null } pgFk && !string.IsNullOrWhiteSpace(pgFk.SetNullColumns))
        {
            if (NormalizeAction(fk.DeleteAction)?.ToUpperInvariant() is not ("SET NULL" or "SET DEFAULT"))
                yield return new Finding(Severity.Error, SetNullColumnsCode, Category, location,
                    $"SetNullColumns is set but DeleteAction is '{fk.DeleteAction ?? "NO ACTION"}': the subset applies to ON DELETE SET NULL or SET DEFAULT alone, so set one of those or remove SetNullColumns.");
            var keyColumns = fkColumns.Select(NormalizeIdentifier).ToHashSet(StringComparer.Ordinal);
            foreach (var column in SplitNames(pgFk.SetNullColumns).Where(column => !keyColumns.Contains(NormalizeIdentifier(column))))
                yield return new Finding(Severity.Error, SetNullColumnsCode, Category, location,
                    $"SetNullColumns names '{column}', which is not one of the key's Columns: only a key column can be set on delete.");
        }

        var (schema, name) = ResolveRelatedTarget(table, fk);
        var relatedTables = tablesByTemplate
            .Where(x => x.Key == owningTemplate || SameDatabases(x.Key, owningTemplate))
            .SelectMany(x => x.Value.TryGetValue((schema, name), out var found) ? found : [])
            .ToList();

        if (relatedTables.Count == 0)
        {
            var elsewhere = tablesByTemplate.Where(x => x.Value.ContainsKey((schema, name))).Select(x => $"'{x.Key.Name}'").ToList();
            if (elsewhere.Count > 0)
            {
                yield return new Finding(Severity.Warning, RelatedTableInOtherTemplateCode, Category, location,
                    $"RelatedTable '{fk.RelatedTable}' is declared in template {string.Join(", ", elsewhere)}, not in " +
                    $"'{owningTemplate.Name}', and the two identify their databases differently. The deploy succeeds only " +
                    $"if that table already exists on the database '{owningTemplate.Name}' deploys to.");
                yield break;
            }

            // A table whose file failed to load is declared, and SS-JSON-001 or SS-LOAD-001 already names the file. Matched on
            // the name alone: the file that failed is the one place its schema could be read from.
            if (tablesByTemplate.Keys.Where(t => t == owningTemplate || SameDatabases(t, owningTemplate))
                .SelectMany(t => t.ComponentLoadErrors)
                .Any(e => e.TableName != null && IdentityKey(e.TableName, ComparesExactly(table)) == name))
                yield break;

            // A warning, not an error: the deploy creates a foreign key to any table that exists on the target,
            // declared or not, so an unresolved reference is only a likely mistake. Never silenced -- not even for
            // a partial deployment such as a SchemaShears patch, where it is expected: DropTablesRemovedFromProduct
            // false is also a common safety setting on a complete product, and there it would hide a real typo.
            yield return new Finding(Severity.Warning, RelatedTableCode, Category, location,
                    $"RelatedTable '{fk.RelatedTable}' does not resolve to any table in the package (resolved schema '{schema}'). The deploy succeeds only if it already exists on the target.");
            yield break;
        }

        var relatedColumnNames = new HashSet<string>(
            relatedTables.SelectMany(ColumnNames),
            NameComparer(table));

        foreach (var column in fkRelatedColumns.Where(column => !relatedColumnNames.Contains(NormalizeIdentifier(column))))
            yield return new Finding(Severity.Error, RelatedColumnCode, Category, location,
                $"Related column '{column}' referenced in RelatedColumns does not exist on related table '{fk.RelatedTable}'.");
    }

    /// <summary>
    /// The foreign keys among <paramref name="tables"/> whose related columns are not a whole primary or unique key of a
    /// related table in the same set (MySQL 8.4 refuses them by default). Shared with SchemaTongs, which warns on extraction.
    /// </summary>
    public static IEnumerable<(Table Table, ForeignKey ForeignKey)> NonStandardKeyReferences(IReadOnlyCollection<Table> tables)
    {
        var tablesByKey = tables.GroupBy(TableKey).ToDictionary(g => g.Key, g => g.ToList());
        return tables.SelectMany(t => t.ForeignKeys.Select(fk => (Table: t, ForeignKey: fk)))
            .Where(x => tablesByKey.TryGetValue(ResolveRelatedTarget(x.Table, x.ForeignKey), out var related) && !ReferencesWholeKey(x.ForeignKey, related));
    }

    private static bool SameDatabases(Template a, Template b) =>
        string.Equals((a.DatabaseIdentificationScript ?? "").Trim(), (b.DatabaseIdentificationScript ?? "").Trim(), StringComparison.Ordinal);

    private static bool ReferencesWholeKey(ForeignKey fk, List<Table> relatedTables)
    {
        var comparer = relatedTables.Count > 0 ? NameComparer(relatedTables[0]) : StringComparer.OrdinalIgnoreCase;
        var related = SplitNames(fk.RelatedColumns).Select(NormalizeIdentifier).ToHashSet(comparer);
        if (related.Count == 0) return true;
        return relatedTables.SelectMany(t => t.Indexes)
            .Where(i => i.PrimaryKey || i.Unique || i.UniqueConstraint)
            // A prefix or expression key part (Code(10)) never equals a column name, so a partial key does not match.
            .Select(i => SplitNames(i.IndexColumns).Select(part => StripOrderingSuffix(part).Trim()).ToList())
            .Any(parts => parts.Select(NormalizeIdentifier).ToHashSet(comparer).SetEquals(related));
    }

    /// <summary>
    /// Two foreign-key shapes the MySQL family accepts at create time but does not honour as written:
    /// <list type="bullet">
    /// <item><c>SET DEFAULT</c> is stored and then acts as <c>RESTRICT</c> (probed on MySQL 8.0 and MariaDB 11.4:
    /// the parent delete fails with 1451), so the declared action never happens;</item>
    /// <item>MySQL 8.4 refuses a key to columns that are not a whole primary or unique key of the related table
    /// (6125, while <c>restrict_fk_on_non_standard_key</c> is on, its default). A package extracted from 8.0 can
    /// carry one. MariaDB has no such restriction.</item>
    /// </list>
    /// Both are warnings: the first deploys, and the second deploys where the server variable is off.
    /// </summary>
    private static IEnumerable<Finding> CheckMySqlFamilyForeignKeys(Table table, string tableLocation,
        IReadOnlyDictionary<(string Schema, string Name), List<Table>> tablesByKey, Platform platform)
    {
        if (platform is not (Platform.MySQL or Platform.MariaDb)) yield break;
        foreach (var fk in table.ForeignKeys)
        {
            var location = $"{tableLocation} / FK '{fk.Name}'";
            foreach (var (clause, action) in new[] { ("ON DELETE", fk.DeleteAction), ("ON UPDATE", fk.UpdateAction) })
                if (NormalizeAction(action) == "SET DEFAULT")
                    yield return new Finding(Severity.Warning, SetDefaultActionCode, Category, location,
                        $"{clause} SET DEFAULT is accepted by {platform} but acts as RESTRICT: the change to the parent row is refused instead. Declare the action the server will carry out.");

            if (platform != Platform.MySQL) continue;
            if (tablesByKey.TryGetValue(ResolveRelatedTarget(table, fk), out var relatedTables) && !ReferencesWholeKey(fk, relatedTables))
                yield return new Finding(Severity.Warning, NonStandardKeyReferenceCode, Category, location,
                    $"RelatedColumns ({fk.RelatedColumns}) are not the whole primary key or a whole unique key of '{fk.RelatedTable}'. MySQL 8.4 refuses such a foreign key while restrict_fk_on_non_standard_key is on, its default. Reference a whole unique key, or declare one on those columns.");
        }
    }

    private static readonly System.Text.RegularExpressions.Regex RemovedHashFunction =
        new(@"\b(MD5|SHA1|SHA)\s*\(", System.Text.RegularExpressions.RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex NationalCharacterType =
        new(@"^\s*(NVARCHAR|NCHAR|NATIONAL\s+(VARCHAR|CHAR|CHARACTER))\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex DeprecatedNumericForm =
        new(@"^\s*(FLOAT|DOUBLE|REAL)\s*\(\s*\d+\s*,\s*\d+\s*\)|^\s*(FLOAT|DOUBLE|REAL|DECIMAL|NUMERIC)\b.*\bUNSIGNED\b|\bZEROFILL\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Column declarations the MySQL family accepts today but that will stop deploying, or that do something other than
    /// the name suggests. All warnings, since each still deploys on the servers that accept it:
    /// <list type="bullet">
    /// <item>MySQL 9.6 removed <c>MD5()</c>, <c>SHA1()</c> and <c>SHA()</c>, so an expression that calls one fails there;</item>
    /// <item><c>NVARCHAR</c> / <c>NCHAR</c> create a <c>utf8mb3</c> column, a character set MySQL has deprecated;</item>
    /// <item>MySQL 8.0.17 deprecated <c>FLOAT(M,D)</c>, <c>UNSIGNED</c> on approximate and decimal types, and <c>ZEROFILL</c>.</item>
    /// </list>
    /// </summary>
    private static IEnumerable<Finding> CheckMySqlFamilyColumnTypes(Table table, string tableLocation, Platform platform)
    {
        if (platform is not (Platform.MySQL or Platform.MariaDb)) yield break;
        var expressions = table.Columns.OfType<MySqlColumn>()
            .SelectMany(c => new[] { ($"Column '{c.Name}'", c.GenerationExpression), ($"Column '{c.Name}'", c.Default) })
            .Concat(table.CheckConstraints.Select(cc => ($"Check constraint '{cc.Name}'", cc.Expression)))
            .Concat(table.Indexes.Select(i => ($"Index '{i.Name}'", i.IndexColumns)))
            .Append(("Partitioning", (table as MySqlTable)?.Partitioning?.Expression));
        if (platform == Platform.MySQL)
            foreach (var (where, expression) in expressions.Where(e => !string.IsNullOrWhiteSpace(e.Item2) && RemovedHashFunction.IsMatch(e.Item2)))
                yield return new Finding(Severity.Warning, RemovedFunctionCode, Category, $"{tableLocation} / {where}",
                    $"The expression calls {RemovedHashFunction.Match(expression).Groups[1].Value.ToUpperInvariant()}(), which MySQL 9.6 removed, so it fails to deploy there. SHA2() is the supported replacement.");

        foreach (var column in table.Columns)
        {
            var location = $"{tableLocation} / Column '{column.Name}'";
            if (NationalCharacterType.IsMatch(column.DataType ?? ""))
                yield return new Finding(Severity.Warning, NationalCharacterTypeCode, Category, location,
                    $"'{column.DataType}' creates a utf8mb3 column, a character set {platform} has deprecated. Declare VARCHAR or CHAR with CharacterSet utf8mb4 instead.");
            if (platform == Platform.MySQL && DeprecatedNumericForm.IsMatch(column.DataType ?? ""))
                yield return new Finding(Severity.Warning, DeprecatedNumericFormCode, Category, location,
                    $"'{column.DataType}' uses a form MySQL 8.0.17 deprecated (FLOAT(M,D), UNSIGNED on FLOAT, DOUBLE or DECIMAL, or ZEROFILL), which a later release will remove.");
        }
    }

    private static readonly Regex IdentityClause = new(@"\bIDENTITY\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // SQL Server refuses a column with two IDENTITY clauses (8148) at CREATE TABLE, which aborts the template.
    private static IEnumerable<Finding> CheckSqlServerIdentityClauses(Table table, string tableLocation, Platform platform)
    {
        if (platform != Platform.SqlServer) yield break;
        foreach (var column in table.Columns.Where(c => IdentityClause.Matches(c.DataType ?? "").Count > 1))
            yield return new Finding(Severity.Error, IdentityRepeatedCode, Category, $"{tableLocation} / Column '{column.Name}'",
                $"'{column.DataType}' declares IDENTITY more than once; SQL Server refuses the table (8148). Declare it once.");
    }

    /// <summary>
    /// A default written as a quoted function call deploys as that text, not as the expression. On the MySQL family a
    /// package extracted before 2.8 wrote expression defaults this way (D5); anywhere, it is an easy hand-written slip,
    /// and a quiet one: PostgreSQL reads <c>'now()'</c> once, at the deploy, and keeps that timestamp as the default, and
    /// SQL Server creates the table and then fails every insert into a datetime column.
    /// </summary>
    private static IEnumerable<Finding> CheckQuotedExpressionDefaults(Table table, string tableLocation, Platform platform)
    {
        foreach (var column in table.Columns)
        {
            var match = QuotedFunctionCall.Match(column.Default ?? "");
            if (!match.Success) continue;
            var hint = platform is Platform.MySQL or Platform.MariaDb
                ? "A package extracted before 2.8 wrote expression defaults this way: re-extract it, or write the expression in parentheses."
                : $"Write it without the quotes ({match.Groups["call"].Value.Replace("''", "'")}).";
            yield return new Finding(Severity.Warning, QuotedExpressionDefaultCode, Category, $"{tableLocation} / Column '{column.Name}'",
                $"Default {column.Default.Trim()} is a quoted function call, so it deploys as that text, not as the expression. {hint}");
        }
    }

    // Optionally wrapped in parentheses and N-prefixed, as a hand-written SQL Server default may be.
    // No space before the parenthesis: 'Pending (review)' is a string, not a call.
    private static readonly System.Text.RegularExpressions.Regex QuotedFunctionCall =
        new(@"^\s*(?:\(\s*)?N?'\s*(?<call>[A-Za-z_][A-Za-z0-9_$]*\(.*\))\s*'\s*(?:\)\s*)?$", System.Text.RegularExpressions.RegexOptions.Singleline);

    /// <summary>
    /// A declared <c>MinimumVersion</c> the engine cannot resolve aborts the deploy before any object is
    /// touched. That refusal is correct — the gap was that nothing said so EARLIER, so the author's first
    /// signal was a failed deployment.
    /// <para>This calls <see cref="VersionHelper.ParseDeclaredVersion"/>, the same function
    /// <c>ProductQuench.ValidateMinimumVersion</c> calls. That is deliberate rather than convenient: any
    /// re-implementation here could disagree with the deploy about what resolves, which is a worse version
    /// of the bug being fixed.</para>
    /// <para><c>MinimumVersion</c> carries no <c>[SchemaProperty]</c>, so no pattern reaches the generated
    /// <c>.json-schema</c> and <c>JsonSchemaCheck</c> cannot cover this. Only SQL Server can reject a
    /// WELL-FORMED value: a year >= 2000 is looked up in a closed table of release years, so 2013 / 2018 /
    /// 2020 / 2023 / 2024 are unresolvable while looking entirely plausible. PostgreSQL and the MySQL family
    /// parse arithmetically and fail only on a non-numeric value.</para>
    /// </summary>
    private static IEnumerable<Finding> CheckMinimumVersion(Product product)
    {
        // Absent is not invalid -- MinimumVersion is optional, and the deploy returns early on it too.
        if (string.IsNullOrWhiteSpace(product.MinimumVersion))
            yield break;

        if (VersionHelper.ParseDeclaredVersion(product.MinimumVersion, product.Platform) != null)
            yield break;

        yield return new Finding(Severity.Error, MinimumVersionUnresolvableCode, Category,
            $"Product '{product.Name}'",
            $"MinimumVersion '{product.MinimumVersion}' is not a valid {product.Platform.ToDisplayName()} version, so the "
            + "deploy will refuse this package before touching any object."
            + (product.Platform == Platform.SqlServer
                ? " On SQL Server a value of 2000 or more is read as a RELEASE YEAR and must be one of "
                  + "2008, 2012, 2014, 2016, 2017, 2019, 2022 or 2025 — an in-between year such as 2018 or "
                  + "2020 does not resolve. A major version number (13, 16) also works."
                : " Use a numeric version such as " + (product.Platform is Platform.MySQL or Platform.MariaDb
                    ? "'8.0' or '10.6'." : "'12' or '16'.")));
    }

    /// <summary>
    /// An edge constraint lives on an edge table and connects node tables. The table kind is an error (SQL Server
    /// refuses the constraint by name); a clause naming a table the package does not declare as a node is a warning,
    /// since the deploy succeeds when the node table already exists on the target.
    /// </summary>
    private static IEnumerable<Finding> CheckEdgeConstraints(Table table, string tableLocation,
        IReadOnlyDictionary<(string Schema, string Name), List<Table>> tablesByKey)
    {
        if (table is not SqlServerTable { EdgeConstraints.Count: > 0 } sqlTable) yield break;
        var schema = NormalizedSchema(table);
        foreach (var constraint in sqlTable.EdgeConstraints)
        {
            var location = $"{tableLocation} / EdgeConstraint '{constraint.Name}'";
            if (!string.Equals(sqlTable.GraphType, "Edge", StringComparison.OrdinalIgnoreCase))
            {
                yield return new Finding(Severity.Error, EdgeConstraintTableKindCode, Category, location,
                    $"Table '{table.Name}' declares an edge constraint but its GraphType is '{sqlTable.GraphType ?? "None"}': only an edge table (GraphType \"Edge\") can carry one.");
                continue;
            }
            foreach (var clause in constraint.Clauses ?? [])
                foreach (var name in new[] { clause.FromTable, clause.ToTable }.Where(n => !string.IsNullOrWhiteSpace(n)))
                {
                    var parts = Identifier.SplitQualifiedParts(name.Trim(), Platform.SqlServer);
                    var key = (parts.Count > 1 ? IdentityKey(parts[0]) : schema, IdentityKey(parts[^1]));
                    if (tablesByKey.TryGetValue(key, out var targets) && targets.OfType<SqlServerTable>().Any(x => string.Equals(x.GraphType, "Node", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var resolvedSchema = parts.Count > 1 ? NormalizeIdentifier(parts[0]) : NormalizeIdentifier((table as IDeliverableTable)?.Schema ?? "");
                    yield return new Finding(Severity.Warning, EdgeConstraintNodeCode, Category, location,
                        $"Clause table '{name}' is not a node table in the package (resolved '{resolvedSchema}.{NormalizeIdentifier(parts[^1])}'). The deploy succeeds only if a node table of that name already exists on the target.");
                }
        }
    }

    /// <summary>
    /// A SQL Server JSON index covers one json column, which takes no second one, on a table with a clustered primary key; its
    /// paths start at <c>$</c>, have no wildcard, and none contains another. The engine refuses each other shape at create
    /// time, so it is reported here. An index-only template owns no columns, so the column and key checks are skipped there.
    /// </summary>
    // An empty path list passed the presence check and deployed nothing, reporting success.
    private static IEnumerable<Finding> CheckSelectiveXmlIndexes(Table table, string tableLocation)
    {
        if (table is not SqlServerTable sqlTable) yield break;
        foreach (var index in sqlTable.XmlIndexes.Where(x => x.Selective != null && (x.Selective.Paths == null || x.Selective.Paths.Count == 0)))
            yield return new Finding(Severity.Error, SelectiveXmlNoPathsCode, Category, $"{tableLocation} / XML index '{index.Name}'",
                $"Selective XML index '{index.Name}' declares no paths, so there is nothing to index and the deploy would create nothing. Declare at least one path.");
    }

    /// <summary>
    /// A secondary XML index is built on a primary XML index of its table, and a secondary selective one on a path of a
    /// selective XML index. Naming one the table does not declare fails the deploy at CREATE XML INDEX.
    /// </summary>
    private static IEnumerable<Finding> CheckXmlSecondaryIndexes(Table table, string tableLocation)
    {
        if (table is not SqlServerTable sqlTable) yield break;
        var byName = sqlTable.XmlIndexes.Where(x => !string.IsNullOrWhiteSpace(x.Name))
            .ToLookup(x => NormalizeIdentifier(x.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var index in sqlTable.XmlIndexes.Where(x => !x.IsPrimary && x.Selective == null))
        {
            var named = byName[NormalizeIdentifier(index.PrimaryIndex)].ToList();
            var location = $"{tableLocation} / XML index '{index.Name}'";
            if (!string.IsNullOrWhiteSpace(index.ForPath))
            {
                var selective = named.Where(x => x.Selective != null).ToList();
                if (selective.Count == 0)
                    yield return new Finding(Severity.Error, XmlSecondaryWithoutPrimaryCode, Category, location,
                        $"Secondary selective XML index '{index.Name}' names PrimaryIndex '{index.PrimaryIndex}', which is not a selective XML " +
                        $"index declared on table '{table.Name}', so the deploy cannot create it. Name one of the table's selective XML indexes.");
                else if (!selective.Any(x => x.Selective.Paths?.Any(p => string.Equals(p.Name, index.ForPath, StringComparison.OrdinalIgnoreCase)) == true))
                    yield return new Finding(Severity.Error, XmlSecondaryWithoutPrimaryCode, Category, location,
                        $"Secondary selective XML index '{index.Name}' names ForPath '{index.ForPath}', which is not a path of selective XML " +
                        $"index '{index.PrimaryIndex}', so the deploy cannot create it. Name one of that index's Paths.");
            }
            else if (!named.Any(x => x.IsPrimary && x.Selective == null))
                yield return new Finding(Severity.Error, XmlSecondaryWithoutPrimaryCode, Category, location,
                    $"Secondary XML index '{index.Name}' names PrimaryIndex '{index.PrimaryIndex}', which is not a primary XML index declared " +
                    $"on table '{table.Name}', so the deploy cannot create it. Name the table's primary XML index, or set IsPrimary.");
        }
    }

    private static IEnumerable<Finding> CheckJsonIndexes(Table table, string tableLocation, bool columnsAreOwnedElsewhere)
    {
        if (table is not SqlServerTable sqlTable || sqlTable.JsonIndexes.Count == 0) yield break;
        if (!columnsAreOwnedElsewhere && !sqlTable.Indexes.OfType<SqlServerIndex>().Any(i => i.PrimaryKey && i.Clustered))
            yield return new Finding(Severity.Error, JsonIndexKeyCode, Category, tableLocation,
                $"Table '{table.Name}' declares a JSON index but no clustered primary key, which a JSON index requires.");
        foreach (var group in sqlTable.JsonIndexes.Where(j => j.Column != null)
                     .GroupBy(j => NormalizeIdentifier(j.Column), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            yield return new Finding(Severity.Error, JsonIndexSameColumnCode, Category, tableLocation,
                $"JSON indexes {string.Join(", ", group.Select(j => $"'{j.Name}'"))} are all on column '{group.First().Column}', which takes one JSON index: declare its paths on one index.");
        foreach (var index in sqlTable.JsonIndexes)
        {
            var location = $"{tableLocation} / JSON index '{index.Name}'";
            if (!columnsAreOwnedElsewhere)
            {
                var column = sqlTable.Columns.FirstOrDefault(c => string.Equals(NormalizeIdentifier(c.Name), NormalizeIdentifier(index.Column), StringComparison.OrdinalIgnoreCase));
                if (column?.DataType?.Trim().Trim('[', ']').ToUpperInvariant() != "JSON")
                    yield return new Finding(Severity.Error, JsonIndexColumnCode, Category, location,
                        column == null
                            ? $"JSON index '{index.Name}' names column '{index.Column}', which the table does not declare."
                            : $"JSON index '{index.Name}' is on column '{index.Column}', which is {column.DataType}: a JSON index needs a json column.");
            }
            var paths = index.Paths ?? [];
            foreach (var path in paths.Where(p => p == null || !p.StartsWith('$') || p.Contains('*')))
                yield return new Finding(Severity.Error, JsonIndexPathCode, Category, location,
                    $"JSON index '{index.Name}' has path '{path}': a path starts at $ and has no wildcard.");
            var valid = paths.Where(p => p != null && p.StartsWith('$') && !p.Contains('*')).ToList();
            foreach (var (outer, inner) in valid.SelectMany((p, i) => valid.Skip(i + 1).Select(q => (p, q)))
                         .Where(x => Contains(x.p, x.q) || Contains(x.q, x.p)))
                yield return new Finding(Severity.Error, JsonIndexPathCode, Category, location,
                    $"JSON index '{index.Name}' has paths '{outer}' and '{inner}', and one contains the other: keep the outer one.");
        }

        static bool Contains(string outer, string inner) =>
            outer == inner || outer == "$" || inner.StartsWith(outer + ".", StringComparison.Ordinal) || inner.StartsWith(outer + "[", StringComparison.Ordinal);
    }

    /// <summary>
    /// A SQL Server spatial index covers one geometry or geography column with a tessellation of the same family; a
    /// geometry index needs a bounding box with an area and a geography index cannot have one; GRIDS belong to the GRID
    /// schemes. The engine refuses each other shape at create time, so it is reported here. An index-only template owns
    /// no columns, so the column checks are skipped there, as for ordinary indexes.
    /// </summary>
    private static IEnumerable<Finding> CheckSpatialIndexes(Table table, string tableLocation, bool columnsAreOwnedElsewhere)
    {
        if (table is not SqlServerTable sqlTable) yield break;
        foreach (var index in sqlTable.SpatialIndexes)
        {
            var location = $"{tableLocation} / Spatial index '{index.Name}'";
            var tessellation = index.Tessellation?.Trim().ToUpperInvariant();
            string family = null;
            if (!columnsAreOwnedElsewhere)
            {
                var column = sqlTable.Columns.FirstOrDefault(c => string.Equals(NormalizeIdentifier(c.Name), NormalizeIdentifier(index.Column), StringComparison.OrdinalIgnoreCase));
                var type = column?.DataType?.Trim().Trim('[', ']').ToUpperInvariant();
                if (type is not ("GEOMETRY" or "GEOGRAPHY"))
                {
                    yield return new Finding(Severity.Error, SpatialColumnCode, Category, location,
                        column == null
                            ? $"Spatial index '{index.Name}' names column '{index.Column}', which the table does not declare."
                            : $"Spatial index '{index.Name}' is on column '{index.Column}', which is {column.DataType}: a spatial index needs a geometry or geography column.");
                    continue;
                }
                family = type;
            }
            family ??= tessellation?.StartsWith("GEOGRAPHY", StringComparison.Ordinal) == true ? "GEOGRAPHY" : tessellation?.StartsWith("GEOMETRY", StringComparison.Ordinal) == true ? "GEOMETRY" : null;
            if (family != null && tessellation?.StartsWith(family, StringComparison.Ordinal) == false)
            {
                yield return new Finding(Severity.Error, SpatialFamilyCode, Category, location,
                    $"Spatial index '{index.Name}' uses {index.Tessellation} on a {family.ToLowerInvariant()} column: use {family}_GRID or {family}_AUTO_GRID.");
                continue;
            }
            if (family == "GEOMETRY" && index.BoundingBox == null)
                yield return new Finding(Severity.Error, SpatialBoundingBoxCode, Category, location,
                    $"Spatial index '{index.Name}' is on a geometry column and declares no BoundingBox, which a geometry spatial index requires.");
            else if (family == "GEOGRAPHY" && index.BoundingBox != null)
                yield return new Finding(Severity.Error, SpatialBoundingBoxCode, Category, location,
                    $"Spatial index '{index.Name}' is on a geography column, which takes no BoundingBox.");
            else if (index.BoundingBox is { } box && (box.XMax <= box.XMin || box.YMax <= box.YMin))
                yield return new Finding(Severity.Error, SpatialBoundingBoxCode, Category, location,
                    $"Spatial index '{index.Name}' has a BoundingBox with no area: XMax must exceed XMin and YMax must exceed YMin.");
            if (index.Grids != null && tessellation?.EndsWith("_AUTO_GRID", StringComparison.Ordinal) == true)
                yield return new Finding(Severity.Error, SpatialGridsCode, Category, location,
                    $"Spatial index '{index.Name}' declares Grids on {index.Tessellation}, which chooses its own: Grids apply to GEOMETRY_GRID and GEOGRAPHY_GRID.");
        }
    }

    /// <summary>
    /// MariaDB's explicit system-time columns follow the same pair rule as SQL Server's period columns (one RowStart, one
    /// RowEnd, on a table with IsSystemVersioned), with MariaDB's types: TIMESTAMP(6), or BIGINT UNSIGNED for
    /// transaction-precise history. MariaDB refuses anything else at CREATE TABLE.
    /// </summary>
    private static IEnumerable<Finding> CheckMariaDbPeriodColumns(Table table, string tableLocation)
    {
        if (table is not Schema.Domain.MariaDb.MariaDbTable mariaTable) yield break;
        var periods = mariaTable.Columns.OfType<Schema.Domain.MariaDb.MariaDbColumn>().Where(c => PeriodRoles.Contains(c.GeneratedAlways?.Trim() ?? "")).ToList();
        if (periods.Count == 0) yield break;
        var byRole = periods.GroupBy(c => c.GeneratedAlways.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var (role, columns) in byRole.Where(r => r.Value.Count > 1))
            yield return new Finding(Severity.Error, PeriodRoleRepeatedCode, Category, tableLocation,
                $"Columns {string.Join(", ", columns.Select(c => $"'{c.Name}'"))} all declare GeneratedAlways {role}: a table has one RowStart and one RowEnd.");
        foreach (var (have, missing) in new[] { ("RowStart", "RowEnd"), ("RowEnd", "RowStart") })
            if (byRole.TryGetValue(have, out var present) && !byRole.ContainsKey(missing))
                yield return new Finding(Severity.Error, PeriodPairIncompleteCode, Category, tableLocation,
                    $"Column '{present[0].Name}' declares GeneratedAlways {have} but no column declares {missing}: PERIOD FOR SYSTEM_TIME needs both.");
        if (!mariaTable.IsSystemVersioned)
            yield return new Finding(Severity.Error, PeriodWithoutTemporalCode, Category, tableLocation,
                $"Table '{table.Name}' declares ROW START / ROW END columns but not IsSystemVersioned: they exist only on a system-versioned table, so set IsSystemVersioned or remove GeneratedAlways.");
        foreach (var column in periods.Where(c => !Regex.IsMatch(c.DataType ?? "", @"^\s*(TIMESTAMP\s*\(\s*6\s*\)|BIGINT(\s*\(\s*\d+\s*\))?\s+UNSIGNED)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            yield return new Finding(Severity.Error, PeriodTypeCode, Category, tableLocation,
                $"System-time column '{column.Name}' is {column.DataType}: MariaDB takes TIMESTAMP(6), or BIGINT UNSIGNED for transaction-precise history.");
    }

    private static readonly HashSet<string> PeriodRoles = new(StringComparer.OrdinalIgnoreCase) { "RowStart", "RowEnd" };
    private static readonly HashSet<string> LedgerRoles = new(StringComparer.OrdinalIgnoreCase)
        { "TransactionIdStart", "TransactionIdEnd", "SequenceNumberStart", "SequenceNumberEnd" };

    /// <summary>
    /// A ledger table's generated columns and view exist only on a ledger table: an append-only one has the two Start
    /// columns and no End ones, each role is one column, and SQL Server makes them BIGINT. Every other shape fails the
    /// CREATE TABLE, so it is stopped here.
    /// </summary>
    private static IEnumerable<Finding> CheckLedgerColumns(Table table, string tableLocation)
    {
        if (table is not SqlServerTable sqlTable) yield break;
        var ledger = sqlTable.Ledger?.Trim();
        var isLedger = !string.IsNullOrEmpty(ledger) && !string.Equals(ledger, "Off", StringComparison.OrdinalIgnoreCase);
        var columns = sqlTable.Columns.OfType<SqlServerColumn>().Where(c => LedgerRoles.Contains(c.GeneratedAlways?.Trim() ?? "")).ToList();
        if (sqlTable.LedgerView != null && !isLedger)
            yield return new Finding(Severity.Error, LedgerViewWithoutLedgerCode, Category, tableLocation,
                $"Table '{table.Name}' declares a LedgerView but no Ledger: a ledger view exists only beside a ledger table.");
        if (columns.Count == 0) yield break;
        if (!isLedger)
        {
            yield return new Finding(Severity.Error, LedgerColumnWithoutLedgerCode, Category, tableLocation,
                $"Column '{columns[0].Name}' declares GeneratedAlways {columns[0].GeneratedAlways}, a ledger column, but table '{table.Name}' declares no Ledger.");
            yield break;
        }
        foreach (var column in columns.Where(c => string.Equals(ledger, "AppendOnly", StringComparison.OrdinalIgnoreCase) && c.GeneratedAlways.Trim().EndsWith("End", StringComparison.OrdinalIgnoreCase)))
            yield return new Finding(Severity.Error, LedgerEndOnAppendOnlyCode, Category, tableLocation,
                $"Column '{column.Name}' declares GeneratedAlways {column.GeneratedAlways} on an append-only ledger table, which has no End columns: rows are never updated or deleted.");
        foreach (var group in columns.GroupBy(c => c.GeneratedAlways.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            yield return new Finding(Severity.Error, LedgerRoleRepeatedCode, Category, tableLocation,
                $"Columns {string.Join(", ", group.Select(c => $"'{c.Name}'"))} all declare GeneratedAlways {group.Key}: a ledger table has one column of each role.");
        foreach (var column in columns.Where(c => !Regex.IsMatch(c.DataType ?? "", @"^\s*\[?BIGINT\]?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            yield return new Finding(Severity.Error, LedgerColumnTypeCode, Category, tableLocation,
                $"Ledger column '{column.Name}' is {column.DataType}: SQL Server makes a ledger table's generated columns BIGINT.");
    }

    /// <summary>
    /// A SQL Server temporal table's period columns are a pair -- one RowStart, one RowEnd, both DATETIME2 -- on a
    /// table with IsTemporal. The engine refuses every other shape, so the package is stopped here instead.
    /// </summary>
    private static IEnumerable<Finding> CheckPeriodColumns(Table table, string tableLocation)
    {
        if (table is not SqlServerTable sqlTable) yield break;
        var periods = sqlTable.Columns.OfType<SqlServerColumn>().Where(c => PeriodRoles.Contains(c.GeneratedAlways?.Trim() ?? "")).ToList();
        if (periods.Count == 0) yield break;

        var byRole = periods.GroupBy(c => c.GeneratedAlways.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var (role, columns) in byRole.Where(r => r.Value.Count > 1))
            yield return new Finding(Severity.Error, PeriodRoleRepeatedCode, Category, tableLocation,
                $"Columns {string.Join(", ", columns.Select(c => $"'{c.Name}'"))} all declare GeneratedAlways {role}: a table has one RowStart and one RowEnd.");
        foreach (var (have, missing) in new[] { ("RowStart", "RowEnd"), ("RowEnd", "RowStart") })
            if (byRole.TryGetValue(have, out var present) && !byRole.ContainsKey(missing))
                yield return new Finding(Severity.Error, PeriodPairIncompleteCode, Category, tableLocation,
                    $"Column '{present[0].Name}' declares GeneratedAlways {have} but no column declares {missing}: PERIOD FOR SYSTEM_TIME needs both.");
        if (sqlTable.IsTemporal != true)
            yield return new Finding(Severity.Error, PeriodWithoutTemporalCode, Category, tableLocation,
                $"Table '{table.Name}' declares period columns but not IsTemporal: they are created only with system versioning, so set IsTemporal or remove GeneratedAlways.");
        foreach (var column in periods.Where(c => !Regex.IsMatch(c.DataType ?? "", @"^\s*\[?DATETIME2\]?\s*(\(\s*\d\s*\))?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            yield return new Finding(Severity.Error, PeriodTypeCode, Category, tableLocation,
                $"Period column '{column.Name}' is {column.DataType}: a period column must be DATETIME2 or DATETIME2(n).");
    }

    /// <summary>
    /// BackfillExistingRows renders as ALTER TABLE ... WITH VALUES, which SQL Server rejects as a SYNTAX
    /// error when the column has no DEFAULT — so the deploy path only emits it alongside one. That guard
    /// keeps the batch runnable but makes the setting a silent no-op, which is the shape worth catching
    /// here: the author asked for existing rows to be populated and nothing would populate them.
    /// </summary>
    private static IEnumerable<Finding> CheckBackfill(Table table, string tableLocation)
    {
        foreach (var column in table.Columns.OfType<SqlServerColumn>()
                     .Where(c => c.BackfillExistingRows && string.IsNullOrWhiteSpace(c.Default)))
            yield return new Finding(Severity.Warning, BackfillWithoutDefaultCode, Category, tableLocation,
                $"Column '{column.Name}' sets BackfillExistingRows but has no Default, so there is no value to " +
                "apply to existing rows and the setting has no effect.");
    }

    /// <summary>
    /// A MySQL-family column that names a character set and no collation gets that character set's DEFAULT
    /// collation, which is not the table's and differs between engine versions (utf8mb4 defaults to
    /// utf8mb4_0900_ai_ci on MySQL 8, utf8mb4_uca1400_ai_ci on MariaDB 11.4, utf8mb4_general_ci on older ones).
    /// The deploy gives a column in the table's own character set the table's collation; one in another set it
    /// cannot place, so it says so here. A table that declares no collation has nothing to compare against.
    /// </summary>
    private static IEnumerable<Finding> CheckCharsetWithoutCollation(Table table, string tableLocation)
    {
        if (table is not MySqlTable { Collation: { } tableCollation } mySqlTable || string.IsNullOrWhiteSpace(tableCollation))
            yield break;
        var tableCharset = CharsetOfCollation(tableCollation.Trim(), mySqlTable.CharacterSet);
        if (tableCharset == null) yield break;

        foreach (var column in table.Columns.OfType<MySqlColumn>()
                     .Where(c => !string.IsNullOrWhiteSpace(c.CharacterSet) && string.IsNullOrWhiteSpace(c.Collation)
                                 && !string.Equals(CanonicalCharset(c.CharacterSet), tableCharset, StringComparison.OrdinalIgnoreCase)))
            yield return new Finding(Severity.Warning, CharsetWithoutCollationCode, Category, tableLocation,
                $"Column '{column.Name}' declares CharacterSet '{column.CharacterSet.Trim()}' but no Collation, so it " +
                $"gets that character set's default collation, which depends on the engine version. Add a Collation " +
                $"to choose one; the table's own '{tableCollation.Trim()}' belongs to a different character set.");
    }

    // A collation name starts with its character set's (charset names hold no underscore), except MariaDB 11.4's short
    // uca1400_* names, which take the table's character set -- or, where it declares none, the database default, which
    // validation cannot see (null). The deploy resolves both forms the same way before it compares.
    private static string CharsetOfCollation(string collation, string tableCharset)
    {
        if (collation.StartsWith("uca1400_", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(tableCharset) ? null : CanonicalCharset(tableCharset);
        var underscore = collation.IndexOf('_');
        return CanonicalCharset(underscore > 0 ? collation[..underscore] : collation);
    }

    // utf8 is utf8mb3 under its older name.
    private static string CanonicalCharset(string charset) =>
        string.Equals(charset.Trim(), "utf8", StringComparison.OrdinalIgnoreCase) ? "utf8mb3" : charset.Trim();

    /// <summary>
    /// Error, not Warning — the distinction from SS-COL-001 is the point. A BackfillExistingRows with no
    /// Default is INERT: the deploy runs, the setting simply does nothing, and a warning is proportionate.
    /// A THRESHOLD mode with no threshold is UNEVALUABLE: there is no number to compare pending changes
    /// against, so a deploy would have to invent a behaviour — alter in place, or rebuild — and either
    /// choice is a guess about what the author meant.
    /// <para>Only the table's OWN declared policy is examined. The deploy-time cascade (environment,
    /// product, template) is not visible from a package-authoring check, and a table that declares
    /// nothing here is not the level that would be at fault.</para>
    /// </summary>
    private static IEnumerable<Finding> CheckRebuildPolicy(RebuildPolicy policy, string owner, string location)
    {
        if (policy == null) yield break;
        // Any whitespace, as the model trims it before the deploy sees it.
        var isThreshold = string.Equals(policy.Mode?.Trim(), "THRESHOLD", StringComparison.OrdinalIgnoreCase);

        if (isThreshold && policy.Threshold is not >= 1)
            yield return new Finding(Severity.Error, RebuildThresholdCode, Category, location,
                $"{owner} sets RebuildPolicy.Mode 'THRESHOLD' but no Threshold of 1 or more. " +
                "THRESHOLD needs a threshold to compare against, so the policy cannot be evaluated — set a " +
                "Threshold, or choose Mode 'ALWAYS' or 'NEVER'. A policy declared here also replaces any " +
                "inherited one, so leaving it unusable blocks rebuilds an outer level asked for.");

        // Mode defaults to NEVER, so a Threshold written without Mode 'THRESHOLD' is not a threshold -- and the
        // declared policy still replaces an inherited one whole, so {"Threshold":50} alone BLOCKS rebuilds.
        if (!isThreshold && policy.Threshold != null)
            yield return new Finding(Severity.Warning, IgnoredThresholdCode, Category, location,
                $"{owner} sets RebuildPolicy.Threshold {policy.Threshold} but Mode is '{policy.Mode}', so the " +
                "threshold is ignored. An omitted Mode defaults to NEVER, and because a policy declared here " +
                "replaces any inherited one whole, it can block rebuilds an outer level asked for. Set Mode " +
                "'THRESHOLD' to use the threshold, or remove it.");
    }
    /// <summary>
    /// Row-level security and its policies are two halves of one feature, and each half on its own
    /// fails silently in an opposite direction.
    /// <para><b>RLS with no policies denies everything.</b> PostgreSQL returns no rows to any user but
    /// the table owner, so a package that enables the flag and declares nothing else locks the table.</para>
    /// <para><b>Policies with no RLS enforce nothing.</b> The policies are created, so the package reads
    /// as secured, but PostgreSQL applies none of them until row-level security is on.</para>
    /// <para>Warning rather than Error: both are legal, deployable configurations, and policies may
    /// genuinely be managed outside the package. Refusing to deploy either would be worse than saying so.</para>
    /// </summary>
    private static IEnumerable<Finding> CheckRowLevelSecurity(Table table, string tableLocation)
    {
        if (table is not PostgreSqlTable pgTable) yield break;

        var hasPolicies = pgTable.Policies.Count > 0;

        if (pgTable.RowLevelSecurity == true && !hasPolicies)
            yield return new Finding(Severity.Warning, RlsWithoutPoliciesCode, Category, tableLocation,
                $"Table '{table.Name}' sets RowLevelSecurity but declares no Policies. PostgreSQL returns " +
                "no rows to anyone except the table owner until at least one permissive policy exists, so " +
                "this locks the table rather than merely restricting it — declare a Policies entry, or " +
                "turn RowLevelSecurity off.");

        if (pgTable.RowLevelSecurity != true && hasPolicies)
            yield return new Finding(Severity.Warning, PoliciesWithoutRlsCode, Category, tableLocation,
                $"Table '{table.Name}' declares Policies but does not set RowLevelSecurity. The policies " +
                "are created and then enforced against nothing, so the table is readable by anyone with " +
                "table privileges — set RowLevelSecurity to true to enforce them.");
    }


    /// <param name="columnsAreOwnedElsewhere">
    /// The template sets IndexOnlyTableQuenches, so the table's columns live outside the package and the
    /// key parts here legitimately name columns it never declares. Indexing a vendor-owned table is the
    /// whole point of that flag, so reporting its key parts as missing columns fails a package that
    /// deploys perfectly well -- and `--Validate` exits 2, which fails the user's CI gate.
    /// </param>
    private static IEnumerable<Finding> CheckIndex(Table table, Index index, string tableLocation,
        bool columnsAreOwnedElsewhere)
    {
        var location = $"{tableLocation} / Index '{index.Name}'";
        var localColumnNames = ColumnNames(table);
        var keyParts = SplitNames(index.IndexColumns);

        // A primary key's columns cannot be NULL, so NULLS NOT DISTINCT decides nothing there and the engine never
        // records it on one. The deploy leaves it off the key rather than re-creating the key on every run.
        if (!columnsAreOwnedElsewhere && index is PostgreSqlIndex { NullsNotDistinct: true } && index.PrimaryKey)
            yield return new Finding(Severity.Warning, NullsNotDistinctOnKeyCode, Category, location,
                $"Index '{index.Name}' sets NullsNotDistinct on a primary key, whose columns cannot be NULL: the clause has no effect and is not applied.");

        // A MariaDB VECTOR index covers one NOT NULL vector column (1252 otherwise), and a table takes one (1235). One behind a
        // ShouldApplyExpression may be another's alternative, so only unconditional ones are counted.
        if (table is MariaDbTable && index is MySqlIndex { IndexType: var indexType } && string.Equals(indexType?.Trim(), "VECTOR", StringComparison.OrdinalIgnoreCase))
        {
            var vectorColumn = keyParts.Count == 1
                ? table.Columns.Find(c => string.Equals(NormalizeIdentifier(c.Name), NormalizeIdentifier(StripOrderingSuffix(keyParts[0])), StringComparison.OrdinalIgnoreCase))
                : null;
            if (!columnsAreOwnedElsewhere
                && (vectorColumn == null || vectorColumn.Nullable
                    || !(vectorColumn.DataType ?? "").TrimStart().StartsWith("VECTOR", StringComparison.OrdinalIgnoreCase)))
                yield return new Finding(Severity.Error, VectorIndexColumnCode, Category, location,
                    $"Index '{index.Name}' is a VECTOR index, which MariaDB builds over exactly one NOT NULL VECTOR column; IndexColumns names " +
                    (keyParts.Count == 1 ? $"'{keyParts[0]}', which is not one." : $"{keyParts.Count} parts."));
            var vectorIndexes = table.Indexes.Where(i => i is MySqlIndex { IndexType: var t } && string.Equals(t?.Trim(), "VECTOR", StringComparison.OrdinalIgnoreCase)
                                                          && string.IsNullOrWhiteSpace(i.ShouldApplyExpression)).ToList();
            if (vectorIndexes.IndexOf(index) > 0)
                yield return new Finding(Severity.Error, VectorIndexCountCode, Category, location,
                    $"Index '{index.Name}' is the table's second VECTOR index, after '{vectorIndexes[0].Name}': MariaDB allows one per table.");
            if (index is MariaDbIndex { M: > VectorIndexCurrentMaxM } wide)
                yield return new Finding(Severity.Warning, VectorIndexLimitCode, Category, location,
                    $"Index '{index.Name}' is a VECTOR index with M {wide.M}. MariaDB 11.8.10, 12.3.4 and 13.1 take at most " +
                    $"{VectorIndexCurrentMaxM}, and a deploy that has to build the index there stops before it changes a table. Declare {VectorIndexCurrentMaxM} or less.");
        }

        if (columnsAreOwnedElsewhere) yield break;

        // A temporal key (WITHOUT OVERLAPS) is a primary key or unique key; on MariaDB its last part names one of the
        // table's periods rather than a column, so that part is not a missing column.
        var withoutOverlaps = index switch
        {
            PostgreSqlIndex p => p.WithoutOverlaps,
            MariaDbIndex m => m.WithoutOverlaps,
            _ => false
        };
        var periodNames = table is MariaDbTable mariaDb
            ? mariaDb.Periods.Select(p => NormalizeIdentifier(p.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lastPartIsPeriod = withoutOverlaps && table is MariaDbTable && keyParts.Count > 0
                               && periodNames.Contains(NormalizeIdentifier(StripOrderingSuffix(keyParts[^1])));
        if (withoutOverlaps)
        {
            var isKey = index.PrimaryKey || (table is MariaDbTable ? index.Unique || index.UniqueConstraint : index.UniqueConstraint);
            if (!isKey)
                yield return new Finding(Severity.Error, TemporalKeyShapeCode, Category, location,
                    $"Index '{index.Name}' sets WithoutOverlaps but is not a primary key or unique " +
                    (table is MariaDbTable ? "key" : "constraint") + ": WITHOUT OVERLAPS is a clause of those alone, so the key would be created without it.");
            if (table is MariaDbTable && !lastPartIsPeriod)
                yield return new Finding(Severity.Error, TemporalKeyPeriodCode, Category, location,
                    $"Index '{index.Name}' sets WithoutOverlaps but its last IndexColumns part is not one of the table's Periods" +
                    (periodNames.Count == 0 ? " (the table declares none)" : "") + ": MariaDB declares a temporal key over a period, named last.");
        }

        // A SQL Server graph table's pseudo-columns are key parts a package can name without declaring them:
        // $node_id on a node table; $edge_id, $from_id and $to_id on an edge table.
        var graphPseudoColumns = (table as SqlServerTable)?.GraphType?.Trim().ToUpperInvariant() switch
        {
            "NODE" => new[] { "$node_id" },
            "EDGE" => new[] { "$edge_id", "$from_id", "$to_id" },
            _ => Array.Empty<string>()
        };

        var hasPrefixKeyParts = table is MySqlTable;
        foreach (var column in keyParts.Take(lastPartIsPeriod ? keyParts.Count - 1 : keyParts.Count).Select(StripOrderingSuffix)
                     .Select(column => hasPrefixKeyParts ? StripPrefixLength(column) : column)
                     .Select(column => table is PostgreSqlTable ? PostgreSqlKeyColumn(column) : column)
                     .Where(column => column != null && !IsExpressionKeyPart(column))
                     .Where(column => !graphPseudoColumns.Contains(NormalizeIdentifier(column), StringComparer.OrdinalIgnoreCase))
                     .Where(column => !localColumnNames.Contains(NormalizeIdentifier(column))))
            yield return new Finding(Severity.Error, IndexColumnCode, Category, location,
                $"Index column '{column}' referenced in IndexColumns does not exist on table '{table.Name}'.");
    }

    /// <summary>
    /// Resolves a FK's target (schema, name). Schema precedence: RelatedTableSchema (SS/PG
    /// platform property — SchemaDefaultResolver.ResolveRelatedTableSchema always fills this
    /// during Template.Load with a concrete schema, so it's never ambiguous) if set, else a
    /// "schema." prefix parsed off RelatedTable, else the OWNING table's schema — this last
    /// default is what makes an unqualified same-schema reference work, including inside a
    /// schema template where every table's schema is the same "{{SchemaName}}" token. On MySQL,
    /// RelatedTableSchema is always null and MySqlTable.Schema is always null, so resolution
    /// collapses to Name-only identity — consistent with the (schema,name) table lookup.
    /// </summary>
    private static (string Schema, string Name) ResolveRelatedTarget(Table owningTable, ForeignKey fk)
    {
        var relatedTableSchema = (fk as IDeliverableForeignKey)?.RelatedTableSchema;
        var hasExplicitSchemaProperty = !string.IsNullOrEmpty(relatedTableSchema);

        // A dot inside a delimited name (`order.detail`) is part of the name, not a schema separator.
        var platform = owningTable switch
        {
            MySqlTable => Platform.MySQL,
            PostgreSqlTable => Platform.PostgreSQL,
            _ => Platform.SqlServer
        };
        var (prefixSchema, unqualified) = Identifier.SplitQualifiedName(fk.RelatedTable ?? "", platform);
        var exact = ComparesExactly(owningTable);
        var name = IdentityKey(unqualified, exact);

        var schema = hasExplicitSchemaProperty ? relatedTableSchema
            : prefixSchema ?? NormalizedSchema(owningTable);

        return (IdentityKey(schema, exact), name);
    }

    // IDeliverableTable.Schema is resolved uniformly across platforms (SchemaDefaultResolver
    // fills "dbo"/"public"/the "{{SchemaName}}" token; MySqlTable's explicit interface
    // implementation always returns null) — matches the identity accessor DuplicationCheck uses.
    // Both sides of the identity comparison must strip identifier wrapping. SchemaDefaultResolver
    // preserves a declared Schema verbatim -- "[dbo]" stays bracketed -- but an FK that OMITS
    // RelatedTableSchema has it filled with the platform default, "dbo", unbracketed. Comparing the raw
    // strings therefore made every such FK unresolvable, which is the ordinary hand-authored shape: two
    // shipped demos reported SS-FK-002 against a table sitting in the same template. Packages that spell
    // RelatedTableSchema out explicitly matched by luck, because then both sides carry the brackets.
    // PostgreSQL compares exactly: SchemaSmith deploys every PostgreSQL name quoted, so `Customer` and `customer` are
    // two tables there, and a key to the wrong spelling fails the deploy with 42P01.
    private static string IdentityKey(string identifier, bool exact = false) =>
        exact ? NormalizeIdentifier(identifier) : NormalizeIdentifier(identifier).ToLowerInvariant();

    internal static bool ComparesExactly(Table table) => table is PostgreSqlTable;

    internal static StringComparer NameComparer(Table table) =>
        ComparesExactly(table) ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static (string Schema, string Name) TableKey(Table table) =>
        (NormalizedSchema(table), IdentityKey(table.Name, ComparesExactly(table)));

    private static string NormalizedSchema(Table table) =>
        IdentityKey((table as IDeliverableTable)?.Schema ?? "", ComparesExactly(table));

    private static HashSet<string> ColumnNames(Table table) =>
        new(table.Columns.Select(c => NormalizeIdentifier(c.Name ?? "")), NameComparer(table));

    // Mirrors SchemaSmith_StripBacktickWrapping.sql (source of truth for the backtick case — keep in
    // sync), generalized to the other two engines' wrapping so a hand-authored/hand-edited package
    // can mix quoting styles without producing a false SS-FK-*/SS-IDX-001: backtick (MySQL/MariaDB),
    // [bracket] (SQL Server), "double-quote" (PostgreSQL). Strips only a matched pair around the
    // WHOLE identifier — a lone/unbalanced quote character is left untouched, and interior content is
    // never touched (in particular, no expression key part reaches here — those are filtered out
    // before comparison). Names compare case-insensitively except on PostgreSQL (see IdentityKey).
    private static string NormalizeAction(string action) =>
        System.Text.RegularExpressions.Regex.Replace((action ?? "").Trim(), @"\s+", " ").ToUpperInvariant();

    internal static string NormalizeIdentifier(string identifier)
    {
        var trimmed = (identifier ?? "").Trim();
        if (trimmed.Length < 2)
            return trimmed;

        if (trimmed[0] == '`' && trimmed[^1] == '`')
            return trimmed[1..^1].Replace("``", "`");
        if (trimmed[0] == '[' && trimmed[^1] == ']')
            return trimmed[1..^1].Replace("]]", "]");
        if (trimmed[0] == '"' && trimmed[^1] == '"')
            return trimmed[1..^1].Replace("\"\"", "\"");

        return trimmed;
    }

    // Mirrors SchemaSmith_NormalizeIndexColumns.sql's top-level-comma split (source of truth — keep
    // in sync, along with StripOrderingSuffix below): splits on a comma only at paren depth 0 and
    // outside a backtick-quoted span, so a functional/expression key part's own internal comma (e.g.
    // `(concat(\`a\`,\`b\`))`) isn't mistaken for a key-part boundary. Also used for FK Columns/
    // RelatedColumns — a no-op there, since FK column lists never contain parens or backticks.
    internal static List<string> SplitNames(string csv)
    {
        var text = csv ?? "";
        var len = text.Length;
        var result = new List<string>();
        var pos = 0;

        while (pos < len)
        {
            var depth = 0;
            var inBacktick = false;
            // A comma inside a string literal or a double-quoted identifier is part of it ('a,b' in a partition bound).
            // A doubled quote toggles twice, so it stays inside.
            var inSingle = false;
            var inDouble = false;
            var comma = -1;

            for (var scan = pos; scan < len; scan++)
            {
                var c = text[scan];
                if (inSingle)
                    inSingle = c != '\'';
                else if (inDouble)
                    inDouble = c != '"';
                else if (!inBacktick && c == '\'')
                    inSingle = true;
                else if (!inBacktick && c == '"')
                    inDouble = true;
                else if (c == '`')
                    inBacktick = !inBacktick;
                else if (!inBacktick && c == '(')
                    depth++;
                else if (!inBacktick && c == ')')
                    depth--;
                else if (!inBacktick && c == ',' && depth == 0)
                {
                    comma = scan;
                    break;
                }
            }
            if (comma < 0)
                comma = len;

            var part = text[pos..comma].Trim();
            if (part.Length > 0)
                result.Add(part);

            pos = comma + 1;
        }

        return result;
    }

    /// <summary>
    /// A name longer than the engine takes. PostgreSQL truncates one over 63 bytes with only a NOTICE, so the object has
    /// another name than the package gives it, and two names alike for 63 bytes are one. The limit is in bytes (NAMEDATALEN - 1), so a multi-byte name reaches it sooner than its length suggests.
    /// MySQL and MariaDB refuse a name over 64 characters (1059 / 1103) and SQL Server one over 128 (Msg 103), so there
    /// the deploy stops part-way through instead.
    /// </summary>
    private static IEnumerable<Finding> IdentifierLengthFindings(IEnumerable<(string Kind, string Name)> parts, string location, Platform platform)
    {
        foreach (var (kind, name) in parts)
        {
            if (string.IsNullOrEmpty(name)) continue;
            var bare = Unwrapped(name, platform);
            if (platform == Platform.PostgreSQL)
            {
                var bytes = System.Text.Encoding.UTF8.GetByteCount(bare);
                if (bytes <= PostgreSqlMaxIdentifierBytes) continue;
                yield return new Finding(Severity.Error, IdentifierTooLongCode, Category, location,
                    $"{kind} '{name}' is {bytes} bytes long. PostgreSQL truncates identifiers to {PostgreSqlMaxIdentifierBytes} " +
                    $"bytes, so it would be stored as '{PostgreSqlStoredNames.Of(bare)}', and another name that starts the same " +
                    $"way would be the same object. Shorten it to {PostgreSqlMaxIdentifierBytes} bytes or fewer.");
                continue;
            }
            // SQL Server's sysname counts UTF-16 code units; MySQL counts characters.
            var limit = platform == Platform.SqlServer ? SqlServerMaxIdentifierLength : MySqlMaxIdentifierLength;
            var length = platform == Platform.SqlServer ? bare.Length : bare.EnumerateRunes().Count();
            if (length <= limit) continue;
            yield return new Finding(Severity.Error, IdentifierTooLongCode, Category, location,
                $"{kind} '{name}' is {length} characters long. {platform} refuses an identifier over {limit} characters, " +
                $"so the deploy would stop at it. Shorten it to {limit} characters or fewer.");
        }
    }

    private static string Unwrapped(string name, Platform platform)
    {
        if (name.Length < 2) return name;
        return platform switch
        {
            Platform.PostgreSQL when name[0] == '"' && name[^1] == '"' => name[1..^1].Replace("\"\"", "\""),
            Platform.SqlServer when name[0] == '[' && name[^1] == ']' => name[1..^1].Replace("]]", "]"),
            Platform.MySQL or Platform.MariaDb when name[0] == '`' && name[^1] == '`' => name[1..^1].Replace("``", "`"),
            _ => name
        };
    }

    /// <summary>
    /// Every name on a table that reaches DDL as an identifier, for SS-IDENT-002. Column <em>lists</em> are out (their
    /// items are checked as the columns they name), and <c>SchemaRef</c> is read by no script.
    /// </summary>
    private static IEnumerable<(string Kind, string Name)> NamedParts(Table table)
    {
        yield return ("Table", table.Name);
        // Schema is resolved through IDeliverableTable, uniformly across platforms -- the same route
        // the duplicate check uses at :285, rather than a property Table itself does not carry.
        var schema = (table as IDeliverableTable)?.Schema;
        if (!string.IsNullOrEmpty(schema)) yield return ("Schema", schema);
        if (!string.IsNullOrEmpty(table.OldName)) yield return ("Table OldName", table.OldName);
        foreach (var c in table.Columns)
        {
            yield return ("Column", c.Name);
            if (!string.IsNullOrEmpty(c.OldName)) yield return ("Column OldName", c.OldName);
        }
        foreach (var i in table.Indexes) yield return ("Index", i.Name);
        foreach (var f in table.ForeignKeys)
        {
            yield return ("Foreign key", f.Name);
            // The REFERENCED table's schema and name are wrapped at ForeignKeyQuench:18 exactly as the
            // local ones are, and are NOT covered by checking the related table's own declaration: a
            // package may reference a table it does not declare, and SS-FK-002 resolves the reference
            // without ever looking at whether the stored text can be emitted.
            var relatedSchema = f switch
            {
                PostgreSqlForeignKey pg => pg.RelatedTableSchema,
                SqlServerForeignKey ss => ss.RelatedTableSchema,
                _ => null
            };
            if (!string.IsNullOrEmpty(relatedSchema)) yield return ("Foreign key RelatedTableSchema", relatedSchema);
            if (!string.IsNullOrEmpty(f.RelatedTable)) yield return ("Foreign key RelatedTable", f.RelatedTable);
        }
        foreach (var cc in table.CheckConstraints) yield return ("Check constraint", cc.Name);

        var engineParts = table switch
        {
            PostgreSqlTable pg => PostgreSqlNamedParts(pg),
            SqlServerTable ss => SqlServerNamedParts(ss),
            MySqlTable my => (my.Partitioning?.Partitions ?? []).Select(p => ("Partition", p.Name)),
            _ => []
        };
        foreach (var part in engineParts) yield return part;
    }

    private static IEnumerable<(string Kind, string Name)> PostgreSqlNamedParts(PostgreSqlTable table)
    {
        foreach (var ec in table.ExcludeConstraints) yield return ("Exclude constraint", ec.Name);
        foreach (var st in table.Statistics) yield return ("Statistics", st.Name);
        // A pointer, not a declaration -- so it is its own kind. When it names a declared index the index
        // reports separately, which is honest: both the CREATE and the REPLICA IDENTITY clause break.
        if (!string.IsNullOrEmpty(table.ReplicaIdentityIndex))
            yield return ("ReplicaIdentityIndex", table.ReplicaIdentityIndex);
        foreach (var name in PartitionNames(table.Partitioning)) yield return ("Partition", name);
    }

    private static IEnumerable<string> PartitionNames(PostgreSqlPartitioning partitioning) =>
        (partitioning?.Partitions ?? []).SelectMany(p => PartitionNames(p.Partitioning).Prepend(p.Name));

    private static IEnumerable<(string Kind, string Name)> SqlServerNamedParts(SqlServerTable table) =>
        table.XmlIndexes.Select(i => ("XML index", i.Name))
            .Concat(table.SpatialIndexes.Select(i => ("Spatial index", i.Name)))
            .Concat(table.JsonIndexes.Select(i => ("JSON index", i.Name)))
            .Concat(table.Statistics.Select(s => ("Statistics", s.Name)))
            .Concat(table.EdgeConstraints.Select(e => ("Edge constraint", e.Name)));

    /// <summary>Every name on a modeled non-table object that reaches DDL as an identifier.</summary>
    private static IEnumerable<(string Kind, string Name)> ModeledObjectNamedParts(Template template)
    {
        foreach (var view in template.MaterializedViews)
        {
            yield return ("Materialized view", view.Name);
            if (!string.IsNullOrEmpty(view.Schema)) yield return ("Materialized view schema", view.Schema);
            // MissingMaterializedViewIndexesQuench:110 wraps an index name on a view exactly as the table
            // path does, so a view's indexes are part of this population rather than the table one.
            foreach (var index in view.Indexes) yield return ("Materialized view index", index.Name);
        }

        foreach (var enumType in template.EnumTypes)
        {
            yield return ("Enum type", enumType.Name);
            if (!string.IsNullOrEmpty(enumType.Schema)) yield return ("Enum type schema", enumType.Schema);
        }

        foreach (var sequence in template.Sequences)
        {
            yield return ("Sequence", sequence.Name);
            if (!string.IsNullOrEmpty(sequence.Schema)) yield return ("Sequence schema", sequence.Schema);
        }

        foreach (var domain in template.DomainTypes)
        {
            yield return ("Domain type", domain.Name);
            if (!string.IsNullOrEmpty(domain.Schema)) yield return ("Domain type schema", domain.Schema);
            foreach (var check in domain.CheckConstraints)
                yield return ("Domain type check constraint", check.Name);
        }

        foreach (var sequence in template.SqlServerSequences)
        {
            yield return ("Sequence", sequence.Name);
            if (!string.IsNullOrEmpty(sequence.Schema)) yield return ("Sequence schema", sequence.Schema);
        }

        foreach (var view in template.IndexedViews)
        {
            yield return ("Indexed view", view.Name);
            if (!string.IsNullOrEmpty(view.Schema)) yield return ("Indexed view schema", view.Schema);
            foreach (var index in view.Indexes) yield return ("Indexed view index", index.Name);
        }

        foreach (var sequence in template.MariaDbSequences) yield return ("Sequence", sequence.Name);
        foreach (var evt in template.Events) yield return ("Event", evt.Name);
    }

    /// <summary>
    /// PostgreSQL REPLICA IDENTITY coherence — issue #407.
    /// <para>The deploy raises on a declaration it cannot honour, but a mid-deploy failure is a worse
    /// place to learn about a typo than <c>--Validate</c>. These catch the same mistakes statically, and
    /// two of them (unknown index, non-unique index) the deploy could only report as PostgreSQL's own
    /// error against generated DDL.</para>
    /// </summary>
    private static IEnumerable<Finding> CheckReplicaIdentity(Table table, string tableLocation)
    {
        if (table is not PostgreSqlTable pgTable) yield break;

        var mode = pgTable.ReplicaIdentity?.Trim();
        var indexName = pgTable.ReplicaIdentityIndex?.Trim();
        var wantsIndex = string.Equals(mode, "INDEX", StringComparison.OrdinalIgnoreCase);

        if (!wantsIndex)
        {
            if (!string.IsNullOrEmpty(indexName))
                yield return new Finding(Severity.Warning, ReplicaIdentityIndexIgnoredCode, Category, tableLocation,
                    $"Table '{table.Name}' names ReplicaIdentityIndex '{indexName}' but its ReplicaIdentity is " +
                    $"'{(string.IsNullOrEmpty(mode) ? "unset" : mode)}', so the index is ignored — set ReplicaIdentity " +
                    "to INDEX, or drop ReplicaIdentityIndex.");
            yield break;
        }

        if (string.IsNullOrEmpty(indexName))
        {
            yield return new Finding(Severity.Error, ReplicaIdentityIndexMissingCode, Category, tableLocation,
                $"Table '{table.Name}' sets ReplicaIdentity to INDEX but declares no ReplicaIdentityIndex. " +
                "PostgreSQL needs the name of the unique index that carries the identity.");
            yield break;
        }

        var named = table.Indexes.FirstOrDefault(i =>
            string.Equals(NormalizeIdentifier(i.Name), NormalizeIdentifier(indexName), StringComparison.Ordinal));

        if (named == null)
        {
            // Only flag when the table declares indexes at all: an index-less table may legitimately
            // carry one created by a script rather than by the package.
            if (table.Indexes.Count > 0)
                yield return new Finding(Severity.Error, ReplicaIdentityIndexUnknownCode, Category, tableLocation,
                    $"Table '{table.Name}' names ReplicaIdentityIndex '{indexName}', which is not one of its " +
                    "declared Indexes. A replica identity pointing at an index that is never created fails the deploy.");
            yield break;
        }

        if (!named.Unique && !named.PrimaryKey && !named.UniqueConstraint)
            yield return new Finding(Severity.Error, ReplicaIdentityIndexNotUniqueCode, Category, tableLocation,
                $"Table '{table.Name}' names ReplicaIdentityIndex '{indexName}', which is not unique. " +
                "PostgreSQL requires a unique, non-partial index over NOT NULL columns.");
    }

    /// <summary>
    /// #417: <c>CdcFilegroup</c> only places a CDC change table, so on a table without <c>EnableCDC</c> it does
    /// nothing, and the deploy has no reason to mention it. Table-level only: a template default legitimately
    /// covers a mix of CDC and non-CDC tables.
    /// </summary>
    private static IEnumerable<Finding> CheckCdcFilegroup(Table table, string tableLocation)
    {
        if (table is not SqlServerTable ssTable || ssTable.EnableCDC == true || string.IsNullOrWhiteSpace(ssTable.CdcFilegroup)) yield break;

        yield return new Finding(Severity.Warning, CdcFilegroupInertCode, Category, tableLocation,
            $"Table '{table.Name}' sets CdcFilegroup '{ssTable.CdcFilegroup}' but not EnableCDC, so there is no change " +
            "table to place and the setting does nothing — set EnableCDC, or drop CdcFilegroup.");
    }

    /// <summary>
    /// #426: <c>CdcSupportsNetChanges</c> shapes a capture instance, so without <c>EnableCDC</c> there is none to shape.
    /// Either value is inert. Table-level only, for the same reason as <c>CdcFilegroup</c>.
    /// </summary>
    private static IEnumerable<Finding> CheckCdcSupportsNetChanges(Table table, string tableLocation)
    {
        if (table is not SqlServerTable ssTable || ssTable.EnableCDC == true || ssTable.CdcSupportsNetChanges is not { } netChanges) yield break;

        yield return new Finding(Severity.Warning, CdcFilegroupInertCode, Category, tableLocation,
            $"Table '{table.Name}' sets CdcSupportsNetChanges {(netChanges ? "true" : "false")} but not EnableCDC, so there " +
            "is no capture instance to shape and the setting does nothing — set EnableCDC, or drop CdcSupportsNetChanges.");
    }

    /// <summary>
    /// <c>CdcIndexName</c> picks the index a capture instance identifies rows by, so without <c>EnableCDC</c> it does
    /// nothing. With it, SQL Server accepts only a unique index over NOT NULL columns, and the deploy refuses anything
    /// else; checked against the declared indexes, as the deploy does, since the index may be created by it.
    /// </summary>
    private static IEnumerable<Finding> CheckCdcIndexName(Table table, string tableLocation)
    {
        if (table is not SqlServerTable ssTable || string.IsNullOrWhiteSpace(ssTable.CdcIndexName)) yield break;

        if (ssTable.EnableCDC != true)
        {
            yield return new Finding(Severity.Warning, CdcFilegroupInertCode, Category, tableLocation,
                $"Table '{table.Name}' sets CdcIndexName '{ssTable.CdcIndexName}' but not EnableCDC, so there is no " +
                "capture instance to identify rows for and the setting does nothing — set EnableCDC, or drop CdcIndexName.");
            yield break;
        }

        var problem = CdcIndexProblem(table, NormalizeIdentifier(ssTable.CdcIndexName));
        if (problem != null)
            yield return new Finding(Severity.Error, CdcIndexNameInvalidCode, Category, tableLocation,
                $"Table '{table.Name}' names CdcIndexName '{ssTable.CdcIndexName}', {problem}. CDC identifies rows by a " +
                "unique index over NOT NULL columns, and the deploy refuses anything else — name one of the table's " +
                "declared unique indexes, or drop CdcIndexName to use the primary key.");
    }

    /// <summary>
    /// SQL Server builds a full-text index only over its KEY INDEX: an unfiltered unique index on a single NOT NULL column. Anything
    /// else fails the deploy when it creates the full-text index; checked against the declared indexes, as CdcIndexName is.
    /// </summary>
    private static IEnumerable<Finding> CheckFullTextKeyIndex(Table table, string tableLocation)
    {
        if (table is not SqlServerTable ssTable) yield break;

        foreach (var fullText in ssTable.FullTextIndex.Where(f => !string.IsNullOrWhiteSpace(f.KeyIndex)))
        {
            var keyIndex = NormalizeIdentifier(fullText.KeyIndex);
            var problem = FullTextKeyIndexProblem(table, keyIndex);
            if (problem != null)
                yield return new Finding(Severity.Error, FullTextKeyIndexInvalidCode, Category, tableLocation,
                    $"Table '{table.Name}' names full-text KeyIndex '{fullText.KeyIndex}', {problem}. SQL Server builds a " +
                    "full-text index only over an unfiltered unique index on a single NOT NULL column (error 7653), so the deploy fails creating it " +
                    "— name one of the table's declared indexes that is.");
        }
    }

    private static string FullTextKeyIndexProblem(Table table, string indexName)
    {
        var index = table.Indexes.FirstOrDefault(i =>
            string.Equals(NormalizeIdentifier(i.Name), indexName, StringComparison.OrdinalIgnoreCase));
        if (index == null) return "which is not one of its declared indexes";
        if (!index.Unique && !index.PrimaryKey && !index.UniqueConstraint) return "which is not unique";

        var keyColumns = SplitNames(index.IndexColumns).Select(c => NormalizeIdentifier(StripOrderingSuffix(c))).ToList();
        if (keyColumns.Count > 1) return "which has more than one key column";
        if (index is SqlServerIndex { FilterExpression: { } filter } && !string.IsNullOrWhiteSpace(filter)) return "which has a filter";
        return table.Columns.Any(c => c.Nullable && keyColumns.Contains(NormalizeIdentifier(c.Name), StringComparer.OrdinalIgnoreCase))
            ? "which has a nullable key column"
            : null;
    }

    private static string CdcIndexProblem(Table table, string indexName)
    {
        var index = table.Indexes.FirstOrDefault(i =>
            string.Equals(NormalizeIdentifier(i.Name), indexName, StringComparison.OrdinalIgnoreCase));
        if (index == null) return "which is not one of its declared indexes";
        if (!index.Unique && !index.PrimaryKey && !index.UniqueConstraint) return "which is not unique";
        if (index.PrimaryKey) return null;

        var nullableColumns = new HashSet<string>(
            table.Columns.Where(c => c.Nullable).Select(c => NormalizeIdentifier(c.Name)), StringComparer.OrdinalIgnoreCase);
        return SplitNames(index.IndexColumns).Select(StripOrderingSuffix)
            .Any(column => nullableColumns.Contains(NormalizeIdentifier(column)))
            ? "which has a nullable key column"
            : null;
    }

    /// <summary>
    /// MariaDB per-column <c>WITHOUT SYSTEM VERSIONING</c> coherence — issue #408.
    /// <para>Verified on 11.4: MariaDB <b>accepts the clause on a table that is not system-versioned and
    /// silently discards it</b> — no error, and <c>EXTRA</c> comes back empty. So the declaration is inert,
    /// and nothing at deploy time can tell the author, because nothing failed.</para>
    /// <para>Warning rather than Error: it is legal and deployable, and a table may gain versioning later.</para>
    /// </summary>
    private static IEnumerable<Finding> CheckSystemVersioningExclusions(Table table, string tableLocation)
    {
        if (table is not MariaDbTable mariaTable || mariaTable.IsSystemVersioned) yield break;

        foreach (var column in table.Columns.OfType<MariaDbColumn>().Where(c => c.WithoutSystemVersioning))
            yield return new Finding(Severity.Warning, VersioningExclusionInertCode, Category, tableLocation,
                $"Column '{column.Name}' on table '{table.Name}' sets WithoutSystemVersioning, but the table " +
                "does not set IsSystemVersioned. MariaDB accepts the clause here and silently discards it, so " +
                "the exclusion does nothing — set IsSystemVersioned, or drop WithoutSystemVersioning.");
    }

    /// <summary>
    /// SQL Server partition placement declared as half a pair, or contradicting a filegroup
    /// (#partitioning, K1).
    /// <para>Both are refused by the quench too, but that refusal only arrives on a live target — and the
    /// half-pair case would otherwise reach the engine as <c>ON &lt;scheme&gt;</c> with no column, whose
    /// syntax error names neither the table nor the property. Catching them at authoring time is what
    /// <c>--Validate</c> is for.</para>
    /// </summary>
    private static IEnumerable<Finding> CheckPartitionPlacement(Table table, string tableLocation)
    {
        if (table is not SqlServerTable sqlTable) yield break;

        foreach (var f in PartitionFindings(table.Name, "Table", tableLocation,
                     sqlTable.PartitionScheme, sqlTable.PartitionColumn, sqlTable.FileGroup))
            yield return f;

        // An index carries its own placement, independently of its table's, so it is checked in its own
        // right rather than inherited.
        foreach (var index in table.Indexes.OfType<SqlServerIndex>())
            foreach (var f in PartitionFindings($"{table.Name}.{index.Name}", "Index", tableLocation,
                         index.PartitionScheme, index.PartitionColumn, index.FileGroup))
                yield return f;
    }

    private static IEnumerable<Finding> PartitionFindings(
        string name,
        string kind,
        string location,
        string scheme,
        string column,
        string fileGroup)
    {
        var hasScheme = !string.IsNullOrWhiteSpace(scheme);
        var hasColumn = !string.IsNullOrWhiteSpace(column);

        if (hasScheme != hasColumn)
            yield return new Finding(Severity.Error, PartitionHalfDeclaredCode, Category, location,
                $"{kind} '{name}' declares {(hasScheme ? "PartitionScheme without PartitionColumn" : "PartitionColumn without PartitionScheme")}. " +
                "SQL Server needs both — the ON clause names the scheme and the column its partition " +
                "function is applied to. Declare both, or neither.");

        if (hasScheme && !string.IsNullOrWhiteSpace(fileGroup))
            yield return new Finding(Severity.Error, PartitionAndFileGroupCode, Category, location,
                $"{kind} '{name}' declares both FileGroup '{fileGroup}' and PartitionScheme '{scheme}'. " +
                "It lives on one data space — declare one or the other, not both.");
    }

    /// <summary>
    /// MySQL/MariaDB compression table options that cannot be combined.
    /// <para><b>Both engines REFUSE the combination, and neither error names what is wrong.</b> Verified
    /// live: MySQL 8.0 rejects <c>COMPRESSION</c> alongside <c>ROW_FORMAT=COMPRESSED</c> with 1031
    /// ("Table storage engine ... doesn't have this option"); MariaDB 11.4 rejects <c>PAGE_COMPRESSED</c>
    /// with the same row format as errno 140 ("Wrong create options"). Both name the table and neither
    /// names the option, so without this the author gets an error that could mean almost anything.</para>
    /// <para>Error rather than Warning: the deploy cannot succeed, so there is nothing to weigh.</para>
    /// </summary>
    private static IEnumerable<Finding> CheckCompressionOptions(Table table, string tableLocation)
    {
        if (table is not MySqlTable mySqlTable) yield break;

        var rowFormatCompressed = string.Equals(mySqlTable.RowFormat?.Trim(), "COMPRESSED",
            StringComparison.OrdinalIgnoreCase);
        var mariaTable = table as MariaDbTable;

        if (rowFormatCompressed && !string.IsNullOrWhiteSpace(mySqlTable.Compression))
            yield return new Finding(Severity.Error, CompressionConflictCode, Category, tableLocation,
                $"Table '{table.Name}' sets Compression to '{mySqlTable.Compression}' and RowFormat to " +
                "COMPRESSED. MySQL refuses that combination (error 1031) — transparent page compression " +
                "needs an uncompressed row format. Drop one of the two.");

        if (rowFormatCompressed && mariaTable is { PageCompressed: true })
            yield return new Finding(Severity.Error, CompressionConflictCode, Category, tableLocation,
                $"Table '{table.Name}' sets PageCompressed and RowFormat to COMPRESSED. MariaDB refuses " +
                "that combination (errno 140, \"Wrong create options\"). Drop one of the two.");

        if (mariaTable is { PageCompressed: false, PageCompressionLevel: not null })
            yield return new Finding(Severity.Warning, CompressionLevelInertCode, Category, tableLocation,
                $"Table '{table.Name}' sets PageCompressionLevel but not PageCompressed, so the level is " +
                "ignored — set PageCompressed, or drop the level.");
    }

    /// <summary>
    /// A memory-optimized (Hekaton) table cannot also declare disk placement (J1). A memory-optimized table
    /// lives in the MEMORY_OPTIMIZED_DATA filegroup, not a regular/FILESTREAM filegroup, and cannot be
    /// partitioned — so FileGroup / TextImageFileGroup / FileStreamFileGroup / PartitionScheme alongside
    /// MemoryOptimized is a contradiction the engine rejects with its own error. Caught here by name so the
    /// author sees which two settings conflict rather than a raw CREATE failure.
    /// </summary>
    // No engine takes a second primary key; the deploy failed after creating the table. A key behind a
    // ShouldApplyExpression may be the other's alternative, so only unconditional keys are counted.
    private static IEnumerable<Finding> CheckPrimaryKeyCount(Table table, string tableLocation)
    {
        var keys = table.Indexes.Where(i => i.PrimaryKey && string.IsNullOrWhiteSpace(i.ShouldApplyExpression))
            .Select(i => i.Name).Distinct(table is PostgreSqlTable ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase).ToList();
        if (keys.Count > 1)
            yield return new Finding(Severity.Error, PrimaryKeyCountCode, Category, tableLocation,
                $"Table '{table.Name}' declares {keys.Count} primary keys ({string.Join(", ", keys.Select(k => $"'{k}'"))}); a table takes one. " +
                "Keep one as PrimaryKey and make the others Unique.");
    }

    private static IEnumerable<Finding> CheckMemoryOptimizedPlacement(Table table, string tableLocation)
    {
        if (table is not SqlServerTable sqlTable || !sqlTable.MemoryOptimized) yield break;

        foreach (var (prop, value) in new[]
                 {
                     ("FileGroup", sqlTable.FileGroup),
                     ("TextImageFileGroup", sqlTable.TextImageFileGroup),
                     ("FileStreamFileGroup", sqlTable.FileStreamFileGroup),
                     ("PartitionScheme", sqlTable.PartitionScheme),
                 })
            if (!string.IsNullOrWhiteSpace(value))
                yield return new Finding(Severity.Error, MemoryOptimizedPlacementCode, Category, tableLocation,
                    $"Table '{table.Name}' is MemoryOptimized but also declares {prop} '{value}'. A " +
                    "memory-optimized table lives in the MEMORY_OPTIMIZED_DATA filegroup and cannot be placed " +
                    "on a regular/FILESTREAM filegroup or partitioned — drop the placement, or drop MemoryOptimized.");
    }

    /// <summary>
    /// PostgreSQL declarative partitioning: what the engine refuses, or what would deploy other than as written, caught
    /// before the deploy. Every level of a nested tree is checked as the top one is.
    /// </summary>
    private static IEnumerable<Finding> CheckPgPartitioning(Table table, string location, Template template)
    {
        if (table is not PostgreSqlTable pg || pg.Partitioning == null) yield break;
        // A column with variants (ShouldApplyExpression) is declared more than once; one of them stands for it here.
        var columns = pg.Columns.OfType<PostgreSqlColumn>().GroupBy(c => NormalizeIdentifier(c.Name ?? ""), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        if (string.Equals(pg.PersistenceType?.Trim(), "unlogged", StringComparison.OrdinalIgnoreCase))
            yield return new Finding(Severity.Error, PgPartitionedTableUnsupportedCode, Category, location,
                $"Table '{table.Name}' is partitioned and declares PersistenceType Unlogged: PostgreSQL 18 refuses an unlogged partitioned table, and 12 to 17 ignore it. Declare it on no partitioned table.");
        if (pg.ExcludeConstraints.Count > 0)
            yield return new Finding(Severity.Warning, PgPartitionedTableUnsupportedCode, Category, location,
                $"Table '{table.Name}' is partitioned and declares an exclusion constraint, which PostgreSQL accepts on a partitioned table from 17; below that the deploy fails creating it.");
        foreach (var index in pg.Indexes.OfType<PostgreSqlIndex>().Where(i => i.Clustered))
            yield return new Finding(Severity.Error, PgPartitionedTableUnsupportedCode, Category, location,
                $"Index '{index.Name}' on table '{table.Name}' is Clustered, but the table is partitioned: PostgreSQL cannot mark an index clustered on a partitioned table, and the deploy fails after creating the table. Remove Clustered.");
        if (pg.UpdateFillFactor || pg.FillFactor is not (0 or 100))
            yield return new Finding(Severity.Warning, PartitioningValueInertCode, Category, location,
                $"Table '{table.Name}' is partitioned, and a partitioned table holds no rows: its FillFactor is not applied. Declare it on no partitioned table.");

        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var finding in CheckPgPartitioningLevel(table.Name, pg.Partitioning, location, columns, names, isTable: true, pg))
            yield return finding;

        var declaredTables = template.Tables.Select(t => (Schema: NormalizeIdentifier((t as IDeliverableTable)?.Schema ?? ""), Name: NormalizeIdentifier(t.Name ?? ""))).ToHashSet();
        var schema = NormalizeIdentifier(pg.Schema ?? "");
        foreach (var (name, count) in names)
        {
            if (count > 1)
                yield return new Finding(Severity.Error, PgPartitionNameCode, Category, location,
                    $"Table '{table.Name}' names partition '{name}' {count} times; each partition is a table of its own and needs its own name.");
            if (declaredTables.Contains((schema, name)))
                yield return new Finding(Severity.Error, PgPartitionNameCode, Category, location,
                    $"Partition '{name}' of table '{table.Name}' is also declared as a table. A partition is declared in its parent's Partitioning only.");
        }
    }

    private static IEnumerable<Finding> CheckPgPartitioningLevel(string parent, PostgreSqlPartitioning p, string location,
        Dictionary<string, PostgreSqlColumn> columns, Dictionary<string, int> names, bool isTable, PostgreSqlTable table)
    {
        var method = (p.Method ?? "").Trim().ToUpperInvariant();
        var keyParts = SplitNames(p.Expression ?? "").Select(k => k.Trim()).Where(k => k.Length > 0).ToList();
        if (keyParts.Count == 0)
            yield return new Finding(Severity.Error, PartitionExpressionMissingCode, Category, location,
                $"'{parent}' partitions by {method} with no Expression: PARTITION BY needs the key.");

        // The key's plain columns: declared, and not generated (the engine refuses a generated column in a partition key).
        // The deploy writes the expression as it stands, so a name without quotes is the lower-case one.
        var keyColumns = keyParts.Select(PostgreSqlKeyColumn).Select(c => c == null || c.StartsWith('"') ? c : c.ToLowerInvariant()).ToList();
        foreach (var column in keyColumns.Where(c => c != null).Select(NormalizeIdentifier))
            if (!columns.TryGetValue(column, out var declared))
                yield return new Finding(Severity.Error, PgPartitionKeyColumnCode, Category, location,
                    $"'{parent}' partitions by {method} ({p.Expression}), but the table declares no column '{column}'." +
                    (columns.Keys.FirstOrDefault(c => string.Equals(c, column, StringComparison.OrdinalIgnoreCase)) is { } meant
                        ? $" PostgreSQL reads a name without quotes in lower case: for the column '{meant}', write \"{meant.Replace("\"", "\"\"")}\"." : ""));
            else if (!string.IsNullOrWhiteSpace(declared.GenerationExpression))
                yield return new Finding(Severity.Error, PgPartitionKeyColumnCode, Category, location,
                    $"'{parent}' partitions by {method} ({p.Expression}), but '{column}' is a generated column, which PostgreSQL refuses in a partition key.");

        // A primary key or unique constraint on the partitioned table must hold every key column, and none can stand
        // on a key with an expression in it.
        if (isTable)
            foreach (var key in table.Indexes.Where(i => i.PrimaryKey || i.UniqueConstraint || i.Unique))
            {
                var held = KeyColumns(table, key).Select(c => NormalizeIdentifier(c.Name ?? "")).ToHashSet(StringComparer.Ordinal);
                if (keyColumns.Any(c => c == null))
                    yield return new Finding(Severity.Error, MyPartitionKeyMissesColumnCode, Category, location,
                        $"'{key.Name}' is a primary or unique key on '{parent}', whose partition key ({p.Expression}) has an expression in it: PostgreSQL refuses a primary or unique key there.");
                else if (keyColumns.Select(NormalizeIdentifier).FirstOrDefault(c => !held.Contains(c)) is { } missing)
                    yield return new Finding(Severity.Error, MyPartitionKeyMissesColumnCode, Category, location,
                        $"'{key.Name}' is a primary or unique key on '{parent}' that does not hold the partition key column '{missing}': PostgreSQL refuses it on a partitioned table.");
            }

        if (p.Partitions.Count == 0 && method is "RANGE" or "LIST")
            yield return new Finding(Severity.Warning, PgPartitionNoPartitionsCode, Category, location,
                $"'{parent}' partitions by {method} and declares no partitions, so every insert fails until one exists (expected only when a partition manager creates them).");

        var defaults = p.Partitions.Count(x => string.Equals((x.Bound ?? "").Trim(), "DEFAULT", StringComparison.OrdinalIgnoreCase));
        if (defaults > 1)
            yield return new Finding(Severity.Error, PgPartitionDefaultTwiceCode, Category, location,
                $"'{parent}' declares {defaults} DEFAULT partitions; a partitioned table takes one.");

        var hash = new List<(string Name, int Modulus, int Remainder)>();
        foreach (var part in p.Partitions)
        {
            var name = NormalizeIdentifier(part.Name ?? "");
            names[name] = names.GetValueOrDefault(name) + 1;
            var bound = Regex.Replace((part.Bound ?? "").Trim(), @"\s+", " ");
            var isDefault = string.Equals(bound, "DEFAULT", StringComparison.OrdinalIgnoreCase);
            var shapeOk = isDefault
                ? method != "HASH"
                : method switch
                {
                    "RANGE" => Regex.IsMatch(bound, @"^FOR VALUES FROM \(.*\) TO \(.*\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline),
                    "LIST" => Regex.IsMatch(bound, @"^FOR VALUES IN \(.*\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline),
                    "HASH" => Regex.IsMatch(bound, @"^FOR VALUES WITH \(\s*MODULUS\s+\d+\s*,\s*REMAINDER\s+\d+\s*\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
                    _ => true
                };
            if (!shapeOk)
                yield return new Finding(Severity.Error, PgPartitionBoundShapeCode, Category, location,
                    $"Partition '{part.Name}' of '{parent}' declares '{part.Bound}', which is not a {method} bound: " + method switch
                    {
                        "RANGE" => "FOR VALUES FROM (...) TO (...), or DEFAULT.",
                        "LIST" => "FOR VALUES IN (...), or DEFAULT.",
                        _ => "FOR VALUES WITH (MODULUS n, REMAINDER r); a HASH partitioned table has no DEFAULT partition."
                    });
            else if (method == "HASH" && !isDefault)
            {
                var m = Regex.Match(bound, @"MODULUS\s+(\d+)\s*,\s*REMAINDER\s+(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                hash.Add((part.Name, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)));
            }
            else if (method == "RANGE" && !isDefault && keyParts.Count > 1)
            {
                var m = Regex.Match(bound, @"^FOR VALUES FROM \((.*)\) TO \((.*)\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
                if (m.Success && (SplitNames(m.Groups[1].Value).Count != keyParts.Count || SplitNames(m.Groups[2].Value).Count != keyParts.Count))
                    yield return new Finding(Severity.Error, PgPartitionBoundShapeCode, Category, location,
                        $"Partition '{part.Name}' of '{parent}' declares '{part.Bound}', but the key has {keyParts.Count} columns: FROM and TO each take one value per key column.");
            }

            if (part.Partitioning != null)
                foreach (var finding in CheckPgPartitioningLevel(part.Name, part.Partitioning, location, columns, names, isTable: false, table))
                    yield return finding;
        }

        foreach (var h in hash.Where(h => h.Remainder >= h.Modulus || h.Modulus < 1))
            yield return new Finding(Severity.Error, PgPartitionHashCode, Category, location,
                $"Partition '{h.Name}' of '{parent}' has REMAINDER {h.Remainder} for MODULUS {h.Modulus}: the remainder must be below the modulus.");
        foreach (var dup in hash.GroupBy(h => (h.Modulus, h.Remainder)).Where(g => g.Count() > 1))
            yield return new Finding(Severity.Error, PgPartitionHashCode, Category, location,
                $"'{parent}' declares MODULUS {dup.Key.Modulus}, REMAINDER {dup.Key.Remainder} more than once ({string.Join(", ", dup.Select(d => d.Name))}).");
        var moduli = hash.Select(h => h.Modulus).Where(m => m > 0).Distinct().OrderBy(m => m).ToList();
        for (var i = 0; i + 1 < moduli.Count; i++)
            if (moduli[i + 1] % moduli[i] != 0)
                yield return new Finding(Severity.Error, PgPartitionHashCode, Category, location,
                    $"'{parent}' mixes MODULUS {moduli[i]} and {moduli[i + 1]}: each modulus must be a factor of the next larger one.");
    }

    /// <summary>
    /// MySQL/MariaDB partitioning (#partitioning K3) internal-consistency checks — the engine equivalent of
    /// the SQL Server SS-PART rules, which this feature shipped without. Only the unambiguous inconsistencies
    /// are flagged (MySQL legitimately allows named HASH partitions, so that is NOT one):
    /// SS-PART-003 RANGE/LIST with no named Partitions (they need per-partition boundaries), and SS-PART-004
    /// a HASH/KEY partition carrying a VALUES boundary (HASH/KEY assign by hashing and have none).
    /// </summary>
    private static IEnumerable<Finding> CheckMyPartitioning(Table table, string tableLocation, Product product)
    {
        if (table is not MySqlTable mySqlTable) yield break;
        var p = mySqlTable.Partitioning;
        if (p == null || string.IsNullOrWhiteSpace(p.Method)) yield break;

        var method = p.Method.Trim().ToUpperInvariant();
        var isHashKey = method is "HASH" or "KEY" or "LINEAR HASH" or "LINEAR KEY";
        var isRangeList = method.StartsWith("RANGE", StringComparison.Ordinal) ||
                          method.StartsWith("LIST", StringComparison.Ordinal);
        var hasNamedPartitions = p.Partitions is { Count: > 0 };

        if (isRangeList && !hasNamedPartitions)
            yield return new Finding(Severity.Error, MyPartitionRangeListNoPartitionsCode, Category, tableLocation,
                $"Table '{table.Name}' partitions by {method} but declares no Partitions. RANGE/LIST need each " +
                "partition named with its boundary (VALUES LESS THAN / VALUES IN) — add Partitions, or use " +
                "HASH/KEY with a PartitionCount.");

        if (isHashKey && hasNamedPartitions)
            foreach (var part in p.Partitions.Where(pt => !string.IsNullOrWhiteSpace(pt.Values)))
                yield return new Finding(Severity.Error, MyPartitionHashBoundaryCode, Category, tableLocation,
                    $"Table '{table.Name}' partitions by {method} but partition '{part.Name}' declares a " +
                    "Values boundary. HASH/KEY assign rows by hashing and have no boundary — drop the Values, " +
                    "or use RANGE/LIST if you meant to define boundaries.");

        // #569: the deploy writes VALUES LESS THAN (...) / VALUES IN (...) around Values, so a Values carrying its own clause
        // failed with a syntax error.
        if (isRangeList && hasNamedPartitions)
            foreach (var part in p.Partitions.Where(pt => ValuesClausePrefix.IsMatch(pt.Values ?? "")))
                yield return new Finding(Severity.Error, MyPartitionValuesClauseCode, Category, tableLocation,
                    $"Partition '{part.Name}' of table '{table.Name}' has Values '{part.Values}', which carries its own clause: " +
                    "Values is the boundary alone (2025, MAXVALUE, 1, 2) and the deploy writes VALUES LESS THAN or VALUES IN around it.");

        foreach (var finding in CheckMyPartitionKeys(mySqlTable, method, p.Expression, tableLocation))
            yield return finding;

        if (method == "SYSTEM_TIME")
        {
            // The engine refuses it on a table that is not system-versioned (4124), and MySQL has no system versioning.
            if (mySqlTable is not Schema.Domain.MariaDb.MariaDbTable { IsSystemVersioned: true })
                yield return new Finding(Severity.Error, SystemTimePartitioningCode, Category, tableLocation,
                    $"Table '{table.Name}' partitions by SYSTEM_TIME, which partitions a system-versioned table's history: " +
                    "it needs a MariaDB table with IsSystemVersioned true.");
        }
        // KEY () with no columns partitions on the primary key, so only KEY may leave the list empty.
        else if (string.IsNullOrWhiteSpace(p.Expression) && method is not ("KEY" or "LINEAR KEY"))
            yield return new Finding(Severity.Error, PartitionExpressionMissingCode, Category, tableLocation,
                $"Table '{table.Name}' partitions by {method} but declares no Expression: every method but SYSTEM_TIME " +
                "partitions on an expression or a column list.");

        // MySQL refuses subpartitioning outside RANGE and LIST (1500); the deploy wrote it before PARTITIONS n, a 1064, and
        // dropped it without a word under SYSTEM_TIME.
        if (p.Subpartitioning != null && !isRangeList)
            yield return new Finding(Severity.Error, SubpartitioningMethodCode, Category, tableLocation,
                $"Table '{table.Name}' subpartitions a table partitioned by {method}: only RANGE and LIST partitions can be " +
                "subpartitioned. Drop Subpartitioning, or partition by RANGE or LIST.");

        foreach (var finding in CheckSystemTimePartitioning(mySqlTable, method, tableLocation))
            yield return finding;

        // Both engines refuse PARTITIONS n beside a list of a different length (1064).
        if (p.PartitionCount is { } count && hasNamedPartitions && count != p.Partitions.Count)
            yield return new Finding(Severity.Error, PartitionCountMismatchCode, Category, tableLocation,
                $"Table '{table.Name}' declares PartitionCount {count} and names {p.Partitions.Count} partition(s): " +
                "the engine refuses the table. Drop PartitionCount, or name that many partitions.");

        // MySQL refuses to rename a column a partitioning expression uses (3855, from 8.0.17); MariaDB renames it.
        if (product.Platform == Platform.MySQL)
        {
            var severity = VersionHelper.ParseDeclaredVersion(product.MinimumVersion, product.Platform) is < 800
                ? Severity.Warning : Severity.Error;
            var expressions = $"{p.Expression} {p.Subpartitioning?.Expression}";
            foreach (var column in table.Columns.Where(c => !string.IsNullOrWhiteSpace(c.OldName)))
            {
                var oldName = NormalizeIdentifier(column.OldName);
                if (!System.Text.RegularExpressions.Regex.IsMatch(expressions,
                        $@"(?<![\w$])`?{System.Text.RegularExpressions.Regex.Escape(oldName)}`?(?![\w$])",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) continue;
                yield return new Finding(severity, PartitionColumnRenamedCode, Category, tableLocation,
                    $"Column '{column.Name}' of table '{table.Name}' is renamed from '{oldName}', which the table's partitioning " +
                    "uses: MySQL refuses to rename a partitioning column from 8.0.17 (3855). Rename it by hand after " +
                    "removing the partitioning, or keep the name.");
            }
        }
    }

    // MariaDB's SYSTEM_TIME rules the schema cannot express, each of which failed the deploy, and the partitioning values
    // the deploy drops or ignores.
    private static IEnumerable<Finding> CheckSystemTimePartitioning(MySqlTable table, string method, string tableLocation)
    {
        var p = table.Partitioning;
        var systemTime = p.SystemTime;
        if (method == "SYSTEM_TIME")
        {
            if (systemTime is { Interval: not null and not "", Limit: not null })
                yield return new Finding(Severity.Error, SystemTimeIntervalAndLimitCode, Category, tableLocation,
                    $"Table '{table.Name}' partitions its history by both Interval and Limit: MariaDB takes one or the other. Keep one.");
            if (systemTime is { Auto: true } && string.IsNullOrWhiteSpace(systemTime.Interval) && systemTime.Limit == null)
                yield return new Finding(Severity.Error, SystemTimeAutoAloneCode, Category, tableLocation,
                    $"Table '{table.Name}' sets Auto with neither Interval nor Limit: AUTO adds history partitions by one of them. Declare it.");
            if (p.PartitionCount is < 2)
                yield return new Finding(Severity.Error, SystemTimePartitionShapeCode, Category, tableLocation,
                    $"Table '{table.Name}' declares PartitionCount {p.PartitionCount} for SYSTEM_TIME, which counts the history " +
                    "partitions and the current one together: MariaDB needs at least one of each, so at least 2.");
            if (p.Partitions is { Count: > 0 })
            {
                var values = p.Partitions.Select(pt => (pt.Values ?? "").Trim().ToUpperInvariant()).ToList();
                var currents = values.Count(v => v == "CURRENT");
                if (values.Any(v => v is not ("HISTORY" or "CURRENT")) || currents != 1 || values[^1] != "CURRENT" || currents == values.Count)
                    yield return new Finding(Severity.Error, SystemTimePartitionShapeCode, Category, tableLocation,
                        $"Table '{table.Name}' names SYSTEM_TIME partitions with Values {string.Join(", ", p.Partitions.Select(pt => pt.Values ?? "(none)"))}: " +
                        "MariaDB needs one or more HISTORY partitions and exactly one CURRENT partition, last, and each Values is HISTORY or CURRENT.");
            }
        }

        var inert = new List<string>();
        if (systemTime != null && method != "SYSTEM_TIME") inert.Add($"SystemTime, which only SYSTEM_TIME partitioning reads");
        if (method == "SYSTEM_TIME" && !string.IsNullOrWhiteSpace(p.Expression)) inert.Add("Expression, which SYSTEM_TIME partitioning does not use");
        if (p.KeyAlgorithm != null && method is not ("KEY" or "LINEAR KEY")) inert.Add("KeyAlgorithm, which only KEY partitioning reads");
        if (systemTime != null && !string.IsNullOrWhiteSpace(systemTime.StartsAt) && string.IsNullOrWhiteSpace(systemTime.Interval))
            inert.Add("SystemTime.StartsAt, which applies only with an Interval");
        foreach (var value in inert)
            yield return new Finding(Severity.Warning, PartitioningValueInertCode, Category, tableLocation,
                $"Table '{table.Name}' declares {value}: the deploy ignores it. Remove it.");
    }

    private static readonly System.Text.RegularExpressions.Regex ValuesClausePrefix =
        new(@"^\s*(LESS\s+THAN\b|VALUES\b|IN\s*\()", System.Text.RegularExpressions.RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // #568: MariaDB refuses a period over a column the table does not have, and allows one application-time period per
    // table; both failed the deploy after --Validate passed them.
    private static IEnumerable<Finding> CheckMariaDbPeriods(Table table, string tableLocation)
    {
        if (table is not MariaDbTable mariaDb || mariaDb.Periods is not { Count: > 0 } periods) yield break;
        var columns = table.Columns.Select(c => NormalizeIdentifier(c.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var period in periods)
            foreach (var column in new[] { period.StartColumn, period.EndColumn }.Where(c => !columns.Contains(NormalizeIdentifier(c ?? ""))))
                yield return new Finding(Severity.Error, PeriodColumnMissingCode, Category, tableLocation,
                    $"Period '{NormalizeIdentifier(period.Name)}' of table '{table.Name}' names column '{NormalizeIdentifier(column ?? "")}', " +
                    "which the table does not declare: MariaDB refuses the period.");
        if (periods.Count > 1)
            yield return new Finding(Severity.Error, SecondPeriodCode, Category, tableLocation,
                $"Table '{table.Name}' declares {periods.Count} periods: MariaDB allows one application-time period per table.");
    }

    // InnoDB has no foreign keys on a partitioned table, on either side: MySQL refuses both with 1506, MariaDB the child
    // with 1506 and the parent with errno 150.
    private static IEnumerable<Finding> CheckPartitionedForeignKeys(Table table, string tableLocation,
        IReadOnlyDictionary<(string Schema, string Name), List<Table>> tablesByKey)
    {
        if (table is not MySqlTable mySqlTable) yield break;
        if (!string.IsNullOrWhiteSpace(mySqlTable.Partitioning?.Method))
            foreach (var fk in table.ForeignKeys)
                yield return new Finding(Severity.Error, PartitionedForeignKeyCode, Category, $"{tableLocation} / FK '{fk.Name}'",
                    $"Table '{table.Name}' is partitioned and declares foreign key '{fk.Name}': InnoDB has no foreign keys on " +
                    "a partitioned table, so the engine refuses it.");
        foreach (var fk in table.ForeignKeys)
        {
            if (!tablesByKey.TryGetValue(ResolveRelatedTarget(table, fk), out var related)) continue;
            if (related.OfType<MySqlTable>().Any(r => !ReferenceEquals(r, table) && !string.IsNullOrWhiteSpace(r.Partitioning?.Method)))
                yield return new Finding(Severity.Error, PartitionedForeignKeyCode, Category, $"{tableLocation} / FK '{fk.Name}'",
                    $"Foreign key '{fk.Name}' references '{fk.RelatedTable}', which is partitioned: InnoDB has no foreign keys " +
                    "to a partitioned table, so the engine refuses it.");
        }
    }

    // Every primary and unique key must hold each partitioning column whole (1503 on every MySQL and MariaDB version);
    // a prefix key part does not count. Checked where the method names columns: KEY (an empty list means the primary
    // key's), the COLUMNS forms and an expression method's identifiers. A string literal is matched so its text is
    // skipped: a column's name inside quotes is not a column.
    private static readonly Regex ExpressionIdentifier = new(
        @"'(?:[^'\\]|\\.|'')*'|""(?:[^""\\]|\\.|"""")*""|`((?:[^`]|``)+)`|\b([A-Za-z_][A-Za-z0-9_$]*)\b", RegexOptions.Compiled);

    private static List<string> ExpressionColumns(string expression, IEnumerable<string> declaredColumns)
    {
        var declared = declaredColumns.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ExpressionIdentifier.Matches(expression ?? "")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value.Replace("``", "`") : m.Groups[2].Value)
            .Where(declared.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IEnumerable<Finding> CheckMyPartitionKeys(MySqlTable table, string method, string expression, string tableLocation)
    {
        var keys = table.Indexes.Where(i => i.PrimaryKey || i.Unique || i.UniqueConstraint).ToList();
        List<string> columns;
        if (method is "KEY" or "LINEAR KEY")
        {
            columns = SplitNames(expression).Select(NormalizeIdentifier).ToList();
            if (columns.Count == 0)
                columns = keys.Where(i => i.PrimaryKey).SelectMany(i => SplitNames(i.IndexColumns))
                    .Select(part => NormalizeIdentifier(StripOrderingSuffix(part).Trim().Split('(')[0])).ToList();
        }
        else if (method is "RANGE COLUMNS" or "LIST COLUMNS")
            columns = SplitNames(expression).Select(NormalizeIdentifier).ToList();
        else if (method is "RANGE" or "LIST" or "HASH" or "LINEAR HASH")
            // An expression: its columns are the identifiers in it that name a declared column, so a function name
            // (YEAR, TO_DAYS) or a keyword (DIV) is never taken for one.
            columns = ExpressionColumns(expression, table.Columns.Select(c => NormalizeIdentifier(c.Name ?? "")));
        else
            yield break;

        foreach (var key in keys)
        {
            var whole = SplitNames(key.IndexColumns).Select(part => NormalizeIdentifier(StripOrderingSuffix(part).Trim()))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var column in columns.Where(c => c.Length > 0 && !whole.Contains(c)))
                yield return new Finding(Severity.Error, MyPartitionKeyMissesColumnCode, Category, tableLocation,
                    $"Table '{NormalizeIdentifier(table.Name)}' partitions by {method} on '{column}', which key '{NormalizeIdentifier(key.Name)}' does not hold whole " +
                    "(a prefix part does not count). Every primary and unique key must include every partitioning column, " +
                    "or the engine refuses the table — add the column to the key, or partition on columns the keys hold.");
        }
    }

    /// <summary>
    /// A scheduled event declared BOTH declaratively and as a script (F4).
    /// <para>Promoting events to a managed type was done additively: the <c>Events/</c> folder now holds
    /// <c>.json</c> (declared, converged, droppable by absence) alongside <c>.sql</c> (scripted, re-run
    /// every deploy), so no existing package had to change. The cost of that choice is that the same
    /// event can be described twice, and the two forms fight — the scripted one drops and recreates on
    /// every deploy, undoing the convergence the declared one just performed, and which wins depends on
    /// slot ordering rather than on anything the author wrote.</para>
    /// <para>Error rather than Warning: there is no reading under which declaring an event twice is what
    /// someone meant.</para>
    /// </summary>
    private static IEnumerable<Finding> CheckScheduledEvents(Template template)
    {
        if (template.Events.Count == 0) yield break;

        var scriptedEventNames = ScriptedNamesIn(template, "Events");

        foreach (var ev in template.Events.Where(e => scriptedEventNames.Contains(e.Name ?? "")))
            yield return new Finding(Severity.Error, DuplicateEventCode, Category,
                $"Template '{template.Name}'",
                $"Event '{ev.Name}' is declared as JSON and also scripted as a .sql file in the same " +
                "Events folder. The scripted form drops and recreates the event on every deploy, undoing " +
                "what the declared form converged — keep one.");
    }


    // The engine keeps 64 characters of an event's comment (MariaDB, MySQL 5.7; 8.0 keeps 2048) and drops the rest
    // silently. The deploy compares what is kept, so this is about the comment the database will show.
    private static IEnumerable<Finding> CheckEventCommentLength(Template template, Platform platform)
    {
        if (platform == Platform.Unknown || platform.GetBasePlatform() != Platform.MySQL) yield break;
        const int Kept = 64;
        foreach (var ev in template.Events)
        {
            var comment = ev.Description ?? ev.Comment;
            if (comment == null || comment.EnumerateRunes().Count() <= Kept) continue;
            var engines = platform == Platform.MariaDb ? "MariaDB keeps" : "MySQL 5.7 keeps (8.0 and later keep 2,048)";
            yield return new Finding(Severity.Warning, EventCommentTruncatedCode, Category,
                $"Template '{template.Name}' / Event '{ev.Name}'",
                $"The event's comment is {comment.EnumerateRunes().Count()} characters; {engines} the first {Kept} and " +
                "drops the rest without a word, so the database will show a shorter comment than the package.");
        }
    }

    /// <summary>
    /// A PostgreSQL enum type, sequence or domain type declared BOTH as JSON and scripted as a .sql file
    /// in the same folder.
    /// <para>These three folders are additive by design -- <c>Enum Types/</c>, <c>Sequences/</c> and
    /// <c>Domain Types/</c> each hold declared <c>.json</c> and scripted <c>.sql</c> side by side, and a
    /// package using only one of the two is correct and common. Declaring the SAME object both ways is the
    /// problem, and until now it validated clean: the coexistence rule existed only for scheduled events
    /// (<c>SS-EVT-001</c>), even though all three of these are already shape-validated.</para>
    /// <para>Why it matters differs per type, so the messages say what the engine actually does rather than
    /// warning in the abstract:</para>
    /// <list type="bullet">
    /// <item>An enum type's scripted form is a GUARDED <c>CREATE TYPE</c> (<c>EnumTypeQuench.sql</c>), so
    /// once the type exists the guard skips and the script silently does nothing -- the declared form is
    /// what converges, and the script is dead weight that reads as if it were in charge.</item>
    /// <item>A domain type is the same trap and <c>DomainTypeQuench.sql</c> says so outright: there is no
    /// <c>CREATE OR REPLACE DOMAIN</c>, so a scripted domain is a guarded <c>CREATE DOMAIN</c>.</item>
    /// <item>For sequences the engine scripts say nothing about a scripted form (checked, not assumed), so
    /// that message claims no mechanism -- only that two authoring paths for one object is ambiguous.</item>
    /// </list>
    /// <para>Deliberately NOT claimed anywhere here: which authoring path wins when both are present. That
    /// needs SchemaQuench slot-ordering evidence which this check does not have, and guessing it in a
    /// finding message would be worse than leaving it out.</para>
    /// </summary>
    private static IEnumerable<Finding> CheckModeledFolderObjectCoexistence(Template template, Platform platform)
    {
        foreach (var finding in CoexistenceFindings(
                     template, platform, "Enum Types", DuplicateEnumTypeCode, "Enum type",
                     template.EnumTypes.Select(e => (e.Schema, e.Name)),
                     "The scripted form is a guarded CREATE TYPE, so once the type exists the script " +
                     "silently does nothing while the declared form is what converges"))
            yield return finding;

        foreach (var finding in CoexistenceFindings(
                     template, platform, "Domain Types", DuplicateDomainTypeCode, "Domain type",
                     template.DomainTypes.Select(d => (d.Schema, d.Name)),
                     "There is no CREATE OR REPLACE DOMAIN, so the scripted form is a guarded CREATE " +
                     "DOMAIN and silently does nothing once the domain exists"))
            yield return finding;

        foreach (var finding in CoexistenceFindings(
                     template, platform, "Sequences", DuplicateSequenceCode, "Sequence",
                     template.Sequences.Select(s => (s.Schema, s.Name)).Concat(template.MariaDbSequences.Select(s => ((string)null, s.Name)))
                         .Concat(template.SqlServerSequences.Select(s => (s.Schema, s.Name))),
                     "Two authoring paths for one object leave it ambiguous which one is in charge"))
            yield return finding;
    }

    private static IEnumerable<Finding> CoexistenceFindings(
        Template template,
        Platform platform,
        string folder,
        string code,
        string noun,
        IEnumerable<(string Schema, string Name)> declaredNames,
        string consequence)
    {
        var declared = declaredNames.Where(n => !string.IsNullOrWhiteSpace(n.Name)).ToList();
        if (declared.Count == 0) yield break;

        var scripted = ScriptedNamesIn(template, folder);
        if (scripted.Count == 0) yield break;

        // A script file names its object bare ("status.sql") or schema-qualified ("public.status.sql"), without the delimiters a
        // declaration may carry and the deploy strips ("[order_no]" deploys order_no).
        bool Scripted((string Schema, string Name) d)
        {
            var name = Identifier.Unwrap(d.Name, platform);
            var qualified = $"{Identifier.Unwrap(d.Schema, platform)}.{name}";
            if (platform != Platform.PostgreSQL) return scripted.Contains(name) || scripted.Contains(qualified);
            // PostgreSQL keeps two names apart by case, so a file whose name differs only in case counts when its script holds the declared one.
            return ScriptsIn(template, folder).Any(s => ScriptedName(s) is var file &&
                (file == name || file == qualified ||
                 (scripted.Comparer.Equals(file, name) || scripted.Comparer.Equals(file, qualified)) && s.Batches.Any(b => b.Contains(name, StringComparison.Ordinal))));
        }

        foreach (var (schema, name) in declared.Where(Scripted))
            yield return new Finding(Severity.Error, code, Category,
                $"Template '{template.Name}'",
                $"{noun} '{(string.IsNullOrEmpty(schema) ? name : $"{schema}.{name}")}' is declared as JSON and also scripted as a .sql file in the same " +
                $"{folder} folder. {consequence} — keep one.");
    }

    // A scripted object is named by its file, and the folder that holds it is what says which kind it is. The folder
    // is the script folder's own path under the template, first segment: matching "/<folder>/" anywhere in a script's
    // full path counted a directory above the package, or a same-named subfolder of another folder, as that folder.
    private static HashSet<string> ScriptedNamesIn(Template template, string folder) =>
        ScriptsIn(template, folder).Select(ScriptedName).Where(n => !string.IsNullOrWhiteSpace(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<SqlScript> ScriptsIn(Template template, string folder) =>
        template.ObjectFolders
            .Where(f => (f.FolderPath ?? "").Split('/', '\\')[0].Equals(folder, StringComparison.OrdinalIgnoreCase))
            .SelectMany(f => f.Scripts);

    private static string ScriptedName(SqlScript script) => Path.GetFileNameWithoutExtension(script.FilePath ?? "");

    // Mirrors SchemaSmith_NormalizeIndexColumns.sql's DESC/ASC suffix handling (source of truth —
    // keep in sync): a trailing " DESC" or " ASC" (case-insensitive) is ordering, not part of the
    // column name.
    internal static string StripOrderingSuffix(string column)
    {
        if (column.EndsWith(" DESC", StringComparison.OrdinalIgnoreCase))
            return column[..^5].TrimEnd();
        if (column.EndsWith(" ASC", StringComparison.OrdinalIgnoreCase))
            return column[..^4].TrimEnd();
        return column;
    }

    // A MySQL/MariaDB prefix key part -- `Email`(20) -- names the column before its length, as extraction writes it.
    internal static string StripPrefixLength(string column)
    {
        if (!column.EndsWith(')')) return column;
        var open = column.LastIndexOf('(');
        var length = open > 0 ? column[(open + 1)..^1].Trim() : "";
        if (length.Length == 0 || !length.All(char.IsAsciiDigit)) return column;
        return column[..open].TrimEnd();
    }

    // A functional/expression key part starts with '(' rather than a backtick — extraction always
    // backtick-wraps a plain column name, so this is an unambiguous discriminator (mirrors
    // SchemaSmith_NormalizeIndexColumns.sql). Validating the identifiers inside the expression would
    // need a real SQL parser and is out of scope — skip rather than false-flag.
    internal static bool IsExpressionKeyPart(string column) => column.StartsWith('(');

    // A PostgreSQL key part is a column followed by what qualifies it (an operator class, COLLATE, NULLS FIRST/LAST), or an
    // expression, which a function call can be without outer parentheses. The column is the part's first name; anything
    // with a parenthesis outside a quoted name is an expression, and names no column here (null).
    internal static string PostgreSqlKeyColumn(string part)
    {
        var text = part.Trim();
        var end = 0;
        if (text.StartsWith('"'))
        {
            end = 1;
            while (end < text.Length && (text[end] != '"' || (end + 1 < text.Length && text[end + 1] == '"')))
                end += text[end] == '"' ? 2 : 1;
            end = Math.Min(end + 1, text.Length);
        }
        else
            while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] != '(') end++;
        return text[end..].Contains('(') || text[..end].Contains('(') ? null : text[..end];
    }

    /// <summary>The table's columns an index key names, matched the way the deploy matches them; expression key parts name none.</summary>
    internal static IEnumerable<Column> KeyColumns(Table table, Index index)
    {
        var keyNames = SplitNames(index.IndexColumns).Select(StripOrderingSuffix)
            .Select(part => table is MySqlTable ? StripPrefixLength(part) : part)
            .Select(part => table is PostgreSqlTable ? PostgreSqlKeyColumn(part) : part)
            .Where(part => part != null && !IsExpressionKeyPart(part))
            .Select(NormalizeIdentifier)
            .ToHashSet(NameComparer(table));
        // Where two columns differ only in case, the key names the one spelled as it is.
        return table.Columns.Where(c => keyNames.TryGetValue(NormalizeIdentifier(c.Name ?? ""), out var named)
                                        && (NormalizeIdentifier(c.Name ?? "").Equals(named, StringComparison.Ordinal)
                                            || !table.Columns.Any(other => NormalizeIdentifier(other.Name ?? "").Equals(named, StringComparison.Ordinal))));
    }
}
