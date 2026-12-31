// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data.Common;

namespace Schema.DataAccess;

/// <summary>
/// Carries the originating SQL Server error number for an error surfaced through the
/// <c>InfoMessage</c> event (which fires instead of throwing when
/// <c>FireInfoMessageEventOnUserErrors</c> is enabled, as it is for the table-quench
/// connection). A raw <see cref="Microsoft.Data.SqlClient.SqlException"/> is never thrown on
/// that path, so without this the error number is lost and only the (locale-dependent) message
/// survives. Preserving the number lets deadlock detection key on 1205 regardless of server
/// message language.
/// </summary>
/// <para>A <see cref="DbException"/>, so every handler written for a failed statement sees it as one: as a plain
/// exception it passed every <c>catch (DbException)</c>, and a best-effort step (the change-audit drain, the expression map,
/// recording a run-once script) failed the deploy on SQL Server where it logged and went on elsewhere.</para>
internal sealed class SqlServerErrorException : DbException
{
    public int Number { get; }

    public SqlServerErrorException(int number, string message) : base(message, number) => Number = number;
}
