// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using NUnit.Framework;

namespace SchemaShears.UnitTests;

// A host that starts a tool with no console window (a runner, a CI agent, a service) reads its output as UTF-8.
// Without a console, the output fell back to the Windows OEM code page, so every non-ASCII character arrived garbled.
public class RedirectedOutputEncodingTests
{
    [Test]
    public void WithNoConsoleWindow_OutputIsUtf8()
    {
        var workDir = Path.Join(Path.GetTempPath(), $"enc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        const string folder = "naïve-señal-─";
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workDir,
        };
        start.ArgumentList.Add(Path.Join(AppContext.BaseDirectory, "SchemaShears.dll"));
        start.ArgumentList.Add($"--Source:{Path.Join(workDir, folder)}");
        start.ArgumentList.Add("--Manifest:m.txt");
        start.ArgumentList.Add($"--Output:{Path.Join(workDir, "out")}");
        start.ArgumentList.Add($"--LogPath:{workDir}");

        byte[] output;
        try
        {
            using var process = Process.Start(start)!;
            using var bytes = new MemoryStream();
            var errors = process.StandardError.BaseStream.CopyToAsync(bytes);
            process.StandardOutput.BaseStream.CopyTo(bytes);
            errors.Wait();
            Assert.That(process.WaitForExit(60_000), Is.True, "the tool exits");
            output = bytes.ToArray();
        }
        finally
        {
            Directory.Delete(workDir, true);
        }

        var text = new UTF8Encoding(false, throwOnInvalidBytes: false).GetString(output);
        Assert.That(text, Does.Contain(folder), "the folder's name, read as UTF-8, in:\n" + text);
    }
}
