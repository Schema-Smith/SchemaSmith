// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class SetAsideKeyWaitingTests : SetAsideKeyWaitingSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "SetAsideKeyWaitingProduct";

    protected override string ProductTableJson(string table) => $$"""
        { "Schema": "public", "Name": "{{table}}",
          "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false } ],
          "Indexes": [ { "Name": "pk_{{table}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
        """;
    protected override string ProductTableFileName(string table) => $"public.{table}.json";
    protected override string CreateParentAndChild =>
        $"CREATE TABLE public.{ParentTable} (id integer NOT NULL PRIMARY KEY); CREATE TABLE public.{ChildTable} (id integer NOT NULL, parent_id integer NULL);";
    protected override string DropParentAndChild => $"DROP TABLE IF EXISTS public.{ChildTable}; DROP TABLE IF EXISTS public.{ParentTable};";
    protected override string PlantRecord => $@"INSERT INTO ""SchemaSmith"".""RebuildSetAsideForeignKeys"" (""ChildSchema"", ""ChildTable"", ""KeyName"", ""ParentSchema"", ""ParentTable"",
            ""ChildColumnNames"", ""ReferencedColumnNames"", ""DeleteAction"", ""UpdateAction"", ""MatchType"", ""IsDeferrable"", ""InitiallyDeferred"", ""WasTrusted"", ""Declared"")
        VALUES ('public', '{ChildTable}', '{KeyName}', 'public', '{ParentTable}', '[""parent_id""]', '[""id""]', 'NO ACTION', 'NO ACTION', 'SIMPLE', FALSE, FALSE, TRUE, FALSE)";
    protected override string DeleteRecord => $@"DELETE FROM ""SchemaSmith"".""RebuildSetAsideForeignKeys"" WHERE ""KeyName"" = '{KeyName}'";
    protected override string HoldLock => "SELECT pg_advisory_lock_shared(hashtext('SchemaSmith:RebuildSetAside'), 0)";
    protected override string LockIsFree => "SELECT CASE WHEN EXISTS (SELECT 1 FROM pg_catalog.pg_locks l WHERE l.locktype = 'advisory' AND l.objsubid = 2 " +
                                            "AND l.database = (SELECT oid FROM pg_catalog.pg_database WHERE datname = current_database()) " +
                                            "AND l.classid::int = hashtext('SchemaSmith:RebuildSetAside') AND l.objid::int = 0) THEN 0 ELSE 1 END";
    protected override string KeyCount => $"SELECT COUNT(*) FROM pg_catalog.pg_constraint WHERE contype = 'f' AND conname = '{KeyName}'";
}
