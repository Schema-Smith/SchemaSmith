// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.DataAccess;

namespace Schema.UnitTests.DataAccess;

[TestFixture]
public class SessionTransactionTests
{
    [TestCase("BEGIN TRANSACTION;")]
    [TestCase("begin tran")]
    [TestCase("BEGIN DISTRIBUTED TRANSACTION")]
    [TestCase("BEGIN;")]
    [TestCase("BEGIN")]
    [TestCase("BEGIN /* the move */ ;")]
    [TestCase("BEGIN -- the move\n;")]
    [TestCase("BEGIN WORK;")]
    [TestCase("BEGIN ISOLATION LEVEL SERIALIZABLE;")]
    [TestCase("START  TRANSACTION WITH CONSISTENT SNAPSHOT")]
    [TestCase("SET autocommit = 0;")]
    [TestCase("SET IMPLICIT_TRANSACTIONS ON")]
    [TestCase("CALL move_rows();")]
    public void TheServerIsAsked_AfterTextThatCanOpenATransaction(string batch) => Assert.That(SessionTransaction.CanOpenOne(batch), Is.True);

    // Most object scripts are these: each question to the server would add to every deploy.
    [TestCase("CREATE PROCEDURE dbo.p AS\nBEGIN\n  SET NOCOUNT ON;\nEND")]
    [TestCase("CREATE FUNCTION f() RETURNS int LANGUAGE plpgsql AS $$\nBEGIN\n  RETURN 1;\nEND $$;")]
    [TestCase("CREATE PROCEDURE p() BEGIN -- one row\n  SELECT 1; END")]
    [TestCase("BEGIN TRY\n  SELECT 1;\nEND TRY BEGIN CATCH THROW; END CATCH")]
    [TestCase("CREATE VIEW v AS SELECT 1 AS a")]
    public void TheServerIsNotAsked_AfterARoutine(string batch) => Assert.That(SessionTransaction.CanOpenOne(batch), Is.False);
}
