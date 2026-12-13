// Aeromux Multi-SDR Mode S and ADSB Demodulator and Decoder for .NET
// Copyright (C) 2025-2026 Nandor Toth <dev@nandortoth.com>
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program. If not, see http://www.gnu.org/licenses.

using FluentAssertions;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Aeromux.CLI.Tests.Configuration;

/// <summary>
/// Runs a command with a broken configuration file through the command line the user runs,
/// and checks what reaches the console: one error naming the file, position, setting and
/// problem, and nothing of the exception behind it.
/// </summary>
public sealed class ConfigurationErrorOutputTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"aeromux-config-error-{Guid.NewGuid():N}");

    public ConfigurationErrorOutputTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // With --log-level debug the exception is also logged, for a bug report, but through the
    // logger; what Spectre prints stays the same
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidValue_PrintsOneErrorWithoutTheException(bool debugLogLevel)
    {
        string path = Path.Combine(_directory, "aeromux.yaml");
        File.WriteAllText(path, "logging:\n  level: loud\n");
        string[] arguments = debugLogLevel
            ? ["version", "--config", path, "--log-level", "debug"]
            : ["version", "--config", path];

        (int exitCode, string output) = Run(arguments);

        exitCode.Should().Be(-1, "Spectre's exit code for every command-line error, the shell sees 255");
        output.Should().Be(
            $"Error: Invalid configuration in {path}, line 2, column 10:\n" +
            "'loud' is not a valid value for logging.level. Use one of: verbose, debug, information, warning, error, fatal.");
    }

    [Fact]
    public void MissingFile_PrintsOneError()
    {
        string missing = Path.Combine(_directory, "missing.yaml");

        (int exitCode, string output) = Run(["version", "--config", missing]);

        exitCode.Should().Be(-1);
        output.Should().Be($"Error: Configuration file not found: {missing}");
    }

    private static (int ExitCode, string Output) Run(string[] arguments)
    {
        using var writer = new StringWriter();
        IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(writer),
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors
        });

        // Wide enough that Spectre does not wrap the message inside the temporary path
        console.Profile.Width = 1000;

        var app = new CommandApp();
        app.Configure(config =>
        {
            Program.ConfigureCommands(config);
            config.ConfigureConsole(console);
        });

        int exitCode = app.Run(arguments);
        string output = string.Join('\n', writer.ToString().ReplaceLineEndings("\n").Split('\n').Select(line => line.TrimEnd())).Trim();
        return (exitCode, output);
    }
}
