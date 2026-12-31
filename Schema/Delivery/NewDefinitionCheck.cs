// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using MySqlConnector;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// MySQL and MariaDB have no CREATE OR REPLACE that keeps a refused trigger or routine, so a script drops the old one first.
/// Before it does, the server is given the new definition under a name of the deploy's own, which is then dropped: refused
/// there, the script is not run. A trigger's check holds the table's write lock, or a row written meanwhile would fire both;
/// on MySQL an account that cannot lock has the trigger checked on an empty copy of the table.
/// </summary>
public sealed class NewDefinitionCheck
{
    private readonly Platform _platform;
    private readonly string _databaseName;
    private readonly Action<IDbCommand, string> _execute;
    private readonly Action<string> _log;
    private readonly Action<string> _warn;

    /// <param name="execute">Runs a statement within the deploy's time limit, and takes the session up again if that cost it.</param>
    internal NewDefinitionCheck(Platform platform, string databaseName, Action<IDbCommand, string> execute, Action<string> log, Action<string> warn) =>
        (_platform, _databaseName, _execute, _log, _warn) = (platform, databaseName, execute, log, warn);

    /// <summary>
    /// Checks one object script before it is run on the command's connection. Does nothing on SQL Server and PostgreSQL, for a
    /// script that does not drop and create one trigger, routine or package, and where the object is not there yet. It costs a
    /// CREATE and a DROP, so a caller that knows the script is unchanged leaves it out.
    /// </summary>
    /// <param name="databaseName">The connection's current database.</param>
    /// <param name="log">Told when what a stopped check left is dropped.</param>
    /// <param name="warn">Told when the account cannot have the definition checked in full.</param>
    /// <returns>True when the check left the command on a new session, in the same database: the caller sets anything else its
    /// session held again.</returns>
    /// <exception cref="DataException">The server refused the new definition. The object is as it was; do not run the script.</exception>
    public static bool Check(IDbCommand command, Platform platform, string databaseName, IReadOnlyList<string> batches, Action<string> log, Action<string> warn)
    {
        if (platform.GetBasePlatform() != Platform.MySQL) return false;
        var newSession = false;
        var check = new NewDefinitionCheck(platform, databaseName, (c, statement) =>
        {
            if (!ScriptStatement.Execute(c, statement, warn)) return;
            newSession = true;
            c.Connection!.ChangeDatabase(databaseName);
        }, log, warn);
        try { check.Run(command, batches); }
        finally { check.Finish(); }
        return newSession;
    }

    private const int AlreadyExistsRoutine = 1304, AlreadyExistsTrigger = 1359, AlreadyExistsEvent = 1537, BodyLacksADeclaredRoutine = 4095, NoSuchTable = 1146,
        ReferencedTriggerMissing = 4031;
    private const string AnyDeploys = "^schemasmith_check_[0-9a-f]{32}$";

    // The deploy's own, so an object under it is never somebody else's, also when this deploy is killed.
    private readonly string _name = $"{ModuleTrial.Name}_{Guid.NewGuid():N}";

    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
    private readonly Dictionary<ModuleKind, HashSet<string>> _thereAtTheStart = [];
    private bool _lookedForLeftovers;
    private bool? _creatorMayDropARoutine;

    internal Action During { get; set; }

    internal static bool IsLive(IDbCommand command, ModuleScriptIdentity module) => Exists(command, module.Kind, module.Schema, module.Name);

    /// <summary>
    /// Whether the module is there, before its script first runs. On a new database nothing is, and asking for each script
    /// was a tenth of the deploy: one read per kind says which names cannot be. What it lists is asked for by itself.
    /// </summary>
    internal bool WasLive(IDbCommand command, ModuleScriptIdentity module)
    {
        // The server compares names by its own collation, where an accent may count for nothing.
        if (module.Schema != null || !System.Text.Ascii.IsValid(module.Name)) return IsLive(command, module);
        if (!_thereAtTheStart.TryGetValue(module.Kind, out var there))
        {
            _thereAtTheStart[module.Kind] = there = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            command.CommandText = module.Kind switch
            {
                ModuleKind.Trigger => "SELECT TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE()",
                ModuleKind.Event => "SELECT EVENT_NAME FROM information_schema.EVENTS WHERE EVENT_SCHEMA = DATABASE()",
                _ => $"SELECT ROUTINE_NAME FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = DATABASE() AND ROUTINE_TYPE = '{Word(module.Kind)}'"
            };
            using var reader = command.ExecuteReader();
            while (reader.Read()) there.Add(reader.GetString(0));
        }
        // An accented name on the server can be this one to it.
        return (there.Contains(module.Name) || there.Any(n => !System.Text.Ascii.IsValid(n))) && IsLive(command, module);
    }

