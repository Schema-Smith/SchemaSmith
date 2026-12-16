// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Schema.Domain;
using Schema.Domain.MariaDb;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Utility;

namespace Schema.UnitTests.Domain;

/// <summary>
/// Every expression or gate a platform's table or view declares either takes custom-property and script tokens, or is a
/// named exclusion with its reason. Found by behaviour, not by a list: each <c>*Expression</c> and <c>Default</c> string at
/// any depth is filled with a token and the deploy's own resolution is run, so a field added without being substituted
/// fails here -- the piecemeal scoping that left PostgreSQL and MariaDB column checks, SQL Server edge-constraint gates and
/// MySQL full-text gates unresolved.
/// </summary>
[TestFixture]
public class CustomPropertySubstitutionGuardTests
{
    private const string Probe = "{{Probe}}";
    private static readonly List<KeyValuePair<string, string>> Tokens = [new("Probe", "RESOLVED")];

    // What stays literal on purpose, and why. custom-properties.md says the same.
    private const string DeliveryGate = "Evaluated by the data delivery step with the folder gate's tokens (SchemaName and the version " +
                                        "tokens), not custom properties; a custom property never reaches a DataDelivery gate.";
    private const string PartitionKey = "The partition key is the table's structure, not a gate or a value; custom properties never " +
                                        "reach Partitioning (custom-properties.md, Where tokens are substituted).";

    private static readonly Dictionary<string, string> Exclusions = new()
    {
        ["SqlServerIndexedView.Indexes[].FilterExpression"] = "SQL Server allows no filtered index on a view.",
        ["SqlServerTable.DataDelivery[].ShouldApplyExpression"] = DeliveryGate,
        ["PostgreSqlTable.DataDelivery[].ShouldApplyExpression"] = DeliveryGate,
        ["MySqlTable.DataDelivery[].ShouldApplyExpression"] = DeliveryGate,
        ["MariaDbTable.DataDelivery[].ShouldApplyExpression"] = DeliveryGate,
        ["PostgreSqlTable.Partitioning.Expression"] = PartitionKey,
        ["MySqlTable.Partitioning.Expression"] = PartitionKey,
        ["MySqlTable.Partitioning.Subpartitioning.Expression"] = PartitionKey,
        ["MariaDbTable.Partitioning.Expression"] = PartitionKey,
        ["MariaDbTable.Partitioning.Subpartitioning.Expression"] = PartitionKey,
    };

    private static Func<Type, Type> Resolver(Platform platform) => RepositoryHelper.PlatformElementResolver(platform);

    [TestCase(typeof(SqlServerTable), Platform.SqlServer)]
    [TestCase(typeof(PostgreSqlTable), Platform.PostgreSQL)]
    [TestCase(typeof(MySqlTable), Platform.MySQL)]
    [TestCase(typeof(MariaDbTable), Platform.MariaDb)]
    public void EveryTableExpression_TakesTokens_OrIsANamedExclusion(Type tableType, Platform platform)
    {
        var table = (Table)Build(tableType, Resolver(platform), []);
        table.ResolveScriptTokensInTableComponentScripts(Tokens);
        AssertOnlyExclusionsLeft(table, tableType.Name);
    }

    [Test]
    public void EveryViewExpression_TakesTokens_OrIsANamedExclusion()
    {
        var mv = (PostgreSqlMaterializedView)Build(typeof(PostgreSqlMaterializedView), Resolver(Platform.PostgreSQL), []);
        var iv = (SqlServerIndexedView)Build(typeof(SqlServerIndexedView), Resolver(Platform.SqlServer), []);
        Template.ResolveViewTokens(mv, Tokens);
        Template.ResolveViewTokens(iv, Tokens);
        AssertOnlyExclusionsLeft(mv, nameof(PostgreSqlMaterializedView));
        AssertOnlyExclusionsLeft(iv, nameof(SqlServerIndexedView));
    }

