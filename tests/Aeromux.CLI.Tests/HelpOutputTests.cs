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

namespace Aeromux.CLI.Tests;

/// <summary>
/// Renders every help screen of the command line the user runs. Spectre.Console reads
/// descriptions and styles as markup, so a bracket in an option description or an empty
/// style ends the help with a markup error instead of listing the options; only rendering
/// the help shows it.
/// </summary>
public class HelpOutputTests
{
    // An empty command is the top-level help, aeromux --help
    [Theory]
    [InlineData("")]
    [InlineData("daemon")]
    [InlineData("live")]
    [InlineData("version")]
    [InlineData("database")]
    [InlineData("device")]
    public void Help_RendersCompletely(string command)
    {
        (int exitCode, string output) = RunHelp(command);

        exitCode.Should().Be(0, output);
        output.Should().Contain("USAGE:");
        output.Should().NotContain("Error:");
        if (!string.IsNullOrEmpty(command))
        {
            output.Should().Contain("OPTIONS:");
        }
    }

    [Fact]
    public void DaemonHelp_ShowsBracketsInDescriptionsLiterally()
    {
        (int _, string output) = RunHelp("daemon");

        output.Should().Contain("host[:port]");
    }

    private static (int ExitCode, string Output) RunHelp(string command)
    {
        using var writer = new StringWriter();
        var app = new CommandApp();
        app.Configure(config =>
        {
            Program.ConfigureCommands(config);
            config.ConfigureConsole(AnsiConsole.Create(new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(writer),
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors
            }));
        });

        int exitCode = app.Run(string.IsNullOrEmpty(command) ? ["--help"] : [command, "--help"]);
        return (exitCode, writer.ToString());
    }
}