    /// <summary>Drops what a stopped deploy left of its check, which on a table is a trigger that still fires.</summary>
    internal void DropWhatAStoppedDeployLeft(IDbCommand command)
    {
        if (_lookedForLeftovers) return;
        _lookedForLeftovers = true;
        var left = new List<(string Kind, string Name)>();
        command.CommandText = $"""
            SELECT 'TABLE', TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND LOWER(TABLE_NAME) REGEXP '{AnyDeploys}'
            UNION ALL SELECT 'TRIGGER', TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND LOWER(TRIGGER_NAME) REGEXP '{AnyDeploys}' AND LOWER(EVENT_OBJECT_TABLE) NOT REGEXP '{AnyDeploys}'
            UNION ALL SELECT ROUTINE_TYPE, ROUTINE_NAME FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = DATABASE() AND ROUTINE_TYPE <> 'PACKAGE BODY' AND LOWER(ROUTINE_NAME) REGEXP '{AnyDeploys}'
            """;
        using (var reader = command.ExecuteReader())
            while (reader.Read()) left.Add((reader.GetString(0), reader.GetString(1)));
        foreach (var (kind, name) in left)
        {
            if (kind == "TABLE" && HoldsRows(command, name))
            {
                _log($"    Table `{name}`, left by a stopped deploy, is not dropped: it holds rows");
                continue;
            }
            Drop(command, kind, name);
            _log($"    Dropped {kind.ToLowerInvariant()} `{name}`, left by a stopped deploy");
        }
    }

    /// <summary>After the last script of a list.</summary>
    internal void Finish() => _thereAtTheStart.Clear();

    /// <param name="live">Whether the module is there, when the caller has just asked.</param>
    /// <exception cref="DataException">The server refused the new definition; the module is as it was.</exception>
    internal void Run(IDbCommand command, IReadOnlyList<string> batches, bool? live = null)
    {
        if (live == false || ModuleTrial.Of(batches, _platform, _name) is not { } trial || !(live ?? IsLive(command, trial.Module))) return;
        DropWhatAStoppedDeployLeft(command);

        var module = trial.Module;
        var here = module.Schema == null || string.Equals(module.Schema, _databaseName, StringComparison.OrdinalIgnoreCase);
        var renamed = trial.CanBeRenamed && here && (module.Kind == ModuleKind.Trigger || (_creatorMayDropARoutine ??= CreatorMayDropARoutine(command)));
        var locked = false;
        var copied = false;
        try
        {
            if (renamed && module.Kind == ModuleKind.Trigger)
            {
                locked = Lock(command, trial, out var whyNot);
                if (!locked && _platform != Platform.MariaDb) copied = CopyTheTable(command, trial, whyNot);
                renamed = locked || copied;
            }
            Try(command, trial, renamed, copied);
        }
        finally
        {
            // Left to the next deploy when the session is gone.
            if (copied && command.Connection is { State: ConnectionState.Open }) Drop(command, "TABLE", _name);
            if (locked)
            {
                // A session the driver gave up is still one to the server, lock and all, until it is closed.
                if (command.Connection is not { State: ConnectionState.Open }) command.Connection?.Close();
                else
                {
                    command.CommandText = "UNLOCK TABLES";
                    command.ExecuteNonQuery();
                }
            }
        }
    }

