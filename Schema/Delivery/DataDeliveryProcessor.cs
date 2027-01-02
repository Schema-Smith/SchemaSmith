// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// IDataDelivery implementation providing 2-pass FK-aware data delivery.
/// Orchestrates topological ordering and delegates SQL fragment generation
/// via IMergeScriptHelper callbacks. Owns assembly logic for deferred merge
/// scripts and CASCADE validation.
/// </summary>
public class DataDeliveryProcessor : IDataDelivery
{
    /// <summary>The object type the skip below MySQL 8.0 records in the deployment manifest.</summary>
    public const string DowngradeObjectType = "data delivery";

    public static IDataDelivery GetFromFactory()
        => FactoryContainer.ResolveOrCreate<IDataDelivery, DataDeliveryProcessor>();

    // Deliveries per table with a real (non-None) MergeType, in declared order — ungated. Used
    // only by ValidateMergeTypes, which is config-validity checking (a bad MergeType string is
    // invalid regardless of whether its gate currently passes) and so must consider every
    // configured delivery. CASCADE validation is gate-aware (see DeliverTables) since it reflects
    // what will actually run. Actual delivery (which deliveries run) is decided by the gate-aware
    // ResolveApplied local function in DeliverTables, whose result is threaded through the rest of
    // the method.
    private static List<(int Index, DataDelivery Delivery)> ApplicableDeliveries(IDeliverableTable table) =>
        (table.DataDeliveries ?? [])
            .Select((d, i) => (Index: i, Delivery: d))
            .Where(x => !string.IsNullOrEmpty(x.Delivery.MergeType) &&
                        !x.Delivery.MergeType.Equals("None", StringComparison.OrdinalIgnoreCase))
            .ToList();

    private static string VariantSuffix(DataDelivery d) =>
        string.IsNullOrWhiteSpace(d.VariantName) ? "" : $" [{d.VariantName}]";

