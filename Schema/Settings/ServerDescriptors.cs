// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Schema.Domain;
using Schema.Domain.Settings;

namespace Schema.Settings;

/// <summary>SQL Server <c>Configuration</c>: <c>sys.configurations</c>, changed with <c>sp_configure</c> and <c>RECONFIGURE</c>.
/// A change to an option that is not dynamic waits for a restart: the configured value and the value in use differ until then.</summary>
public sealed class SqlServerConfigurationDescriptor(int serverMajorVersion = 0) : ISettingDescriptor
{
    public string Kind => SettingKinds.Configuration;
    public SettingScope Scope => SettingScope.Server;
    public bool PersistsAcrossRestart => true;

    public SettingReading Read(IDbCommand cmd, string name, string database)
    {
        var row = SettingSql.FirstRow(cmd, "SELECT CAST(value AS NVARCHAR(100)), CAST(value_in_use AS NVARCHAR(100)), CAST(is_dynamic AS INT) FROM sys.configurations WHERE name = @name",
            ("@name", name));
        if (row == null) return SettingReading.Missing($"'{name}' is not a server configuration option on this version");
        // A dynamic option is in effect after RECONFIGURE; where the value in use still differs, it is one the server runs at
        // a value of its own ('min server memory' configured as 0 runs as 16), which no restart changes.
        var waiting = row[0] != row[1] && row[2] == "0";
        return new SettingReading(true, row[0], row[1], waiting, null) { StillWaiting = waiting };
    }

    public bool Equivalent(string declared, SettingReading current) => SettingValueComparer.Boolish(declared, current.Configured);

    // 'show advanced options' is turned on only for the change and put back as it was, even when the change fails.
    // sp_configure takes an int, so the script and the deploy refuse the same values.
    private static int Number(string name, string value) =>
        int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new SettingValueException($"'{value}' for Configuration '{name}' is not a whole number sp_configure accepts (an int).");

    public void Apply(IDbCommand cmd, string name, string value, string database)
    {
        var number = Number(name, value);
        const string sql = """
            DECLARE @advanced INT = (SELECT CAST(value_in_use AS INT) FROM sys.configurations WHERE name = 'show advanced options');
            BEGIN TRY
                IF @advanced = 0 BEGIN EXEC sp_configure 'show advanced options', 1; RECONFIGURE; END;
                EXEC sp_configure @name, @value; RECONFIGURE;
                IF @advanced = 0 BEGIN EXEC sp_configure 'show advanced options', 0; RECONFIGURE; END;
            END TRY
            BEGIN CATCH
                DECLARE @error NVARCHAR(4000) = ERROR_MESSAGE();
                IF @advanced = 0 BEGIN EXEC sp_configure 'show advanced options', 0; RECONFIGURE; END;
                RAISERROR(@error, 16, 1); -- the re-raise statement arrived in SQL Server 2012; the floor is 2008
            END CATCH
            """;
        SettingSql.Execute(cmd, sql, ("@name", name), ("@value", number));
    }

    public string RenderScript(string name, string value, string database)
    {
        var number = Number(name, value);
        SettingCatalog.RefuseOutOfRange(Platform.SqlServer, SettingScope.Server, Kind, name, value);
        var n = SettingSql.NLiteral(name);
        return $"IF EXISTS (SELECT 1 FROM sys.configurations WHERE name = {n} AND CAST(value AS BIGINT) <> {number})\r\n" +
               "BEGIN\r\n" +
               "    DECLARE @advanced INT = (SELECT CAST(value_in_use AS INT) FROM sys.configurations WHERE name = 'show advanced options');\r\n" +
               "    IF @advanced = 0 BEGIN EXEC sp_configure 'show advanced options', 1; RECONFIGURE; END;\r\n" +
               $"    EXEC sp_configure {n}, {number}; RECONFIGURE;\r\n" +
               "    IF @advanced = 0 BEGIN EXEC sp_configure 'show advanced options', 0; RECONFIGURE; END;\r\n" +
               "END\r\n";
    }

