// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using log4net;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schema.DataAccess;
using Schema.Delivery;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;
using Schema.Configuration;

namespace DataTongs;

public class DataTongs
{
    private readonly ILog _progressLog = LogFactory.GetLogger("ProgressLog");
    private readonly ILog _errorLog = LogFactory.GetLogger("ErrorLog");

    /// <summary>True when a table's extraction failed.</summary>
    public bool Failed { get; private set; }

    /// <summary>True when a table was skipped, so the run finished without producing everything asked of it.</summary>
    public bool Incomplete { get; private set; }

    /// <summary>2 when a table failed, 1 when one was skipped, otherwise 0.</summary>
    public int ExitCode => Failed ? 2 : Incomplete ? 1 : 0;
    private readonly Platform _platform;

    public DataTongs(Platform platform)
    {
        _platform = platform;
    }

    // The Json extraction uses FOR JSON (2016) and STRING_AGG (2017), neither of which depends on the
    // compatibility level. An explicit DeliveryEncoding wins; unset, a SQL Server source below 2017 extracts Xml. Other
    // engines extract Json unless asked for Xml.
    private const int JsonExtractionSqlServerMajor = 14;

    // A tokenized MySQL/MariaDB script reads its content file with JSON_TABLE when it is deployed, and nothing converts
    // an Xml file on that path, so every script failed with "Invalid JSON text". The content files themselves deliver
    // through DataDelivery, which converts Xml to JSON first; and an untokenized script embeds converted data.
    internal static void RefuseUndeliverableScripts(bool extractAsXml, Platform platform, bool tokenizeScripts)
    {
        if (extractAsXml && tokenizeScripts && platform.GetBasePlatform() == Platform.MySQL)
            throw new RunFailedException(
                "DeliveryEncoding is Xml, but MySQL and MariaDB merge scripts read their content file with JSON_TABLE, so " +
                "tokenized scripts cannot deploy an Xml file. Use DeliveryEncoding Json, or set ShouldCast:TokenizeScripts " +
                "to false to embed the data in each script.");
    }

    internal static bool ChooseXmlDeliveryEncoding(string deliveryEncoding, Platform platform, TargetVersionInfo sqlServerSource)
    {
        if (!string.IsNullOrWhiteSpace(deliveryEncoding))
        {
            var xml = deliveryEncoding.Trim().Equals("Xml", StringComparison.OrdinalIgnoreCase);
            if (!xml && platform.GetBasePlatform() == Platform.SqlServer && sqlServerSource is { } source && source.ServerComparable < JsonExtractionSqlServerMajor)
                throw new RunFailedException(
                    $"DeliveryEncoding is Json, but the source is SQL Server {source.RawVersion}, and the Json extraction " +
                    "needs SQL Server 2017 or later. Set DeliveryEncoding to Xml, or leave it unset to choose automatically.");
            return xml;
        }

        return platform.GetBasePlatform() == Platform.SqlServer
               && sqlServerSource != null
               && sqlServerSource.ServerComparable < JsonExtractionSqlServerMajor;
    }

    private IDbConnection GetConnection(string targetDb)
    {
        var connectionStringOverride = CommandLineParser.ValueOfSwitch("ConnectionString", null);
        if (!string.IsNullOrEmpty(connectionStringOverride))
        {
            if (_platform.GetBasePlatform() == Platform.MySQL &&
                !connectionStringOverride.Contains("AllowUserVariables", StringComparison.OrdinalIgnoreCase))
            {
                _progressLog.Warn("Connection string override for MySQL does not contain AllowUserVariables=true. " +
                                  "This is required for SchemaSmith stored procedures that use PREPARE/EXECUTE.");
            }
            var overrideFactory = GetConnectionFactory();
            var overrideConnection = overrideFactory.GetDbConnection(
                ConnectionString.WithSourceCommandTimeout(connectionStringOverride, _platform, FactoryContainer.ResolveOrCreate<IConfigurationRoot>()));
            overrideConnection.Open();
            SourceLockTimeout.Apply(overrideConnection, _platform, FactoryContainer.ResolveOrCreate<IConfigurationRoot>());
            return overrideConnection;
        }

        var config = FactoryContainer.ResolveOrCreate<IConfigurationRoot>();
        var server = config[SettingsKeys.Source.Server] ?? config[SettingsKeys.Target.Server];
        var user = config[SettingsKeys.Source.User] ?? config[SettingsKeys.Target.User];
        var password = config[SettingsKeys.Source.Password] ?? config[SettingsKeys.Target.Password];
        var port = config[SettingsKeys.Source.Port] ?? config[SettingsKeys.Target.Port];
        var connectionProperties = ConnectionString.ReadProperties(config, SettingsKeys.Source.ConnectionProperties);
        if (connectionProperties.Count == 0)
            connectionProperties = ConnectionString.ReadProperties(config, SettingsKeys.Target.ConnectionProperties);
        CommandLineParser.ApplyTransportSecuritySwitch(_platform, connectionProperties);
        var integratedSecurity = string.Equals(config[SettingsKeys.Source.IntegratedSecurity] ?? config[SettingsKeys.Target.IntegratedSecurity], "true", StringComparison.OrdinalIgnoreCase);

        var connectionString = ConnectionString.WithSourceCommandTimeout(
            ConnectionString.Build(_platform, server, targetDb, user, password, port, connectionProperties, integratedSecurity: integratedSecurity), _platform, config);
        var connectionFactory = GetConnectionFactory();
        var connection = connectionFactory.GetDbConnection(connectionString);
        connection.Open();
        // A table another session's DDL holds would otherwise keep a read waiting as long as the server's lock wait.
        SourceLockTimeout.Apply(connection, _platform, config);
        return connection;
    }

    private IDbConnectionFactory GetConnectionFactory()
    {
        return _platform.GetBasePlatform() switch
        {
            Platform.SqlServer => SqlServerConnectionFactory.GetFromFactory(),
            Platform.PostgreSQL => PostgreSqlConnectionFactory.GetFromFactory(),
            Platform.MySQL => MySqlConnectionFactory.GetFromFactory(),
            _ => throw new Exception($"Unsupported platform: {_platform}")
        };
    }

    // What a run decides once, before its first table, and every table then reads.
    private sealed record CastRun
    {
        public bool DisableTriggers { get; init; }
        public bool TokenizeScripts { get; init; }
        public bool MergeUpdate { get; init; }
        public bool MergeDelete { get; init; }
        public bool DisableRules { get; init; }
        public bool UpdateDescendents { get; init; }
        public bool OutputContents { get; init; }
        public bool OutputScripts { get; init; }
        public string ContentsPath { get; init; }
        public string ScriptPath { get; init; }
        public bool ConfigureDataDelivery { get; init; }
        public string DeliveryEncoding { get; init; }
        public string TemplatePath { get; init; }
        public string SourceSchema { get; init; }
        public bool SchemaTemplateMode { get; init; }
        public string SourceDb { get; init; }
        public bool ExtractAsXml { get; init; }
        public int PgServerVersionNum { get; init; }
        public int MySqlServerVersionNum { get; init; }
        public bool SourceIsMariaDb { get; init; }
        public string ExtractionTimeZone { get; init; }
    }

    public void CastData()
    {
        var config = FactoryContainer.ResolveOrCreate<IConfigurationRoot>();
        var run = ReadCastSettings(config);
        var tables = ReadTablesToExtract(config, run.SchemaTemplateMode);

        _progressLog.Info("Starting DataTongs...");
        _progressLog.Info($"  Platform: {_platform}");
        _progressLog.Info($"  Source Database: {run.SourceDb}");
        if (run.SchemaTemplateMode)
            _progressLog.Info($"  Schema-template extraction mode: source schema = '{run.SourceSchema}', destination refs use {{{{SchemaName}}}}.");

        if (tables.Count == 0)
        {
            _progressLog.Warn("No tables configured for data extraction.");
            _progressLog.Info("DataTongs completed (no tables to process).");
            return;
        }

        IDbConnection sourceConnection;
        try
        {
            sourceConnection = GetConnection(run.SourceDb);
        }
        catch (DbException e)
        {
            var fromOverride = !string.IsNullOrEmpty(CommandLineParser.ValueOfSwitch("ConnectionString", null));
            throw new RunFailedException(SourceConnection.FailureMessage(_platform, run.SourceDb, e, fromOverride), e);
        }
        using var sourceConnectionScope = sourceConnection;
        var cmd = sourceConnection.CreateCommand();

        run = DetectSource(cmd, run);
        RefuseTablesOfAnotherDatabase(cmd, tables, run.SourceDb);
        RefuseTablesThatShareAFile(cmd, tables, run);

        // A MySQL or MariaDB TIMESTAMP is rendered in the session's time zone. Extract at +00:00 and record it, so the
        // delivery reads the values back in the same zone wherever it runs.
        using var timeZone = run.ExtractionTimeZone != null ? MySqlSessionSettings.UseTimeZone(cmd, run.ExtractionTimeZone) : null;
        // The values are read as the default sql_mode reads them: PAD_CHAR_TO_FULL_LENGTH would extract CHAR values padded.
        using var sqlMode = _platform.GetBasePlatform() == Platform.MySQL ? MySqlSessionSettings.UseParseNeutralSqlMode(cmd) : null;

        var tablesProcessed = 0;
        var errors = 0;

        foreach (var table in tables)
        {
            try
            {
                if (CastTable(cmd, table, run)) tablesProcessed++;
            }
            // prepush-allow: generic-catch -- one table's failure of any kind is recorded and the run moves to the next table
            catch (Exception ex)
            {
                errors++;
                Failed = true;
                var held = IsLockTimeout(ex)
                    ? $" Another session holds the table, and DataTongs stopped waiting for it within {SourceLockTimeout.Seconds(FactoryContainer.ResolveOrCreate<IConfigurationRoot>()).ToString(CultureInfo.InvariantCulture)} seconds ({SettingsKeys.SourceLockTimeoutSeconds}). Run again once it lets go, or wait longer with that setting."
                    : "";
                _progressLog.Error($"  Error processing table {table.TableName}: {ex.Message}{held}");
                _errorLog.Error($"Error processing table {table.TableName}", ex);
            }
        }

        sourceConnection.Close();
        LogSummary(tablesProcessed, errors);
    }