    public void DeliverTables(DataDeliveryContext context)
    {
        if (context?.Tables == null || context.Tables.Count == 0) return;

        var platform = context.Platform;
        var helper = context.ScriptHelper ?? throw new InvalidOperationException("DataDeliveryContext.ScriptHelper is required");
        var log = context.ProgressLog ?? (_ => { });
        var logError = context.ProgressLogError ?? (_ => { });

        var isPostgreSql = string.Equals(platform, "PostgreSQL", StringComparison.OrdinalIgnoreCase);
        var tablesToDeliver = context.Tables
            .Where(DataDeliveryHelper.HasDeliverable)
            .Select(t => isPostgreSql ? new PostgreSqlStoredTable(t) : t)
            .OrderBy(t => DataDeliveryHelper.GetTableKey(t, platform))
            .ToList();

        if (tablesToDeliver.Count == 0) return;

        // Automatic data delivery below MySQL 8.0 is unsupported: 5.7 has neither JSON_TABLE nor recursive
        // CTEs, so the JSON-array shred cannot be generated. Skip it with a clear message (warn, the default)
        // or abort (fail) per Target:UnsupportedFeaturePolicy. The supported path on such targets is manual
        // data scripts. MariaDB always proceeds -- 10.2-10.5 use the recursive-CTE fallback.
        if (context.MySqlServerVersionNum is > 0 and < 800)
        {
            var msg = $"Automatic data delivery requires MySQL 8.0+ (JSON_TABLE); the target is MySQL " +
                      $"{context.MySqlServerVersionNum / 100}.{context.MySqlServerVersionNum % 100}. " +
                      "Deliver data on this target with manual data scripts.";
            if (string.Equals(context.UnsupportedFeaturePolicy, "fail", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException(msg);
            log($"  Skipping data delivery (requires MySQL 8.0 - downgraded): " +
                string.Join(", ", tablesToDeliver.Select(t => DataDeliveryHelper.GetTableKey(t, platform))) + $". {msg}");
            foreach (var table in tablesToDeliver)
                context.RecordDowngrade?.Invoke(DowngradeObjectType, DataDeliveryHelper.GetTableKey(table, platform));
            return;
        }

        log("  Delivering table data");

        // Answer each table's catalog questions once for the length of this pass. Building one table's
        // merge script reads INFORMATION_SCHEMA several times over, and on MySQL/MariaDB every such read
        // materialises to a disk temp table -- measured at 65% of a no-op quench's catalog traffic.
        // Bounded to this call on purpose: delivery performs DML only (the user's own table-data scripts
        // run after it returns), so the catalog cannot move underneath it. Anything wider would break the
        // point-in-time reads the rest of the quench depends on.
        using var catalogScope = MergeScriptHelper.BeginCatalogScope();

        var mergeTypeErrors = ValidateMergeTypes(tablesToDeliver);
        if (mergeTypeErrors.Count > 0)
        {
            foreach (var error in mergeTypeErrors)
                logError($"    {error}");
            throw new InvalidOperationException("Data delivery aborted: Invalid MergeType values detected.");
        }

        var encodingErrors = ValidateContentEncodings(tablesToDeliver);
        if (encodingErrors.Count > 0)
        {
            foreach (var error in encodingErrors)
                logError($"    {error}");
            throw new InvalidOperationException("Data delivery aborted: Invalid ContentEncoding values detected.");
        }

        // Gate-aware applicable deliveries per table: non-None MergeType AND a passing
        // ShouldApplyExpression (blank expression always applies). Evaluated once per table so
        // sequenced gate mocks/real scalar reads see each delivery's gate exactly once, and so
        // the result can be threaded through the rest of the method (CASCADE validation, content
        // resolution, FK edges, and the per-delivery deliver loop) instead of being recomputed.
        // Runs in WhatIf too (read-only scalar) so WhatIf reporting accurately reflects
        // deliver-vs-skip. A gate-eval exception propagates (fail-closed), aborting the run like
        // FolderGate callers — and runs BEFORE the CASCADE check below, so a gate exception aborts
        // the same way it always has.
        var gateTokenPlatform = PlatformExtensions.ParsePlatform(platform);
        List<(int Index, DataDelivery Delivery)> ResolveApplied(IDeliverableTable table)
        {
            var applied = new List<(int, DataDelivery)>();
            var idx = 0;
            foreach (var d in table.DataDeliveries ?? [])
            {
                var i = idx++;
                if (string.IsNullOrEmpty(d.MergeType) || d.MergeType.Equals("None", StringComparison.OrdinalIgnoreCase))
                    continue;
                bool apply;
                var gateExpression = ResolveGateExpression(d.ShouldApplyExpression, context.SchemaName,
                    context.VersionTokens, gateTokenPlatform);
                try { apply = GateEvaluator.ShouldApply(context.Command, gateExpression); }
                catch (Exception e)
                {
                    logError($"    Data delivery gate for {DataDeliveryHelper.GetTableKey(table, platform)}" +
                             $"{VariantSuffix(d)} failed: {e.Message}");
                    throw;
                }
                if (apply) applied.Add((i, d));
                else log($"    Skipping data delivery for {DataDeliveryHelper.GetTableKey(table, platform)}{VariantSuffix(d)} — ShouldApplyExpression evaluated false");
            }
            return applied;
        }

        var appliedByTable = tablesToDeliver.ToDictionary(t => t, ResolveApplied);

        // CASCADE validation is scoped to the gated-IN (applied) deliveries only — a delivery
        // whose gate is false this run will never execute here, so its table must not be able to
        // false-abort the whole run just because a CASCADE FK exists on it (#278). Unlike
        // ValidateMergeTypes (config-validity, environment-independent, still checks every
        // non-None delivery), this check must reflect what the deliver loop is actually about to do.
        var deleteTables = tablesToDeliver.Where(t => appliedByTable[t].Any(x =>
                (x.Delivery.MergeType ?? "").IndexOf("Delete", StringComparison.OrdinalIgnoreCase) >= 0))
            .Select(t => (
                Schema: GetSchemaOrDb(t, context.DatabaseName, platform, context.SchemaName),
                TableName: DataDeliveryHelper.TrimIdentifierQuotes(t.Name, platform)
            )).ToList();
        RefuseDeleteMergeWithoutForeignKeyView(context.Command, platform, context.DatabaseName, deleteTables, logError);
        var cascadeErrors = ValidateDeleteCascade(context.Command, platform, context.DatabaseName, deleteTables);
        if (cascadeErrors.Count > 0)
        {
            foreach (var error in cascadeErrors)
                logError($"    {error}");
            throw new InvalidOperationException("Data delivery aborted: Delete merge type with CASCADE delete detected.");
        }

        tablesToDeliver = tablesToDeliver.Where(t => appliedByTable[t].Count > 0).ToList();
        if (tablesToDeliver.Count == 0) return;

        // Merge scripts are generated for the default reading of SQL text (backslash escapes in the payload, backtick
        // identifiers). A key-0 AUTO_INCREMENT row in a data file is a real row, so it keeps 0 instead of taking a new id
        // on every delivery. Set after the gates above, which are the user's SQL and run under the server's mode.
        using var sqlMode = platform.Equals("MySQL", StringComparison.OrdinalIgnoreCase) && !context.WhatIf && context.Command != null
            ? MySqlSessionSettings.UseDeliverySqlMode(context.Command)
            : null;

        var tableNamed = DataDeliveryHelper.TableNameLookup(DataDeliveryHelper.BuildDeliveryTableSet(tablesToDeliver, platform));

        var tableEdges = new Dictionary<IDeliverableTable, (HashSet<string> RequiredDeps, List<string> DeferredColumns)>();
        var tableDataMap = new Dictionary<(IDeliverableTable Table, int Index), DeliveryContent>();
        var contentFileErrors = new List<string>();

        // Below SQL Server compatibility level 130 there is no OPENJSON, but the XML shred works at every level, so a
        // JSON delivery is converted to the XML shape on read and delivered through the XML merge.
        var jsonAsXml = platform.Equals("SqlServer", StringComparison.OrdinalIgnoreCase) && context.SqlServerCompatibilityLevel is > 0 and < 130;

        foreach (var table in tablesToDeliver.ToList())
        {
            var tableKey = DataDeliveryHelper.GetTableKey(table, platform);
            var types = DeliveredTypes.OnServer(gateTokenPlatform, context.Command, GetSchemaOrDb(table, context.DatabaseName, platform, context.SchemaName), table.Name);
            if (context.WhatIf) types = DeliveredTypes.ForPreview(gateTokenPlatform, table.DeliverableColumns, types);

            foreach (var (index, delivery) in appliedByTable[table])
            {
                var contentPath = ResolveContentFilePath(context.TemplateRootPath, delivery.ContentFile);
                if (contentPath == null)
                {
                    contentFileErrors.Add($"{tableKey}: Unable to locate content file: '{delivery.ContentFile}'");
                    continue;
                }

                if (context.ReadFileContent == null)
                {
                    contentFileErrors.Add($"{tableKey}: No content file reader configured for '{contentPath}'");
                    continue;
                }

                try
                {
                    var content = context.ReadFileContent(contentPath);
                    if (content == null)
                    {
                        contentFileErrors.Add($"{tableKey}: Content file not found: '{contentPath}'");
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(content.TrimStart('\uFEFF')))
                    {
                        contentFileErrors.Add($"{tableKey}: Content file is blank: '{contentPath}'. A table without rows is written as {(IsXml(delivery) ? "<rows></rows>" : "[]")}.");
                        continue;
                    }
                    if (DeliveredContent.ShapeProblem(content, IsXml(delivery)) is { } problem)
                    {
                        contentFileErrors.Add($"{tableKey}: Content file '{contentPath}' {problem}");
                        continue;
                    }
                    if (isPostgreSql && table.DeliverableColumns.Any(c => PostgreSqlStoredNames.MayBeCut(c.Name)))
                        content = ContentKeys.AsPostgreSqlStores(content, IsXml(delivery), tableKey,
                            table.DeliverableColumns.Where(c => PostGisType.IsMatch(c.DataType ?? "")).Select(c => Identifier.Unwrap(c.Name, Platform.PostgreSQL)));
                    if (DeliveredContent.ValueProblem(content, IsXml(delivery), types) is { } lost)
                    {
                        contentFileErrors.Add($"{tableKey}: Content file '{contentPath}' {lost}");
                        continue;
                    }
                    // Converted, it is read as an Xml file is.
                    if (LostOffsets.Problem(gateTokenPlatform, context.Command, GetSchemaOrDb(table, context.DatabaseName, platform, context.SchemaName), table.Name,
                            context.WhatIf ? table.DeliverableColumns : null, content, IsXml(delivery) || jsonAsXml) is { } offset)
                    {
                        contentFileErrors.Add($"{tableKey}: Content file '{contentPath}' {offset}");
                        continue;
                    }
                    content = LostOffsets.WithoutZeroOffsets(gateTokenPlatform, context.Command, GetSchemaOrDb(table, context.DatabaseName, platform, context.SchemaName), table.Name,
                        context.WhatIf ? table.DeliverableColumns : null, content, IsXml(delivery) || jsonAsXml);
                    var needs = NeedsOf(context, table, delivery, content);
                    if (MatchProblem(context, table, delivery, needs.Exists) is { } unmatchable)
                    {
                        contentFileErrors.Add($"{tableKey}: {unmatchable}");
                        continue;
                    }
                    if (DeliveredContent.RowProblem(content, IsXml(delivery), gateTokenPlatform, needs) is { } keyless)
                    {
                        contentFileErrors.Add($"{tableKey}: Content file '{contentPath}' {keyless}");
                        continue;
                    }
                    if (Deletes(delivery) && needs.EmptyRowsWarning(gateTokenPlatform, context.Command, GetSchemaOrDb(table, context.DatabaseName, platform, context.SchemaName), table.Name, content, IsXml(delivery)) is { } emptied)
                        (context.WarningLog ?? log)($"    {tableKey}: Content file '{contentPath}' {emptied}");
                    if (context.WhatIf) WarnOfLostCharacters(context, table, delivery, needs, contentPath, content);
                    var (repeated, heldTwice) = KeysHeldTwice(context, table, delivery, needs);
                    var oneForSeveral = "";
                    var several = OneRowForSeveral(context, table, delivery, needs, content, repeated, heldTwice);
                    // A key that is warned of for its one row is not warned of again for its delete.
                    if (Deletes(delivery) && DeliveredContent.MoreRowsThanTheFile([content], IsXml(delivery), repeated, several == null ? heldTwice : DeliveredContent.WithoutKeys(heldTwice, several.Value.Keys)) is { } kept)
                        (context.WarningLog ?? log)($"    {tableKey}: Content file '{contentPath}' {kept}");
                    if (several != null)
                    {
                        (context.WarningLog ?? log)($"    {tableKey}: Content file '{contentPath}' {several.Value.Warning}");
                        content = several.Value.Content;
                        oneForSeveral = several.Value.Alone ? "One row of the data would change several rows of" : "One row of the data would change several rows, or two rows the same row, of";
                    }
                    if (gateTokenPlatform.GetBasePlatform() == Platform.SqlServer && !IsXml(delivery)) content = ContentKeys.WithoutBase64LineBreaks(content, types.Binary);
                    content = WithJsonStrings(context, table, delivery, content);
                    tableDataMap[(table, index)] = jsonAsXml && !IsXml(delivery)
                        ? new DeliveryContent(MergeScriptHelper.JsonPayloadToXml(content), "Xml", $" (converted to Xml for compatibility level {context.SqlServerCompatibilityLevel})",
                            string.Join(",", MergeScriptHelper.DeclaredColumnNames(delivery.Columns ?? "", Platform.SqlServer).Union(MergeScriptHelper.GetJsonDataKeys(content) ?? [])
                                .Select(c => $"[{Identifier.EscapeDelimited(c, Platform.SqlServer)}]")), oneForSeveral)
                        : new DeliveryContent(content, delivery.ContentEncoding ?? "Json", OneForSeveral: oneForSeveral);
                }
                catch (XmlCannotHoldCharacterException ex)
                {
                    contentFileErrors.Add($"{tableKey}: {ex.Message}, so '{contentPath}' cannot be converted to Xml for compatibility level "
                                          + $"{context.SqlServerCompatibilityLevel}. At compatibility level 130 or later the Json is delivered as it is.");
                }
                catch (Exception ex)
                {
                    contentFileErrors.Add($"{tableKey}: Error reading content file: '{contentPath}' - {ex.Message}");
                }
            }

            var matchedBy = MatchColumnNames(context, table, appliedByTable[table].Select(a => (a.Delivery, ContentOf(tableDataMap, table, a.Index, a.Delivery))));
            var (requiredDeps, deferred) = DataDeliveryHelper.ClassifyFKEdges(table, tableNamed, platform, matchedBy);
            deferred.AddRange(DataDeliveryHelper.SelfReferencingNullableColumns(table, platform, matchedBy)
                .Where(c => !deferred.Contains(c, StringComparer.OrdinalIgnoreCase)));
            tableEdges[table] = (requiredDeps, deferred);
        }

        if (contentFileErrors.Count > 0)
        {
            foreach (var error in contentFileErrors)
                logError($"    {error}");
            throw new InvalidOperationException("Data delivery aborted: Unable to read one or more content files.");
        }

        // Keyed by the declared name as it is spelled: two tables whose names differ only in case are two deliveries.
        var delivered = new HashSet<string>(StringComparer.Ordinal);
        // The parts of a content file in which two rows share their key, for a delivery in two passes.
        var sharedKeys = new Dictionary<(IDeliverableTable Table, int Index), RowsBySharedKey>();
        var addedInPass1 = new HashSet<(IDeliverableTable Table, int Index)>();
        var pass2Units = new List<(IDeliverableTable Table, int Index, DataDelivery Delivery, List<string> DeferredColumns)>();
        // The deliveries whose rows are stored and whose deletes wait for the tables that reference theirs.
        var deletesLeft = new List<(IDeliverableTable Table, int Index, DataDelivery Delivery)>();
        var referencedByChanges = ReferencedByChanges(appliedByTable.Where(a => a.Value.Any(d => Deletes(d.Delivery) || Updates(d.Delivery))).Select(a => a.Key), tableNamed, platform);
        // Failing SQL per (table, delivery), recorded on failure but NOT written to an artifact yet.
        // A delivery that fails an early dependency-ordering pass often succeeds on retry, so writing
        // the artifact inline would leave a misleading "Failed DataDelivery" artifact on a green
        // deploy. An entry is removed when its delivery later succeeds, so what remains after every
        // pass is exactly the deliveries that never recovered — those are flushed to artifacts
        // alongside the aggregate failure below. (Keyed by artifact key = table key + variant/index,
        // so a table attempted in both the while loop and the circular-fallback loop yields one
        // artifact per failed delivery, not one per attempt.)
        var pendingArtifacts = new Dictionary<string, string>(StringComparer.Ordinal);
        // Per-delivery success tracking: a table with multiple deliveries can be re-attempted
        // (dependency retry loop + circular-fallback loop). A delivery that already succeeded on a
        // prior attempt must not re-run when a *sibling* delivery's failure re-queues the table.
        var deliverySucceeded = new HashSet<string>(StringComparer.Ordinal);
        // Record (don't log) the FIRST failure reason per table. First-pass failures are usually
        // transient dependency-ordering ones that succeed on retry, so logging them would be noise on a
        // green deploy. But a single genuine failure can leave the shared connection unusable, making
        // *later* tables report that downstream symptom instead of their own root cause. Capturing the
        // first reason here lets the permanent-failure pass below report the real root, not the cascade.
        var firstFailureReason = new Dictionary<string, Exception>(StringComparer.Ordinal);
        // The delivery each table last tried, so a permanent failure can name the row it was refused for.
        var lastDeliveries = new Dictionary<string, LastDelivery>(StringComparer.Ordinal);
        var lastCount = -1;

        while (tablesToDeliver.Count > 0 && tablesToDeliver.Count != lastCount)
        {
            lastCount = tablesToDeliver.Count;
            var remaining = new List<IDeliverableTable>();

            foreach (var table in tablesToDeliver)
            {
                var (requiredDeps, deferredColumns) = tableEdges[table];

                if (requiredDeps.Any(dep => !delivered.Contains(dep)))
                {
                    remaining.Add(table);
                    continue;
                }

                try
                {
                    DeliverTable(context, table, tableDataMap, deferredColumns, delivered, pass2Units, false, pendingArtifacts, deliverySucceeded, appliedByTable[table], lastDeliveries, sharedKeys, addedInPass1, referencedByChanges.Contains(DataDeliveryHelper.GetTableKey(table, platform)) ? deletesLeft : null);
                }
                catch (Exception ex)
                {
                    var failedKey = DataDeliveryHelper.GetTableKey(table, context.Platform);
                    if (!firstFailureReason.ContainsKey(failedKey))
                        firstFailureReason[failedKey] = ex;
                    remaining.Add(table);
                }
            }

            tablesToDeliver = remaining;
        }

        // Deliveries that survive the dependency-retry while-loop and still fail here (or in pass 2)
        // are PERMANENT failures — not transient dependency-ordering ones. They are logged (+ artifact
        // written) per delivery below, but a permanent failure must also fail the whole deploy (exit 2)
        // rather than shipping "green" with a silent data gap (#334). Accumulate them and throw one
        // aggregate at the very end, after every deliverable table has been attempted ("deliver what
        // you can, then fail").
        var permanentFailures = new List<string>();
        Exception firstRoot = null;

        foreach (var table in tablesToDeliver)
        {
            try
            {
                DeliverTable(context, table, tableDataMap, new List<string>(), delivered, pass2Units, true, pendingArtifacts, deliverySucceeded, appliedByTable[table], lastDeliveries, sharedKeys, addedInPass1, referencedByChanges.Contains(DataDeliveryHelper.GetTableKey(table, platform)) ? deletesLeft : null);
            }
            catch (Exception ex)
            {
                var failedKey = DataDeliveryHelper.GetTableKey(table, context.Platform);
                // Prefer the first recorded failure reason: it is the real root, captured before any
                // connection-poisoning cascade rewrote later attempts into a downstream symptom.
                var root = firstFailureReason.TryGetValue(failedKey, out var r) ? r : ex;
                var detail = lastDeliveries.TryGetValue(failedKey, out var failed)
                    ? RefusalDetail(context, failed, root, ex) + StoredRows(context, failed.TableName)
                    : "";
                var said = lastDeliveries.TryGetValue(failedKey, out var last) ? last.Content.Said(root.Message) : root.Message;
                logError($"    Error delivering {failedKey}: {said}{detail}");
                permanentFailures.Add(failedKey);
                firstRoot ??= root;
            }
        }

        // Insert-only units whose references are filled, held until none of them can be taken back.
        var filled = new List<string>();
        var fillFailed = new List<string>();
        foreach (var (table, index, delivery, deferred) in pass2Units)
        {
            try
            {
                var tableKey = DataDeliveryHelper.GetTableKey(table, platform);
                var variantLabel = !string.IsNullOrWhiteSpace(delivery.VariantName) ? delivery.VariantName : index.ToString(CultureInfo.InvariantCulture);
                var artifactKey = $"{tableKey}#{variantLabel}";
                log($"    Delivering {tableKey}{VariantSuffix(delivery)} (pass 2 - updating deferred FK columns)");

                var schemaOrDb = GetSchemaOrDb(table, context.DatabaseName, platform, context.SchemaName);
                var keyColumns = string.IsNullOrWhiteSpace(delivery.MatchColumns)
                    ? helper.GetKeyColumns(context.Command, schemaOrDb, table.Name)
                    : delivery.MatchColumns;
                var content = ContentOf(tableDataMap, table, index, delivery);
                var update = (delivery.MergeType ?? "").IndexOf("Update", StringComparison.OrdinalIgnoreCase) >= 0;
                var delete = (delivery.MergeType ?? "").IndexOf("Delete", StringComparison.OrdinalIgnoreCase) >= 0;
                var mergeFilter = ResolveMergeFilter(delivery.MergeFilter, context.SchemaName);

                var insertOnly = IsInsertOnly(delivery);
                var mergeScript = insertOnly
                    ? sharedKeys.ContainsKey((table, index)) ? ""
                        : BuildDeferredMergeScript(context, schemaOrDb, table, delivery, content, keyColumns, deferred, AddedRowsTable(tableKey, index), DeferredMergeBuilder.Step.Fill)
                    : Merge(delete);
                string Merge(bool deletes) => helper.BuildMergeScript(context.Command, schemaOrDb, table.Name,
                    content.Data, keyColumns, update, deletes, delivery.MergeDisableTriggers, false, mergeFilter,
                    delivery.MergeDisableRules, delivery.MergeUpdateDescendents, context.PostgreSqlServerVersionNum, context.MySqlServerVersionNum,
                    content.Encoding, content.Columns ?? delivery.Columns);

                if (!context.WhatIf)
                {
                    try
                    {
                        // Then the merge finds these rows as delivered. Otherwise it would refuse them: it does not know that this run added them.
                        if (sharedKeys.TryGetValue((table, index), out var rows)) FillRowsOfSharedKeys(context, table, delivery, schemaOrDb, keyColumns, deferred, AddedRowsTable(tableKey, index), rows);
                        // Empty when the data carries none of the deferred columns: nothing is left to fill.
                        if (mergeScript.Length > 0)
                            try
                            {
                                ExecuteDelivery(context, delivery, schemaOrDb, table.Name, mergeScript);
                            }
                            catch (System.Data.Common.DbException ex) when (delete && referencedByChanges.Contains(tableKey) && IsStillReferenced(ex))
                            {
                                ExecuteDelivery(context, delivery, schemaOrDb, table.Name, Merge(false));
                                deletesLeft.Add((table, index, delivery));
                                continue;
                            }
                        // Recorded here, not after pass 1: until pass 2 lands, the deferred columns are still NULL.
                        if (insertOnly) filled.Add($"{tableKey}{VariantSuffix(delivery)}");
                        else context.RecordDelivery?.Invoke($"{tableKey}{VariantSuffix(delivery)}");
                    }
                    catch (Exception ex)
                    {
                        pendingArtifacts[artifactKey] = WithDeliveryTimeZone(context, delivery, mergeScript);
                        var detail = RefusalDetail(context, new LastDelivery(delivery, schemaOrDb, table.Name, content, keyColumns), ex);
                        var takenBack = insertOnly || sharedKeys.ContainsKey((table, index));
                        logError($"    Error in pass 2 for {tableKey}: {content.Said(ex.Message)}{detail}" + (takenBack || !addedInPass1.Contains((table, index)) ? "" : " The rows pass 1 added are in the table, " +
                                 $"with {string.Join(", ", deferred)} still NULL."));
                        if (insertOnly) fillFailed.Add(tableKey);
                        else if (takenBack) TakeBackAddedRows(context, [(table, index, delivery, deferred)], logError);
                        permanentFailures.Add(tableKey);
                        firstRoot ??= ex;
                    }
                }
            }
            catch (Exception ex)
            {
                logError($"    Error in pass 2 for {DataDeliveryHelper.GetTableKey(table, platform)}: {ex.Message}");
                permanentFailures.Add(DataDeliveryHelper.GetTableKey(table, platform));
                firstRoot ??= ex;
            }
        }

        foreach (var (table, _, delivery, error) in DeleteWhatIsNoLongerReferenced(context, deletesLeft, tableDataMap, pendingArtifacts))
        {
            var tableKey = DataDeliveryHelper.GetTableKey(table, platform);
            logError($"    Error deleting from {tableKey}: {error.Message.TrimEnd('.', '\r', '\n', ' ')}. The rows of {delivery.ContentFile} are stored; none that the file does not have was deleted.");
            permanentFailures.Add(tableKey);
            firstRoot ??= error;
        }

        if (context.WhatIf) ReferencedDeletes.Warn(context, appliedByTable, (table, index, delivery) => ContentOf(tableDataMap, table, index, delivery));

        if (fillFailed.Count > 0) TakeBackAddedRows(context, [.. pass2Units.Where(u => IsInsertOnly(u.Delivery))], logError);
        else filled.ForEach(key => context.RecordDelivery?.Invoke(key));

        // Flush the deferred failure artifacts. Only deliveries that never recovered remain in
        // pendingArtifacts (successful retries removed their entries), so each one is a genuine
        // permanent failure worth a "Failed DataDelivery" artifact — no artifact is left behind for a
        // delivery that failed an early pass but succeeded on retry.
        foreach (var kvp in pendingArtifacts)
            context.WriteResolvedSqlArtifact?.Invoke(kvp.Key, kvp.Value);

        if (permanentFailures.Count > 0)
        {
            var failed = permanentFailures.Distinct().ToList();
            throw new DataDeliveryFailedException(
                $"Data delivery failed for {failed.Count} table(s): {string.Join(", ", failed)}", firstRoot);
        }
    }

    // The tables that a table this run updates or deletes from references: until it is delivered, a row to delete can still be referenced.
    private static HashSet<string> ReferencedByChanges(IEnumerable<IDeliverableTable> changed, Func<string, string> tableNamed, string platform) =>
        [.. changed.SelectMany(t => t.DeliverableForeignKeys.Select(fk => DataDeliveryHelper.ReferencedTable(fk, tableNamed, platform))
            .Where(r => r != null && r != DataDeliveryHelper.GetTableKey(t, platform)))];

    // The deletes run in rounds, for as long as one of them succeeds: a chain of references is undone from its end.
    private static List<(IDeliverableTable Table, int Index, DataDelivery Delivery, Exception Error)> DeleteWhatIsNoLongerReferenced(DataDeliveryContext context,
        List<(IDeliverableTable Table, int Index, DataDelivery Delivery)> deletesLeft, Dictionary<(IDeliverableTable Table, int Index), DeliveryContent> tableDataMap, Dictionary<string, string> pendingArtifacts)
    {
        var failed = deletesLeft.Select(d => (d.Table, d.Index, d.Delivery, Error: (Exception)null)).ToList();
        for (var before = -1; failed.Count > 0 && failed.Count != before;)
        {
            before = failed.Count;
            var left = new List<(IDeliverableTable, int, DataDelivery, Exception)>();
            foreach (var (table, index, delivery, _) in failed)
            {
                var tableKey = DataDeliveryHelper.GetTableKey(table, context.Platform);
                var schemaOrDb = GetSchemaOrDb(table, context.DatabaseName, context.Platform, context.SchemaName);
                var content = ContentOf(tableDataMap, table, index, delivery);
                var keyColumns = string.IsNullOrWhiteSpace(delivery.MatchColumns) ? context.ScriptHelper.GetKeyColumns(context.Command, schemaOrDb, table.Name) : delivery.MatchColumns;
                context.ProgressLog?.Invoke($"    Delivering {tableKey}{VariantSuffix(delivery)} (deleting the rows that were still referenced)");
                var script = context.ScriptHelper.BuildMergeScript(context.Command, schemaOrDb, table.Name, content.Data, keyColumns, (delivery.MergeType ?? "").Contains("Update", StringComparison.OrdinalIgnoreCase), true,
                    delivery.MergeDisableTriggers, false, ResolveMergeFilter(delivery.MergeFilter, context.SchemaName), delivery.MergeDisableRules, delivery.MergeUpdateDescendents,
                    context.PostgreSqlServerVersionNum, context.MySqlServerVersionNum, content.Encoding, content.Columns ?? delivery.Columns);
                var artifactKey = $"{tableKey}#{(!string.IsNullOrWhiteSpace(delivery.VariantName) ? delivery.VariantName : index.ToString(CultureInfo.InvariantCulture))}";
                try
                {
                    ExecuteDelivery(context, delivery, schemaOrDb, table.Name, script);
                    pendingArtifacts.Remove(artifactKey);
                    context.RecordDelivery?.Invoke($"{tableKey}{VariantSuffix(delivery)}");
                }
                catch (System.Data.Common.DbException ex) { Left(ex); }
                catch (InvalidOperationException ex) { Left(ex); }

                void Left(Exception error)
                {
                    pendingArtifacts[artifactKey] = WithDeliveryTimeZone(context, delivery, script);
                    left.Add((table, index, delivery, error));
                }
            }
            failed = left;
        }
        return failed;
    }

    // The server refused a delete because another row references the one to delete.
    private static bool IsStillReferenced(Exception error)
    {
        for (var e = error; e != null; e = e.InnerException)
            if (e is Microsoft.Data.SqlClient.SqlException { Number: 547 } or Npgsql.PostgresException { SqlState: "23503" or "23001" } or MySqlConnector.MySqlException { Number: 1451 or 1217 }) return true;
        return false;
    }

    private static readonly Regex PostGisType = new(@"\b(geometry|geography)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool Updates(DataDelivery delivery) => (delivery.MergeType ?? "").Contains("Update", StringComparison.OrdinalIgnoreCase);

    internal static bool Deletes(DataDelivery delivery) => (delivery.MergeType ?? "").Contains("Delete", StringComparison.OrdinalIgnoreCase);

    private static string MatchProblem(DataDeliveryContext context, IDeliverableTable table, DataDelivery delivery, bool onServer)
    {
        var platform = Enum.Parse<Platform>(context.Platform, ignoreCase: true);
        var schemaOrDb = GetSchemaOrDb(table, context.DatabaseName, context.Platform, context.SchemaName);
        var keys = !string.IsNullOrWhiteSpace(delivery.MatchColumns) ? delivery.MatchColumns
            : onServer ? context.ScriptHelper?.GetKeyColumns(context.Command, schemaOrDb, table.Name) : null;
        if (string.IsNullOrWhiteSpace(keys)) return null;
        var types = onServer ? MatchColumnTypes.OnServer(platform, context.Command, schemaOrDb, table.Name) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return MatchColumnTypes.Problem(platform, RowNeeds.Columns(keys, platform), context.WhatIf ? MatchColumnTypes.ForPreview(platform, table.DeliverableColumns, types) : types);
    }

    // For an update. Rows of the table that are the same in every delivered column are still updated together.
    private static (string Content, string Warning, bool Alone, List<object[]> Keys)? OneRowForSeveral(DataDeliveryContext context, IDeliverableTable table, DataDelivery delivery, RowNeeds needs, string content,
        List<string> columns, List<(object[] Key, long Rows)> heldTwice)
    {
        if (!Updates(delivery) || !DeliveredContent.NamesSeveralRows(content, IsXml(delivery), columns, heldTwice)) return null;
        var platform = Enum.Parse<Platform>(context.Platform, ignoreCase: true);
        var schemaOrDb = GetSchemaOrDb(table, context.DatabaseName, context.Platform, context.SchemaName);
        var updated = MergeScriptHelper.GetUpdatedColumns(platform, context.Command, schemaOrDb, table.Name, columns, IsXml(delivery) ? MergeScriptHelper.GetXmlDataKeys(content) : MergeScriptHelper.GetJsonDataKeys(content));
        return DeliveredContent.WithRowsTwice(content, IsXml(delivery), columns, needs.KeysOfSeveralRows(platform, context.Command, schemaOrDb, table.Name, columns, delivery.MergeUpdateDescendents, updated));
    }

    // The match columns, and their values that more than one row of the table has. Asked once for an update and a delete: it reads the whole table.
    private static (List<string> Columns, List<(object[] Key, long Rows)> Held) KeysHeldTwice(DataDeliveryContext context, IDeliverableTable table, DataDelivery delivery, RowNeeds needs)
    {
        if (context.Command == null || !(Updates(delivery) || Deletes(delivery)) || MatchedBy(context, table, delivery, needs) is not { } keys) return ([], []);
        var platform = Enum.Parse<Platform>(context.Platform, ignoreCase: true);
        var columns = RowNeeds.Columns(keys, platform);
        return (columns, needs.KeysOfSeveralRows(platform, context.Command, GetSchemaOrDb(table, context.DatabaseName, context.Platform, context.SchemaName), table.Name, columns, delivery.MergeUpdateDescendents));
    }

    // The match columns of a table that is there, or null where no two of its rows can have the same.
    private static string MatchedBy(DataDeliveryContext context, IDeliverableTable table, DataDelivery delivery, RowNeeds needs)
    {
        if (!needs.Exists) return null;
        var platform = Enum.Parse<Platform>(context.Platform, ignoreCase: true);
        var schemaOrDb = GetSchemaOrDb(table, context.DatabaseName, context.Platform, context.SchemaName);
        var named = !string.IsNullOrWhiteSpace(delivery.MatchColumns);
        var keys = named ? delivery.MatchColumns : context.ScriptHelper?.GetKeyColumns(context.Command, schemaOrDb, table.Name);
        // A key that is not named is the table's unique one, which only NULLs can repeat.
        return !named && RowNeeds.Columns(keys, platform).All(needs.NotNull.Contains) ? null : keys;
    }

    private static RowNeeds NeedsOf(DataDeliveryContext context, IDeliverableTable table, DataDelivery delivery, string content)
    {
        var platform = Enum.Parse<Platform>(context.Platform, ignoreCase: true);
        var schemaOrDb = GetSchemaOrDb(table, context.DatabaseName, context.Platform, context.SchemaName);
        var needs = RowNeeds.OnServer(platform, context.Command, schemaOrDb, table.Name, () =>
        {
            var keys = string.IsNullOrWhiteSpace(delivery.MatchColumns) ? context.ScriptHelper?.GetKeyColumns(context.Command, schemaOrDb, table.Name) : delivery.MatchColumns;
            // Without its key in the data, a MySQL delivery finds rows by another unique index the data has whole.
            var instead = platform.GetBasePlatform() != Platform.MySQL ? null
                : MergeScriptHelper.KeysMatchedByMySql(context.Command, schemaOrDb, table.Name, keys, content, IsXml(delivery), delivery.Columns);
            return [.. RowNeeds.Columns(keys, platform).Union(RowNeeds.Columns(instead, platform), StringComparer.OrdinalIgnoreCase)];
        });
        if (!context.WhatIf || context.Command == null) return needs;
        if (needs.Exists) return needs.ForPreview(platform, table.DeliverableColumns);
        var declared = (table is PostgreSqlStoredTable stored ? stored.Declared : table) as Table;
        if (declared != null && DeclaredRowNeeds.Of(platform, declared, delivery.MatchColumns, IsXml(delivery) ? null : MergeScriptHelper.GetJsonDataKeys(content)) is { } asDeclared) return asDeclared;
        (context.WarningLog ?? context.ProgressLog)?.Invoke($"    {DataDeliveryHelper.GetTableKey(table, context.Platform)}: Content file '{delivery.ContentFile}' is not checked for rows without their key: " +
            "the table is not in the database yet, and its file does not say for certain which columns the rows are matched by. The deploy checks it. Name them in MatchColumns to have the preview check them too.");
        return needs;
    }

    // Only a table with references needs them; a key read from the server costs a query.
    private static List<string> MatchColumnNames(DataDeliveryContext context, IDeliverableTable table, IEnumerable<(DataDelivery Delivery, DeliveryContent Content)> deliveries)
    {
        if (!table.DeliverableForeignKeys.Any()) return [];
        var platform = Enum.Parse<Platform>(context.Platform, ignoreCase: true);
        var reads = !context.WhatIf && context.Command != null;
        var schemaOrDb = reads ? GetSchemaOrDb(table, context.DatabaseName, context.Platform, context.SchemaName) : "";
        return deliveries.Select(d =>
            {
                var keys = !string.IsNullOrWhiteSpace(d.Delivery.MatchColumns) ? d.Delivery.MatchColumns
                    : reads ? context.ScriptHelper.GetKeyColumns(context.Command, schemaOrDb, table.Name) : "";
                return reads && platform.GetBasePlatform() == Platform.MySQL
                    ? MergeScriptHelper.KeysMatchedByMySql(context.Command, schemaOrDb, table.Name, keys, d.Content.Data, IsXml(d.Delivery), d.Delivery.Columns)
                    : keys;
            })
            .SelectMany(keys => Identifier.SplitDelimitedList(keys ?? "", platform))
            .Select(k => Identifier.Unwrap(k.Trim().TrimStart('*').Trim(), platform)).ToList();
    }

    private void DeliverTable(DataDeliveryContext context, IDeliverableTable table,
        Dictionary<(IDeliverableTable Table, int Index), DeliveryContent> tableDataMap, List<string> deferredColumns,
        HashSet<string> delivered,
        List<(IDeliverableTable Table, int Index, DataDelivery Delivery, List<string> DeferredColumns)> pass2Units,
        bool isCircularFallback, Dictionary<string, string> pendingArtifacts, HashSet<string> deliverySucceeded,
        List<(int Index, DataDelivery Delivery)> appliedDeliveries, Dictionary<string, LastDelivery> lastDeliveries,
        Dictionary<(IDeliverableTable Table, int Index), RowsBySharedKey> sharedKeys, HashSet<(IDeliverableTable Table, int Index)> addedInPass1,
        List<(IDeliverableTable Table, int Index, DataDelivery Delivery)> deletesLeft)
    {
        var platform = context.Platform;
        var helper = context.ScriptHelper;
        var log = context.ProgressLog ?? (_ => { });
        var tableKey = DataDeliveryHelper.GetTableKey(table, platform);
        var schemaOrDb = GetSchemaOrDb(table, context.DatabaseName, platform, context.SchemaName);

        if (context.WhatIf)
        {
            foreach (var (index, delivery) in appliedDeliveries)
            {
                var content = ContentOf(tableDataMap, table, index, delivery);
                ContentKeys.Align(content.Data, string.Equals(content.Encoding, "Xml", StringComparison.OrdinalIgnoreCase), PreviewColumns(context, table, schemaOrDb), tableKey);
                WarnOfTwoRowsOfOneKey(context, table, delivery, content, schemaOrDb, tableKey);
                log($"    Would DELIVER: {tableKey}{VariantSuffix(delivery)}");
                context.RecordDelivery?.Invoke($"{tableKey}{VariantSuffix(delivery)}");
            }
            delivered.Add(tableKey);
            return;
        }

        foreach (var (index, delivery) in appliedDeliveries)
        {
            var variantLabel = !string.IsNullOrWhiteSpace(delivery.VariantName) ? delivery.VariantName : index.ToString(CultureInfo.InvariantCulture);
            var artifactKey = $"{tableKey}#{variantLabel}";
            var deliveryKey = $"{tableKey}#{index}";

            if (deliverySucceeded.Contains(deliveryKey))
                continue; // already delivered on a prior attempt of this table; don't re-run an idempotent sibling

            var keyColumns = string.IsNullOrWhiteSpace(delivery.MatchColumns)
                ? helper.GetKeyColumns(context.Command, schemaOrDb, table.Name)
                : delivery.MatchColumns;
            var content = ContentOf(tableDataMap, table, index, delivery);
            lastDeliveries[tableKey] = new LastDelivery(delivery, schemaOrDb, table.Name, content, keyColumns);

            if (deferredColumns.Count > 0 && !isCircularFallback)
            {
                log($"    Delivering {tableKey}{VariantSuffix(delivery)}{content.Note} (pass 1 - deferred columns as NULL){Retry(pendingArtifacts, artifactKey)}");

                var rows = SharedKeysOf(context, table, delivery, content, schemaOrDb, keyColumns, deferredColumns);
                var addedRows = rows != null || IsInsertOnly(delivery) ? AddedRowsTable(tableKey, index) : null;
                var mergeScript = BuildDeferredMergeScript(context, schemaOrDb, table, delivery, content, keyColumns, deferredColumns, addedRows,
                    rows == null ? DeferredMergeBuilder.Step.Add : DeferredMergeBuilder.Step.NoteKeys);

                var before = addedRows == null ? RowsIn(context, schemaOrDb, table.Name) : null;
                try
                {
                    if (addedRows != null && string.Equals(platform, "SqlServer", StringComparison.OrdinalIgnoreCase))
                        Run(context, DeferredMergeBuilder.BuildAddedRowsTableSqlServer(schemaOrDb, table.Name, keyColumns, AddedRowsTable(tableKey, index)));
                    ExecuteDelivery(context, delivery, schemaOrDb, table.Name, mergeScript);
                    if (rows?.AllButAlike is { Data: not null } first)
                    {
                        mergeScript = BuildDeferredMergeScript(context, schemaOrDb, table, delivery, first, keyColumns, deferredColumns, addedRows, DeferredMergeBuilder.Step.AddNoted);
                        ExecuteDelivery(context, delivery, schemaOrDb, table.Name, mergeScript);
                    }
                    if (rows != null) sharedKeys[(table, index)] = rows;
                }
                catch
                {
                    pendingArtifacts[artifactKey] = WithDeliveryTimeZone(context, delivery, mergeScript);   // defer; flushed only if it never recovers
                    throw;
                }

                pendingArtifacts.Remove(artifactKey);   // pass-1 succeeded — clear any earlier deferred artifact
                if (before < RowsIn(context, schemaOrDb, table.Name)) addedInPass1.Add((table, index));
                pass2Units.Add((table, index, delivery, deferredColumns));
                deliverySucceeded.Add(deliveryKey);
            }
            else
            {
                log($"    Delivering {tableKey}{VariantSuffix(delivery)}{content.Note}{Retry(pendingArtifacts, artifactKey)}");
                var update = (delivery.MergeType ?? "").IndexOf("Update", StringComparison.OrdinalIgnoreCase) >= 0;
                var delete = (delivery.MergeType ?? "").IndexOf("Delete", StringComparison.OrdinalIgnoreCase) >= 0;
                var mergeFilter = ResolveMergeFilter(delivery.MergeFilter, context.SchemaName);
                var mergeScript = Merge(delete);
                string Merge(bool deletes) => helper.BuildMergeScript(context.Command, schemaOrDb, table.Name,
                    content.Data, keyColumns, update, deletes, delivery.MergeDisableTriggers, false, mergeFilter,
                    delivery.MergeDisableRules, delivery.MergeUpdateDescendents, context.PostgreSqlServerVersionNum, context.MySqlServerVersionNum,
                    content.Encoding, content.Columns ?? delivery.Columns);

                try
                {
                    ExecuteDelivery(context, delivery, schemaOrDb, table.Name, mergeScript);
                }
                // A row to delete is still referenced, and the table that references it is delivered too, maybe after this one.
                catch (System.Data.Common.DbException ex) when (delete && deletesLeft != null && IsStillReferenced(ex))
                {
                    // Written out only if the rows are refused as well.
                    pendingArtifacts[artifactKey] = WithDeliveryTimeZone(context, delivery, mergeScript);
                    ExecuteDelivery(context, delivery, schemaOrDb, table.Name, Merge(false));
                    pendingArtifacts.Remove(artifactKey);
                    deliverySucceeded.Add(deliveryKey);
                    deletesLeft.Add((table, index, delivery));
                    continue;
                }
                catch
                {
                    pendingArtifacts[artifactKey] = WithDeliveryTimeZone(context, delivery, mergeScript);   // defer; flushed only if it never recovers
                    throw;
                }
                pendingArtifacts.Remove(artifactKey);   // delivery succeeded — clear any earlier deferred artifact
                deliverySucceeded.Add(deliveryKey);
                context.RecordDelivery?.Invoke($"{tableKey}{VariantSuffix(delivery)}");
            }
        }

        delivered.Add(tableKey);
    }

    // The deploy's script makes this check before it changes a row, so the preview runs that part of the script. Rows that are not
    // comparable with the table as it is now, because the run changes the table first, are left to the deploy.
    private static void WarnOfTwoRowsOfOneKey(DataDeliveryContext context, IDeliverableTable table, DataDelivery delivery, DeliveryContent content, string schemaOrDb, string tableKey)
    {
        if (context.Command == null || (delivery.MergeType ?? "").IndexOf("Update", StringComparison.OrdinalIgnoreCase) < 0) return;
        var platform = Enum.Parse<Platform>(context.Platform, ignoreCase: true);
        if (ContentKeys.ColumnNames(platform, context.Command, schemaOrDb, table.Name).Count == 0) return;   // a new table holds no row
        var keyColumns = string.IsNullOrWhiteSpace(delivery.MatchColumns) ? context.ScriptHelper.GetKeyColumns(context.Command, schemaOrDb, table.Name) : delivery.MatchColumns;
        string refused;
        try
        {
            using var zone = PinsTimeZone(context, delivery) ? MySqlSessionSettings.UseTimeZone(context.Command, delivery.TimeZone) : null;
            refused = MergeScriptHelper.TwoRowsOfOneKey(platform, context.Command, context.ScriptHelper.BuildMergeScript(context.Command, schemaOrDb, table.Name, content.Data, keyColumns,
                mergeUpdate: true, mergeDelete: false, disableTriggers: false, tokenizeScripts: false, mergeFilter: null, disableRules: false, delivery.MergeUpdateDescendents,
                context.PostgreSqlServerVersionNum, context.MySqlServerVersionNum, content.Encoding, content.Columns ?? delivery.Columns));
        }
        catch (SystemException ex) when (ex is System.Data.Common.DbException or InvalidOperationException or System.Data.DataException)
        {
            if (DeliveredContent.RepeatsAKey(content.Data, string.Equals(content.Encoding, "Xml", StringComparison.OrdinalIgnoreCase), RowNeeds.Columns(keyColumns, platform)))
                (context.WarningLog ?? context.ProgressLog)?.Invoke($"    {tableKey}: Content file '{delivery.ContentFile}' has two rows with one match key, and they cannot be compared with the table as it is now ({ex.Message}). The deploy checks them.");
            return;
        }
        if (refused == null) return;
        var warning = MergeScriptHelper.TheDeployWouldFail(content.Said(refused));
        (context.WarningLog ?? context.ProgressLog)?.Invoke($"    {tableKey}: {warning}");
        context.RecordWouldFail?.Invoke(tableKey, warning[MergeScriptHelper.WouldFailWarning.Length..]);
    }

    // The deploy's own statements refuse them, by the column as the run has made it.
    private static void WarnOfLostCharacters(DataDeliveryContext context, IDeliverableTable table, DataDelivery delivery, RowNeeds needs, string contentPath, string content)
    {
        var platform = Enum.Parse<Platform>(context.Platform, ignoreCase: true);
        if (LostCharacters.Problem(platform, context.Command, GetSchemaOrDb(table, context.DatabaseName, context.Platform, context.SchemaName), table.Name, content, IsXml(delivery), written: null,
                [.. needs.Match], !IsInsertOnly(delivery), needs.Exists, table.DeliverableColumns) is not { } lost) return;
        var tableKey = DataDeliveryHelper.GetTableKey(table, context.Platform);
        var warning = MergeScriptHelper.TheDeployWouldFail($"Content file '{contentPath}' {lost}");
        (context.WarningLog ?? context.ProgressLog)?.Invoke($"    {tableKey}: {warning}");
        context.RecordWouldFail?.Invoke(tableKey, warning[MergeScriptHelper.WouldFailWarning.Length..]);
    }

    // The columns the deploy would deliver to: as the package declares them, which is how the table step leaves them, with
    // any the table has beside those.
    private static List<string> PreviewColumns(DataDeliveryContext context, IDeliverableTable table, string schemaOrDb)
    {
        var platform = Enum.Parse<Platform>(context.Platform, ignoreCase: true);
        var columns = (table.DeliverableColumns ?? []).Select(c => Identifier.Unwrap(c.Name.Trim(), platform)).ToList();
        if (context.Command == null) return columns;
        var onServer = ContentKeys.ColumnNames(platform, context.Command, schemaOrDb, table.Name);
        if (onServer.Count == 0 && platform == Platform.SqlServer && !CodePageKeeps(context.Command, table.Name)) ContentKeys.RefuseNoColumn(platform, null, onServer, table.Name);
        columns.AddRange(onServer.Where(c => !columns.Contains(c, StringComparer.InvariantCultureIgnoreCase)).ToList());
        return columns;
    }

    // A table that is not there yet is created by the deploy, under the name the database's code page makes of the declared one.
    private static bool CodePageKeeps(System.Data.IDbCommand command, string tableName)
    {
        MergeScriptHelper.BindIdentifierParameters(command, ("@table", Identifier.Unwrap(tableName.Trim(), Platform.SqlServer)));
        command.CommandText = "SELECT CASE WHEN CAST(@table AS VARCHAR(256)) = @table THEN 1 ELSE 0 END";
        var kept = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
        command.Parameters.Clear();
        return kept;
    }

    // A delivery that records the zone its data was extracted in runs in that zone, so its TIMESTAMP values arrive as
    // they were read. MySQL family only: the other engines' zone-aware types carry their offset in the value.
    internal static bool PinsTimeZone(DataDeliveryContext context, DataDelivery delivery) =>
        !string.IsNullOrEmpty(delivery.TimeZone) && string.Equals(context.Platform, "MySQL", StringComparison.OrdinalIgnoreCase);

    // One delivery is one transaction: a refused row leaves none of the delivery's rows behind. SQL Server's MERGE and
    // PostgreSQL's script are that already; on MySQL and MariaDB the update, the insert and the delete are statements of
    // their own. What an aborted SQL Server batch leaves on the session is put back, or it would fail the next table.
    private static void ExecuteDelivery(DataDeliveryContext context, DataDelivery delivery, string schemaOrDb, string tableName, string script)
    {
        using var zone = PinsTimeZone(context, delivery) && context.Command != null
            ? MySqlSessionSettings.UseTimeZone(context.Command, delivery.TimeZone)
            : null;
        var isMySql = string.Equals(context.Platform, "MySQL", StringComparison.OrdinalIgnoreCase);
        var delivered = false;
        try
        {
            if (isMySql) Run(context, "START TRANSACTION");
            context.ExecuteScript?.Invoke(tableName, script);
            if (isMySql) Run(context, "COMMIT");
            delivered = true;
            if (script.Contains(MergeScriptHelper.HeldAsTextRows, StringComparison.Ordinal)) ReportHeldAsText(context, tableName);
        }
        catch (System.Data.Common.DbException ex) when (isMySql && MergeScriptHelper.InOwnWords(ex, Platform.MySQL, [script], $"`{schemaOrDb}`.`{tableName}`") is InvalidOperationException told)
        {
            throw told;
        }
        finally
        {
            if (!delivered && isMySql) TryRun(context, "ROLLBACK");
            else if (!delivered && string.Equals(context.Platform, "SqlServer", StringComparison.OrdinalIgnoreCase))
            {
                var target = $"[{Identifier.EscapeDelimited(Identifier.Unwrap(schemaOrDb.Trim(), Platform.SqlServer), Platform.SqlServer)}]." +
                             $"[{Identifier.EscapeDelimited(Identifier.Unwrap(tableName.Trim(), Platform.SqlServer), Platform.SqlServer)}]";
                TryRun(context, "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION");
                TryRun(context, $"IF OBJECTPROPERTY(OBJECT_ID(N'{target.Replace("'", "''")}'), 'TableHasIdentity') = 1 SET IDENTITY_INSERT {target} OFF");
            }
        }
    }

    // The rows may also hold a real change from a value to the string of its text, which cannot be told apart, so they are counted.
    private static void ReportHeldAsText(DataDeliveryContext context, string tableName)
    {
        if (context.Command == null) return;
        context.Command.Parameters?.Clear();
        context.Command.CommandText = $"SELECT {MergeScriptHelper.HeldAsTextRows}";
        var rows = Convert.ToInt64(context.Command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (rows > 0)
            context.ProgressLog?.Invoke($"      {tableName}: {rows} {(rows == 1 ? "row keeps" : "rows keep")} a JSON value that the content file holds as a string of its text, " +
                                        "as an earlier DataTongs wrote it on MariaDB. Extract the table again so that the file holds the value itself.");
    }

    private static void Run(DataDeliveryContext context, string sql)
    {
        if (context.Command == null) return;
        context.Command.Parameters?.Clear();
        context.Command.CommandText = sql;
        context.Command.ExecuteNonQuery();
    }

    // For after a failure, where the connection may be gone and the failure is what must be reported.
    private static void TryRun(DataDeliveryContext context, string sql)
    {
        try { Run(context, sql); }
        catch (System.Data.Common.DbException) { /* the delivery's own error follows */ }
        catch (InvalidOperationException) { /* the delivery's own error follows */ }
    }

    // Only for what a failure says, so a count that is refused is no failure of its own.
    private static long? RowsIn(DataDeliveryContext context, string schemaOrDb, string tableName)
    {
        if (context.Command == null) return null;
        var platform = Enum.Parse<Platform>(context.Platform, ignoreCase: true);
        string Name(string name) => RowNeeds.Quoted(platform, Identifier.Unwrap(name.Trim(), platform));
        try
        {
            context.Command.Parameters?.Clear();
            context.Command.CommandText = $"SELECT COUNT(*) FROM {Name(schemaOrDb)}.{Name(tableName)}";
            return Convert.ToInt64(context.Command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        catch (System.Data.Common.DbException) { return null; }
    }

    private sealed record LastDelivery(DataDelivery Delivery, string SchemaOrDb, string TableName, DeliveryContent Content, string KeyColumns);

    // Tried without the delivery's delete half: a try on part of the rows would delete the rest.
    private static string RefusalDetail(DataDeliveryContext context, LastDelivery failed, params Exception[] errors)
    {
        if (context.Command == null || errors.All(e => e is not (System.Data.Common.DbException or InvalidOperationException)) || NotTransactional(context, failed.TableName) != null) return "";
        var isXml = string.Equals(failed.Content.Encoding, "Xml", StringComparison.OrdinalIgnoreCase);
        var delivery = failed.Delivery;
        var update = (delivery.MergeType ?? "").IndexOf("Update", StringComparison.OrdinalIgnoreCase) >= 0;
        using var zone = PinsTimeZone(context, delivery) ? MySqlSessionSettings.UseTimeZone(context.Command, delivery.TimeZone) : null;
        var refused = new RefusedRow(context.Command, Enum.Parse<Platform>(context.Platform, ignoreCase: true), rows =>
            context.ScriptHelper.BuildMergeScript(context.Command, failed.SchemaOrDb, failed.TableName,
                isXml ? MergeScriptHelper.JsonPayloadToXml(rows) : rows, failed.KeyColumns, update, false, delivery.MergeDisableTriggers, false, null,
                delivery.MergeDisableRules, delivery.MergeUpdateDescendents, context.PostgreSqlServerVersionNum, context.MySqlServerVersionNum,
                failed.Content.Encoding, failed.Content.Columns ?? delivery.Columns), errors);
        try
        {
            var json = isXml ? MergeScriptHelper.XmlPayloadToJson(failed.Content.Data) : JsonText.Minify(failed.Content.Data);
            return refused.Describe(MergeScriptHelper.SplitJsonArrayRows(json), failed.KeyColumns)
                   + (errors.Any(e => e.Message.Contains(MergeScriptHelper.TwoRows, StringComparison.OrdinalIgnoreCase)) ? MergeScriptHelper.TellThemApart : "");
        }
        // The content itself cannot be read, which is the error already reported.
        catch (Newtonsoft.Json.JsonException) { return ""; }
        catch (System.Xml.XmlException) { return ""; }
    }

    private static string StoredRows(DataDeliveryContext context, string tableName) =>
        NotTransactional(context, tableName) is { } engine
            ? $" The table's engine, {engine}, has no transactions, so rows delivered before the refused one are stored."
            : " None of this delivery's rows were stored.";

    // The storage engine of a MySQL or MariaDB table that cannot roll back, or null.
    private static string NotTransactional(DataDeliveryContext context, string tableName)
    {
        if (context.Command == null || !string.Equals(context.Platform, "MySQL", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            context.Command.Parameters?.Clear();
            context.Command.CommandText = "SELECT t.ENGINE FROM INFORMATION_SCHEMA.TABLES t JOIN INFORMATION_SCHEMA.ENGINES e ON e.ENGINE = t.ENGINE " +
                                          "WHERE t.TABLE_SCHEMA = DATABASE() AND e.TRANSACTIONS = 'NO' AND t.TABLE_NAME = " +
                                          $"'{Identifier.Unwrap(tableName.Trim(), Platform.MySQL).Replace("\\", "\\\\").Replace("'", "''")}'";
            return context.Command.ExecuteScalar() as string;
        }
        catch (System.Data.Common.DbException) { return null; }
    }

    private static string WithDeliveryTimeZone(DataDeliveryContext context, DataDelivery delivery, string script) =>
        PinsTimeZone(context, delivery) ? MySqlSessionSettings.WithTimeZone(script, delivery.TimeZone) : script;

    // A delivery's content as read, and the encoding it is delivered in, which differs from the declared one when a JSON
    // delivery was converted to XML for a target below compatibility level 130.
    // Xml leaves out a NULL, so there Columns names every column the JSON held.
    internal readonly record struct DeliveryContent(string Data, string Encoding, string Note = "", string Columns = null, string OneForSeveral = "")
    {
        // A row that names several of the table's is delivered twice, and the refusal of two rows of one key is its own.
        internal string Said(string message) =>
            string.IsNullOrEmpty(OneForSeveral) ? message : message.Replace("Two rows of the data would change the same row of", OneForSeveral, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsXml(DataDelivery delivery) =>
        string.Equals(delivery.ContentEncoding, "Xml", StringComparison.OrdinalIgnoreCase);

    // Before 10.4.3 MariaDB shows a JSON column as LONGTEXT, and a string delivered to it lost its quotes, which left text that is not JSON.
    private static string WithJsonStrings(DataDeliveryContext context, IDeliverableTable table, DataDelivery delivery, string content)
    {
        if (context.WhatIf || context.Command == null || context.MySqlServerVersionNum > 1004 || !MergeScriptHelper.IsMariaDbVersionNum(context.MySqlServerVersionNum)) return content;
        var declared = (table.DeliverableColumns ?? []).Where(c => string.Equals(c.DataType?.Trim(), "JSON", StringComparison.OrdinalIgnoreCase))
            .Select(c => Identifier.Unwrap(c.Name.Trim(), Platform.MySQL)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (declared.Count == 0) return content;
        declared.ExceptWith(MergeScriptHelper.JsonColumnNames(Platform.MySQL, context.Command, GetSchemaOrDb(table, context.DatabaseName, context.Platform, context.SchemaName), table.Name));
        return MergeScriptHelper.QuoteBareJsonStrings(content, IsXml(delivery), declared);
    }

    private static DeliveryContent ContentOf(Dictionary<(IDeliverableTable Table, int Index), DeliveryContent> tableDataMap,
        IDeliverableTable table, int index, DataDelivery delivery) =>
        tableDataMap.TryGetValue((table, index), out var content) ? content : new DeliveryContent("", delivery.ContentEncoding ?? "Json");

    internal static string BuildDeferredMergeScript(DataDeliveryContext context, string schemaOrDb,
        IDeliverableTable table, DataDelivery delivery, DeliveryContent content, string keyColumns, List<string> deferredColumns,
        string addedRows = null, DeferredMergeBuilder.Step step = DeferredMergeBuilder.Step.Add)
    {
        return DeferredMergeBuilder.Build(context.ScriptHelper, context.Command, context.Platform,
            schemaOrDb, table.Name, content.Data, keyColumns,
            delivery.MergeDisableTriggers, deferredColumns,
            delivery.MergeDisableRules, delivery.MergeUpdateDescendents,
            context.PostgreSqlServerVersionNum, content.Encoding, addedRows, step, content.Columns ?? delivery.Columns);
    }

    private sealed record RowsBySharedKey(DeliveryContent Own, DeliveryContent Shared, DeliveryContent Alike, DeliveryContent AllButAlike);

    // Added without its reference, a row is found again by its key, which two rows of one key share.
    private static RowsBySharedKey SharedKeysOf(DataDeliveryContext context, IDeliverableTable table, DataDelivery delivery, DeliveryContent content, string schemaOrDb, string keyColumns, List<string> deferred)
    {
        if (content.Data == null) return null;
        var platform = Enum.Parse<Platform>(context.Platform, ignoreCase: true);
        var isXml = string.Equals(content.Encoding, "Xml", StringComparison.OrdinalIgnoreCase);
        var keys = platform.GetBasePlatform() == Platform.MySQL
            ? MergeScriptHelper.KeysMatchedByMySql(context.Command, schemaOrDb, table.Name, keyColumns, content.Data, isXml, delivery.Columns)
            : keyColumns;
        if (DeliveredContent.BySharedKey(content.Data, isXml, RowNeeds.Columns(keys, platform), deferred) is not { } parts) return null;
        // A column that only the rows of one part have is a column of the others too, NULL in each.
        var columns = string.Join(",", MergeScriptHelper.DeclaredColumnNames(content.Columns ?? delivery.Columns ?? "", platform)
            .Union(isXml ? MergeScriptHelper.GetXmlDataKeys(content.Data) : MergeScriptHelper.GetJsonDataKeys(content.Data)).Select(c => Quoted(c, platform)));
        DeliveryContent Part(string data) => content with { Data = data, Columns = columns };
        return new RowsBySharedKey(Part(parts.Own), Part(parts.Shared), Part(parts.Alike), Part(parts.AllButAlike));
    }

    private static string Quoted(string name, Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => $"[{Identifier.EscapeDelimited(name, Platform.SqlServer)}]",
        Platform.PostgreSQL => $"\"{Identifier.EscapeDelimited(name, Platform.PostgreSQL)}\"",
        _ => $"`{Identifier.EscapeDelimited(name, Platform.MySQL)}`"
    };

    // The rows alike in all but their references go in now, whole. Another table's rows could not need them earlier: they are alike in
    // the columns a reference could name, which are unique. Only InnoDB takes a reference to a column that is not; then such a row
    // of the same table finds them here, before its reference is filled.
    private static void FillRowsOfSharedKeys(DataDeliveryContext context, IDeliverableTable table, DataDelivery delivery, string schemaOrDb, string keyColumns, List<string> deferred, string addedRows, RowsBySharedKey rows)
    {
        foreach (var (part, references, step) in new[] { (rows.Alike, [], DeferredMergeBuilder.Step.AddNoted), (rows.Own, deferred, DeferredMergeBuilder.Step.Fill), (rows.Shared, deferred, DeferredMergeBuilder.Step.FillByAllValues) })
            if (part.Data != null && BuildDeferredMergeScript(context, schemaOrDb, table, delivery, part, keyColumns, references, addedRows, step) is { Length: > 0 } script)
                ExecuteDelivery(context, delivery, schemaOrDb, table.Name, script);
    }

    private static bool IsInsertOnly(DataDelivery delivery) =>
        (delivery.MergeType ?? "").IndexOf("Update", StringComparison.OrdinalIgnoreCase) < 0 && (delivery.MergeType ?? "").IndexOf("Delete", StringComparison.OrdinalIgnoreCase) < 0;

    // One name per delivery; the hash keeps it inside every engine's name length.
    private static string AddedRowsTable(string tableKey, int index) =>
        "_ss_added_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{tableKey}#{index}")), 0, 8);

    // A refused reference is as much a refused row as any other, so nothing the insert-only deliveries added stays: the next
    // deploy would find the rows there and leave their references NULL for good. Rows that reference each other go together.
    private static void TakeBackAddedRows(DataDeliveryContext context, List<(IDeliverableTable Table, int Index, DataDelivery Delivery, List<string> DeferredColumns)> units, Action<string> logError)
    {
        var names = string.Join(", ", units.Select(u => DataDeliveryHelper.GetTableKey(u.Table, context.Platform)).Distinct());
        void NotTakenBack(Exception ex) => logError($"    The rows this deploy added to {names} could not be taken back ({ex.Message}). They are stored with " +
            $"{string.Join(", ", units.SelectMany(u => u.DeferredColumns).Distinct())} NULL where it was not filled. The next deploy will not fill them: set the column, or delete the rows and deploy again.");
        try
        {
            var script = DeferredMergeBuilder.BuildTakeBack(context.ScriptHelper, context.Command, context.Platform, units.Select(u =>
            {
                var schemaOrDb = GetSchemaOrDb(u.Table, context.DatabaseName, context.Platform, context.SchemaName);
                var keys = string.IsNullOrWhiteSpace(u.Delivery.MatchColumns) ? context.ScriptHelper.GetKeyColumns(context.Command, schemaOrDb, u.Table.Name) : u.Delivery.MatchColumns;
                return (schemaOrDb, u.Table.Name, keys, u.DeferredColumns, u.Delivery.MergeUpdateDescendents, AddedRowsTable(DataDeliveryHelper.GetTableKey(u.Table, context.Platform), u.Index),
                    u.Delivery.MergeDisableTriggers, u.Delivery.MergeDisableRules);
            }).ToList());
            ExecuteDelivery(context, units[0].Delivery, GetSchemaOrDb(units[0].Table, context.DatabaseName, context.Platform, context.SchemaName), units[0].Table.Name, script);
            logError($"    None of the rows this deploy added to {names} were stored.");
        }
        catch (System.Data.Common.DbException ex) { NotTakenBack(ex); }
        catch (InvalidOperationException ex) { NotTakenBack(ex); }
    }

    /// <summary>
    /// Validates that tables using Delete merge type don't have referencing FKs with
    /// CASCADE delete. Deletes would cascade to child tables, which is almost never
    /// intended during data delivery. Cross-platform (MySQL, PostgreSQL, SQL Server).
    /// </summary>
    internal static List<string> ValidateDeleteCascade(System.Data.IDbCommand cmd, string platform, string databaseName,
        IList<(string Schema, string TableName)> deleteTables)
    {
        var errors = new List<string>();
        if (deleteTables == null || deleteTables.Count == 0) return errors;

        var isMySql = platform.Equals("MySQL", StringComparison.OrdinalIgnoreCase);
        var enginePlatform = Enum.Parse<Platform>(platform, ignoreCase: true);
        var dbName = (databaseName ?? string.Empty).Trim().Trim('`');

        var innoDbView = isMySql ? ReadableInnoDbForeignKeyView(cmd) : null;
        var ruleRecorded = innoDbView == null || InnoDbForeignKeyRuleIsRecorded(ServerVersion(cmd));
        foreach (var (schema, tableName) in deleteTables)
        {
            var (schemaKey, tableKey) = isMySql
                ? ((schema ?? string.Empty).Trim().Trim('`', '"', '[', ']'), (tableName ?? string.Empty).Trim().Trim('`', '"', '[', ']'))
                : (Identifier.Unwrap((schema ?? string.Empty).Trim(), enginePlatform), Identifier.Unwrap((tableName ?? string.Empty).Trim(), enginePlatform));

            if (innoDbView != null)
            {
                foreach (var key in InnoDbCascadesInto(cmd, innoDbView, dbName, tableKey, ruleRecorded))
                    errors.Add(key.RuleUnreadable
                        ? FormatUnreadableRuleError(tableKey, key.Name, key.Child)
                        : FormatCascadeError(platform, schemaKey, tableKey, key.Name, null, key.Child));
                continue;
            }

            cmd.CommandText = isMySql
                ? BuildMySqlCascadeQuery(dbName, tableKey)
                : platform.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase)
                    ? BuildPostgreSqlCascadeQuery(schemaKey, tableKey)
                    : BuildSqlServerCascadeQuery(schemaKey, tableKey);

            using var reader = cmd.ExecuteReader();
            var kind = "FK";
            do
            {
                while (reader.Read())
                {
                    var childSchema = reader.GetString(1);
                    errors.Add(FormatCascadeError(platform, schemaKey, tableKey, reader.GetString(0),
                        isMySql && string.Equals(childSchema, dbName, StringComparison.OrdinalIgnoreCase) ? null : childSchema, reader.GetString(2), kind));
                }
                kind = "edge constraint";
            } while (reader.NextResult());
        }

        return errors;
    }

    /// <summary>
    /// The cascade check reads the foreign keys into a table as the delivery account sees them, and an engine lists a
    /// foreign key only to an account with a right on the table that holds it. A delete merge run by an account that
    /// cannot see every table could pass the check and cascade into a table it cannot even see, so it is refused unless
    /// the account's view is shown to be complete. PostgreSQL needs no proof: its check reads pg_constraint, which lists
    /// every constraint to every role. Returns null when the view is complete, else what the account must be given.
    /// </summary>
    internal static string ForeignKeyViewGap(System.Data.IDbCommand cmd, string platform, string databaseName)
    {
        if (platform.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase)) return null;
        if (platform.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
        {
            cmd.CommandText = Schema.DataAccess.CatalogVisibility.SqlServerSeesEveryObject;
            return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1
                ? null
                : "GRANT VIEW DEFINITION to this account in the database and remove any DENY of VIEW DEFINITION or CONTROL";
        }
        // InnoDB's own catalog of foreign keys is complete to an account that can read it, whatever its rights on the tables.
        if (ReadableInnoDbForeignKeyView(cmd) != null) return null;
        // MySQL and MariaDB: a foreign key into this table can live in any database on the server, and is listed only to an
        // account with a right on its table. A table right held on the whole server makes every one visible; one held on
        // this database alone misses a child in another (measured). REFERENCES is the least of them: it reads no data.
        const string grantee = "CONCAT('''', SUBSTRING_INDEX(CURRENT_USER(), '@', 1), '''@''', SUBSTRING_INDEX(CURRENT_USER(), '@', -1), '''')";
        // A grant on the database pattern `%` (what a managed service allows where ON *.* is refused) covers every database
        // the same way (measured); a narrower pattern covers only some, so it does not count.
        cmd.CommandText = $@"SELECT COUNT(*) FROM (
            SELECT PRIVILEGE_TYPE FROM information_schema.USER_PRIVILEGES WHERE GRANTEE = {grantee}
            UNION ALL
            SELECT PRIVILEGE_TYPE FROM information_schema.SCHEMA_PRIVILEGES WHERE GRANTEE = {grantee} AND TABLE_SCHEMA = '%') p
          WHERE PRIVILEGE_TYPE IN ('SELECT', 'INSERT', 'UPDATE', 'DELETE', 'CREATE', 'DROP', 'REFERENCES', 'INDEX', 'ALTER', 'CREATE VIEW', 'SHOW VIEW', 'TRIGGER')";
        // A right held through a role shows only in SHOW GRANTS.
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0
               || Schema.DataAccess.MySqlGrants.Holds(Schema.DataAccess.MySqlGrants.Read(cmd), null, ServerWideTableRights)
            ? null
            : "GRANT REFERENCES ON *.* to this account (or ON `%`.* where the service does not allow a server-level grant), or GRANT PROCESS ON *.*";
    }

    private static readonly string[] ServerWideTableRights =
        ["SELECT", "INSERT", "UPDATE", "DELETE", "CREATE", "DROP", "REFERENCES", "INDEX", "ALTER", "CREATE VIEW", "SHOW VIEW", "TRIGGER"];

    // InnoDB lists every foreign key on the server, with the database and table of both ends and the delete action, to an
    // account that can read its catalog (PROCESS, held directly or through a role), whatever its rights on the child's table
    // (measured: MySQL 5.7, 8.0, 8.4; MariaDB 10.2, 10.6, 11.4). Tried rather than checked for PROCESS, so a right held any
    // way counts. INNODB_FOREIGN on MySQL 8.0 and later, INNODB_SYS_FOREIGN on 5.7 and MariaDB; null when neither reads.
    internal static string ReadableInnoDbForeignKeyView(System.Data.IDbCommand cmd)
    {
        foreach (var view in new[] { "INNODB_FOREIGN", "INNODB_SYS_FOREIGN" })
        {
            // A read that fills the view: with LIMIT 0 MariaDB 10.2 answers without filling it, which is where it checks PROCESS.
            cmd.CommandText = $"SELECT ID FROM information_schema.{view} LIMIT 1";
            try
            {
                using (var reader = cmd.ExecuteReader()) { while (reader.Read()) { /* one row at most */ } }
                return view;
            }
            catch (System.Data.Common.DbException) { /* the other version's view, or no right to read it */ }
        }
        return null;
    }

    // MySQL 8.0.0-8.0.15 give every key TYPE 0 in INNODB_FOREIGN whatever its rules (measured on 8.0.11-8.0.15: CASCADE, SET
    // NULL, RESTRICT and NO ACTION alike); 8.0.16 and later record them, as 5.7's and MariaDB's INNODB_SYS_FOREIGN do. The rest
    // of the row (the key, and both tables with their databases) is right on those patches too.
    internal static bool InnoDbForeignKeyRuleIsRecorded(string serverVersion)
    {
        if (serverVersion == null || serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)) return true;
        return VersionHelper.ParsePatchComparable(serverVersion, Platform.MySQL) is not (>= 80000 and < 80016);
    }

    private static string ServerVersion(System.Data.IDbCommand cmd)
    {
        cmd.CommandText = "SELECT VERSION()";
        return cmd.ExecuteScalar()?.ToString();
    }

    private readonly record struct InnoDbKey(string Name, string Child, bool RuleUnreadable);

    // The foreign keys into a table that cascade its deletes: TYPE bit 1 is ON DELETE CASCADE. SET NULL (bit 2) changes the
    // child's rows without deleting them, and RESTRICT or NO ACTION makes the delivery's own delete fail; the check has
    // always refused only a cascade, for a child it can see as for one it cannot. Where the catalog does not record the rule
    // it still lists every key into the table, and each key's rule is read from information_schema instead; a key whose
    // rule the account cannot read there (it lists a key only to an account with a right on the child's table) could
    // cascade, and is returned as unreadable to be refused by name.
    private static List<InnoDbKey> InnoDbCascadesInto(System.Data.IDbCommand cmd, string view, string database, string table, bool ruleRecorded)
    {
        cmd.CommandText = $"CALL SchemaSmith_InnodbTableName({MergeScriptHelper.NameLiteral(database, Platform.MySQL)}, {MergeScriptHelper.NameLiteral(table, Platform.MySQL)}, @ss_fk_parent)";
        cmd.ExecuteNonQuery();
        cmd.CommandText = $"SELECT ID, FOR_NAME FROM information_schema.{view} WHERE REF_NAME = @ss_fk_parent" + (ruleRecorded ? " AND (TYPE & 1) = 1" : "");
        var keys = new List<(string Name, string ChildDatabase, string ChildTable)>();
        using (var reader = cmd.ExecuteReader())
        {
            // "db/name" in InnoDB's file-name spelling, which keeps plain names as they are.
            while (reader.Read())
            {
                var id = reader.GetString(0);
                var child = reader.GetString(1).Split('/', 2);
                keys.Add((id[(id.IndexOf('/') + 1)..], child.Length == 2 ? child[0] : database, child[^1]));
            }
        }
        var found = new List<InnoDbKey>();
        foreach (var (name, childDatabase, childTable) in keys)
        {
            // A child in another database is named with it, quoted as two names.
            var child = string.Equals(childDatabase, database, StringComparison.OrdinalIgnoreCase) ? childTable : $"{childDatabase}`.`{childTable}";
            if (ruleRecorded)
            {
                found.Add(new InnoDbKey(name, child, false));
                continue;
            }
            // A key's name is unique in its database whatever its case (measured), so the database and the name find it.
            cmd.CommandText = $@"SELECT DELETE_RULE FROM information_schema.REFERENTIAL_CONSTRAINTS
WHERE {MySqlNameMatch.Folded("CONSTRAINT_SCHEMA", MySqlNameMatch.Literal(childDatabase))}
  AND {MySqlNameMatch.Folded("CONSTRAINT_NAME", MySqlNameMatch.Literal(name))}";
            var rule = cmd.ExecuteScalar();
            if (rule == null || rule is DBNull) found.Add(new InnoDbKey(name, child, true));
            else if (string.Equals(rule.ToString(), "CASCADE", StringComparison.OrdinalIgnoreCase)) found.Add(new InnoDbKey(name, child, false));
        }
        return found;
    }

    private static string FormatUnreadableRuleError(string tableName, string fkName, string childTable) =>
        $"Table `{tableName}` uses MergeType=Insert/Update/Delete and is referenced by FK `{fkName}` on `{childTable}`, whose delete rule this account cannot read: "
        + $"before 8.0.16 MySQL leaves the rule out of InnoDB's catalog, and information_schema shows it only to an account with a right on `{childTable}`. "
        + $"Deletes could cascade to `{childTable}`. Grant this account a right on that table (REFERENCES is enough), or change MergeType to Insert/Update.";

    // The one verdict on a delete merge whose cascade check cannot see every table. Refused: the cost of being wrong is
    // rows deleted from a table the account cannot see.
    private static void RefuseDeleteMergeWithoutForeignKeyView(System.Data.IDbCommand cmd, string platform, string databaseName,
        IList<(string Schema, string TableName)> deleteTables, Action<string> logError)
    {
        if (deleteTables.Count == 0) return;
        var gap = ForeignKeyViewGap(cmd, platform, databaseName);
        if (gap == null) return;
        foreach (var (_, table) in deleteTables)
            logError($"    Table {table} uses a MergeType that deletes, and this account cannot see every table that could hold a foreign key into it, "
                     + $"so it cannot confirm that none would cascade those deletes into a table it cannot see. {gap}, or change MergeType to Insert/Update.");
        throw new InvalidOperationException("Data delivery aborted: a delete merge whose cascade check cannot see every table.");
    }

    private static string BuildMySqlCascadeQuery(string databaseName, string tableName) => $@"
SELECT rc.CONSTRAINT_NAME, rc.CONSTRAINT_SCHEMA, rc.TABLE_NAME
FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS rc
WHERE {MySqlNameMatch.Folded("rc.UNIQUE_CONSTRAINT_SCHEMA", MySqlNameMatch.Literal(databaseName))}
  AND {MySqlNameMatch.Folded("rc.REFERENCED_TABLE_NAME", MySqlNameMatch.Literal(tableName))}
  AND rc.DELETE_RULE = 'CASCADE';
";

    // pg_constraint, not information_schema: the latter lists a foreign key only to a role with a right on its table.
    private static string BuildPostgreSqlCascadeQuery(string schema, string tableName) => $@"
SELECT c.conname, chn.nspname, ch.relname
FROM pg_catalog.pg_constraint c
JOIN pg_catalog.pg_class p ON p.oid = c.confrelid
JOIN pg_catalog.pg_namespace pn ON pn.oid = p.relnamespace
JOIN pg_catalog.pg_class ch ON ch.oid = c.conrelid
JOIN pg_catalog.pg_namespace chn ON chn.oid = ch.relnamespace
WHERE c.contype = 'f' AND c.confdeltype = 'c'
  AND pn.nspname = '{schema.Replace("'", "''")}'
  AND p.relname = '{tableName.Replace("'", "''")}';
";

    // sys.foreign_keys, not INFORMATION_SCHEMA: the latter finds a key through the constraint it references, and a key can
    // reference a unique index, which is none. The second result is the edge constraints, which cascade to the edges at either
    // end of a deleted node; SQL Server has them from 2019 on, so older versions must not see the view's name outside a string.
    private static string BuildSqlServerCascadeQuery(string schema, string tableName) => $@"
DECLARE @target INT = OBJECT_ID(N'[{schema.Replace("]", "]]").Replace("'", "''")}].[{tableName.Replace("]", "]]").Replace("'", "''")}]');
SELECT fk.[name], SCHEMA_NAME(ch.[schema_id]), ch.[name]
FROM sys.foreign_keys fk
JOIN sys.objects ch ON ch.[object_id] = fk.parent_object_id
WHERE fk.referenced_object_id = @target
  AND fk.delete_referential_action = 1;
IF OBJECT_ID(N'sys.edge_constraints') IS NOT NULL
    EXEC sys.sp_executesql N'
SELECT ec.[name], SCHEMA_NAME(ch.[schema_id]), ch.[name]
FROM sys.edge_constraints ec
JOIN sys.objects ch ON ch.[object_id] = ec.parent_object_id
WHERE ec.delete_referential_action = 1
  AND EXISTS (SELECT 1 FROM sys.edge_constraint_clauses cl WHERE cl.[object_id] = ec.[object_id] AND @target IN (cl.from_object_id, cl.to_object_id))',
        N'@target INT', @target;
";