    // Each option's value on a freshly installed server, read from sys.configurations of SQL Server 2017, 2019, 2022 and
    // 2025 containers (2026-11-14) and matching the documentation. An option not listed is treated as default, so it is
    // captured only when allowlisted: SqlServerConfigurationDefaultsTests fails when the server reports a name not here.
    internal static readonly Dictionary<string, string> Defaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ADR cleaner lock timeout (s)"] = "5", ["ADR cleaner retry timeout (min)"] = "15", ["ADR Cleaner Thread Count"] = "1",
        ["ADR Preallocation Factor"] = "4", ["affinity64 I/O mask"] = "0", ["affinity64 mask"] = "0", ["allow filesystem enumeration"] = "1",
        ["allow polybase export"] = "0", ["allow server scoped db credentials"] = "0", ["automatic soft-NUMA disabled"] = "0",
        ["availability group commit time (ms)"] = "0", ["backup compression algorithm"] = "0", ["column encryption enclave type"] = "0",
        ["common criteria compliance enabled"] = "0", ["Data processed daily limit in TB"] = "2147483647",
        ["Data processed monthly limit in TB"] = "2147483647", ["Data processed weekly limit in TB"] = "2147483647",
        ["EKM provider enabled"] = "0", ["external AI runtimes enabled"] = "0", ["external rest endpoint enabled"] = "0",
        ["external xtp dll gen util enabled"] = "0", ["ft crawl bandwidth (max)"] = "100", ["ft crawl bandwidth (min)"] = "0",
        ["ft notify bandwidth (max)"] = "100", ["ft notify bandwidth (min)"] = "0", ["hadoop connectivity"] = "0",
        ["hardware offload config"] = "0", ["hardware offload enabled"] = "0", ["hardware offload mode"] = "0",
        ["max lock manager cache memory (%)"] = "20", ["max RPC request params (KB)"] = "0", ["max server tiered memory (MB)"] = "2147483647",
        ["max UCS send boxcars"] = "256", ["min server memory (MB)"] = "0", ["openrowset auto_create_statistics"] = "1",
        ["polybase enabled"] = "0", ["polybase network encryption"] = "1", ["remote data archive"] = "0", ["Replication XPs"] = "0",
        ["SLOG memory quota (%)"] = "75", ["suppress recovery model errors"] = "0", ["tempdb metadata memory-optimized"] = "0",
        ["tiered memory enabled"] = "0", ["version high part of SQL Server"] = "0", ["version low part of SQL Server"] = "0",
        ["access check cache bucket count"] = "0", ["access check cache quota"] = "0", ["Ad Hoc Distributed Queries"] = "0",
        ["affinity I/O mask"] = "0", ["affinity mask"] = "0", ["allow updates"] = "0", ["backup checksum default"] = "0",
        ["backup compression default"] = "0", ["blocked process threshold (s)"] = "0", ["c2 audit mode"] = "0", ["clr enabled"] = "0",
        ["clr strict security"] = "1", ["contained database authentication"] = "0", ["cost threshold for parallelism"] = "5",
        ["cross db ownership chaining"] = "0", ["cursor threshold"] = "-1", ["Database Mail XPs"] = "0", ["default full-text language"] = "1033",
        ["default language"] = "0", ["default trace enabled"] = "1", ["disallow results from triggers"] = "0", ["external scripts enabled"] = "0",
        ["filestream access level"] = "0", ["fill factor (%)"] = "0", ["index create memory (KB)"] = "0", ["in-doubt xact resolution"] = "0",
        ["lightweight pooling"] = "0", ["locks"] = "0", ["max degree of parallelism"] = "0", ["max full-text crawl range"] = "4",
        ["max server memory (MB)"] = "2147483647", ["max text repl size (B)"] = "65536", ["max worker threads"] = "0", ["media retention"] = "0",
        ["min memory per query (KB)"] = "1024", ["nested triggers"] = "1", ["network packet size (B)"] = "4096",
        ["Ole Automation Procedures"] = "0", ["open objects"] = "0", ["optimize for ad hoc workloads"] = "0", ["PH timeout (s)"] = "60",
        ["precompute rank"] = "0", ["priority boost"] = "0", ["query governor cost limit"] = "0", ["query wait (s)"] = "-1",
        ["recovery interval (min)"] = "0", ["remote access"] = "1", ["remote admin connections"] = "0", ["remote login timeout (s)"] = "10",
        ["remote proc trans"] = "0", ["remote query timeout (s)"] = "600", ["scan for startup procs"] = "0", ["server trigger recursion"] = "1",
        ["set working set size"] = "0", ["SMO and DMO XPs"] = "1", ["transform noise words"] = "0", ["two digit year cutoff"] = "2049",
        ["user connections"] = "0", ["user options"] = "0", ["xp_cmdshell"] = "0",
    };

    // State of this installation, not a choice about a class of server.
    internal static readonly HashSet<string> MachineIdentity = new(StringComparer.OrdinalIgnoreCase) { "show advanced options", "Agent XPs" };

    // The one default that moved between versions: SQL Server 2019 shipped the ADR cleaner retry timeout at 120 minutes.
    internal string DefaultFor(string name) =>
        serverMajorVersion == 15 && string.Equals(name, "ADR cleaner retry timeout (min)", StringComparison.OrdinalIgnoreCase)
            ? "120"
            : Defaults.GetValueOrDefault(name);

    public IEnumerable<CapturedSetting> Enumerate(IDbCommand cmd, string database) =>
        SettingSql.Rows(cmd, "SELECT name, CAST(value AS NVARCHAR(100)) FROM sys.configurations")
            .Select(r => new CapturedSetting(Kind, r[0], r[1], DefaultFor(r[0]) is not { } d || d == r[1], MachineIdentity.Contains(r[0])));
}

