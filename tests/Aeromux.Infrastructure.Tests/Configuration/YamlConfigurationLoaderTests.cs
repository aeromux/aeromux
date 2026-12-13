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

using System.Net;
using Aeromux.Core.Configuration;
using Aeromux.Core.Configuration.Enums;
using Aeromux.Infrastructure.Configuration;
using RtlSdrManager.Modes;
using Serilog.Events;

namespace Aeromux.Infrastructure.Tests.Configuration;

/// <summary>
/// Tests for <see cref="YamlConfigurationLoader"/>: the key paths it records, the example
/// configurations that ship with Aeromux, and how it treats valid and invalid input.
/// </summary>
public sealed class YamlConfigurationLoaderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"aeromux-yaml-{Guid.NewGuid():N}");
    private readonly YamlConfigurationLoader _loader = new();

    public YamlConfigurationLoaderTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private YamlConfigurationDocument Load(string yaml)
    {
        string path = Path.Combine(_directory, $"{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, yaml);
        return _loader.LoadDocument(path);
    }

    private static string ExamplePath(string fileName) =>
        Path.Combine(AppContext.BaseDirectory, "ExampleConfigs", fileName);

    // === Key paths ===

    [Fact]
    public void KeyPaths_NestedMappings_RecordSectionsAndLeaves()
    {
        YamlConfigurationDocument document = Load("""
            logging:
              level: debug
              file:
                path: "x.log"
            """);

        document.KeyPaths.Should().BeEquivalentTo("logging", "logging.level", "logging.file", "logging.file.path");
    }

    [Fact]
    public void KeyPaths_SequenceItems_RecordIndexedPaths()
    {
        YamlConfigurationDocument document = Load("""
            sdrSources:
              - name: a
              - name: b
                tunerGain: 40
            """);

        document.KeyPaths.Should().BeEquivalentTo(
            "sdrSources",
            "sdrSources[0]", "sdrSources[0].name",
            "sdrSources[1]", "sdrSources[1].name", "sdrSources[1].tunerGain");
    }

    [Fact]
    public void KeyPaths_ScalarSequence_IsOnePath()
    {
        YamlConfigurationDocument document = Load("""
            network:
              apiPort: 8080
            beastSources: []
            """);

        document.KeyPaths.Should().BeEquivalentTo("network", "network.apiPort", "beastSources");
    }

    [Fact]
    public void KeyPaths_SectionWithoutKeys_RecordsOnlyTheSection()
    {
        YamlConfigurationDocument document = Load("network:\n");

        document.KeyPaths.Should().BeEquivalentTo("network");
        document.Config.Network.Should().BeNull();
    }

    [Fact]
    public void KeyPaths_ValueEqualToDefault_IsStillRecorded()
    {
        YamlConfigurationDocument document = Load("network:\n  apiPort: 8080\n");

        document.KeyPaths.Should().Contain("network.apiPort");
    }

    // === Empty files ===

    [Theory]
    [InlineData("")]
    [InlineData("\n\n")]
    [InlineData("# every line commented out\n# network:\n#   apiPort: 9000\n")]
    public void EmptyOrCommentOnlyFile_GivesConfigurationWithNullSections(string yaml)
    {
        YamlConfigurationDocument document = Load(yaml);

        document.KeyPaths.Should().BeEmpty();
        document.Config.Logging.Should().BeNull();
        document.Config.SdrSources.Should().BeNull();
        document.Config.BeastSources.Should().BeNull();
        document.Config.Network.Should().BeNull();
        document.Config.Tracking.Should().BeNull();
        document.Config.Receiver.Should().BeNull();
        document.Config.Mlat.Should().BeNull();
        document.Config.Database.Should().BeNull();
        document.Config.Heatmap.Should().BeNull();
    }

    // === Parsing rules ===

    [Theory]
    [InlineData("debug")]
    [InlineData("Debug")]
    [InlineData("DEBUG")]
    public void EnumValues_AreCaseInsensitive(string level)
    {
        YamlConfigurationDocument document = Load($"logging:\n  level: {level}\n");

        document.Config.Logging!.Level.Should().Be(LogEventLevel.Debug);
    }

    [Fact]
    public void EnumValues_AreCaseInsensitive_ForEveryEnumKey()
    {
        YamlConfigurationDocument document = Load("""
            logging:
              file:
                rollingInterval: HOUR
            tracking:
              confidenceLevel: high
            sdrSources:
              - gainMode: MANUAL
            """);

        document.Config.Logging!.File.RollingInterval.Should().Be(RollingInterval.Hour);
        document.Config.Tracking!.ConfidenceLevel.Should().Be(ConfidenceLevel.High);
        document.Config.SdrSources![0].GainMode.Should().Be(TunerGainModes.Manual);
    }

    [Fact]
    public void BindAddress_ParsesAsIpAddress()
    {
        YamlConfigurationDocument document = Load("network:\n  bindAddress: \"127.0.0.1\"\n");

        document.Config.Network!.BindAddress.Should().Be(IPAddress.Loopback);
    }

    // === Invalid input: one message with the file, position, setting and problem ===

    [Theory]
    [InlineData("logging:\n  level: loud\n", 2, 10, "logging.level",
        "'loud' is not a valid value for logging.level. Use one of: verbose, debug, information, warning, error, fatal.")]
    [InlineData("network:\n  apiPort: abc\n", 2, 12, "network.apiPort",
        "'abc' is not a whole number, which network.apiPort needs.")]
    [InlineData("network:\n  apiPort: 99999999999\n", 2, 12, "network.apiPort",
        "'99999999999' is too large for network.apiPort.")]
    [InlineData("network:\n  apiEnabled: maybe\n", 2, 15, "network.apiEnabled",
        "'maybe' is not true or false, which network.apiEnabled needs.")]
    [InlineData("receiver:\n  latitude: north\n", 2, 13, "receiver.latitude",
        "'north' is not a number, which receiver.latitude needs.")]
    [InlineData("receiver:\n  receiverUuid: not-a-uuid\n", 2, 17, "receiver.receiverUuid",
        "'not-a-uuid' is not a UUID, which receiver.receiverUuid needs")]
    [InlineData("network:\n  bindAddress: \"300.1.1.1\"\n", 2, 16, "network.bindAddress",
        "'300.1.1.1' is not an IP address, which network.bindAddress needs.")]
    [InlineData("logging:\n  levle: debug\n", 2, 3, "logging.levle",
        "logging has no setting 'levle'. Did you mean 'level'?")]
    [InlineData("loging:\n  level: debug\n", 1, 1, "loging",
        "There is no section 'loging'. Did you mean 'logging'?")]
    [InlineData("logging: debug\n", 1, 10, "logging",
        "logging is a section: put its settings on the lines below it, indented.")]
    [InlineData("network:\n  apiPort: [8080, 8081]\n", 2, 12, "network.apiPort",
        "network.apiPort takes a single value, not a list.")]
    [InlineData("network:\n  apiPort:\n    value: 8080\n", 3, 5, "network.apiPort",
        "network.apiPort takes a single value, not a section.")]
    [InlineData("sdrSources:\n  name: primary\n", 2, 3, "sdrSources",
        "sdrSources is a list: start each item with '- '.")]
    [InlineData("network:\n  apiPort: 8080\n  apiPort: 8081\n", 3, 3, "network.apiPort",
        "network has apiPort twice.")]
    [InlineData("sdrSources:\n  - name: a\n  - name: b\n    gainMode: loud\n", 4, 15, "sdrSources[1].gainMode",
        "'loud' is not a valid value for sdrSources[1].gainMode.")]
    public void InvalidSetting_DescribesWhereAndWhat(string yaml, int line, int column, string keyPath, string problem)
    {
        Action act = () => Load(yaml);

        ConfigurationException ex = act.Should().Throw<ConfigurationException>().Which;
        ex.Line.Should().Be(line);
        ex.Column.Should().Be(column);
        ex.KeyPath.Should().Be(keyPath);
        ex.Message.Should().StartWith($"Invalid configuration in {ex.FilePath}, line {line}, column {column}:\n");
        ex.Message.Should().Contain(problem);
    }

    [Theory]
    [InlineData("network:\n  apiPort: [8080\n", "did not find expected ',' or ']'")]
    [InlineData("logging:\n  level: debug\n   console:\n    enabled: true\n", "found invalid mapping")]
    [InlineData("receiver:\n  name: \"unterminated\n", "found unexpected end of stream")]
    public void InvalidYaml_KeepsTheParserSentenceWithoutItsPositionPrefix(string yaml, string sentence)
    {
        Action act = () => Load(yaml);

        ConfigurationException ex = act.Should().Throw<ConfigurationException>().Which;
        ex.Message.Should().Contain(sentence).And.NotContain("(Line:").And.NotContain("Exception");
        ex.Line.Should().NotBeNull();
        ex.KeyPath.Should().BeNull();
    }

    [Fact]
    public void TabIndentation_IsReportedOnTheLineWithTheTab()
    {
        // YamlDotNet itself reports a tab at line 1, column 1, wherever it is
        Action act = () => Load("network:\n  apiPort: 8080\n\tapiEnabled: true\n");

        ConfigurationException ex = act.Should().Throw<ConfigurationException>().Which;
        ex.Line.Should().Be(3);
        ex.Message.Should().EndWith("The line is indented with a tab. YAML needs spaces.");
    }

    [Fact]
    public void UnknownKeyFarFromAnySetting_HasNoSuggestion()
    {
        Action act = () => Load("logging:\n  zzzz: 1\n");

        act.Should().Throw<ConfigurationException>()
            .Which.Message.Should().EndWith("logging has no setting 'zzzz'.");
    }

    [Fact]
    public void InvalidSetting_NamesTheFileAbsolutely()
    {
        string relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), Path.Combine(_directory, "relative.yaml"));
        File.WriteAllText(relative, "logging:\n  level: loud\n");

        Action act = () => _loader.LoadDocument(relative);

        ConfigurationException ex = act.Should().Throw<ConfigurationException>().Which;
        ex.FilePath.Should().Be(Path.GetFullPath(relative));
        ex.Message.Should().Contain(Path.GetFullPath(relative));
    }

    [Fact]
    public void MissingFile_SaysNotFound()
    {
        string missing = Path.Combine(_directory, "missing.yaml");

        Action act = () => _loader.LoadDocument(missing);

        act.Should().Throw<ConfigurationException>()
            .Which.Message.Should().Be($"Configuration file not found: {missing}");
    }

    [Fact]
    public void Directory_SaysItIsNotAFile()
    {
        Action act = () => _loader.LoadDocument(_directory);

        act.Should().Throw<ConfigurationException>()
            .Which.Message.Should().Be($"Configuration file {_directory} is a directory, not a file.");
    }

    // === Example configurations ===

    [Theory]
    [InlineData("aeromux.example.yaml")]
    [InlineData("aeromux.example-single.yaml")]
    [InlineData("aeromux.example-multi.yaml")]
    [InlineData("aeromux.example-relay.yaml")]
    public void ExampleConfiguration_LoadsWithItsSharedSettings(string fileName)
    {
        YamlConfigurationDocument document = _loader.LoadDocument(ExamplePath(fileName));
        AeromuxConfig config = document.Config;

        config.Logging!.Level.Should().Be(LogEventLevel.Debug);
        config.Logging.Console.Colored.Should().BeTrue();
        config.Logging.File.Path.Should().Be("logs/aeromux-.log");
        config.Network!.BindAddress.Should().Be(IPAddress.Any);
        config.Network.ApiPort.Should().Be(8080);
        config.Network.ApiCorsOrigins.Should().BeEmpty();
        document.KeyPaths.Should().Contain("network.apiCorsOrigins", "every example documents the CORS setting");
        config.Tracking!.ConfidenceLevel.Should().Be(ConfidenceLevel.Medium);
        config.Receiver!.Name.Should().Be("Kecskemét");
        config.Receiver.Latitude.Should().NotBeNull();
        config.Database!.AutoUpdate.Should().NotBeNull();
        config.Mlat!.InputPort.Should().Be(30104);
        config.Heatmap!.Collect.Should().BeTrue();
    }

    [Theory]
    [InlineData("aeromux.example.yaml")]
    [InlineData("aeromux.example-single.yaml")]
    public void SingleDeviceExamples_HaveOneSdrAndNoBeastSource(string fileName)
    {
        AeromuxConfig config = _loader.LoadDocument(ExamplePath(fileName)).Config;

        config.SdrSources.Should().ContainSingle()
            .Which.GainMode.Should().Be(TunerGainModes.Manual);
        config.BeastSources.Should().BeNull();
    }

    [Fact]
    public void MultiDeviceExample_HasTwoSdrDevicesWithDistinctIndices()
    {
        AeromuxConfig config = _loader.LoadDocument(ExamplePath("aeromux.example-multi.yaml")).Config;

        config.SdrSources.Should().HaveCount(2);
        config.SdrSources!.Select(s => s.DeviceIndex).Should().Equal(0, 1);
        config.BeastSources.Should().BeNull();
    }

    [Fact]
    public void RelayExample_HasTwoBeastSourcesAndNoSdr()
    {
        AeromuxConfig config = _loader.LoadDocument(ExamplePath("aeromux.example-relay.yaml")).Config;

        config.SdrSources.Should().BeNull();
        config.BeastSources.Should().HaveCount(2);
        config.BeastSources!.Should().AllSatisfy(b => b.Port.Should().Be(30005));
    }
}
