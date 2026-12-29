// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Tasks;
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

    // Git Bash reads UTF-8 and runs its programs in a console with a window. Its pipes are named by its runtime (the first
    // name here is one Git for Windows gave); a file it redirects to looks like any other.
    [Platform("Win")]
    [TestCase("1888ae32e00d56aa-78504-pipe-nt-0x2", "", true)]
    [TestCase("msys-1888ae32e00d56aa-78504-pipe-0x2", "", true)]
    [TestCase("msys-1888ae32e00d56aa-pty0-to-master", "", true)]
    [TestCase("other-reader", "MINGW64", false)]
    [TestCase("other-reader", "", false)]
    [TestCase(null, "MINGW64", true)]
    [TestCase(null, "", false)]
    public void WithAConsoleWindow_OutputIsUtf8OnlyForAReaderThatExpectsIt(string pipe, string msystem, bool utf8)
    {
        var workDir = Path.Join(Path.GetTempPath(), $"enc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        const string folder = "Łódź-日本-─";
        try
        {
            var name = pipe == null ? null : $"{pipe}-{Guid.NewGuid():N}";
            var target = name == null ? Path.Join(workDir, "run.txt") : $@"\\.\pipe\{name}";
            using var server = name == null ? null : new NamedPipeServerStream(name, PipeDirection.InOut);
            using var received = new MemoryStream();
            var reading = server == null ? Task.CompletedTask : Task.Run(() =>
            {
                server.WaitForConnection();
                server.CopyTo(received);
            });

            // The shell gives the tool a console of its own, with a window that is not shown.
            var tool = $"dotnet \"{Path.Join(AppContext.BaseDirectory, "SchemaShears.dll")}\" \"--Source:{Path.Join(workDir, folder)}\""
                       + $" --Manifest:m.txt \"--Output:{Path.Join(workDir, "out")}\" \"--LogPath:{workDir}\"";
            using var process = Process.Start(new ProcessStartInfo("cmd.exe",
                $"/d /s /c \"chcp 437 >nul & set \"MSYSTEM={msystem}\" & {tool} > \"{target}\" 2>&1\"")
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = workDir,
            })!;
            Assert.That(process.WaitForExit(60_000), Is.True, "the tool exits");
            Assert.That(reading.Wait(10_000), Is.True, "the pipe's reader reaches the end");

            var output = name == null ? File.ReadAllBytes(target) : received.ToArray();
            var text = new UTF8Encoding(false, throwOnInvalidBytes: false).GetString(output);
            Assert.That(text, Does.Contain("Source"), "the tool wrote its output");
            Assert.That(text.Contains(folder, StringComparison.Ordinal), Is.EqualTo(utf8), "the folder's name, read as UTF-8, in:\n" + text);
        }
        finally
        {
            Directory.Delete(workDir, true);
        }
    }
}