/// <summary>SQL Server <c>TraceFlag</c>, global. <c>DBCC TRACEON</c> lasts until the next restart; only a startup parameter keeps it.</summary>
public sealed class SqlServerTraceFlagDescriptor : ISettingDescriptor
{
    public string Kind => SettingKinds.TraceFlag;
    public SettingScope Scope => SettingScope.Server;
    public bool PersistsAcrossRestart => false;

    public string RevertAdvice(string name) => $"add -T{name} to the startup parameters to keep it";

    private static int? Flag(string name) => int.TryParse(name?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    public SettingReading Read(IDbCommand cmd, string name, string database)
    {
        if (Flag(name) is not { } flag) return SettingReading.Missing("a trace flag is named by its number");
        var row = SettingSql.FirstRow(cmd, $"""
            CREATE TABLE #status (TraceFlag INT, Status INT, Global INT, Session INT);
            INSERT #status EXEC('DBCC TRACESTATUS({flag}, -1) WITH NO_INFOMSGS');
            SELECT CASE WHEN MAX(Global) = 1 THEN 'ON' ELSE 'OFF' END FROM #status;
            DROP TABLE #status;
            """);
        return new SettingReading(true, row?[0] ?? "OFF", row?[0] ?? "OFF", false, null);
    }

    public bool Equivalent(string declared, SettingReading current) => SettingValueComparer.Boolish(declared, current.Configured);

    public void Apply(IDbCommand cmd, string name, string value, string database)
    {
        var flag = Flag(name) ?? throw new SettingValueException("a trace flag is named by its number");
        SettingSql.Execute(cmd, $"DBCC {(IsOn(name, value) ? "TRACEON" : "TRACEOFF")}({flag}, -1)");
    }

    private static bool IsOn(string name, string value)
    {
        if (SettingValueComparer.Boolish(value, "ON")) return true;
        if (SettingValueComparer.Boolish(value, "OFF")) return false;
        throw new SettingValueException($"'{value}' for TraceFlag '{name}' is not ON or OFF.");
    }

    public string RenderScript(string name, string value, string database)
    {
        var flag = Flag(name) ?? throw new SettingValueException("a trace flag is named by its number");
        var on = IsOn(name, value);
        return $"-- Lasts until the next restart; add -T{flag} to the startup parameters to keep it.\r\nDBCC {(on ? "TRACEON" : "TRACEOFF")}({flag}, -1);\r\n";
    }

    // Each trace flag on globally is one somebody turned on.
    public IEnumerable<CapturedSetting> Enumerate(IDbCommand cmd, string database) =>
        SettingSql.Rows(cmd, """
            CREATE TABLE #status (TraceFlag INT, Status INT, Global INT, Session INT);
            INSERT #status EXEC('DBCC TRACESTATUS(-1) WITH NO_INFOMSGS');
            SELECT CAST(TraceFlag AS NVARCHAR(10)) FROM #status WHERE Global = 1;
            DROP TABLE #status;
            """).Select(r => new CapturedSetting(Kind, r[0], "ON", false));
}

/// <summary>PostgreSQL server <c>Parameter</c>: <c>ALTER SYSTEM</c>, then a configuration reload. A <c>postmaster</c> parameter
/// waits for a restart, which <c>pg_settings.pending_restart</c> reports.</summary>
public sealed class PostgreSqlServerParameterDescriptor : ISettingDescriptor
{
    private string _unit;
    private string _name;

