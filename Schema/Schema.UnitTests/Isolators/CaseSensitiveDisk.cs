// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Schema.Isolators;

namespace Schema.UnitTests.Isolators;

/// <summary>A disk that keeps case apart, as Linux's does, held in memory so the tests mean the same on every OS.</summary>
internal sealed class CaseSensitiveDisk : IDirectory, IFile
{
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);

    public CaseSensitiveDisk With(string path, string contents = "") { _files[Of(path)] = contents; return this; }

    private static string Of(string path) => Regex.Replace((path ?? "").Replace('\\', '/'), "/+", "/").TrimEnd('/');
    private IEnumerable<string> Under(string path) => _files.Keys.Where(f => f.StartsWith(Of(path) + "/", StringComparison.Ordinal));

    bool IDirectory.Exists(string path) => Of(path) != "" && Under(path).Any();
    public string[] GetFiles(string path, string searchPattern, SearchOption searchOption)
    {
        if (!((IDirectory)this).Exists(path)) throw new DirectoryNotFoundException(path);
        var pattern = new Regex($"^{Regex.Escape(searchPattern).Replace(@"\*", ".*")}$", RegexOptions.IgnoreCase);
        return Under(path).Where(f => pattern.IsMatch(Path.GetFileName(f)) && (searchOption == SearchOption.AllDirectories || !f[(Of(path).Length + 1)..].Contains('/'))).ToArray();
    }
    public string[] GetDirectories(string path, string searchPattern, SearchOption searchOption)
    {
        if (!((IDirectory)this).Exists(path)) throw new DirectoryNotFoundException(path);
        return Under(path).Select(f => f[(Of(path).Length + 1)..]).Where(f => f.Contains('/')).Select(f => $"{Of(path)}/{f[..f.IndexOf('/')]}").Distinct().ToArray();
    }

    bool IFile.Exists(string path) => _files.ContainsKey(Of(path));
    public string ReadAllText(string path) => _files.TryGetValue(Of(path), out var contents) ? contents : throw new FileNotFoundException(path);
    public byte[] ReadAllBytes(string path) => Encoding.UTF8.GetBytes(ReadAllText(path));
    public Stream OpenRead(string path) => new MemoryStream(ReadAllBytes(path));
    public string[] ReadAllLines(string path) => ReadAllText(path).Split('\n');

    public IDirectoryInfo CreateDirectory(string path) => throw new NotSupportedException();
    public IEnumerable<string> EnumerateFiles(string path, string searchPattern, SearchOption searchOption) => throw new NotSupportedException();
    public IEnumerable<string> EnumerateFileSystemEntries(string path, string searchPattern, SearchOption searchOption) => throw new NotSupportedException();
    public IEnumerable<TimestampedFile> EnumerateFilesWithTimestamps(string path, string searchPattern, SearchOption searchOption) => throw new NotSupportedException();
    public void Delete(string path, bool recursive = false) => throw new NotSupportedException();
    public string GetCurrentDirectory() => "/";
    public void Copy(string source, string destination, bool overwrite = false) => throw new NotSupportedException();
    void IFile.Delete(string path) => throw new NotSupportedException();
    void IDirectory.Move(string sourceDirName, string destDirName) => throw new NotSupportedException();
    void IFile.Move(string sourceFileName, string destFileName) => throw new NotSupportedException();
    public void WriteAllText(string path, string contents) => throw new NotSupportedException();
    public DateTime GetLastWriteTimeUtc(string path) => throw new NotSupportedException();
}