    [Test]
    public void EveryExclusion_StillNamesAFieldLeftLiteral()
    {
        var left = new HashSet<string>();
        foreach (var (type, platform) in new[] { (typeof(SqlServerTable), Platform.SqlServer), (typeof(PostgreSqlTable), Platform.PostgreSQL),
                     (typeof(MySqlTable), Platform.MySQL), (typeof(MariaDbTable), Platform.MariaDb) })
        {
            var table = (Table)Build(type, Resolver(platform), []);
            table.ResolveScriptTokensInTableComponentScripts(Tokens);
            left.UnionWith(Literal(table, type.Name));
        }
        var mv = (PostgreSqlMaterializedView)Build(typeof(PostgreSqlMaterializedView), Resolver(Platform.PostgreSQL), []);
        var iv = (SqlServerIndexedView)Build(typeof(SqlServerIndexedView), Resolver(Platform.SqlServer), []);
        Template.ResolveViewTokens(mv, Tokens);
        Template.ResolveViewTokens(iv, Tokens);
        left.UnionWith(Literal(mv, nameof(PostgreSqlMaterializedView)));
        left.UnionWith(Literal(iv, nameof(SqlServerIndexedView)));
        Assert.That(Exclusions.Keys.Where(k => !left.Contains(k)), Is.Empty, "an exclusion whose field is now substituted is out of date");
    }

    private static void AssertOnlyExclusionsLeft(object root, string rootName)
    {
        var unexpected = Literal(root, rootName).Where(path => !Exclusions.ContainsKey(path)).ToList();
        Assert.That(unexpected, Is.Empty, "fields the deploy leaves literal: substitute them, or add a named exclusion with its reason");
    }

    // The fields still holding the probe after resolution, as Type.Property paths ("PostgreSqlTable.Columns[].CheckExpression").
    private static IEnumerable<string> Literal(object obj, string path)
    {
        foreach (var prop in Properties(obj.GetType()))
        {
            var value = prop.GetValue(obj);
            if (prop.PropertyType == typeof(string))
            {
                if (value is string s && s.Contains(Probe)) yield return $"{path}.{prop.Name}";
            }
            else if (value is IList list)
            {
                foreach (var item in list.Cast<object>().Where(i => i != null && !IsLeaf(i.GetType())).Take(1))
                foreach (var found in Literal(item, $"{path}.{prop.Name}[]"))
                    yield return found;
            }
            else if (value != null && !IsLeaf(prop.PropertyType))
                foreach (var found in Literal(value, $"{path}.{prop.Name}"))
                    yield return found;
        }
    }

    // An instance with every expression and default filled with the probe, and one element in every list of objects.
    private static object Build(Type type, Func<Type, Type> resolver, HashSet<Type> building)
    {
        var instance = Activator.CreateInstance(type)!;
        if (!building.Add(type)) return instance;
        foreach (var prop in Properties(type).Where(p => p.CanWrite))
        {
            if (prop.PropertyType == typeof(string))
            {
                if (prop.Name.EndsWith("Expression", StringComparison.Ordinal) || prop.Name == "Default") prop.SetValue(instance, Probe);
                continue;
            }
            if (prop.PropertyType.IsGenericType && prop.PropertyType.GetGenericTypeDefinition() == typeof(List<>))
            {
                var declared = prop.PropertyType.GetGenericArguments()[0];
                if (IsLeaf(declared)) continue;
                var element = resolver(declared) ?? declared;
                if (element.IsAbstract || element.GetConstructor(Type.EmptyTypes) == null) continue;
                var list = (IList)Activator.CreateInstance(prop.PropertyType)!;
                list.Add(Build(element, resolver, building));
                prop.SetValue(instance, list);
            }
            else if (!IsLeaf(prop.PropertyType) && !prop.PropertyType.IsAbstract && prop.PropertyType.GetConstructor(Type.EmptyTypes) != null)
                prop.SetValue(instance, Build(prop.PropertyType, resolver, building));
        }
        building.Remove(type);
        return instance;
    }

    private static IEnumerable<PropertyInfo> Properties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0 && p.GetCustomAttribute<JsonIgnoreAttribute>() == null && p.CanRead);

    private static bool IsLeaf(Type type) =>
        type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || Nullable.GetUnderlyingType(type) != null
        || type.Namespace?.StartsWith("Newtonsoft", StringComparison.Ordinal) == true || type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true;
}
