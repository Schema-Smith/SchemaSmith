// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class UnreadableScriptStampTests : UnreadableScriptStampSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => Schema.IntegrationTests.PostgreSQL.FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "UnreadableScriptStampProduct";
    protected override string ProcedureScript => "CREATE OR REPLACE PROCEDURE public.p_stamp() LANGUAGE sql AS $$ SELECT 1 $$;";
    protected override string DropProcedure => "DROP PROCEDURE IF EXISTS public.p_stamp()";
    protected override string BreakTheStamp => "ALTER TABLE \"SchemaSmith\".\"ScriptStamp\" RENAME COLUMN \"TextHash\" TO \"TextHash_unreadable\"";
    protected override string MendTheStamp => "ALTER TABLE \"SchemaSmith\".\"ScriptStamp\" RENAME COLUMN \"TextHash_unreadable\" TO \"TextHash\"";
    protected override string ProcedureAuditName => "p_stamp";
    protected override string ProcedureCount => "SELECT COUNT(*) FROM pg_proc WHERE proname = 'p_stamp' AND pronamespace = 'public'::regnamespace";
}