    public string Kind => SettingKinds.Parameter;
    public SettingScope Scope => SettingScope.Server;
    public bool PersistsAcrossRestart => true;

    public SettingReading Read(IDbCommand cmd, string name, string database)
    {
        _name = name;
        var row = SettingSql.FirstRow(cmd, "SELECT setting, unit, context, CASE WHEN pending_restart THEN 1 ELSE 0 END, source, boot_val FROM pg_settings WHERE lower(name) = lower(@name)",
            ("@name", name));
        if (row == null) return SettingReading.Missing($"'{name}' is not a parameter on this server");
        _unit = row[1];
        var unfixable = row[2] == "internal" ? "an internal parameter is fixed when the server is built" : null;
        if (row[4] is not ("user" or "database" or "client" or "session"))
            return new SettingReading(true, row[0], row[0], row[3] == "1", unfixable);

        // The deploy login's own value (ALTER ROLE / ALTER DATABASE) hides the server's, and ALTER SYSTEM cannot change it:
        // read the server's from its configuration files instead, or the built-in value when they do not set it.
        try
        {
            var file = SettingSql.FirstRow(cmd, "SELECT setting FROM pg_file_settings WHERE lower(name) = lower(@name) AND error IS NULL ORDER BY seqno DESC LIMIT 1",
                ("@name", name));
            var server = file?[0] ?? row[5];
            return new SettingReading(true, server, server, row[3] == "1", unfixable);
        }
        catch (DbException)
        {
            return SettingReading.Missing($"the deploy login sets its own '{name}', which hides the server's value, and it cannot read pg_file_settings to see past it");
        }
    }

    public bool Equivalent(string declared, SettingReading current) =>
        PostgreSqlNames.IsName(_name) ? PostgreSqlNames.Same(declared, current.Configured)
        : PostgreSqlLists.IsList(_name) ? PostgreSqlLists.Same(_name, declared, current.Configured) : SettingValueComparer.PostgreSql(declared, current.Configured, _unit);

    // A settings entry with no Name is a finding, as on every other engine, not a crash.
    internal static string RequireName(string name) =>
        string.IsNullOrWhiteSpace(name) ? throw new SettingValueException("A Parameter setting needs a Name.") : name;

    public void Apply(IDbCommand cmd, string name, string value, string database)
    {
        RequireName(name);
        SettingSql.Execute(cmd, $"ALTER SYSTEM SET {SettingSql.DoubleQuote(name.ToLowerInvariant())} = {PostgreSqlLists.Literal(name, value)}");
        SettingSql.Execute(cmd, "SELECT pg_reload_conf()");
        // The reload is a signal the server acts on in its own time: wait briefly for the value (or the pending restart) to show.
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var now = Read(cmd, name, database);
            if (now.PendingRestart == true || (now.Exists && Equivalent(value, now))) return;
            System.Threading.Thread.Sleep(100);
        }
    }

