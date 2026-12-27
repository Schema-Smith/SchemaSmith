// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;

namespace Schema.Isolators;

/// <summary>A package's files on disk, found as <see cref="PackagePaths"/> finds them.</summary>
internal sealed class PackageFile(IDirectory directory, IFile disk) : IFile
{
    // The name as asked for when there is no such file, so a failure names that.
    private string Find(string path) => PackagePaths.File(directory, disk, path) ?? path;

    public bool Exists(string path) => PackagePaths.File(directory, disk, path) != null;
    public Stream OpenRead(string path) => disk.OpenRead(Find(path));
    public byte[] ReadAllBytes(string path) => disk.ReadAllBytes(Find(path));
    public string ReadAllText(string path) => disk.ReadAllText(Find(path));
    public string[] ReadAllLines(string path) => disk.ReadAllLines(Find(path));
    public DateTime GetLastWriteTimeUtc(string path) => disk.GetLastWriteTimeUtc(Find(path));

    public void Copy(string source, string destination, bool overwrite = false) => disk.Copy(source, destination, overwrite);
    public void Delete(string path) => disk.Delete(path);
    public void Move(string sourceFileName, string destFileName) => disk.Move(sourceFileName, destFileName);
    public void WriteAllText(string path, string contents) => disk.WriteAllText(path, contents);
}
