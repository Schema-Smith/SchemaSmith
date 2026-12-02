// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// The PostgreSQL side of the MySQL-family pooled-session test: a script may change its session (session_replication_role,
/// a custom setting), and the next work unit must not inherit it. Npgsql discards a pooled session on close unless
/// No Reset On Close is set.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class PooledSessionTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "PooledSession";

    private const string Folders = """{ "FolderPath": "Before", "QuenchSlot": "Before" }""";
    private static readonly Dictionary<string, string> NoResetOnClose = new() { ["Target:ConnectionProperties:No Reset On Close"] = "true" };

    [SetUp]
    [TearDown]
    public void DropTheObservations() => Exec("DROP TABLE IF EXISTS public.pooled_observed");

    [Test]
    public void AUnit_StartsWithAFreshSession_WhateverTheLastUnitsScriptsLeftOnIt()
    {
        Exec("CREATE TABLE public.pooled_observed (unit TEXT NOT NULL, session INT NOT NULL, state TEXT NOT NULL)");

        WritePackage(Folders, "Before");
        WriteFile("Before", "leave state.sql",
            "SET session_replication_role = replica; SET schemasmith_test.marker = 'first unit'; INSERT INTO public.pooled_observed VALUES ('first', pg_backend_pid(), '');");
        Deploy(settings: NoResetOnClose);

        WritePackage(Folders, "Before");
        WriteFile("Before", "observe state.sql",
            "INSERT INTO public.pooled_observed SELECT 'second', pg_backend_pid(), 'role=' || current_setting('session_replication_role') || ' marker=' || COALESCE(NULLIF(current_setting('schemasmith_test.marker', true), ''), '(none)');");
        Deploy(settings: NoResetOnClose);

        // DISCARD ALL keeps the backend, so the same pid proves the second unit was handed the first unit's session.
        Assert.That(Scalar("SELECT COUNT(DISTINCT session) FROM public.pooled_observed"), Is.EqualTo(1L),
            "Precondition: the second unit's script ran on the pooled session the first unit's script used");
        Assert.That(Scalar("SELECT state FROM public.pooled_observed WHERE unit = 'second'"), Is.EqualTo("role=origin marker=(none)"),
            "the second unit ran on the session the first unit's script left");
    }
}