    private static string FormatCascadeError(string platform, string schema, string tableName, string fkName, string childSchema, string childTable, string kind = "FK")
    {
        var isSqlServer = platform.Equals("SqlServer", StringComparison.OrdinalIgnoreCase);
        var isPg = platform.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase);
        var (open, close) = isSqlServer ? ("[", "]") : isPg ? ("\"", "\"") : ("`", "`");
        string Q(string s) => $"{open}{s}{close}";

        var parent = isSqlServer || isPg ? $"{Q(schema)}.{Q(tableName)}" : Q(tableName);
        var child = childSchema == null ? Q(childTable) : $"{Q(childSchema)}.{Q(childTable)}";

        return $"Table {parent} uses MergeType=Insert/Update/Delete but is referenced by {kind} {Q(fkName)} on {child} with ON DELETE CASCADE. " +
               $"Deletes would cascade to {child}. Change MergeType to Insert/Update or remove the CASCADE rule.";
    }

    /// <summary>
    /// Resolves the schema (or database, on MySQL) qualifier for a table at delivery time.
    /// For schema-template iterations (<paramref name="iterationSchemaName"/> non-empty),
    /// substitutes the <c>{{SchemaName}}</c> token in <c>table.Schema</c> with the resolved
    /// iteration value before returning. Without this substitution the literal token would
    /// reach the catalog probes in <see cref="Schema.Utility.MergeScriptHelper"/> (returning
    /// empty result sets) and the emitted <c>MERGE INTO [{{SchemaName}}].[Table]</c> clause —
    /// slice-3 audit bug B3.
    /// Regular templates pass an empty <paramref name="iterationSchemaName"/> and the method
    /// behaves identically to its pre-bug-fix form.
    /// </summary>
    internal static string GetSchemaOrDb(IDeliverableTable table, string databaseName, string platform,
        string iterationSchemaName)
    {
        if (platform.Equals("MySQL", StringComparison.OrdinalIgnoreCase))
            return databaseName;
        var raw = table.Schema ?? DataDeliveryHelper.GetDefaultSchema(platform);
        return string.IsNullOrEmpty(iterationSchemaName)
            ? raw
            : raw.Replace("{{SchemaName}}", iterationSchemaName, StringComparison.OrdinalIgnoreCase);
    }

    // A failed attempt leaves its artifact pending until a later one succeeds, so a pending one marks a retry: the table is
    // tried again after the tables it may depend on, and the line says so rather than reading as another delivery.
    private static string Retry(Dictionary<string, string> pendingArtifacts, string artifactKey) =>
        pendingArtifacts.ContainsKey(artifactKey) ? " (retry)" : "";

    internal static string ResolveContentFilePath(string templateRootPath, string contentFile)
    {
        if (string.IsNullOrEmpty(contentFile) || string.IsNullOrEmpty(templateRootPath))
            return null;

        // Normalize both separator styles to the platform separator so output is native on either OS.
        var normalized = contentFile
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

        // An absolute contentFile is never inside the template root — reject it outright.
        if (Path.IsPathRooted(normalized))
            return null;

        // A relative root is a path inside a zipped package, read through the zip: it is resolved against a stand-in
        // anchor for the containment check and handed back relative, never against the working directory.
        var relativeRoot = !Path.IsPathRooted(templateRootPath);
        var fullRoot = relativeRoot ? Path.GetFullPath(templateRootPath, ZipAnchor) : Path.GetFullPath(templateRootPath);
        // Append the (now guaranteed relative) suffix and canonicalize. Concatenate rather than
        // Path.Combine, which would discard fullRoot for a rooted suffix — already excluded above.
        var fullCombined = Path.GetFullPath(fullRoot + Path.DirectorySeparatorChar + normalized);

        // Require that the resolved path stays inside the template root (containment guard).
        // Append the separator before comparing so "/rootEvil" is not treated as inside "/root".
        if (!fullCombined.Equals(fullRoot, StringComparison.Ordinal) &&
            !fullCombined.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return null;

        return relativeRoot ? Path.GetRelativePath(ZipAnchor, fullCombined) : fullCombined;
    }

    private static readonly string ZipAnchor = Path.GetFullPath(Path.Join(Path.DirectorySeparatorChar.ToString(), "package-root"));

    /// <summary>
    /// Substitutes the <c>{{SchemaName}}</c> token in a user-authored
    /// <see cref="DataDelivery.MergeFilter"/> with the iteration's resolved schema name.
    /// Mirrors the <see cref="GetSchemaOrDb"/> pattern (slice-3 audit B3) for the parallel
    /// case: MergeFilter is verbatim text embedded into the executed merge body and never
    /// passes through engine-level token resolution between the helper and the database.
    /// Without this substitution, schema-template authors who reference <c>{{SchemaName}}</c>
    /// in MergeFilter would see the literal token reach the server and produce a SQL parse
    /// error. Regular templates pass an empty <paramref name="iterationSchemaName"/> and
    /// MergeFilter is returned unchanged.
    /// </summary>
    internal static string ResolveMergeFilter(string mergeFilter, string iterationSchemaName)
    {
        if (string.IsNullOrEmpty(mergeFilter) || string.IsNullOrEmpty(iterationSchemaName))
            return mergeFilter;
        return mergeFilter.Replace("{{SchemaName}}", iterationSchemaName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves the full gate-token vocabulary — <c>{{SchemaName}}</c> plus the per-target version
    /// tokens (<c>{{ServerMajorVersion}}</c>, <c>{{CompatibilityLevel}}</c>) — in a delivery's
    /// <see cref="DataDelivery.ShouldApplyExpression"/> before it reaches <see cref="GateEvaluator.ShouldApply"/>,
    /// which sets the resolved text as the command's CommandText and executes it directly — there is no
    /// engine-level token resolution between here and the database. Uses <see cref="TokenHelper.AssembleGateTokens"/>,
    /// the same assembly <c>DatabaseQuench.ResolveFolderGateExpression</c> uses for folder gates, so this
    /// site speaks the same gate vocabulary rather than a narrower subset (N2 — this resolver used to
    /// substitute only <c>{{SchemaName}}</c>, leaving a version-token gate here to error against the server).
    /// </summary>
    internal static string ResolveGateExpression(string shouldApplyExpression, string iterationSchemaName,
        List<KeyValuePair<string, string>> versionTokens, Platform platform = Platform.SqlServer)
    {
        if (string.IsNullOrEmpty(shouldApplyExpression)) return shouldApplyExpression;
        var tokens = TokenHelper.AssembleGateTokens(iterationSchemaName, versionTokens);
        return tokens.Count == 0 ? shouldApplyExpression : SqlScript.TokenReplace(shouldApplyExpression, tokens, platform);
    }

    private static readonly string[] ValidMergeTypes =
        { "Insert", "Insert/Update", "Insert/Update/Delete" };

    private static List<string> ValidateMergeTypes(IList<IDeliverableTable> tables)
    {
        var errors = new List<string>();
        foreach (var table in tables)
        {
            foreach (var (_, delivery) in ApplicableDeliveries(table))
            {
                var mergeType = delivery.MergeType;
                if (ValidMergeTypes.Any(v => v.Equals(mergeType, StringComparison.OrdinalIgnoreCase))) continue;
                errors.Add($"Table {table.Name} has invalid MergeType '{mergeType}'. " +
                           $"Valid values: {string.Join(", ", ValidMergeTypes)}");
            }
        }
        return errors;
    }

    // Blank means Json. Any other value was read as Json, so a typo delivered as if it were the default.
    private static readonly string[] ValidContentEncodings = ["Json", "Xml"];

    private static List<string> ValidateContentEncodings(IList<IDeliverableTable> tables) =>
        tables.SelectMany(table => ApplicableDeliveries(table)
                .Where(x => !string.IsNullOrWhiteSpace(x.Delivery.ContentEncoding) &&
                            !ValidContentEncodings.Any(v => v.Equals(x.Delivery.ContentEncoding, StringComparison.OrdinalIgnoreCase)))
                .Select(x => $"Table {table.Name} has invalid ContentEncoding '{x.Delivery.ContentEncoding}'. " +
                             $"Valid values: {string.Join(", ", ValidContentEncodings)}"))
            .ToList();
}
