// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Schema.Isolators;

/// <summary>A package's folders on disk, found as <see cref="PackagePaths"/> finds them. Two that differ only in case are read as one.</summary>
internal sealed class PackageDirectory(IDirectory disk) : IDirectory
{
    public bool Exists(string path) => disk.Exists(path) || PackagePaths.Folders(disk, path).Count > 0;

    public string[] GetFiles(string path, string searchPattern, SearchOption searchOption) =>
        PackagePaths.Folders(disk, path) is { Count: > 0 } folders
            ? folders.SelectMany(f => disk.GetFiles(f, searchPattern, searchOption) ?? []).ToArray()
            : disk.GetFiles(path, searchPattern, searchOption);

    public string[] GetDirectories(string path, string searchPattern, SearchOption searchOption) =>
        PackagePaths.Folders(disk, path) is { Count: > 0 } folders
            ? folders.SelectMany(f => disk.GetDirectories(f, searchPattern, searchOption) ?? []).ToArray()
            : disk.GetDirectories(path, searchPattern, searchOption);

    public IDirectoryInfo CreateDirectory(string path) => disk.CreateDirectory(path);
    public IEnumerable<string> EnumerateFiles(string path, string searchPattern, SearchOption searchOption) => disk.EnumerateFiles(path, searchPattern, searchOption);
    public IEnumerable<string> EnumerateFileSystemEntries(string path, string searchPattern, SearchOption searchOption) => disk.EnumerateFileSystemEntries(path, searchPattern, searchOption);
    public IEnumerable<TimestampedFile> EnumerateFilesWithTimestamps(string path, string searchPattern, SearchOption searchOption) => disk.EnumerateFilesWithTimestamps(path, searchPattern, searchOption);
    public void Delete(string path, bool recursive = false) => disk.Delete(path, recursive);
    public void Move(string sourceDirName, string destDirName) => disk.Move(sourceDirName, destDirName);
    public string GetCurrentDirectory() => disk.GetCurrentDirectory();
}
