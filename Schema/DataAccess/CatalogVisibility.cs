// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

namespace Schema.DataAccess;

/// <summary>Whether the catalog shows this account every object, so that a name missing from it is gone.</summary>
public static class CatalogVisibility
{
    /// <summary>
    /// SQL Server hides an object from an account without VIEW DEFINITION on it. 1 when the account sees every object in
    /// the database: sysadmin, the database owner itself, or a member of db_owner, whom a DENY of VIEW DEFINITION or CONTROL
    /// hides nothing from (measured on SQL Server 2022: the denied table, procedure or schema's objects stay visible, columns
    /// and definitions too); or VIEW DEFINITION on the database with no DENY of VIEW DEFINITION or CONTROL on the database,
    /// an object or a schema (classes 0, 1, 3) to the account or a role it is in, since such a DENY hides exactly what it
    /// names from that account. A DENY on any other kind of securable (a user, a certificate) hides no object.
    /// </summary>
    public const string SqlServerSeesEveryObject = @"SELECT CASE
        WHEN IS_SRVROLEMEMBER('sysadmin') = 1 OR USER_NAME() = 'dbo' OR IS_ROLEMEMBER('db_owner') = 1 THEN 1
        WHEN HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION') = 1
             AND NOT EXISTS (SELECT 1 FROM sys.database_permissions p
                              WHERE p.state = 'D' AND p.permission_name IN ('VIEW DEFINITION', 'CONTROL') AND p.class IN (0, 1, 3)
                                AND (p.grantee_principal_id = DATABASE_PRINCIPAL_ID() OR IS_MEMBER(USER_NAME(p.grantee_principal_id)) = 1)) THEN 1
        ELSE 0 END";
}