    // ALTER SYSTEM cannot run inside a transaction block, so not inside a DO block either; repeating it is harmless.
    public string RenderScript(string name, string value, string database)
    {
        SettingCatalog.RefuseOutOfRange(Platform.PostgreSQL, SettingScope.Server, Kind, name, value);
        return $"ALTER SYSTEM SET {SettingSql.DoubleQuote(RequireName(name).ToLowerInvariant())} = {PostgreSqlLists.Literal(name, value)};\r\nSELECT pg_reload_conf();\r\n";
    }

    internal static readonly HashSet<string> MachineIdentity = new(StringComparer.OrdinalIgnoreCase)
    {
        "data_directory", "config_file", "hba_file", "ident_file", "hosts_file", "external_pid_file", "listen_addresses", "port", "cluster_name",
        "ssl_cert_file", "ssl_key_file", "ssl_ca_file", "ssl_crl_file", "ssl_crl_dir", "ssl_dh_params_file", "unix_socket_directories",
        "log_directory", "krb_server_keyfile"
    };

    // Chosen by initdb from the machine's locale and time zone, as the paths above are from its layout.
    internal static readonly HashSet<string> InitdbChoices = new(StringComparer.OrdinalIgnoreCase)
    {
        "lc_messages", "lc_monetary", "lc_numeric", "lc_time", "timezone", "log_timezone", "default_text_search_config"
    };

    // The server's own value is the configuration files' (ALTER SYSTEM writes one) or the command line's. pg_settings shows
    // this session's, which a database or role setting hides and a pending restart has not reached yet, so the files are read
    // where the login may; either way a value equal to the built-in one is the default, though initdb wrote it to a file.
    public IEnumerable<CapturedSetting> Enumerate(IDbCommand cmd, string database)
    {
        var files = FileSettings(cmd);
        foreach (var r in SettingSql.Rows(cmd, "SELECT name, setting, source, boot_val, unit, CASE WHEN pending_restart THEN 1 ELSE 0 END, vartype, min_val, max_val, array_to_string(enumvals, ',') FROM pg_settings"))
        {
            var waiting = r[5] == "1";
            // A value waiting for a restart carries the same error as an invalid one, so the server's word and the value decide.
            var value = files?[r[0]].FirstOrDefault(l => l.Error == null || (waiting && CanHold(l.Value, r[4], r[6], r[7], r[8], r[9]))).Value;
            if (value == null && (r[2] == "command line" || (files == null && r[2] == "configuration file"))) value = r[1];
            var isDefault = value == null || SettingValueComparer.PostgreSql(value, r[3], r[4]);
            // With no line left, a restart brings back the built-in value.
            yield return new CapturedSetting(Kind, r[0], value ?? (waiting && files != null ? r[3] : r[1]), isDefault, MachineIdentity.Contains(r[0]) || InitdbChoices.Contains(r[0]));
        }
    }

    private static readonly string[] Booleans = ["true", "false", "yes", "no", "on", "off", "1", "0"];

    // A text is taken as it is: only the server can judge it.
    private static bool CanHold(string value, string unit, string type, string min, string max, string choices) => type switch
    {
        "bool" => value.Length > 0 && !value.Equals("o", StringComparison.OrdinalIgnoreCase) && Booleans.Any(b => b.StartsWith(value, StringComparison.OrdinalIgnoreCase)),
        "enum" => choices.Split(',').Contains(value, StringComparer.OrdinalIgnoreCase),
        "integer" or "real" => SettingValueComparer.PostgreSqlIsWithin(value, unit, min, max),
        _ => true
    };

    // Each parameter's lines across the configuration files, the last first, or null when the login cannot read them.
    private static ILookup<string, (string Value, string Error)> FileSettings(IDbCommand cmd)
    {
        try
        {
            return SettingSql.Rows(cmd, "SELECT name, setting, error FROM pg_file_settings WHERE name IS NOT NULL AND setting IS NOT NULL ORDER BY seqno DESC")
                .ToLookup(r => r[0], r => (r[1], r[2]), StringComparer.OrdinalIgnoreCase);
        }
        catch (DbException)
        {
            return null;
        }
    }
}

