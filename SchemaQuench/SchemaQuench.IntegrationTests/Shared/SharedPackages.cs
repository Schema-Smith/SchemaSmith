// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

// Lets the tests of a fixture share their deploys, which are what they cost: every case of one path goes in one package,
// deployed once for all of them, and each test reads what that did to its own tables. The cases are the fixture's own test
// methods: the first test to ask runs each of them once with Declares answering true, so a method hands over its case and
// returns. A package that does not deploy leaves each case to deploy alone, so the failure still names the case.
internal sealed class SharedPackages<TCase, TSeen>(object fixture, Func<TCase, string[]> tablesOf, Func<TCase, object> pathOf,
    Func<IReadOnlyList<TCase>, IReadOnlyList<TSeen>> deploy, params string[] testsWithoutACase)
{
    internal sealed record Package(IReadOnlyList<TCase> Cases, IReadOnlyList<TSeen> Seen, string? Failure);

    private readonly Dictionary<object, Package> _packages = [];
    private List<TCase>? _cases;
    private List<TCase>? _collecting;
    private int _declared;

    /// <summary>True while the cases are being collected: the test method returns at once.</summary>
    /// <param name="alone">The case takes no part in a package.</param>
    public bool Declares(TCase declared, bool alone = false)
    {
        if (_collecting == null) return false;
        _declared++;
        if (!alone) _collecting.Add(declared);
        return true;
    }

    public TSeen SeenBy(TCase asked)
    {
        var package = PackageOf(pathOf(asked));
        if (package.Failure != null) return deploy([asked])[0];
        for (var i = 0; i < package.Cases.Count; i++)
            if (tablesOf(package.Cases[i])[0] == tablesOf(asked)[0]) return package.Seen[i];
        throw new InvalidOperationException($"No package holds {tablesOf(asked)[0]}.");
    }

    public IReadOnlyList<Package> All() => [.. Cases().Select(pathOf).Distinct().ToList().Select(PackageOf)];

    private Package PackageOf(object path)
    {
        if (_packages.TryGetValue(path, out var package)) return package;
        var cases = Cases().Where(c => pathOf(c).Equals(path)).ToList();
        try
        {
            package = new Package(cases, deploy(cases), null);
        }
        catch (DbException e)
        {
            package = new Package(cases, [], e.Message);
        }
        return _packages[path] = package;
    }

    private List<TCase> Cases()
    {
        if (_cases != null) return _cases;
        var cases = _collecting = [];
        try
        {
            foreach (var test in fixture.GetType().GetMethods().Where(m => !testsWithoutACase.Contains(m.Name)))
            foreach (var arguments in ArgumentsOf(test))
                Declare(test, arguments);
        }
        finally
        {
            _collecting = null;
        }
        RefuseTablesThatReadAsEachOther(cases);
        return _cases = cases;
    }

    private static IEnumerable<object?[]> ArgumentsOf(MethodInfo method) =>
        method.IsDefined(typeof(TestAttribute)) ? [[]] : method.GetCustomAttributes<TestCaseAttribute>().Select(c => c.Arguments);

    private void Declare(MethodInfo test, object?[] arguments)
    {
        var before = _declared;
        try
        {
            test.Invoke(fixture, BindingFlags.DoNotWrapExceptions, null, arguments, null);
        }
        catch (IgnoreException)
        {
            return; // Not for this server; the test says so itself when it runs.
        }
        if (_declared == before)
            throw new InvalidOperationException($"{test.Name} declared no case: name it among the tests that have none.");
    }

    // The tests find their rows by a table name the row contains, so no case's table may be part of another's.
    private void RefuseTablesThatReadAsEachOther(List<TCase> cases)
    {
        foreach (var path in cases.GroupBy(pathOf))
        foreach (var one in path)
        foreach (var other in path.Where(o => !ReferenceEquals(o, one)))
        foreach (var table in tablesOf(one))
            if (tablesOf(other).Any(t => t.Contains(table, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"{table} is part of another case's table name ({string.Join(", ", tablesOf(other))}); rename one.");
    }
}
