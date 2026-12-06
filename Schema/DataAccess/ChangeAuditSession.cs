// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using System.Data.Common;
using Schema.Domain;

namespace Schema.DataAccess;

/// <summary>
/// The table procedures record what they change in the ChangeAudit table, keyed by the session that changed it, and read
/// those rows back within the deploy: on PostgreSQL a table this session created gets its indexes the plain way, since it
/// is empty. A session id outlives a deploy (a pooled connection hands the same session to the next caller, and an engine
/// reuses an ended session's id), so rows an earlier deploy left would be read as this one's. SchemaQuench discards them
/// when each work unit starts; an in-process caller calls <see cref="DiscardStale"/> before each quench, on the connection
/// the procedures will run on. It is not done inside the procedures because SchemaQuench calls some of them mid-deploy.
/// </summary>
public static class ChangeAuditSession
{
    public static void DiscardStale(Platform platform, IDbCommand command)
    {
        var sql = platform.GetBasePlatform() switch
        {
            // A missing table is checked for rather than caught: a SQL Server connection that reports errors as messages
            // would not throw.
            // A login without DELETE on the table is not sent the DELETE: SQL Server reports the refusal as an error message
            // on the connection, which the run logs as a failure although nothing failed. Its rows are passed over by the
            // watermark instead.
            Platform.SqlServer => "IF OBJECT_ID(N'SchemaSmith.ChangeAudit', N'U') IS NOT NULL AND HAS_PERMS_BY_NAME(N'SchemaSmith.ChangeAudit', N'OBJECT', N'DELETE') = 1 "
                                  + "DELETE FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID",
            Platform.PostgreSQL => "DELETE FROM \"SchemaSmith\".\"ChangeAudit\" WHERE \"SessionId\" = pg_backend_pid()",
            _ => "DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()",
        };
        try
        {
            command.Parameters.Clear();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        catch (DbException)
        {
            // Before kindling the table does not exist, and then there is nothing stale to discard.
        }
    }
}
