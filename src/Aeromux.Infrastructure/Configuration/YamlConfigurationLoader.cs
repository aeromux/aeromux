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

using Aeromux.Core.Configuration;
using Serilog;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Aeromux.Infrastructure.Configuration;

/// <summary>
/// Loads and validates Aeromux configuration from YAML files.
/// Uses YamlDotNet for deserialization with camelCase naming convention.
/// Uses Serilog for structured logging.
/// </summary>
public class YamlConfigurationLoader : IYamlConfigurationLoader
{
    /// <summary>
    /// Loads configuration from a YAML file and validates it.
    /// </summary>
    /// <param name="path">The absolute or relative path to the YAML configuration file.</param>
    /// <returns>A validated AeromuxConfig instance.</returns>
    /// <exception cref="ConfigurationException">Thrown when the file is missing, cannot be read,
    /// or its content is not a valid configuration; the message says where and why.</exception>
    public AeromuxConfig LoadFromFile(string path) => LoadDocument(path).Config;

    /// <summary>
    /// Loads configuration from a YAML file together with the key paths it writes.
    /// </summary>
    /// <param name="path">The absolute or relative path to the YAML configuration file.</param>
    /// <returns>The deserialized configuration and every key path written in the file.</returns>
    /// <exception cref="ConfigurationException">Thrown when the file is missing, cannot be read,
    /// or its content is not a valid configuration; the message says where and why.</exception>
    public YamlConfigurationDocument LoadDocument(string path)
    {
        Log.Debug("Loading configuration from {ConfigPath}", path);

        // Every message names the file absolutely, so a journal entry says which file it means
        string fullPath = Path.GetFullPath(path);
        string yaml = ReadText(fullPath);

        // Parse first: a syntax error is found here, and the index locates the key or value a
        // later deserialization error is about
        YamlDocumentIndex index;
        try
        {
            index = YamlDocumentIndex.Build(yaml);
        }
        catch (YamlException ex)
        {
            throw YamlConfigurationErrors.Syntax(fullPath, yaml, ex);
        }

        if (index.FirstDuplicateKey is { } duplicate)
        {
            throw YamlConfigurationErrors.DuplicateKey(fullPath, duplicate.Entry, duplicate.Start);
        }

        // Configure YamlDotNet deserializer with camelCase convention
        // This allows YAML keys like "centerFrequency" to map to C# properties like "CenterFrequency"
        IDeserializer deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .Build();

        // Deserialize YAML into strongly-typed configuration object.
        // Enums are converted from strings case-insensitively (e.g., "debug" -> LogEventLevel.Debug).
        // An empty or comment-only file has no document, for which YamlDotNet returns null; that
        // is a file that writes nothing, so every section keeps its default.
        AeromuxConfig config;
        try
        {
            config = deserializer.Deserialize<AeromuxConfig?>(yaml) ?? new AeromuxConfig();
        }
        catch (YamlException ex)
        {
            throw YamlConfigurationErrors.Deserialization(fullPath, index, ex);
        }

        // Log successful load with source counts
        int sdrCount = config.SdrSources?.Count ?? 0;
        int beastCount = config.BeastSources?.Count ?? 0;
        Log.Information("Configuration loaded successfully: {SdrCount} SDR source(s), {BeastCount} Beast source(s)",
            sdrCount, beastCount);

        // Debug: Log receiver config status
        if (config.Receiver != null)
        {
            Log.Debug("Receiver config loaded: Lat={Lat}, Lon={Lon}, Alt={Alt}, Name={Name}",
                config.Receiver.Latitude, config.Receiver.Longitude,
                config.Receiver.Altitude, config.Receiver.Name);
        }
        else
        {
            Log.Debug("Receiver config is null after YAML deserialization");
        }

        // The key paths come from the text, not the deserialized object, because a key the file
        // omits and a key it writes with the default value look the same there
        return new YamlConfigurationDocument(config, index.KeyPaths);
    }

    /// <summary>
    /// Reads the file, turning the ways that can fail into a message about the file.
    /// </summary>
    private static string ReadText(string fullPath)
    {
        if (Directory.Exists(fullPath))
        {
            throw new ConfigurationException(fullPath, $"Configuration file {fullPath} is a directory, not a file.");
        }

        if (!File.Exists(fullPath))
        {
            throw new ConfigurationException(fullPath, $"Configuration file not found: {fullPath}");
        }

        try
        {
            return File.ReadAllText(fullPath);
        }
        catch (UnauthorizedAccessException ex)
        {
            // .NET's own message repeats the whole path
            throw new ConfigurationException(fullPath, $"Cannot read configuration file {fullPath}: permission denied.", ex);
        }
        catch (IOException ex)
        {
            throw new ConfigurationException(fullPath, $"Cannot read configuration file {fullPath}: {ex.Message}", ex);
        }
    }
}