    private void Try(IDbCommand command, ModuleTrial trial, bool renamed, bool onCopy)
    {
        var module = trial.Module;
        var next = 0;
        var created = false;
        try
        {
            for (; next < trial.Steps.Count; next++)
            {
                var step = trial.Steps[next];
                if (step.Creates == null) _execute(command, step.Text);
                else if (renamed)
                {
                    _execute(command, onCopy ? step.Copied.On(_name) : step.Renamed);
                    created = true;
                }
                else if (Exists(command, step.Creates.Value, module.Schema, module.Name)) TryOver(command, step.Text, trial);
            }
            if (created) During?.Invoke();
        }
        catch (MySqlException e) when (IsAnAnswer(e))
        {
            var said = e.Message.Trim().TrimEnd('.');
            throw new DataException($"The server refused the new definition of {Said(module.Kind)} `{module.Name}`: "
                                    + $"{said.Replace(_name, module.Name, StringComparison.Ordinal)}. The {Said(module.Kind)} is unchanged.", e);
        }
        finally
        {
            if (command.Connection is { State: ConnectionState.Open })
            {
                if (created) Drop(command, Word(module.Kind), _name);
                // The script's own SETs after its CREATE put the session back.
                foreach (var step in trial.Steps.Skip(next + 1).Where(s => s.Creates == null)) _execute(command, step.Text);
            }
            // The next check looks again: the session may have ended with the check's object in place.
            else _lookedForLeftovers = false;
        }
    }

    // Not a lock it waited for, nor a session that ended. MariaDB's "referenced trigger does not exist" has the number MySQL
    // gives a session it ends.
    private bool IsAnAnswer(MySqlException e) =>
        (_platform == Platform.MariaDb && e.Number == ReferencedTriggerMissing)
        || (!DeadlockClassifier.IsLockTimeout(e) && !DeadlockClassifier.IsDeadlock(e) && !ConnectionLostClassifier.IsConnectionLost(e));

    // The server parses the statement, and MariaDB reads its columns, before it says the name is taken.
    private void TryOver(IDbCommand command, string create, ModuleTrial trial)
    {
        try
        {
            _execute(command, create);
        }
        catch (MySqlException e) when (e.Number is AlreadyExistsRoutine or AlreadyExistsTrigger or AlreadyExistsEvent)
        {
            // Accepted as far as the server reads it.
        }
        // Compared with the specification that is there, which the script replaces too.
        catch (MySqlException e) when (e.Number == BodyLacksADeclaredRoutine && trial.Steps.Count(s => s.Creates != null) > 1)
        {
            // Not an answer about the new pair.
        }
    }

    // False when this account, or this server, does not lock tables. MariaDB then finds as much by trying the statement over
    // the trigger that is there; MySQL is given a copy of the table.
    private bool Lock(IDbCommand command, ModuleTrial trial, out string whyNot)
    {
        var module = trial.Module;
        var table = TableOf(module);
        whyNot = null;
        try
        {
            _execute(command, $"LOCK TABLES {table} WRITE");
            return true;
        }
        catch (MySqlException e) when (e.Number == NoSuchTable)
        {
            throw Refused(module, e.Message, e);
        }
        catch (MySqlException e) when (IsAnAnswer(e))
        {
            whyNot = e.Message.Trim().TrimEnd('.');
            return false;
        }
    }

    // The copy is empty and nobody writes to it, so a trigger on it needs no lock. False when it cannot be made: the
    // statement is then tried over the trigger that is there, which on MySQL finds errors of syntax only.
    private bool CopyTheTable(IDbCommand command, ModuleTrial trial, string noLock)
    {
        var module = trial.Module;
        var create = trial.Steps.Single(s => s.Creates != null).Copied;
        var here = module.TableSchema == null || string.Equals(module.TableSchema, _databaseName, StringComparison.OrdinalIgnoreCase);
        var whyNot = "its script is not one the check can read";
        try
        {
            if (create != null && here)
            {
                if (create.PlacedBy != null && !IsBeside(command, trial.Module, create))
                    throw Refused(module, $"Referenced trigger '{create.PlacedBy}' for the given action time and event type does not exist", null);
                // A table may hold a default this session's mode refuses.
                _execute(command, $"SET @ss_check_sql_mode = @@SESSION.sql_mode; SET SESSION sql_mode = ''; CREATE TABLE {Quoted(_name)} LIKE {TableOf(module)}");
                return true;
            }
        }
        catch (MySqlException e) when (e.Number == NoSuchTable)
        {
            throw Refused(module, e.Message, e);
        }
        catch (MySqlException e) when (IsAnAnswer(e))
        {
            whyNot = e.Message.Trim().TrimEnd('.');
        }
        finally
        {
            if (create != null && here && command.Connection is { State: ConnectionState.Open })
            {
                command.CommandText = "SET SESSION sql_mode = COALESCE(@ss_check_sql_mode, @@SESSION.sql_mode), @ss_check_sql_mode = NULL";
                command.ExecuteNonQuery();
            }
        }
        // Once, though a failing script is tried again on every pass.
        if (_warned.Add(module.Name))
            _warn($"The new definition of trigger `{module.Name}` cannot be checked in full before the old one is dropped, because this account cannot lock {TableOf(module)} "
                 + $"({noLock}) and no copy of the table could be made ({whyNot}). If the server refuses it, for a column the table does not have for one, the trigger is lost. "
                 + $"GRANT LOCK TABLES, SELECT ON {Quoted(module.TableSchema ?? _databaseName)}.* to the deploy account lets it check first.");
        return false;
    }