    // On MySQL and MariaDB the only qualifier is a database, and one run reads Source:Database alone: archive.orders would
    // otherwise be read as that database's own orders.
    private void RefuseTablesOfAnotherDatabase(IDbCommand cmd, List<TableConfig> tables, string sourceDb)
    {
        if (_platform.GetBasePlatform() != Platform.MySQL) return;
        var others = tables
            .Select(t => (t.TableName, Database: Identifier.SplitQualifiedName(t.TableName.Trim(), _platform).Item1?.Trim()))
            .Where(t => !string.IsNullOrEmpty(t.Database) && !string.Equals(t.Database, sourceDb, StringComparison.Ordinal))
            .ToList();
        if (others.Count == 0) return;

        cmd.CommandText = "SELECT @@lower_case_table_names";
        if (Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) != 0)
            others = others.Where(t => !string.Equals(t.Database, sourceDb, StringComparison.OrdinalIgnoreCase)).ToList();
        if (others.Count > 0)
            throw new RunFailedException($"Tables of another database than Source:Database '{sourceDb}' are listed: {string.Join(", ", others.Select(t => t.TableName))}. " +
                                         "Nothing was extracted. Extract them in a separate run whose Source:Database is that database.");
    }

    // Two tables whose names come to one file name are written to one file, and the second replaces the first's rows: a dot in a
    // name makes two such tables ([a].[b.c] and [a.b].[c]), and where the file system ignores case, or the scripts name their files by token, so does case alone. A name listed in two spellings that the source reads as one table is left alone.
    private void RefuseTablesThatShareAFile(IDbCommand cmd, List<TableConfig> tables, CastRun run)
    {
        var names = run is { OutputScripts: true, TokenizeScripts: true } || FileSystemCase.IsIgnoredIn(run.OutputContents ? run.ContentsPath : run.ScriptPath) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var clashes = tables
            .Select(t => ParseTableName(t.TableName, run.SourceDb))
            .Select(t => (Schema: run.SchemaTemplateMode ? run.SourceSchema : t.Schema, t.Name))
            .Distinct()
            .GroupBy(t => MergeScriptHelper.EncodeTableDisplayName(t.Schema, t.Name, run.SchemaTemplateMode), names)
            .Where(g => g.Count() > 1)
            .ToList();
        if (clashes.Count == 0) return;

        var stored = StoredTableNames(cmd);
        var refused = clashes
            .Select(g => g.Where(stored.Contains).Select(t => FormatTableName(t.Schema, t.Name)).ToList())
            .Where(g => g.Count > 1)
            .Select(g => string.Join(" and ", g))
            .ToList();
        if (refused.Count > 0)
            throw new RunFailedException("Tables whose names come to one file name cannot each have a data file of their own here: "
                                         + string.Join("; ", refused) + ". Nothing was extracted. Extract them in separate runs, each with a ContentPath and ScriptPath of its own, and with ShouldCast:TokenizeScripts false if the names differ only in case.");
    }

    // Every table as the source spells it.
    private HashSet<(string Schema, string Name)> StoredTableNames(IDbCommand cmd)
    {
        cmd.CommandText = _platform.GetBasePlatform() switch
        {
            Platform.PostgreSQL => "SELECT ns.nspname, tbl.relname FROM pg_class tbl JOIN pg_namespace ns ON ns.oid = tbl.relnamespace",
            Platform.MySQL => "SELECT '', TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE()",
            _ => "SELECT SCHEMA_NAME([schema_id]), [name] FROM sys.objects"
        };
        using var reader = cmd.ExecuteReader();
        var names = new HashSet<(string, string)>();
        while (reader.Read()) names.Add(($"{reader[0]}", $"{reader[1]}"));
        return names;
    }

    // On MySQL 5.7 and MariaDB the catalog reads a table another session's DDL holds as absent, or with no columns or keys,
    // past the lock wait (5.7 without even a warning). Opening the table tells them apart: a held one raises the lock-wait
    // error, which the table's error reports; any other answer leaves the catalog's verdict standing.
    private void StopIfHeld(IDbCommand cmd, string database, string table)
    {
        if (_platform.GetBasePlatform() != Platform.MySQL) return;
        var previous = cmd.CommandText;
        try
        {
            cmd.CommandText = $"SELECT 1 FROM `{database.Replace("`", "``")}`.`{table.Replace("`", "``")}` LIMIT 0";
            using var wait = SourceLockTimeout.WaitWhole(cmd, _platform);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) { }
        }
        catch (MySqlConnector.MySqlException ex) when (ex.Number != 1205)
        {
            // Not held: the catalog's verdict stands.
        }
        finally
        {
            cmd.CommandText = previous;
        }
    }

    // #1109: read without columns, each row is an empty object, and a delivery of those can delete the table's rows.
    private void StopWithoutColumns(IDbCommand cmd, string schemaOrDb, string table)
    {
        StopIfHeld(cmd, schemaOrDb, table);
        throw new InvalidOperationException("The server returned no column of it that can be extracted, so its rows were not read. Its data file and merge script, if there are any, " +
                                            "stay as they were. Another session may have held the table for a moment, or this account may not see its columns. Run the extraction again.");
    }

    private string ColumnsToSelect(IDbCommand cmd, string schemaOrDb, string table)
    {
        var columns = GetSelectColumns(cmd, schemaOrDb, table);
        if (string.IsNullOrWhiteSpace(columns)) StopWithoutColumns(cmd, schemaOrDb, table);
        return columns;
    }

    // Source:LockTimeoutSeconds ran out on a lock another session holds: SQL Server 1222, PostgreSQL 55P03, MySQL family 1205.
    private static bool IsLockTimeout(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is Microsoft.Data.SqlClient.SqlException { Number: 1222 } or Npgsql.PostgresException { SqlState: "55P03" } or MySqlConnector.MySqlException { Number: 1205 })
                return true;
        return false;
    }

    private CastRun ReadCastSettings(IConfigurationRoot config)
    {
        // OPT-IN, unlike its siblings, because this is the one flag in the family whose "on" state DESTROYS DATA: it
        // emits the delete branch, which removes target rows the extracted source does not contain. An absent key must
        // not mean Insert/Update/Delete.
        var mergeDelete = config[SettingsKeys.ShouldCast.MergeDelete]?.ToLowerInvariant() == "true";

        var outputScriptsSetting = config[SettingsKeys.ShouldCast.OutputScripts];
        var outputScripts = outputScriptsSetting?.ToLowerInvariant() != "false";
        var outputContents = config[SettingsKeys.ShouldCast.OutputContentFiles]?.ToLowerInvariant() != "false";
        var contentsPath = ConfigHelper.PathSetting(config, SettingsKeys.ContentPath);
        var scriptPath = ConfigHelper.PathSetting(config, SettingsKeys.ScriptPath);
        var configureDataDelivery = CommandLineParser.ContainsSwitch("ConfigureDataDelivery")
            || config[SettingsKeys.ShouldCast.ConfigureDataDelivery]?.ToLowerInvariant() == "true";

        // Delivery content can be extracted as Xml (default Json), so a package can deploy on a SQL Server below the
        // OPENJSON cliff, or a consumer can read the file as XML. Resolved once the source is open
        // (ChooseXmlDeliveryEncoding): unset, a SQL Server source that cannot produce the Json extraction gets Xml.
        var deliveryEncoding = CommandLineParser.ValueOfSwitch("DeliveryEncoding", null)
            ?? config[SettingsKeys.ShouldCast.DeliveryEncoding];
        var templatePath = CommandLineParser.ValueOfSwitch("TemplatePath", null)
            ?? config[SettingsKeys.TemplatePath];
        // The delimiters come off once, as SchemaTongs takes them off: [acme] is the schema acme.
        var sourceSchemaSetting = Identifier.Unwrap(config[SettingsKeys.Source.Schema] ?? "", _platform) ?? "";

        // Always resolve the template root: schema-template detection must run even when Source.Schema is unset, so a
        // schema template without Source.Schema is refused cleanly.
        if (string.IsNullOrWhiteSpace(templatePath))
        {
            templatePath = FindTemplateRootPath(contentsPath);
            if (string.IsNullOrWhiteSpace(templatePath) && configureDataDelivery)
            {
                _progressLog.Warn($"  ContentPath '{contentsPath}' is not within a template (no Template.json found walking up). Disabling ConfigureDataDelivery.");
                configureDataDelivery = false;
            }
        }

        // Delivery takes precedence over merge scripts, per table: a table whose data delivery got configured this run
        // does not also get a merge script. A defaulted OutputScripts is a quiet Info; an explicit true is contradictory
        // config that is still overridden, so it warns.
        if (configureDataDelivery && outputScripts)
        {
            if (outputScriptsSetting == null)
                _progressLog.Info("  ConfigureDataDelivery is enabled; merge scripts will be suppressed for tables where data delivery is configured (OutputScripts defaulted).");
            else
                _progressLog.Warn("  ConfigureDataDelivery is enabled and OutputScripts is explicitly true — merge scripts will still be suppressed for tables where data delivery is configured. Delivery takes precedence.");
        }

        // Schema-template mode takes two signals: the target Template.json has a SchemaIdentificationScript, and
        // Source.Schema is set.
        var targetTemplateIsSchemaTemplate = !string.IsNullOrWhiteSpace(templatePath)
            && TargetTemplateHasSchemaIdentificationScript(templatePath);
        var sourceSchemaSet = !string.IsNullOrWhiteSpace(sourceSchemaSetting);

        if (targetTemplateIsSchemaTemplate && !sourceSchemaSet)
        {
            throw new RunFailedException(
                "Target template is a schema template (has SchemaIdentificationScript), but Source.Schema " +
                "is not set in DataTongs.settings.json. Set Source.Schema to the name of the source schema " +
                "you are extracting data from (typically a seed-tenant schema), or point DataTongs at a " +
                "regular template instead.");
        }

        if (!targetTemplateIsSchemaTemplate && sourceSchemaSet)
        {
            _progressLog.Warn($"  Source.Schema='{sourceSchemaSetting}' is set, but the target template is not a schema template " +
                              $"(no SchemaIdentificationScript). Source.Schema is ignored in regular extraction mode.");
        }

        var tokenizeScripts = config[SettingsKeys.ShouldCast.TokenizeScripts]?.ToLowerInvariant() != "false";
        if (tokenizeScripts && outputScripts && string.IsNullOrWhiteSpace(templatePath))
        {
            _progressLog.Info($"  ContentPath '{contentsPath}' is not within a template, and only a template can declare a script's content token, so each script holds its rows.");
            tokenizeScripts = false;
        }

        if (outputContents) DirectoryWrapper.GetFromFactory().CreateDirectory(contentsPath);
        if (outputScripts) DirectoryWrapper.GetFromFactory().CreateDirectory(scriptPath);

        var sourceDb = config[SettingsKeys.Source.Database];
        if (string.IsNullOrEmpty(sourceDb)) throw new RunFailedException("Source database is required. Set Source:Database in DataTongs.settings.json.");

        return new CastRun
        {
            DisableTriggers = config[SettingsKeys.ShouldCast.DisableTriggers]?.ToLowerInvariant() == "true",
            TokenizeScripts = tokenizeScripts,
            MergeUpdate = config[SettingsKeys.ShouldCast.MergeUpdate]?.ToLowerInvariant() != "false",
            MergeDelete = mergeDelete,
            DisableRules = config[SettingsKeys.ShouldCast.DisableRules]?.ToLowerInvariant() == "true",
            UpdateDescendents = config[SettingsKeys.ShouldCast.UpdateDescendents]?.ToLowerInvariant() != "false",
            OutputContents = outputContents,
            OutputScripts = outputScripts,
            ContentsPath = contentsPath,
            ScriptPath = scriptPath,
            ConfigureDataDelivery = configureDataDelivery,
            DeliveryEncoding = deliveryEncoding,
            TemplatePath = templatePath,
            SourceSchema = sourceSchemaSetting,
            SchemaTemplateMode = targetTemplateIsSchemaTemplate && sourceSchemaSet,
            SourceDb = sourceDb,
        };
    }

    private static List<TableConfig> ReadTablesToExtract(IConfigurationRoot config, bool schemaTemplateMode)
    {
        var tables = config.GetSection(SettingsKeys.TablesToExtract)
            .GetChildren()
            .Select(t => new TableConfig
            {
                TableName = t["Name"] ?? "",
                KeyColumns = t["KeyColumns"] ?? "",
                SelectColumns = t["SelectColumns"] ?? "",
                Filter = t["Filter"] ?? "",
                MergeType = t["MergeType"] ?? "",
                VariantName = t["VariantName"] ?? ""
            })
            .Where(t => !string.IsNullOrWhiteSpace(t.TableName))
            .ToList();

        // In schema-template mode Source.Schema is the one source schema for every entry, so a qualified name is refused.
        if (schemaTemplateMode)
        {
            for (var i = 0; i < tables.Count; i++)
            {
                if (tables[i].TableName.Contains('.'))
                {
                    throw new RunFailedException(
                        $"Table names in schema-template mode must be unqualified. " +
                        $"Tables[{i}].Name = \"{tables[i].TableName}\". " +
                        $"Use \"{tables[i].TableName.Split('.').Last()}\" and let Source.Schema specify the source. " +
                        $"Cross-schema data extraction (e.g., from dbo) goes in a separate DataTongs run targeting a regular template.");
                }
            }
        }

        return tables;
    }

    // The source's version is read once: the floor check, the encoding choice, and the merge builders' version gates.
    private CastRun DetectSource(IDbCommand cmd, CastRun run)
    {
        var basePlatform = _platform.GetBasePlatform();
        // SQL Server proceeds without a version (the Json encoding is the default); PostgreSQL and MySQL generate
        // version-specific scripts, so an undetectable or mismatched engine stops the run.
        var sourceVersion = basePlatform == Platform.SqlServer
            ? TargetVersionDetector.TryDetect(cmd, _platform, run.SourceDb)
            : TargetVersionDetector.Detect(cmd, _platform, run.SourceDb);
        // The engine floor SchemaQuench checks before a deploy: below it the extraction queries do not run.
        if (sourceVersion != null)
            PreFlightVersionGuard.CheckOrThrow(sourceVersion, $"Source {run.SourceDb}", run.SourceDb);

        var sqlServerSource = basePlatform == Platform.SqlServer ? sourceVersion : null;
        var extractAsXml = ChooseXmlDeliveryEncoding(run.DeliveryEncoding, _platform, sqlServerSource);
        if (extractAsXml && string.IsNullOrWhiteSpace(run.DeliveryEncoding) && sqlServerSource != null)
            _progressLog.Info($"  Delivery data is extracted as Xml: the source is SQL Server {sqlServerSource.RawVersion}, " +
                              "and the Json extraction needs SQL Server 2017. Set DeliveryEncoding to choose.");

        // The source version stands in for the target's: PostgreSQL below 15 has no MERGE, and MySQL/MariaDB delivery
        // differs by version (JSON_TABLE, the recursive-CTE shred, none on 5.7).
        var mySqlServerVersionNum = basePlatform == Platform.MySQL ? sourceVersion!.ServerComparable : 0;

        // When every table gets a script the settings alone decide this, so it is refused before anything is extracted.
        // With ConfigureDataDelivery only the tables delivery could not be configured for get one; those are checked per table.
        if (run.OutputScripts && !run.ConfigureDataDelivery && mySqlServerVersionNum is not (> 0 and < 800))
            RefuseUndeliverableScripts(extractAsXml, _platform, run.TokenizeScripts);

        return run with
        {
            ExtractAsXml = extractAsXml,
            PgServerVersionNum = basePlatform == Platform.PostgreSQL ? sourceVersion!.ServerComparable : 0,
            MySqlServerVersionNum = mySqlServerVersionNum,
            SourceIsMariaDb = basePlatform == Platform.MySQL && sourceVersion!.RawVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase),
            ExtractionTimeZone = basePlatform == Platform.MySQL ? "+00:00" : null,
        };
    }

    // True when the table counts as processed; false when it was skipped.
    private bool CastTable(IDbCommand cmd, TableConfig table, CastRun run)
    {
        _progressLog.Info($"  Casting data for: {table.TableName}");

        var parts = ParseTableName(table.TableName, run.SourceDb);
        // In schema-template mode the names are unqualified and Source.Schema names the source schema.
        var tableSchema = run.SchemaTemplateMode ? run.SourceSchema : parts.Schema;
        var tableName = parts.Name;

        // MySQL uses the database name for INFORMATION_SCHEMA queries, not a schema prefix
        var querySchema = _platform.GetBasePlatform() == Platform.MySQL ? run.SourceDb : tableSchema;
        var displayName = FormatTableName(tableSchema, tableName);
        // #390: EncodeTableDisplayName is the one place the file name stem is derived, and the merge script embeds this
        // token verbatim, so the file name and the script's {{key}} can never disagree.
        var encodedDisplayName = MergeScriptHelper.EncodeTableDisplayName(tableSchema, tableName, run.SchemaTemplateMode);
        var contentFileToken = $"{encodedDisplayName}.tabledata";

        var (exists, isGraphEdge) = SourceTableState(cmd, querySchema, tableName);
        if (!exists)
        {
            StopIfHeld(cmd, querySchema, tableName);
            SkipTable($"  Table {displayName} does not exist in source database. Skipping table.");
            return false;
        }

        if (isGraphEdge)
        {
            MarkIncomplete(TablesSkipped);
            _progressLog.Warn($"  Table {displayName} is a graph edge table. Its $from_id and $to_id name rows of other node " +
                              "tables by internal id, which delivery cannot translate, so it is not extracted. Skipping table.");
            return false;
        }

        var keyColumns = string.IsNullOrWhiteSpace(table.KeyColumns)
            ? MergeScriptHelper.GetKeyColumns(_platform, cmd, querySchema, tableName)
            : table.KeyColumns;

        if (string.IsNullOrWhiteSpace(keyColumns))
        {
            StopIfHeld(cmd, querySchema, tableName);
            SkipTable($"  No match columns found for {displayName}. Skipping table.");
            return false;
        }

        if (!IsValidKeyColumns(keyColumns))
        {
            SkipTable($"  Invalid KeyColumns '{keyColumns}' for {displayName}. Expected comma-separated column names (e.g., 'Col1,Col2'). Skipping table.");
            return false;
        }

        // Written without its key, the data could not be delivered.
        if (MergeScriptHelper.UnmatchableKey(_platform, cmd, querySchema, tableName, keyColumns) is { } unmatchable)
            throw new InvalidOperationException($"{displayName} is not extracted: {unmatchable} Its data file and merge script, if there are any, stay as they were.");

        var orderColumns = FormatOrderColumns(keyColumns);

        LogUnsupportedColumns(cmd, _platform, querySchema, tableName);

        var (tableData, extractedColumns) = ExtractTableData(cmd, table, run, tableSchema, querySchema, tableName, orderColumns, displayName);
        var noRows = string.IsNullOrEmpty(tableData) || tableData == "null" || tableData == "[]" || tableData == "<rows></rows>" || tableData == "<rows/>";
        var rowCount = noRows ? 0 : run.ExtractAsXml ? CountXmlRows(tableData) : CountRows(tableData, displayName);

        if (noRows)
        {
            var oldScript = Path.Join(run.ScriptPath, $"Populate {encodedDisplayName}.sql");
            var holdsOldRows = run is { OutputScripts: true, TokenizeScripts: false } && FileWrapper.GetFromFactory().Exists(oldScript);
            _progressLog.Info($"    No rows found for {displayName}.{(holdsOldRows ? "" : " Skipping merge script.")}");

            if (run.OutputContents)
            {
                // Empty markers differ by encoding: XML delivery shreds <rows></rows>, JSON shreds [].
                var emptyContentFilePath = Path.Join(run.ContentsPath, contentFileToken);
                _progressLog.Info($"    Writing contents to : {emptyContentFilePath}");
                FileWrapper.GetFromFactory().WriteAllText(emptyContentFilePath, run.ExtractAsXml ? "<rows></rows>" : "[]");
            }

            if (holdsOldRows)
            {
                _progressLog.Warn($"    {displayName} has no rows any more. The merge script an earlier run wrote for it holds rows, so it is written again without them.");
                WriteMergeScript(cmd, table, run, querySchema, tableName, run.ExtractAsXml ? "<rows></rows>" : "[]", keyColumns, null,
                    encodedDisplayName, contentFileToken, null);
            }

            return true;
        }

        _progressLog.Info($"    Extracted {rowCount} row(s) from {table.TableName}.");

        string contentFilePath = null;
        if (run.OutputContents)
        {
            contentFilePath = Path.Join(run.ContentsPath, contentFileToken);
            _progressLog.Info($"    Writing contents to : {contentFilePath}");
            FileWrapper.GetFromFactory().WriteAllText(contentFilePath, tableData);
        }

        var deliveryConfigured = run.ConfigureDataDelivery && !string.IsNullOrWhiteSpace(run.TemplatePath) && !string.IsNullOrEmpty(contentFilePath)
            && DataDeliveryConfiguratorImpl.GetFromFactory().Configure(new DataDeliveryConfiguratorContext
            {
                TemplateRootPath = run.TemplatePath,
                Platform = _platform.ToString(),
                TableSchema = tableSchema,
                SchemaTemplate = run.SchemaTemplateMode,
                TableName = tableName,
                ContentFilePath = contentFilePath,
                KeyColumns = keyColumns,
                Columns = _platform.GetBasePlatform() == Platform.SqlServer || run.ExtractAsXml ? extractedColumns : null,
                DefaultMergeType = run.MergeDelete ? "Insert/Update/Delete" : run.MergeUpdate ? "Insert/Update" : "Insert",
                ContentEncoding = run.ExtractAsXml ? "Xml" : "Json",
                TimeZone = run.ExtractionTimeZone,
                DisableTriggers = run.DisableTriggers,
                DisableRules = run.DisableRules,
                UpdateDescendents = run.UpdateDescendents,
                MergeTypeOverride = table.MergeType,
                KeyColumnsOverride = table.KeyColumns,
                MergeFilterOverride = table.Filter,
                VariantName = table.VariantName,
                ProgressLog = _progressLog.Info,
                WarningLog = _progressLog.Warn
            });

        // Delivery takes precedence, per table: a table whose delivery was configured this run gets no merge script.
        if (!run.OutputScripts || deliveryConfigured) return true;

        WriteMergeScript(cmd, table, run, querySchema, tableName, tableData, keyColumns, extractedColumns,
            encodedDisplayName, contentFileToken, contentFilePath);
        return true;
    }

    // The data, and the names of the columns it was read from: delivery takes its columns from the data, and FOR JSON and every
    // Xml form leave out a column that is NULL in every row. No names where the data itself has them all.
    private (string TableData, string Columns) ExtractTableData(IDbCommand cmd, TableConfig table, CastRun run,
        string tableSchema, string querySchema, string tableName, string orderColumns, string displayName)
    {
        RefuseSridClash(cmd, table, querySchema, tableName);

        // Native producer on SQL Server: the delivery XML shape the legacy-tier shred consumes directly.
        if (run.ExtractAsXml && _platform.GetBasePlatform() == Platform.SqlServer)
        {
            if (string.IsNullOrWhiteSpace(table.SelectColumns))
                return (GetTableDataXmlSqlServer(cmd, tableSchema, tableName, orderColumns, table.Filter),
                    SelectListNames(ColumnsToSelect(cmd, querySchema, tableName), _platform));
            var selected = ResultColumnsSqlServer(cmd, table.SelectColumns, tableSchema, tableName);
            return (GetSelectedDataXmlSqlServer(cmd, tableSchema, tableName, orderColumns, table.Filter, table.SelectColumns, selected),
                NameList(selected.Where(IsDeliverableSqlServer).Select(c => c.Name)));
        }

        // Every other engine has no native XML producer: the Json extraction is converted into the delivery XML shape,
        // so the file deploys through the SQL Server shred.
        if (_platform.GetBasePlatform() == Platform.MySQL)
        {
            var json = GetTableDataJsonMySql(cmd, querySchema, tableName, orderColumns, table.Filter, table.SelectColumns, run.SourceIsMariaDb);
            return (run.ExtractAsXml ? ToDeliveryXml(cmd, json, querySchema, tableName) : json, KeysOf(json, table, run));
        }

        var selectColumns = string.IsNullOrWhiteSpace(table.SelectColumns)
            ? ColumnsToSelect(cmd, querySchema, tableName)
            : table.SelectColumns;
        var tableData = GetTableDataJson(cmd, selectColumns, tableSchema, tableName, orderColumns, table.Filter);
        // SQL Server names a result column as the query spells it, and PostgreSQL folds an unquoted alias, so a configured
        // SelectColumns can give the file another spelling than the column's, which a merge script reads exactly. The
        // conversion to Xml finds a JSON column by its key too.
        if (!string.IsNullOrEmpty(tableData) && !string.IsNullOrWhiteSpace(table.SelectColumns))
            tableData = ContentKeys.Align(tableData, false, ContentKeys.ColumnNames(_platform, cmd, querySchema, tableName), displayName);
        if (_platform.GetBasePlatform() != Platform.SqlServer)
            return (run.ExtractAsXml ? ToDeliveryXml(cmd, tableData, querySchema, tableName) : tableData, KeysOf(tableData, table, run));
        var names = string.IsNullOrWhiteSpace(table.SelectColumns)
            ? SelectListNames(selectColumns, _platform)
            : NameList(ResultColumnsSqlServer(cmd, selectColumns, tableSchema, tableName).Where(c => c.Name.Length > 0).Select(c => c.Name));
        return (tableData, names);
    }

    private string KeysOf(string json, TableConfig table, CastRun run)
    {
        if (!run.ExtractAsXml && (!run.OutputScripts || string.IsNullOrWhiteSpace(table.SelectColumns))) return null;
        return NameList(MergeScriptHelper.GetJsonDataKeys(json));
    }

    private string NameList(IEnumerable<string> names) => names == null ? null : string.Join(",", names.Select(n => n.IndexOfAny([',', '[', ']', '"', '`']) < 0 ? n : Delimited(n, _platform)));

    // A hand-written SelectColumns can hold any expression, so the server names what it selects, and gives its type.
    private List<ColumnInfo> ResultColumnsSqlServer(IDbCommand cmd, string selectColumns, string tableSchema, string tableName)
    {
        cmd.CommandText = $"SELECT {selectColumns} FROM [{Identifier.EscapeDelimited(tableSchema, Platform.SqlServer)}].[{Identifier.EscapeDelimited(tableName, Platform.SqlServer)}] WITH (NOLOCK) WHERE 1 = 0";
        List<(string Name, string Type)> columns;
        using (var reader = cmd.ExecuteReader())
            // A CLR type comes back as database.sys.geography.
            columns = Enumerable.Range(0, reader.FieldCount).Select(i => (reader.GetName(i), reader.GetDataTypeName(i).Split('.')[^1])).ToList();
        var names = ContentKeys.Align(columns.Select(c => c.Name).ToList(), ContentKeys.ColumnNames(_platform, cmd, tableSchema, tableName), tableName);
        return names.Zip(columns, (name, column) => new ColumnInfo { Name = name, DataType = column.Type }).ToList();
    }

    // A hand-written SelectColumns can give the columns any name. MySQL checks the columns it is about to read.
    private void RefuseSridClash(IDbCommand cmd, TableConfig table, string querySchema, string tableName)
    {
        var platform = _platform.GetBasePlatform();
        if (platform == Platform.MySQL || !string.IsNullOrWhiteSpace(table.SelectColumns)) return;
        MergeScriptHelper.RefuseSridClash(_platform, MergeScriptHelper.GetColumnMetadata(_platform, cmd, querySchema, tableName));
    }

    // Worded as SQL Server's refusal is, so a table stops the same way on every engine.
    internal string ToDeliveryXml(IDbCommand cmd, string json, string tableSchema, string tableName)
    {
        try
        {
            return MergeScriptHelper.JsonPayloadToXml(json, MergeScriptHelper.JsonColumnNames(_platform, cmd, tableSchema, tableName));
        }
        catch (XmlCannotHoldCharacterException e)
        {
            var quote = _platform.GetBasePlatform() == Platform.MySQL ? "`" : "\"";
            var kind = e.Character < 0x20 ? "a control character" : char.IsSurrogate((char)e.Character) ? "a lone half of a surrogate pair" : "a character XML reserves";
            throw new DataException($"column {quote}{Identifier.EscapeDelimited(e.Column, _platform)}{quote} of {FormatTableName(tableSchema, tableName)} holds "
                                    + $"a character (0x{e.Character:X4}) that XML cannot hold ({kind}), so nothing was written for this table. "
                                    + "Json content encoding (ShouldCast:DeliveryEncoding Json) carries it exactly.", e);
        }
        catch (JsonReaderException e)
        {
            throw NotJson(FormatTableName(tableSchema, tableName), e);
        }
    }

    private void WriteMergeScript(IDbCommand cmd, TableConfig table, CastRun run, string querySchema, string tableName,
        string tableData, string keyColumns, string extractedColumns, string encodedDisplayName, string contentFileToken,
        string contentFilePath)
    {
        if (run.MySqlServerVersionNum is > 0 and < 800)
        {
            _progressLog.Warn($"    Skipping data delivery script for {tableName}: automatic data delivery requires MySQL 8.0 " +
                              $"(detected {run.MySqlServerVersionNum / 100}.{run.MySqlServerVersionNum % 100}); use manual data scripts.");
            MarkIncomplete(ScriptsNotWritten);
            return;
        }

        RefuseUndeliverableScripts(run.ExtractAsXml, _platform, run.TokenizeScripts);

        // #390: wire the ScriptTokens entry the script's {{key}} placeholder needs, with the key already in the file
        // name. It takes a written content file; without one the script cannot deploy. Only a template tokenizes.
        if (run.TokenizeScripts)
        {
            if (!string.IsNullOrEmpty(contentFilePath))
            {
                MergeScriptTokenConfiguratorImpl.GetFromFactory().Configure(new MergeScriptTokenConfiguratorContext
                {
                    TemplateRootPath = run.TemplatePath,
                    TokenKey = contentFileToken,
                    ContentFilePath = contentFilePath,
                    ProgressLog = _progressLog.Info,
                    WarningLog = _progressLog.Warn
                });
            }
            else
            {
                _progressLog.Warn($"    Cannot wire the '{{{{{contentFileToken}}}}}' token for {tableName}: " +
                                  "OutputContentFiles is disabled, so no .tabledata file was written. " +
                                  "The generated script will not deploy without manual ScriptTokens configuration.");
                MarkIncomplete(ScriptsNeedingTokens);
            }
        }

        // A MySQL/MariaDB script names the table alone, so it writes into the database it is deployed to.
        var destSchemaOverride = run.SchemaTemplateMode ? "{{SchemaName}}" : _platform.GetBasePlatform() == Platform.MySQL ? "" : null;
        var mergeSQL = MergeScriptHelper.BuildMergeScript(_platform, cmd, querySchema, tableName, tableData,
            keyColumns, run.MergeUpdate, run.MergeDelete, run.DisableTriggers, run.TokenizeScripts, table.Filter,
            run.DisableRules, run.UpdateDescendents, destSchemaOverride, run.PgServerVersionNum, run.MySqlServerVersionNum,
            run.ExtractAsXml ? "Xml" : "Json", contentFileToken, declaredColumns: extractedColumns,
            declaredColumnsOnly: !string.IsNullOrWhiteSpace(table.SelectColumns));

        if (run.ExtractionTimeZone != null)
            mergeSQL = MySqlSessionSettings.WithTimeZone(mergeSQL, run.ExtractionTimeZone);

        var scriptFilePath = Path.Join(run.ScriptPath, $"Populate {encodedDisplayName}.sql");
        _progressLog.Info($"    Writing merge script to : {scriptFilePath}");
        FileWrapper.GetFromFactory().WriteAllText(scriptFilePath, mergeSQL);
    }

    private void LogSummary(int tablesProcessed, int errors)
    {
        _progressLog.Info("=== DataTongs Summary ===");
        _progressLog.Info($"  Tables processed: {tablesProcessed}");
        if (_incomplete.TryGetValue(TablesSkipped, out var skipped)) _progressLog.Info($"  Skipped: {skipped}");
        if (errors > 0) _progressLog.Info($"  Failed: {errors}");
        var shortfalls = _incomplete.Where(i => i.Key != TablesSkipped).Select(i => $"{i.Value} {i.Key}").ToList();
        if (shortfalls.Count > 0) _progressLog.Info($"  Incomplete: {string.Join(", ", shortfalls)}");
        // The exit code is otherwise unexplained: the run ends "completed" either way.
        if (ExitCode == 2)
            _progressLog.Info($"Exit code 2: {errors} table(s) failed; see Errors.log.");
        else if (ExitCode == 1)
            _progressLog.Info($"Exit code 1: the run did not produce everything asked of it ({string.Join(", ", _incomplete.Select(i => $"{i.Value} {i.Key}"))}); each is logged above.");
        _progressLog.Info("DataTongs completed.");
    }

    private const string TablesSkipped = "table(s) skipped";
    private const string ScriptsNotWritten = "delivery script(s) not written";
    private const string ScriptsNeedingTokens = "script(s) that need a ScriptTokens entry to deploy";
    private const string ColumnsLeftOut = "column(s) left out";
    private readonly Dictionary<string, int> _incomplete = new();

    private void MarkIncomplete(string kind)
    {
        Incomplete = true;
        _incomplete[kind] = _incomplete.GetValueOrDefault(kind) + 1;
    }

    private void SkipTable(string message)
    {
        MarkIncomplete(TablesSkipped);
        _progressLog.Error(message);
        _errorLog.Error(message.Trim());
    }

    /// <summary>
    /// Returns true when the <c>Template.json</c> at <paramref name="templateRoot"/> has a
    /// non-empty <c>SchemaIdentificationScript</c> field — i.e. the target template is a
    /// schema template (design §8.1, signal 1). Reads the file directly via JObject rather
    /// than going through <c>Template.Load</c> because we only need one scalar field and
    /// the full load path requires the Product to be set, which DataTongs does not have
    /// in its calling context.
    /// </summary>
    internal static bool TargetTemplateHasSchemaIdentificationScript(string templateRoot)
    {
        if (string.IsNullOrWhiteSpace(templateRoot)) return false;

        var templateJsonPath = Path.Join(templateRoot, "Template.json");
        var fileWrapper = FileWrapper.GetFromFactory();
        if (!fileWrapper.Exists(templateJsonPath)) return false;

        try
        {
            var json = fileWrapper.ReadAllText(templateJsonPath);
            if (string.IsNullOrWhiteSpace(json)) return false;
            var obj = JsonText.ParseObject(json);
            var scriptValue = obj[JsonText.Key(obj, "SchemaIdentificationScript")]?.ToString();
            return !string.IsNullOrWhiteSpace(scriptValue);
        }
        catch
        {
            // Malformed Template.json is not our problem to diagnose here — the engine
            // surfaces a richer error at quench time. Return false so DataTongs falls
            // back to regular mode.
            return false;
        }
    }

    /// <summary>
    /// Walks up from <paramref name="contentPath"/> (a Tables-sibling directory such as
    /// a template's Content/ folder) looking for the nearest ancestor containing a
    /// Template.json file, and returns that ancestor. Returns null when no Template.json
    /// is found — typically because the user is running DataTongs outside of a template.
    /// </summary>
    internal static string FindTemplateRootPath(string contentPath)
    {
        if (string.IsNullOrWhiteSpace(contentPath)) return null;

        var dir = Path.GetFullPath(contentPath);
        while (!string.IsNullOrEmpty(dir))
        {
            var candidate = Path.Join(dir, "Template.json");
            if (FileWrapper.GetFromFactory().Exists(candidate))
                return dir;

            var parent = Path.GetDirectoryName(dir);
            if (parent == null || parent == dir) return null;
            dir = parent;
        }

        return null;
    }

    #region Table Name Parsing

    internal (string Schema, string Name) ParseTableName(string fullName, string databaseName = null)
    {
        // Split at the dot between the parts only: a delimited name ([Sales.Q1], "a.b", `a.b`) keeps its own.
        var (schema, name) = Identifier.SplitQualifiedName(fullName.Trim(), _platform);
        name = name.Trim();

        // MySQL has no schema concept — database.table is the only dotted form.
        // The prefix is the source database (RefuseTablesOfAnotherDatabase), which the connection already names.
        if (_platform.GetBasePlatform() == Platform.MySQL)
            return ("", name);

        if (schema != null)
            return (schema.Trim(), name);

        var defaultSchema = _platform.GetBasePlatform() switch
        {
            Platform.SqlServer => "dbo",
            Platform.PostgreSQL => "public",
            _ => ""
        };

        return (defaultSchema, name);
    }

    /// <summary>
    /// Formats schema.table for filenames and display. MySQL tables have no schema prefix.
    /// </summary>
    internal string FormatTableName(string tableSchema, string tableName) =>
        string.IsNullOrEmpty(tableSchema) ? tableName : $"{tableSchema}.{tableName}";

    #endregion

    #region Order Columns Formatting

    internal string FormatOrderColumns(string keyColumns)
    {
        var (open, close) = _platform.GetBasePlatform() switch
        {
            Platform.SqlServer => ("[", "]"),
            Platform.PostgreSQL => ("\"", "\""),
            Platform.MySQL => ("`", "`"),
            _ => (null, null)
        };
        if (open == null) return keyColumns;
        // Each key of the list, its nullable marker dropped and its delimiters put back with the name's own escaped.
        return string.Join(",", Identifier.SplitDelimitedList(keyColumns, _platform)
            .Select(c => open + Identifier.EscapeDelimited(Identifier.Unwrap(c.TrimStart('*').Trim(), _platform), _platform) + close));
    }

    internal static bool IsValidKeyColumns(string keyColumns)
    {
        if (string.IsNullOrWhiteSpace(keyColumns)) return false;

        // Reject JSON array syntax: starts with ["
        var trimmed = keyColumns.TrimStart();
        if (trimmed.StartsWith("[\"", StringComparison.Ordinal) || trimmed == "[]") return false;

        // Split on comma and verify each segment is non-empty after trimming
        var segments = keyColumns.Split(',');
        return segments.All(s => !string.IsNullOrWhiteSpace(s));
    }

    #endregion

    #region Table Existence Checks

    // One query on SQL Server: whether the table exists, and whether it is a graph edge table (2017+). OBJECTPROPERTYEX's
    // IsEdge is NULL on 2017, so an edge is a graph table with the visible $edge_id_ pseudo column.
    private (bool Exists, bool IsGraphEdge) SourceTableState(IDbCommand cmd, string schemaOrDb, string tableName)
    {
        if (_platform.GetBasePlatform() != Platform.SqlServer) return (TableExists(cmd, schemaOrDb, tableName), false);
        var id = SqlServerObjectId(schemaOrDb, tableName);
        cmd.CommandText = $"SELECT CASE WHEN {id} IS NULL THEN 0 WHEN {MergeScriptHelper.SqlServerIsGraphTable(id)} " +
                          $"AND EXISTS (SELECT 1 FROM sys.columns e WHERE e.[object_id] = {id} AND e.[name] LIKE '$edge[_]id[_]%') THEN 2 ELSE 1 END";
        var state = Convert.ToInt32(cmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
        return (state > 0, state == 2);
    }

    internal bool TableExists(IDbCommand cmd, string schemaOrDb, string tableName)
    {
        return _platform.GetBasePlatform() switch
        {
            Platform.SqlServer => TableExistsSqlServer(cmd, schemaOrDb, tableName),
            Platform.PostgreSQL => TableExistsPostgreSql(cmd, schemaOrDb, tableName),
            Platform.MySQL => TableExistsMySql(cmd, schemaOrDb, tableName),
            _ => throw new Exception($"Unsupported platform: {_platform}")
        };
    }

    // The table's id from its quoted two-part name, as a Unicode literal: unquoted, a name holding a dot or a bracket
    // named another object or none, and a character outside the code page was lost.
    private static string SqlServerObjectId(string schema, string table) =>
        $"OBJECT_ID(N'{$"[{Identifier.EscapeDelimited(schema, Platform.SqlServer)}].[{Identifier.EscapeDelimited(table, Platform.SqlServer)}]".Replace("'", "''")}')";

    private static bool TableExistsSqlServer(IDbCommand cmd, string tableSchema, string tableName)
    {
        cmd.CommandText = $"SELECT CAST(CASE WHEN {SqlServerObjectId(tableSchema, tableName)} IS NOT NULL THEN 1 ELSE 0 END AS BIT)";
        return cmd.ExecuteScalar() as bool? ?? false;
    }

    private static bool TableExistsPostgreSql(IDbCommand cmd, string tableSchema, string tableName)
    {
        cmd.CommandText = $"SELECT EXISTS (SELECT * FROM pg_class tbl JOIN pg_namespace ns ON ns.oid = tbl.relnamespace WHERE ns.nspname = '{tableSchema.Replace("'", "''")}' AND tbl.relname = '{tableName.Replace("'", "''")}');";
        return cmd.ExecuteScalar() as bool? ?? false;
    }

    private static string Literal(string value) => MySqlNameMatch.Literal(value);

    private static bool TableExistsMySql(IDbCommand cmd, string databaseName, string tableName)
    {
        databaseName = databaseName.Trim().Trim('`');
        tableName = tableName.Trim().Trim('`');
        cmd.CommandText = $@"
SELECT EXISTS (
    SELECT 1 FROM INFORMATION_SCHEMA.TABLES
    WHERE {MySqlNameMatch.Folded("TABLE_SCHEMA", Literal(databaseName))}
      AND {MySqlNameMatch.Folded("TABLE_NAME", Literal(tableName))}
      AND TABLE_TYPE = 'BASE TABLE'
);";
        var result = cmd.ExecuteScalar();
        return Convert.ToInt64(result, CultureInfo.InvariantCulture) == 1;
    }

    #endregion

    #region Select Columns

    // The output names of a select list DataTongs built: each item ends in its bracketed name or alias. A name that holds a
    // comma is written in the platform's delimiters, so the list reads back whole (MergeScriptHelper.DeclaredColumnNames).
    internal static string SelectListNames(string selectList, Platform platform = Platform.SqlServer)
    {
        if (string.IsNullOrWhiteSpace(selectList)) return null;
        var names = System.Text.RegularExpressions.Regex.Matches(selectList, @"\[(?<n>(?:[^\]]|\]\])+)\](?=\s*(?:,|$))")
            .Select(m => m.Groups["n"].Value.Replace("]]", "]"))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return names.Count == 0 ? null : string.Join(",", names.Select(n => n.Contains(',') ? Delimited(n, platform) : n));
    }

    private static string Delimited(string name, Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.PostgreSQL => $"\"{name.Replace("\"", "\"\"")}\"",
        Platform.MySQL => $"`{name.Replace("`", "``")}`",
        _ => $"[{name.Replace("]", "]]")}]"
    };

    internal string GetSelectColumns(IDbCommand cmd, string schemaOrDb, string tableName)
    {
        return _platform.GetBasePlatform() switch
        {
            Platform.SqlServer => GetSelectColumnsSqlServer(cmd, schemaOrDb, tableName),
            Platform.PostgreSQL => GetSelectColumnsPostgreSql(cmd, schemaOrDb, tableName),
            Platform.MySQL => GetSelectColumnsMySql(cmd, schemaOrDb, tableName),
            _ => throw new Exception($"Unsupported platform: {_platform}")
        };
    }

    // Joined with FOR XML PATH, which every compatibility level parses: STRING_AGG's WITHIN GROUP is parsed only from
    // level 110, so a level-100 source failed every table (#573).
    private static string GetSelectColumnsSqlServer(IDbCommand cmd, string tableSchema, string tableName)
    {
        cmd.CommandText = $@"
SELECT STUFF((SELECT ',' + CASE WHEN c.DATA_TYPE IN ('geography', 'geometry')
                       THEN QUOTENAME(c.COLUMN_NAME) + '.ToString() AS ' + QUOTENAME(c.COLUMN_NAME) + ', ' + QUOTENAME(c.COLUMN_NAME) + '.STSrid AS ' + QUOTENAME(c.COLUMN_NAME + '.STSrid')
                       WHEN c.DATA_TYPE = 'hierarchyid'
                       THEN QUOTENAME(c.COLUMN_NAME) + '.ToString() AS ' + QUOTENAME(c.COLUMN_NAME)
                       -- A vector as its text, which SQL Server writes exactly; FOR JSON would write an array delivery cannot read.
                       WHEN c.DATA_TYPE = 'vector'
                       THEN 'CAST(' + QUOTENAME(c.COLUMN_NAME) + ' AS NVARCHAR(MAX)) AS ' + QUOTENAME(c.COLUMN_NAME)
                       ELSE QUOTENAME(c.COLUMN_NAME) END
  FROM INFORMATION_SCHEMA.COLUMNS c
  JOIN sys.columns sc ON sc.[object_id] = OBJECT_ID(QUOTENAME(c.TABLE_SCHEMA) + '.' + QUOTENAME(c.TABLE_NAME)) AND sc.[name] = c.COLUMN_NAME
  LEFT JOIN sys.computed_columns cc ON cc.[name] = c.COLUMN_NAME
                                                 AND cc.[object_id] = OBJECT_ID(QUOTENAME(c.TABLE_SCHEMA) + '.' + QUOTENAME(c.TABLE_NAME))
  WHERE c.TABLE_SCHEMA = N'{tableSchema.Replace("'", "''")}' AND c.TABLE_NAME = N'{tableName.Replace("'", "''")}'
    AND cc.[name] IS NULL
    {MergeScriptHelper.SqlServerGraphColumnFilter}AND c.DATA_TYPE NOT IN ('sql_variant', 'rowversion', 'timestamp')
  ORDER BY c.COLUMN_NAME
  FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '')
";
        return cmd.ExecuteScalar()?.ToString();
    }

    private static string GetSelectColumnsPostgreSql(IDbCommand cmd, string tableSchema, string tableName)
    {
        cmd.CommandText = $@"
SELECT STRING_AGG(
    CASE WHEN c.udt_name IN ('geometry','geography')
         THEN 'ST_AsText(""' || replace(c.column_name, '""', '""""') || '"") AS ""' || replace(c.column_name, '""', '""""') || '"", ST_SRID(""' || replace(c.column_name, '""', '""""') || '"") AS ""' || replace(c.column_name, '""', '""""') || '.STSrid""'
         WHEN c.udt_name = 'bytea'
         THEN 'encode(""' || replace(c.column_name, '""', '""""') || '"", ''base64'') AS ""' || replace(c.column_name, '""', '""""') || '""'
         -- An array as PostgreSQL's own literal, which keeps its dimensions, bounds and quoting; joining it on '*,*'
         -- flattened a two-dimensional array, lost non-default lower bounds, and split any element containing the delimiter.
         WHEN LEFT(c.udt_name, 1) = '_'
         THEN '""' || replace(c.column_name, '""', '""""') || '""::text AS ""' || replace(c.column_name, '""', '""""') || '""'
         -- The single-byte char type; a non-ASCII byte is written as its signed number (always '-' and digits, which no
         -- char text can be), since its text form is an escape that PostgreSQL before 15 cannot read back.
         WHEN c.udt_name = 'char'
         THEN 'CASE WHEN ""' || replace(c.column_name, '""', '""""') || '""::int < 0 THEN (""' || replace(c.column_name, '""', '""""') || '""::int)::text ELSE ""' || replace(c.column_name, '""', '""""') || '""::text END AS ""' || replace(c.column_name, '""', '""""') || '""'
         ELSE '""' || replace(c.column_name, '""', '""""') || '""' END, ',' ORDER BY c.column_name)
  FROM information_schema.columns c
  JOIN pg_class cls ON cls.relname = c.table_name
  JOIN pg_namespace ns ON ns.oid = cls.relnamespace AND ns.nspname = c.table_schema
  JOIN pg_attribute a ON a.attrelid = cls.oid AND a.attname = c.column_name AND NOT a.attisdropped AND a.attgenerated = ''
  WHERE c.table_schema = '{tableSchema.Replace("'", "''")}'
    AND c.table_name = '{tableName.Replace("'", "''")}'
    AND c.udt_name NOT IN ('tsvector', 'tsquery', 'money', 'box', 'circle', 'line', 'lseg', 'path')
    AND NOT EXISTS (SELECT 1 FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace
                    WHERE t.typname = c.udt_name AND n.nspname = c.udt_schema AND t.typtype = 'c');
";
        return cmd.ExecuteScalar()?.ToString();
    }

    private static string GetSelectColumnsMySql(IDbCommand cmd, string databaseName, string tableName)
    {
        databaseName = databaseName.Trim().Trim('`');
        tableName = tableName.Trim().Trim('`');
        cmd.CommandText = $@"
SELECT GROUP_CONCAT(
    CASE
        WHEN c.DATA_TYPE IN ('binary','varbinary','tinyblob','blob','mediumblob','longblob','vector')
            THEN CONCAT('REPLACE(REPLACE(TO_BASE64(`', c.COLUMN_NAME, '`), ''\n'', ''''), ''\r'', '''') AS `', c.COLUMN_NAME, '`')
        WHEN c.DATA_TYPE IN ('geometry','point','linestring','polygon','multipoint','multilinestring','multipolygon','geometrycollection','geomcollection')
            THEN CONCAT('ST_AsText(`', c.COLUMN_NAME, '`) AS `', c.COLUMN_NAME, '`, ST_SRID(`', c.COLUMN_NAME, '`) AS `', c.COLUMN_NAME, '.STSrid`')
        WHEN c.DATA_TYPE = 'bit'
            THEN CONCAT('CAST(`', c.COLUMN_NAME, '` AS UNSIGNED) AS `', c.COLUMN_NAME, '`')
        WHEN c.DATA_TYPE IN ('date')
            THEN CONCAT('DATE_FORMAT(`', c.COLUMN_NAME, '`, ''%Y-%m-%d'') AS `', c.COLUMN_NAME, '`')
        WHEN c.DATA_TYPE IN ('datetime','timestamp')
            THEN CONCAT('DATE_FORMAT(`', c.COLUMN_NAME, '`, ''%Y-%m-%dT%H:%i:%s'') AS `', c.COLUMN_NAME, '`')
        WHEN c.DATA_TYPE = 'time'
            THEN CONCAT('TIME_FORMAT(`', c.COLUMN_NAME, '`, ''%H:%i:%s'') AS `', c.COLUMN_NAME, '`')
        ELSE CONCAT('`', c.COLUMN_NAME, '`')
    END
    ORDER BY c.ORDINAL_POSITION SEPARATOR ',')
  FROM INFORMATION_SCHEMA.COLUMNS c
  WHERE {MySqlNameMatch.Folded("c.TABLE_SCHEMA", Literal(databaseName))}
    AND {MySqlNameMatch.Folded("c.TABLE_NAME", Literal(tableName))}
    AND (c.GENERATION_EXPRESSION IS NULL OR c.GENERATION_EXPRESSION = '')
";
        return cmd.ExecuteScalar()?.ToString();
    }

    #endregion

    #region Table Data JSON Extraction

    internal string GetTableDataJson(IDbCommand cmd, string selectColumns, string schemaOrDb,
        string tableName, string orderColumns, string filter)
    {
        return _platform.GetBasePlatform() switch
        {
            Platform.SqlServer => GetTableDataJsonSqlServer(cmd, selectColumns, schemaOrDb, tableName, orderColumns, filter),
            Platform.PostgreSQL => GetTableDataJsonPostgreSql(cmd, selectColumns, schemaOrDb, tableName, orderColumns, filter),
            Platform.MySQL => GetTableDataJsonMySql(cmd, schemaOrDb, tableName, orderColumns, filter, null),
            _ => throw new Exception($"Unsupported platform: {_platform}")
        };
    }

    private static string GetTableDataJsonSqlServer(IDbCommand cmd, string selectColumns, string tableSchema,
        string tableName, string orderColumns, string filter)
    {
        var floats = FloatColumnsSqlServer(cmd, tableSchema, tableName);
        selectColumns = ReplaceNamedColumns(selectColumns, floats, n => $"N'{FloatMark}' + CONVERT(VARCHAR(30), CAST({n} AS FLOAT), 3) AS {n}");
        // By the column, not by the text of the same name in the select list.
        orderColumns = ReplaceNamedColumns(orderColumns, floats, n => $"[{Identifier.EscapeDelimited(tableName, Platform.SqlServer)}].{n}");
        cmd.CommandText = $@"
SELECT CAST((
SELECT {selectColumns}
  FROM [{Identifier.EscapeDelimited(tableSchema, Platform.SqlServer)}].[{Identifier.EscapeDelimited(tableName, Platform.SqlServer)}] WITH (NOLOCK)
  {(string.IsNullOrWhiteSpace(filter) ? "" : $"WHERE {filter}")}
  ORDER BY {orderColumns}
  FOR JSON AUTO) AS NVARCHAR(MAX))
";
        return FormatJsonResult(JsonText.EscapeLoneSurrogates(MarkedFloat.Replace(cmd.ExecuteScalar()?.ToString() ?? "", "$1")));
    }

    // FOR JSON writes a float with 16 significant digits, where about one double in four needs 17, and a real with 8, where
    // some need 9. Style 3 (SQL Server 2016, as FOR JSON is) writes enough for both, but only as text, so the text is marked
    // and then written as the number it is. The mark is this process's own, so no stored value can hold it.
    internal static readonly string FloatMark = $"float-{Guid.NewGuid():N}:";
    private static readonly Regex MarkedFloat = new($"\"{FloatMark}([-+.0-9e]+)\"", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex MarkedFloatBytes = new($"{FloatMark}([0-9A-F]{{16}})", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // In the form style 3 gives, so the package is the same whichever version it was extracted from.
    internal static string WriteFloatBytes(string rows) => MarkedFloatBytes.Replace(rows, m =>
        BitConverter.Int64BitsToDouble(long.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture))
            .ToString("e16", CultureInfo.InvariantCulture));

    // By the names as they are; a configured list may spell one in another case, which counts where no column has that spelling.
    private static Func<string, bool> FloatColumnsSqlServer(IDbCommand cmd, string tableSchema, string tableName)
    {
        cmd.CommandText = $@"
SELECT c.COLUMN_NAME, CASE WHEN c.DATA_TYPE IN ('float', 'real') THEN 1 ELSE 0 END
  FROM INFORMATION_SCHEMA.COLUMNS c
  WHERE c.TABLE_SCHEMA = N'{tableSchema.Replace("'", "''")}' AND c.TABLE_NAME = N'{tableName.Replace("'", "''")}'";
        var isFloat = new Dictionary<string, bool>(StringComparer.Ordinal);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) isFloat[reader.GetString(0)] = reader.GetInt32(1) == 1;
        return name => isFloat.TryGetValue(name, out var exact)
            ? exact
            : isFloat.Any(c => c.Value && string.Equals(c.Key, name, StringComparison.OrdinalIgnoreCase));
    }

    // Only an item that is a column's name alone: a configured SelectColumns may hold an expression, which stays as written.
    private static string ReplaceNamedColumns(string list, Func<string, bool> applies, Func<string, string> replacement)
    {
        return string.Join(", ", Identifier.SplitDelimitedList(list, Platform.SqlServer).Select(item =>
        {
            var name = Identifier.Unwrap(item, item.StartsWith('"') ? Platform.PostgreSQL : Platform.SqlServer);
            return applies(name) ? replacement($"[{Identifier.EscapeDelimited(name, Platform.SqlServer)}]") : item;
        }));
    }

    private static string GetTableDataJsonPostgreSql(IDbCommand cmd, string selectColumns, string tableSchema,
        string tableName, string orderColumns, string filter)
    {
        cmd.CommandText = $@"
SELECT JSON_AGG(ROW_TO_JSON(tbl))
  FROM(SELECT {selectColumns}
         FROM ""{Identifier.EscapeDelimited(tableSchema, Platform.PostgreSQL)}"".""{Identifier.EscapeDelimited(tableName, Platform.PostgreSQL)}""
         -- The table's own rows, not an inheritance child's -- what ONLY read -- except that a partitioned table holds none
         -- of its own: every row is in a partition, and ONLY read nothing at all.
        WHERE (tableoid = '""{Identifier.EscapeDelimited(tableSchema, Platform.PostgreSQL).Replace("'", "''")}"".""{Identifier.EscapeDelimited(tableName, Platform.PostgreSQL).Replace("'", "''")}""'::regclass
               OR (SELECT c.relkind FROM pg_class c WHERE c.oid = '""{Identifier.EscapeDelimited(tableSchema, Platform.PostgreSQL).Replace("'", "''")}"".""{Identifier.EscapeDelimited(tableName, Platform.PostgreSQL).Replace("'", "''")}""'::regclass) = 'p')
{(string.IsNullOrWhiteSpace(filter) ? "" : $"          AND ({filter})")}
         ORDER BY {orderColumns}) tbl
";
        return FormatJsonResult(cmd.ExecuteScalar()?.ToString() ?? "");
    }

    // Each column is read in the form its type needs, so an entry has to be a column: with its name as an alias at most.
    private static readonly Regex AliasedColumnMySql = new(@"^(?<column>`(?:[^`]|``)+`|[^\s`]+)(?:\s+AS)?\s+(?<alias>`(?:[^`]|``)+`|[^\s`]+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static HashSet<string> SelectedColumnsMySql(string selectColumns, IReadOnlyCollection<string> columns, string tableName)
    {
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Identifier.SplitDelimitedList(selectColumns, Platform.MySQL).Select(e => e.Trim()).Where(e => e.Length > 0))
        {
            // A name with a space in it reads like a column and its alias.
            if (columns.Contains(entry, StringComparer.OrdinalIgnoreCase))
            {
                selected.Add(entry);
                continue;
            }
            var aliased = AliasedColumnMySql.Match(entry);
            var name = Identifier.Unwrap(aliased.Success ? aliased.Groups["column"].Value : entry, Platform.MySQL);
            var renamed = aliased.Success && !name.Equals(Identifier.Unwrap(aliased.Groups["alias"].Value, Platform.MySQL), StringComparison.OrdinalIgnoreCase);
            if (renamed || !columns.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"SelectColumns entry '{entry}' is not a column of `{tableName}` that can be extracted. On MySQL and MariaDB each entry is the name of one; an expression is not read.");
            selected.Add(name);
        }
        return selected;
    }

    internal string GetTableDataJsonMySql(IDbCommand cmd, string databaseName,
        string tableName, string orderColumns, string filter, string configSelectColumns, bool? isMariaDb = null)
    {
        databaseName = databaseName.Trim().Trim('`');
        tableName = tableName.Trim().Trim('`');

        // Get structured column info for type-aware JSON generation
        // A configured SelectColumns narrows the real column list rather than replacing it: read as plain varchar, the
        // selected columns lost every type-aware form below -- binary unencoded, BIT, geometry, ZEROFILL, dates.
        var columns = GetMySqlColumnInfo(cmd, databaseName, tableName);
        if (columns.Count == 0) StopWithoutColumns(cmd, databaseName, tableName);
        if (!string.IsNullOrWhiteSpace(configSelectColumns))
        {
            var selected = SelectedColumnsMySql(configSelectColumns, columns.Select(c => c.Name).ToList(), tableName);
            columns = columns.Where(c => selected.Contains(c.Name)).ToList();
        }
        MergeScriptHelper.RefuseSridClash(_platform, columns.Select(c => (c.Name, MergeScriptHelper.IsGeometryTypeMySql(c.DataType))).ToList());

        var mariaDb = isMariaDb ?? IsMariaDb(cmd);
        if (mariaDb) MarkJsonReadAsText(cmd, databaseName, tableName, columns);
        var jsonObjectArgs = columns.Select(c => FormatColumnForJsonObject(c, mariaDb)).ToList();
        var row = columns.Any(c => c.JsonNotNested) ? RowFromParts(columns, jsonObjectArgs)
            : $@"JSON_OBJECT(
            {string.Join(",\n            ", jsonObjectArgs)}
        )";
        var whereClause = string.IsNullOrWhiteSpace(filter) ? "" : $"WHERE {filter}";

        var qualifiedTable = $"`{Identifier.EscapeDelimited(databaseName, Platform.MySQL)}`.`{Identifier.EscapeDelimited(tableName, Platform.MySQL)}`";

        // One row per read, joined here the way each engine's JSON_ARRAYAGG prints an array. Aggregated on the server, the
        // rows came back NULL, with only a warning, once they passed max_allowed_packet (4 MiB by default on MySQL 5.7), and
        // a NULL was written as an empty table.
        cmd.CommandText = $@"
SELECT {row} AS row_json
FROM {qualifiedTable}
{whereClause}
ORDER BY {orderColumns};";
        var separator = mariaDb ? "," : ", ";
        var json = new StringBuilder("[");
        using (SourceLockTimeout.WaitWhole(cmd, _platform))
        using (var reader = cmd.ExecuteReader())
        {
            var first = true;
            while (reader.Read())
            {
                if (!first) json.Append(separator);
                json.Append(reader.GetValue(0)?.ToString());
                first = false;
            }
        }
        return json.Append(']').ToString();
    }

    // Delivery reads a column with a json_valid check as JSON. JSON_OBJECT does not always: MariaDB 10.4 writes every such column as a
    // string of its text, and later versions one whose check is the user's own, so each value came back from a delivery as that
    // string. One stored value shows what this server does with the column.
    private static void MarkJsonReadAsText(IDbCommand cmd, string databaseName, string tableName, List<ColumnInfo> columns)
    {
        if (!columns.Any(c => c.DataType.Contains("text", StringComparison.OrdinalIgnoreCase) || c.DataType.Contains("char", StringComparison.OrdinalIgnoreCase))) return;
        var json = MergeScriptHelper.JsonColumnNames(Platform.MariaDb, cmd, databaseName, tableName);
        foreach (var column in columns.Where(c => json.Contains(c.Name)))
        {
            var name = $"`{Identifier.EscapeDelimited(column.Name, Platform.MySQL)}`";
            cmd.CommandText = $"SELECT JSON_OBJECT('v', {name}), {name}, JSON_OBJECT({MySqlNameMatch.Literal("v")}, JSON_COMPACT({name})), CONVERT(JSON_COMPACT({name}) USING utf8mb4) FROM `{Identifier.EscapeDelimited(databaseName, Platform.MySQL)}`." +
                              $"`{Identifier.EscapeDelimited(tableName, Platform.MySQL)}` WHERE {name} IS NOT NULL LIMIT 1";
            using var wait = SourceLockTimeout.WaitWhole(cmd, Platform.MariaDb);
            using var reader = cmd.ExecuteReader();
            column.JsonReadAsText = reader.Read() && JsonText.IsStringOf(reader.GetString(0), "v", reader.GetString(1));
            column.JsonNotNested = column.JsonReadAsText && JsonText.IsStringOf(reader.GetString(2), "v", reader.GetString(3));
        }
    }

    // MariaDB before 10.2.22 makes even JSON_COMPACT's result a string when JSON_OBJECT converts any argument beside it. There the
    // row is put together from one object per column, in the order and form JSON_OBJECT gives.
    private static string RowFromParts(List<ColumnInfo> columns, List<string> jsonObjectArgs)
    {
        var parts = columns.Zip(jsonObjectArgs, (column, args) => column.JsonReadAsText
            ? $"JSON_QUOTE({MySqlNameMatch.Literal(column.Name)}), ': ', COALESCE(JSON_COMPACT(`{Identifier.EscapeDelimited(column.Name, Platform.MySQL)}`), 'null')"
            : $"SUBSTRING(JSON_OBJECT({args}), 2, CHAR_LENGTH(JSON_OBJECT({args})) - 2)");
        return $"CONCAT('{{', {string.Join(", ', ', ", parts)}, '}}')";
    }

    private static bool IsMariaDb(IDbCommand cmd)
    {
        cmd.CommandText = "SELECT VERSION()";
        return (cmd.ExecuteScalar()?.ToString() ?? "").Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
    }

    #region Table Data XML Extraction (SQL Server, B1 slice 3)

    // Extracts a table's rows in the delivery XML shape the SQL Server legacy-tier shred consumes:
    //   <rows><row><c n="Col">value</c>...</row></rows>
    // Attribute-named columns so any name (incl. [Order Date]) round-trips verbatim; NULL columns are
    // omitted (absent <c> = NULL). Per-type text forms match the shred's typed .value(): bit -> 0/1,
    // datetime -> ISO-8601 (style 126), geometry -> WKT + a <c n="Col.STSrid"> companion, binary ->
    // base64 (xs:base64Binary decodes it in-shred). The whole shape was verified round-trip on a live
    // instance. Native producer used only when extracting FROM SQL Server (see the caller's platform
    // check) — every other engine extracts JSON and converts via MergeScriptHelper.JsonPayloadToXml (B4b).
    internal string GetTableDataXmlSqlServer(IDbCommand cmd, string tableSchema, string tableName,
        string orderColumns, string filter)
    {
        var columns = GetSqlServerColumnInfo(cmd, tableSchema, tableName);
        var where = string.IsNullOrWhiteSpace(filter) ? "" : $"WHERE {filter}";
        var source = $"[{Identifier.EscapeDelimited(tableSchema, Platform.SqlServer)}].[{Identifier.EscapeDelimited(tableName, Platform.SqlServer)}] AS t WITH (NOLOCK)\r\n  {where}";
        return ReadXmlSqlServer(cmd, tableSchema, tableName, columns, source, orderColumns);
    }

    // The configured list read as a derived table whose columns are named here, by position, so any expression, TOP or
    // DISTINCT in it goes through the same value forms as a whole table does.
    private string GetSelectedDataXmlSqlServer(IDbCommand cmd, string tableSchema, string tableName, string orderColumns, string filter,
        string selectColumns, List<ColumnInfo> selected)
    {
        var unnamed = selected.FindIndex(c => c.Name.Length == 0);
        if (unnamed >= 0) throw new DataException($"column {unnamed + 1} of SelectColumns has no name; give the expression one with AS");

        var where = string.IsNullOrWhiteSpace(filter) ? "" : $" WHERE {filter}";
        // An ORDER BY is allowed inside only with a TOP, whose rows it chooses.
        var innerOrder = TopSelect.IsMatch(selectColumns) ? $" ORDER BY {orderColumns}" : "";
        var names = string.Join(", ", selected.Select(c => $"[{Identifier.EscapeDelimited(c.Name, Platform.SqlServer)}]"));
        var source = $"(SELECT {selectColumns} FROM [{Identifier.EscapeDelimited(tableSchema, Platform.SqlServer)}].[{Identifier.EscapeDelimited(tableName, Platform.SqlServer)}] WITH (NOLOCK)"
                     + $"{where}{innerOrder}) AS t({names})";
        var keys = Identifier.SplitDelimitedList(orderColumns, Platform.SqlServer).Select(k => Identifier.Unwrap(k, Platform.SqlServer))
            .Select(k => selected.Find(c => c.Name == k) ?? selected.Find(c => c.Name.Equals(k, StringComparison.OrdinalIgnoreCase)))
            .Where(c => c != null).Select(c => $"t.[{Identifier.EscapeDelimited(c.Name, Platform.SqlServer)}]");
        return ReadXmlSqlServer(cmd, tableSchema, tableName, selected.Where(IsDeliverableSqlServer).ToList(), source, string.Join(", ", keys));
    }

    private static readonly Regex TopSelect = new(@"^\s*(?:(?:ALL|DISTINCT)\s+)?TOP\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool IsDeliverableSqlServer(ColumnInfo column) => column.DataType.ToLowerInvariant() is not ("sql_variant" or "rowversion" or "timestamp");

    private static string ReadXmlSqlServer(IDbCommand cmd, string tableSchema, string tableName, List<ColumnInfo> columns, string source, string orderColumns)
    {
        if (columns.Count == 0) return "";

        // Style 3 (17 significant digits, lossless) is SQL Server 2016+, and an unknown style is an error, so it is
        // chosen here rather than in the query. 2008-2014 offer 16 digits at most, so they give the value's bytes instead.
        cmd.CommandText = "SELECT CAST(PARSENAME(CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(128)), 4) AS INT)";
        var exactFloatText = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) >= 13;
        var fragments = string.Join(",\r\n        ", columns.Select(c => BuildSqlServerXmlValueFragment(c, exactFloatText)));

        // QUOTED_IDENTIFIER ON is required for the XML data-type methods used below.
        cmd.CommandText = $@"
SET QUOTED_IDENTIFIER ON;
SELECT CAST((
  SELECT (
    SELECT x.n AS [@n], x.v AS [*]
      FROM (VALUES
        {fragments}
      ) AS x(n, v)
     WHERE x.v IS NOT NULL
       FOR XML PATH('c'), TYPE
  )
    FROM {source}
   {(orderColumns.Length == 0 ? "" : $"ORDER BY {orderColumns}")}
     FOR XML PATH('row'), ROOT('rows')
) AS NVARCHAR(MAX))
";
        try
        {
            var rows = cmd.ExecuteScalar()?.ToString() ?? "";
            return exactFloatText ? rows : WriteFloatBytes(rows);
        }
        catch (Microsoft.Data.SqlClient.SqlException e) when (e.Number == XmlCannotHoldCharacter)
        {
            throw new DataException(XmlCannotHoldMessage(cmd, columns, exactFloatText, tableSchema, tableName, source, e.Message), e);
        }
    }

    private const int XmlCannotHoldCharacter = 6841;
    private static readonly Regex XmlRefusedCharacter = new(@"\(0x([0-9A-F]{4})\)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // SQL Server names no column in the refusal, so each column is tried alone to find the ones that hold such a character.
    private static string XmlCannotHoldMessage(IDbCommand cmd, IEnumerable<ColumnInfo> columns, bool exactFloatText, string tableSchema,
        string tableName, string source, string serverMessage)
    {
        var table = $"[{Identifier.EscapeDelimited(tableSchema, Platform.SqlServer)}].[{Identifier.EscapeDelimited(tableName, Platform.SqlServer)}]";
        var offending = new List<string>();
        foreach (var column in columns)
        {
            cmd.CommandText = $@"
SET QUOTED_IDENTIFIER ON;
SELECT CAST((
  SELECT (SELECT x.v AS [*] FROM (VALUES {BuildSqlServerXmlValueFragment(column, exactFloatText)}) AS x(n, v) WHERE x.v IS NOT NULL FOR XML PATH('c'), TYPE)
    FROM {source}
     FOR XML PATH('row'), ROOT('rows')
) AS NVARCHAR(MAX))";
            try
            {
                cmd.ExecuteScalar();
            }
            catch (Microsoft.Data.SqlClient.SqlException e) when (e.Number == XmlCannotHoldCharacter)
            {
                offending.Add($"[{column.Name.Replace("]", "]]")}]");
            }
        }

        var character = XmlRefusedCharacter.Match(serverMessage) is { Success: true } m ? $" (0x{m.Groups[1].Value})" : "";
        var where = offending.Count == 0 ? "a value" : $"column {string.Join(", ", offending)}";
        return $"{where} of {table} holds a character{character} that XML cannot hold (a lone half of a surrogate pair, or a control "
               + "character), so nothing was written for this table. Json content encoding (ShouldCast:DeliveryEncoding Json, SQL Server "
               + "2016 and later) carries it exactly.";
    }

    // One VALUES tuple per column: ('ColName', <text-yielding expression over t.[ColName]>). The name
    // becomes a SQL string literal (for the @n attribute); the value expression uses the DB's native
    // text form so it matches the shred's typed .value(...). Geometry emits a second (SRID) tuple.
    internal static string BuildSqlServerXmlValueFragment(ColumnInfo c, bool exactFloatText = true)
    {
        var nameLiteral = c.Name.Replace("'", "''");
        var ident = $"[{c.Name.Replace("]", "]]")}]";
        switch ((c.DataType ?? "").ToLowerInvariant())
        {
            case "geometry":
            case "geography":
                // AsTextZM, not STAsText: the latter drops Z and M, so POINT (1 2 3 4) arrived as POINT (1 2).
                return $"(N'{nameLiteral}', t.{ident}.AsTextZM())," +
                       $"(N'{nameLiteral}.STSrid', CONVERT(NVARCHAR(MAX), t.{ident}.STSrid))";
            case "hierarchyid":
                return $"(N'{nameLiteral}', t.{ident}.ToString())";
            // CONVERT's default style keeps 6 significant digits of a float and 2 decimals of money.
            // Through float, which holds a real exactly, and into VARCHAR(30): style 3 into NVARCHAR overflows (Msg 8115) on
            // any negative value and on a real, probed on SQL Server 2022. The longest value is 24 characters.
            case "float":
            case "real":
                return exactFloatText
                    ? $"(N'{nameLiteral}', CONVERT(VARCHAR(30), CAST(t.{ident} AS FLOAT), 3))"
                    : $"(N'{nameLiteral}', '{FloatMark}' + CONVERT(VARCHAR(16), CAST(CAST(t.{ident} AS FLOAT) AS BINARY(8)), 2))";
            case "money":
            case "smallmoney":
                return $"(N'{nameLiteral}', CONVERT(NVARCHAR(MAX), t.{ident}, 2))";
            case "binary":
            case "varbinary":
            case "image":
                return $"(N'{nameLiteral}', CAST('' AS XML).value('xs:base64Binary(sql:column(\"t.{ident.Replace("'", "''")}\"))','NVARCHAR(MAX)'))";
            case "date":
            case "time":
            case "datetime":
            case "datetime2":
            case "datetimeoffset":
            case "smalldatetime":
                return $"(N'{nameLiteral}', CONVERT(NVARCHAR(MAX), t.{ident}, 126))";
            default:
                return $"(N'{nameLiteral}', CONVERT(NVARCHAR(MAX), t.{ident}))";
        }
    }

    // Column roster for XML extraction: identical filters to GetSelectColumnsSqlServer (exclude computed
    // and the delivery-unsupported sql_variant/rowversion/timestamp), ordered by name.
    internal static List<ColumnInfo> GetSqlServerColumnInfo(IDbCommand cmd, string tableSchema, string tableName)
    {
        cmd.CommandText = $@"
SELECT c.COLUMN_NAME, c.DATA_TYPE
  FROM INFORMATION_SCHEMA.COLUMNS c
  JOIN sys.columns sc ON sc.[object_id] = OBJECT_ID(QUOTENAME(c.TABLE_SCHEMA) + '.' + QUOTENAME(c.TABLE_NAME)) AND sc.[name] = c.COLUMN_NAME
  LEFT JOIN sys.computed_columns cc ON cc.[name] = c.COLUMN_NAME
                                                 AND cc.[object_id] = OBJECT_ID(QUOTENAME(c.TABLE_SCHEMA) + '.' + QUOTENAME(c.TABLE_NAME))
  WHERE c.TABLE_SCHEMA = N'{tableSchema.Replace("'", "''")}' AND c.TABLE_NAME = N'{tableName.Replace("'", "''")}'
    AND cc.[name] IS NULL
    {MergeScriptHelper.SqlServerGraphColumnFilter}AND c.DATA_TYPE NOT IN ('sql_variant', 'rowversion', 'timestamp')
  ORDER BY c.COLUMN_NAME";

        var columns = new List<ColumnInfo>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            columns.Add(new ColumnInfo { Name = reader.GetString(0), DataType = reader.GetString(1) });
        return columns;
    }

    #endregion

    internal static List<ColumnInfo> GetMySqlColumnInfo(IDbCommand cmd, string databaseName, string tableName)
    {
        cmd.CommandText = $@"
SELECT c.COLUMN_NAME, c.DATA_TYPE, CASE WHEN c.COLUMN_TYPE LIKE '%zerofill%' THEN 1 ELSE 0 END AS IsZeroFill,
       COALESCE(c.DATETIME_PRECISION, 0) AS DtPrecision
FROM INFORMATION_SCHEMA.COLUMNS c
WHERE {MySqlNameMatch.Folded("c.TABLE_SCHEMA", Literal(databaseName))}
  AND {MySqlNameMatch.Folded("c.TABLE_NAME", Literal(tableName))}
  AND (c.GENERATION_EXPRESSION IS NULL OR c.GENERATION_EXPRESSION = '')
ORDER BY c.ORDINAL_POSITION;";

        var columns = new List<ColumnInfo>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            columns.Add(new ColumnInfo
            {
                Name = reader.GetString(0),
                DataType = reader.GetString(1),
                ZeroFill = Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture) == 1,
                DatetimePrecision = Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture)
            });
        }
        return columns;
    }

    internal static string FormatColumnForJsonObject(ColumnInfo column, bool mariaDb = true)
    {
        var quotedName = MySqlNameMatch.Literal(column.Name);
        var columnRef = $"`{Identifier.EscapeDelimited(column.Name, Platform.MySQL)}`";
        var dataType = column.DataType.ToLowerInvariant();
        // Its own text, every digit as stored, and JSON_OBJECT takes the result as JSON.
        if (column.JsonReadAsText) return $"{quotedName}, JSON_COMPACT({columnRef})";

        return dataType switch
        {
            "date" => $"{quotedName}, DATE_FORMAT({columnRef}, '%Y-%m-%d')",
            // The fraction, cut to the column's precision, only where it has one: '%s' alone dropped it.
            "datetime" or "timestamp" when column.DatetimePrecision > 0
                => $"{quotedName}, CONCAT(DATE_FORMAT({columnRef}, '%Y-%m-%dT%H:%i:%s.'), LEFT(DATE_FORMAT({columnRef}, '%f'), {column.DatetimePrecision}))",
            "datetime" or "timestamp" => $"{quotedName}, DATE_FORMAT({columnRef}, '%Y-%m-%dT%H:%i:%s')",
            "time" when column.DatetimePrecision > 0
                => $"{quotedName}, CONCAT(TIME_FORMAT({columnRef}, '%H:%i:%s.'), LEFT(REPLACE(TIME_FORMAT({columnRef}, '%f'), '-', ''), {column.DatetimePrecision}))",
            "time" => $"{quotedName}, TIME_FORMAT({columnRef}, '%H:%i:%s')",
            // A vector goes as its raw bytes too: the engines' text form keeps six significant digits, which changes a float32.
            "binary" or "varbinary" or "tinyblob" or "blob" or "mediumblob" or "longblob" or "vector"
                => $"{quotedName}, REPLACE(REPLACE(TO_BASE64({columnRef}), '\n', ''), '\r', '')",
            "geometry" or "point" or "linestring" or "polygon" or "multipoint"
                or "multilinestring" or "multipolygon" or "geometrycollection" or "geomcollection"
                // WKT alone drops the reference system. Pair it with a "<col>.STSrid" companion, the
                // same shape SQL Server extraction has always produced, so the CRS survives delivery
                // into an untyped destination column.
                => $"{quotedName}, ST_AsText({columnRef}), {MySqlNameMatch.Literal(column.Name + ".STSrid")}, ST_SRID({columnRef})",
            "bit" => $"{quotedName}, CAST({columnRef} AS UNSIGNED)",
            // As a string: MySQL reads a JSON number back as a double, so delivery would round a DECIMAL wider than one.
            "decimal" or "numeric" when !mariaDb => $"{quotedName}, CAST({columnRef} AS CHAR)",
            // MariaDB writes a FLOAT with six significant digits; as a double, which holds it exactly, it is written in full.
            "float" when mariaDb => $"{quotedName}, {columnRef} + 0e0",
            // As strings too: the JSON parser of MySQL 8.0 and 8.4 reads some numbers of 16 or 17 digits one bit off. Their text as JSON is
            // exact; CAST to CHAR alone writes a FLOAT with six digits and cuts the longest doubles short.
            "float" or "double" when !mariaDb => $"{quotedName}, CAST(CAST({columnRef} AS JSON) AS CHAR)",
            // MariaDB's JSON_OBJECT writes a ZEROFILL number with its padding (MDEV-30962) -- 00007, which is not JSON,
            // so delivery failed parsing the file. Adding zero yields the plain number.
            // MariaDB writes the year 0 as 0000, which is not JSON, and MySQL 5.7 and early 8.0 write any year as "base64:type13:...".
            "year" => $"{quotedName}, {columnRef} + 0",
            _ when column.ZeroFill => $"{quotedName}, {columnRef} + 0",
            _ => $"{quotedName}, {columnRef}"
        };
    }

    internal static string FormatJsonResult(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return "";
        // The same breaks as always, outside string values only: a value holding "},{" was split across lines.
        var sb = new StringBuilder(rawJson.Length + 64);
        var inString = false;
        for (var i = 0; i < rawJson.Length; i++)
        {
            var ch = rawJson[i];
            if (inString)
            {
                sb.Append(ch);
                if (ch == '\\' && i + 1 < rawJson.Length) sb.Append(rawJson[++i]);
                else if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') inString = true;
            if (ch == '}' && string.CompareOrdinal(rawJson, i, "}, {", 0, 4) == 0)
            {
                sb.Append("},\r\n{");
                i += 3;
                continue;
            }
            sb.Append(ch);
            if ((ch == '}' && i + 2 < rawJson.Length && rawJson[i + 1] == ',' && rawJson[i + 2] == '{')
                || (ch == '[' && i + 1 < rawJson.Length && rawJson[i + 1] == '{'))
            {
                if (ch == '}') { sb.Append(','); i++; }
                sb.Append("\r\n");
            }
            else if (ch == '}' && i + 1 < rawJson.Length && rawJson[i + 1] == ']')
                sb.Append("\r\n");
        }
        return sb.ToString();
    }

    internal static int CountRows(string tableDataJson) => JsonText.ParseArray(tableDataJson).Count;

    private static int CountRows(string tableDataJson, string table)
    {
        try
        {
            return CountRows(tableDataJson);
        }
        catch (JsonReaderException e)
        {
            throw NotJson(table, e);
        }
    }

    private static DataException NotJson(string table, JsonReaderException e) =>
        new($"the rows the server returned for {table} do not read as JSON, so nothing was written for this table: {e.Message}", e);

    // Counts <row> elements in the delivery XML shape (<rows><row>...</row></rows>). The element is
    // always emitted as a bare "<row>" (no attributes), so a literal substring count is exact and
    // "<rows>" is never miscounted (it is "<row" + "s", not "<row>").
    internal static int CountXmlRows(string tableDataXml)
    {
        if (string.IsNullOrEmpty(tableDataXml)) return 0;
        var count = 0;
        for (var i = tableDataXml.IndexOf("<row>", StringComparison.Ordinal); i >= 0;
             i = tableDataXml.IndexOf("<row>", i + 5, StringComparison.Ordinal))
            count++;
        return count;
    }

    #endregion

    #region Unsupported Column Warnings

    internal void LogUnsupportedColumns(IDbCommand cmd, Platform platform, string schema, string table)
    {
        switch (platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                LogUnsupportedColumnsSqlServer(cmd, schema, table);
                break;
            case Platform.PostgreSQL:
                LogUnsupportedColumnsPostgreSql(cmd, schema, table);
                break;
        }
    }

    private void LogUnsupportedColumnsSqlServer(IDbCommand cmd, string tableSchema, string tableName)
    {
        cmd.CommandText = $@"
SELECT c.COLUMN_NAME, c.DATA_TYPE
  FROM INFORMATION_SCHEMA.COLUMNS c
  WHERE c.TABLE_SCHEMA = N'{tableSchema.Replace("'", "''")}' AND c.TABLE_NAME = N'{tableName.Replace("'", "''")}'
    AND c.DATA_TYPE IN ('sql_variant', 'rowversion', 'timestamp')
";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var colName = reader.GetString(0);
            var typeName = reader.GetString(1);
            _progressLog.Warn($"Column {tableSchema}.{tableName}.{colName} has type {typeName} which is not supported for data delivery — skipping");
            // A rowversion is generated by the target on every write, so leaving it out loses nothing. Only
            // sql_variant leaves data behind.
            if (typeName.Equals("sql_variant", StringComparison.OrdinalIgnoreCase))
                MarkIncomplete(ColumnsLeftOut);
        }
    }

    private void LogUnsupportedColumnsPostgreSql(IDbCommand cmd, string tableSchema, string tableName)
    {
        cmd.CommandText = $@"
SELECT c.column_name, c.udt_name
  FROM information_schema.columns c
  JOIN pg_class cls ON cls.relname = c.table_name
  JOIN pg_namespace ns ON ns.oid = cls.relnamespace AND ns.nspname = c.table_schema
  JOIN pg_attribute a ON a.attrelid = cls.oid AND a.attname = c.column_name AND NOT a.attisdropped AND a.attgenerated = ''
  WHERE c.table_schema = '{tableSchema.Replace("'", "''")}' AND c.table_name = '{tableName.Replace("'", "''")}'
    AND (c.udt_name IN ('tsvector', 'tsquery', 'money', 'box', 'circle', 'line', 'lseg', 'path')
         OR EXISTS (SELECT 1 FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace
                    WHERE t.typname = c.udt_name AND n.nspname = c.udt_schema AND t.typtype = 'c'))
";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var colName = reader.GetString(0);
            var typeName = reader.GetString(1);
            _progressLog.Warn($"Column {tableSchema}.{tableName}.{colName} has type {typeName} which is not supported for data delivery — skipping");
            MarkIncomplete(ColumnsLeftOut);
        }
    }

    #endregion

    internal class TableConfig
    {
        public string TableName { get; set; } = "";
        public string KeyColumns { get; set; } = "";
        public string SelectColumns { get; set; } = "";
        public string Filter { get; set; } = "";
        public string MergeType { get; set; } = "";
        public string VariantName { get; set; } = "";
    }

    internal class ColumnInfo
    {
        public string Name { get; init; } = "";
        public string DataType { get; init; } = "";
        public bool ZeroFill { get; init; }
        public int DatetimePrecision { get; init; }
        public bool JsonReadAsText { get; set; }
        public bool JsonNotNested { get; set; }
    }
}