/// <summary>MySQL / MariaDB <c>Variable</c>. MySQL 8 persists with <c>SET PERSIST</c> (a read-only variable with
/// <c>SET PERSIST_ONLY</c>, for the next start); MySQL 5.7 and MariaDB have only <c>SET GLOBAL</c>, which a restart loses.</summary>
public sealed class MySqlVariableDescriptor(Platform platform, int serverMajorVersion) : ISettingDescriptor
{
    private static readonly Regex VariableName = new("^[A-Za-z0-9_]+$", RegexOptions.CultureInvariant);
    private static readonly Regex Bare = new(@"^(-?\d+(\.\d+)?|ON|OFF)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private bool CanPersist => platform == Platform.MySQL && serverMajorVersion >= 8;

    public string Kind => SettingKinds.Variable;
    public SettingScope Scope => SettingScope.Server;
    public bool PersistsAcrossRestart => CanPersist;

    public SettingReading Read(IDbCommand cmd, string name, string database)
    {
        if (!VariableName.IsMatch(name ?? "")) return SettingReading.Missing($"'{name}' is not a variable name");
        var row = SettingSql.FirstRow(cmd, "SHOW GLOBAL VARIABLES WHERE Variable_name = @name", ("@name", name));
        if (row == null) return SettingReading.Missing($"'{name}' is not a variable on this server");
        var running = row[1];
        if (!CanPersist) return new SettingReading(true, running, running, null, null) { FixRefusal = IsKnownReadOnly(cmd, name) ? ReadOnlyVariable : null };

        // A PERSIST_ONLY value differing from the running one is waiting for a restart.
        string persisted = null, source = null;
        try
        {
            var kept = SettingSql.FirstRow(cmd, "SELECT p.VARIABLE_VALUE, i.VARIABLE_SOURCE FROM performance_schema.persisted_variables p " +
                                                "LEFT JOIN performance_schema.variables_info i ON i.VARIABLE_NAME = p.VARIABLE_NAME WHERE p.VARIABLE_NAME = @name", ("@name", name));
            persisted = kept?[0];
            source = kept?[1];
        }
        catch (DbException)
        {
            // performance_schema off: the running value is all there is to compare.
        }
        var pending = persisted != null && !Same(persisted, running);
        return new SettingReading(true, persisted ?? running, running, pending, null) { StillWaiting = RestartWouldApply(name, persisted, running, source) };
    }

    // Read-only variables a start sets to a value of its own when the one persisted does not suit it: rounded to a block or
    // a power of two, or held to the buffer pool or the operating system's limit. Measured on 8.0, 8.4 and 9.7 by persisting
    // the next number for every read-only number and restarting.
    private static readonly HashSet<string> AdjustedAtStart = new(StringComparer.OrdinalIgnoreCase)
    {
        "binlog_row_event_max_size", "ft_max_word_len", "innodb_autoinc_lock_mode", "innodb_buffer_pool_chunk_size", "innodb_buffer_pool_instances",
        "innodb_ft_max_token_size", "innodb_ft_sort_pll_degree", "innodb_log_file_size", "innodb_page_cleaners", "open_files_limit", "thread_stack"
    };

    // Once the server has started from a persisted value, one of those differing from it is the server's own adjustment.
    internal static bool RestartWouldApply(string name, string persisted, string running, string source) =>
        persisted != null && !Same(persisted, running)
        && !(AdjustedAtStart.Contains(name) && string.Equals(source, "PERSISTED", StringComparison.OrdinalIgnoreCase));

    public bool Equivalent(string declared, SettingReading current) => Same(declared, current.Configured);

    // A comma list (sql_mode) is a set: the server reorders it. A list of flag=value pairs (optimizer_switch) is merged into
    // the flags the server already has, so the flags declared are what must hold.
    private static bool Same(string declared, string current)
    {
        var flags = Items(declared);
        if (flags.Count > 0 && flags.All(f => f.Contains('=')))
        {
            var held = Items(current).Select(i => i.Split('=', 2)).Where(p => p.Length == 2)
                .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last()[1].Trim(), StringComparer.OrdinalIgnoreCase);
            return flags.Select(f => f.Split('=', 2)).All(p => held.TryGetValue(p[0].Trim(), out var v) && string.Equals(v, p[1].Trim(), StringComparison.OrdinalIgnoreCase));
        }
        if ((declared ?? "").Contains(',') || (current ?? "").Contains(','))
            return flags.SetEquals(Items(current));
        return SettingValueComparer.Boolish(declared, current);
    }