    private static string TableOf(ModuleScriptIdentity module) => (module.TableSchema == null ? "" : Quoted(module.TableSchema) + ".") + Quoted(module.TableName);

    private static DataException Refused(ModuleScriptIdentity module, string why, Exception cause) =>
        new($"The server refused the new definition of trigger `{module.Name}`: {why.Trim().TrimEnd('.')}. The trigger is unchanged.", cause);

    // The trigger named by FOLLOWS or PRECEDES has to fire on the same table at the same moment, and be another one: the
    // script drops its own first.
    private static bool IsBeside(IDbCommand command, ModuleScriptIdentity module, ModuleTrial.CopyTrial create)
    {
        command.CommandText = "SELECT COUNT(*) FROM information_schema.TRIGGERS "
                              + $"WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = {Literal(create.PlacedBy)} AND TRIGGER_NAME <> {Literal(module.Name)} AND EVENT_OBJECT_TABLE = {Literal(module.TableName)} "
                              + $"AND ACTION_TIMING = {Literal(create.Timing)} AND EVENT_MANIPULATION = {Literal(create.Event)}";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static bool HoldsRows(IDbCommand command, string table)
    {
        command.CommandText = $"SELECT EXISTS (SELECT 1 FROM {Quoted(table)})";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    // Before MySQL 5.7.23 and MariaDB 10.2.17 an account with the grant option gets no right on a routine it creates, and
    // with automatic_sp_privileges off none does: it could not drop the check's own.
    private static bool CreatorMayDropARoutine(IDbCommand command)
    {
        command.CommandText = "SELECT CONCAT(@@automatic_sp_privileges, '|', VERSION())";
        var answer = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture)!.Split('|', 2);
        var version = answer[1].Split('.', '-');
        var patch = int.Parse(new string(version[2].TakeWhile(char.IsAsciiDigit).ToArray()), CultureInfo.InvariantCulture);
        return answer[0] is "1" or "ON" && (version[0], version[1]) switch
        {
            ("5", "7") => patch >= 23,
            ("10", "2") => patch >= 17,
            _ => true
        };
    }

    private static bool Exists(IDbCommand command, ModuleKind kind, string schema, string name)
    {
        var database = schema == null ? "DATABASE()" : Literal(schema);
        command.CommandText = kind switch
        {
            ModuleKind.Trigger => $"SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = {database} AND TRIGGER_NAME = {Literal(name)}",
            ModuleKind.Event => $"SELECT COUNT(*) FROM information_schema.EVENTS WHERE EVENT_SCHEMA = {database} AND EVENT_NAME = {Literal(name)}",
            _ => $"SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = {database} AND ROUTINE_TYPE = '{Word(kind)}' AND ROUTINE_NAME = {Literal(name)}"
        };
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    // Before MariaDB 11.4 PACKAGE is a keyword only under ORACLE mode.
    private static void Drop(IDbCommand command, string kind, string name)
    {
        var package = kind == "PACKAGE";
        command.CommandText = (package ? "SET @ss_check_sql_mode = @@SESSION.sql_mode; SET SESSION sql_mode = 'ORACLE'; " : "")
                              + $"DROP {kind} IF EXISTS {Quoted(name)}"
                              + (package ? "; SET SESSION sql_mode = @ss_check_sql_mode" : "");
        command.ExecuteNonQuery();
    }

    private static string Word(ModuleKind kind) => kind == ModuleKind.PackageBody ? "PACKAGE BODY" : kind.ToString().ToUpperInvariant();

    internal static string Said(ModuleKind kind) => Word(kind).ToLowerInvariant();

    private static string Quoted(string name) => $"`{name.Replace("`", "``")}`";

    private static string Literal(string value) => $"'{value.Replace("\\", "\\\\").Replace("'", "''")}'";
}