    private static HashSet<string> Items(string value) =>
        (value ?? "").Split(',').Select(i => i.Trim()).Where(i => i.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public void Apply(IDbCommand cmd, string name, string value, string database)
    {
        if (!VariableName.IsMatch(name ?? "")) throw new SettingValueException($"'{name}' is not a variable name.");
        var v = (value ?? "").Trim();
        var literal = Bare.IsMatch(v) ? v : SettingSql.MySqlLiteral(v);
        try
        {
            SettingSql.Execute(cmd, $"SET {(CanPersist ? "PERSIST" : "GLOBAL")} {name} = {literal}");
        }
        catch (DbException e) when (IsReadOnly(e))
        {
            if (!CanPersist) throw new SettingUnfixableException(ReadOnlyVariable);
            SettingSql.Execute(cmd, $"SET PERSIST_ONLY {name} = {literal}");
        }
    }

    private const string ReadOnlyVariable = "read-only variable; set it in the server's option file";

    // MySQL 5.7 has no catalog that says so: there only the attempt tells.
    private bool IsKnownReadOnly(IDbCommand cmd, string name) =>
        platform == Platform.MariaDb && SettingSql.FirstRow(cmd, "SELECT READ_ONLY FROM information_schema.SYSTEM_VARIABLES WHERE VARIABLE_NAME = @name", ("@name", name))?[0] == "YES";

    private static bool IsReadOnly(DbException e) => e.Message.Contains("read only variable", StringComparison.OrdinalIgnoreCase);

    // The script runs on every deploy, so it sets the variable only when the value differs: a read-only variable already
    // at its value would otherwise fail every deploy. A boolean reads back as 1/0, so ON/OFF match either spelling.
    public string RenderScript(string name, string value, string database)
    {
        if (!VariableName.IsMatch(name ?? "")) throw new SettingValueException($"'{name}' is not a variable name.");
        SettingCatalog.RefuseOutOfRange(platform, SettingScope.Server, Kind, name, value);
        var v = (value ?? "").Trim();
        var literal = Bare.IsMatch(v) ? v : SettingSql.MySqlLiteral(v);
        var matches = v.ToUpperInvariant() switch
        {
            "ON" => $"@@GLOBAL.{name} IN ('ON', 1)",
            "OFF" => $"@@GLOBAL.{name} IN ('OFF', 0)",
            _ => $"@@GLOBAL.{name} = {literal}"
        };
        var set = $"SET {(CanPersist ? "PERSIST" : "GLOBAL")} {name} = {literal}";
        return $"SET @schemasmith_setting = IF({matches}, 'DO 0', {SettingSql.MySqlLiteral(set)});\r\n" +
               "PREPARE schemasmith_setting FROM @schemasmith_setting;\r\n" +
               "EXECUTE schemasmith_setting;\r\n" +
               "DEALLOCATE PREPARE schemasmith_setting;\r\n";
    }

    // A global-only variable has no @@SESSION value, so reading one fails (1238).
    private static bool HasSessionScope(IDbCommand cmd, string name)
    {
        if (!VariableName.IsMatch(name)) return true;
        try
        {
            SettingSql.FirstRow(cmd, $"SELECT @@SESSION.{name}");
            return true;
        }
        catch (DbException)
        {
            return false;
        }
    }

    private static readonly HashSet<string> MachineIdentity = new(StringComparer.OrdinalIgnoreCase)
    {
        "datadir", "basedir", "tmpdir", "socket", "port", "hostname", "server_id", "server_uuid", "log_bin_basename", "log_bin_index",
        "relay_log", "relay_log_basename", "relay_log_index", "pid_file", "general_log_file", "slow_query_log_file", "log_error",
        "innodb_data_home_dir", "innodb_log_group_home_dir", "secure_file_priv", "plugin_dir", "character_sets_dir", "lc_messages_dir",
        "innodb_undo_directory", "log_slow_query_file", "relay_log_info_file", "slave_load_tmpdir", "report_port", "report_host",
        "ft_stopword_file",
        // Sized by the server from the machine's memory, CPUs and file limits when nothing sets them.
        "back_log", "open_files_limit", "thread_cache_size", "innodb_io_capacity_max", "innodb_buffer_pool_size_auto_min",
        "table_open_cache_instances", "innodb_buffer_pool_instances"
    };

    // MySQL 8 says where each value came from; MariaDB keeps each variable's default; MySQL 5.7 has neither, so nothing
    // counts as changed there and only an allowlist captures anything. MySQL reports DYNAMIC for a variable a session set
    // (SchemaSmith's own routines set foreign_key_checks and group_concat_max_len for their session), so DYNAMIC counts
    // as a choice only for a variable no session can set. A persisted variable is a choice whatever its source says: until a
    // restart the source is that of the value it replaces, and for the server's character set it says COMPILED after one too.
    public IEnumerable<CapturedSetting> Enumerate(IDbCommand cmd, string database)
    {
        var builtIn = platform == Platform.MySQL && !CanPersist ? null : BuiltInCharacterSet.Of(platform, SettingSql.FirstRow(cmd, "SELECT VERSION()")?[0]);
        if (CanPersist)
            return SettingSql.Rows(cmd, "SELECT v.VARIABLE_NAME, g.VARIABLE_VALUE, v.VARIABLE_SOURCE, p.VARIABLE_VALUE FROM performance_schema.variables_info v " +
                                        "JOIN performance_schema.global_variables g ON g.VARIABLE_NAME = v.VARIABLE_NAME " +
                                        "LEFT JOIN performance_schema.persisted_variables p ON p.VARIABLE_NAME = v.VARIABLE_NAME")
                .Select(r => new CapturedSetting(Kind, r[0], r[3] ?? r[1],
                    r[3] == null && (r[2] == "COMPILED" ? !DiffersFromTheBuild(builtIn, r[0], r[1]) : r[2] == "DYNAMIC" && HasSessionScope(cmd, r[0])),
                    MachineIdentity.Contains(r[0])))
                .ToList();
        // MariaDB says where each global value came from. A COMPILE-TIME value can still differ from DEFAULT_VALUE (one
        // derived from another variable, or spelled differently), and an AUTO one is sized by the server, so only a value
        // from an option file, the command line or SET GLOBAL is somebody's choice -- and then only where it is not the default.
        if (platform == Platform.MariaDb)
            return SettingSql.Rows(cmd, "SELECT LOWER(VARIABLE_NAME), GLOBAL_VALUE, DEFAULT_VALUE, GLOBAL_VALUE_ORIGIN FROM information_schema.SYSTEM_VARIABLES WHERE GLOBAL_VALUE IS NOT NULL")
                .Select(r => new CapturedSetting(Kind, r[0], r[1],
                    !DiffersFromTheBuild(builtIn, r[0], r[1]) &&
                    (r[3] is "COMPILE-TIME" or "AUTO" || r[2] == null || SettingValueComparer.Boolish(r[1], r[2])), MachineIdentity.Contains(r[0])));
        return SettingSql.Rows(cmd, "SHOW GLOBAL VARIABLES").Select(r => new CapturedSetting(Kind, r[0], r[1], true, MachineIdentity.Contains(r[0])));
    }

    // Neither server says that one of these two was set in an option file or on the command line (see BuiltInCharacterSet).
    private static bool DiffersFromTheBuild((string CharacterSet, string Collation)? builtIn, string name, string value) =>
        builtIn is var (characterSet, collation) && name.ToLowerInvariant() switch
        {
            "character_set_server" => !string.Equals(value, characterSet, StringComparison.OrdinalIgnoreCase),
            "collation_server" => !string.Equals(value, collation, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
}
