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

using Aeromux.Core.Configuration.Enums;
using RtlSdrManager.Modes;
using Serilog.Events;

namespace Aeromux.Core.Configuration;

/// <summary>
/// Builds application configuration using a hierarchy: Defaults → YAML → Command-line overrides.
/// This ensures command-line arguments have the highest priority, followed by YAML, then built-in defaults.
/// Encapsulates all configuration loading and merging logic.
/// </summary>
public class ConfigurationBuilder
{
    /// <summary>
    /// Builds configuration from settings using the hierarchy: Defaults → YAML → CLI overrides.
    /// </summary>
    /// <param name="settings">Global settings containing config path and CLI overrides.</param>
    /// <param name="yamlLoader">The YAML configuration loader (injected for testability).</param>
    /// <returns>The fully built and merged configuration.</returns>
    /// <exception cref="ConfigurationException">Thrown when the YAML file cannot be used; see
    /// <see cref="Build"/>.</exception>
    public AeromuxConfig BuildFromSettings(IGlobalSettings settings, IYamlConfigurationLoader yamlLoader) =>
        Build(settings, yamlLoader).Config;

    /// <summary>
    /// Builds configuration from settings using the hierarchy: Defaults → YAML → CLI overrides,
    /// and records which file was loaded and which keys the YAML file and the global CLI
    /// options set. This is the main entry point for configuration building.
    /// </summary>
    /// <param name="settings">Global settings containing config path and CLI overrides.</param>
    /// <param name="yamlLoader">The YAML configuration loader (injected for testability).</param>
    /// <returns>The merged configuration and its origin.</returns>
    /// <exception cref="ConfigurationException">Thrown when the YAML file cannot be used: --config
    /// names a missing file, the path is a directory, or the file cannot be read or is not a valid
    /// configuration. The message says where and why.</exception>
    public ConfigurationResult Build(IGlobalSettings settings, IYamlConfigurationLoader yamlLoader)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(yamlLoader);

        // 1. Start with built-in defaults
        AeromuxConfig config = GetDefaults();

        // 2. Determine config file path; messages name it absolutely, so a journal entry says
        // which file it means also when aeromux.yaml was found in the working directory
        string configPath = settings.ConfigPath ?? "aeromux.yaml";
        bool isDefaultPath = settings.ConfigPath == null;
        string fullPath = Path.GetFullPath(configPath);
        string? loadedPath = null;
        IReadOnlySet<string> yamlKeys = ConfigurationOrigin.None.YamlKeys;

        // 3. Try to load and merge YAML file
        if (Directory.Exists(fullPath))
        {
            // A directory named like the file is a mistake whether or not --config named it
            throw new ConfigurationException(fullPath, $"Configuration file {fullPath} is a directory, not a file.");
        }

        if (File.Exists(fullPath))
        {
            try
            {
                YamlConfigurationDocument document = yamlLoader.LoadDocument(configPath);
                config = MergeYamlIntoConfig(config, document.Config);
                yamlKeys = document.KeyPaths;
                loadedPath = fullPath;
            }
            catch (Exception ex) when (ex is not ConfigurationException)
            {
                // The loader describes every problem it knows; anything else is unexpected, and
                // still has to name the file
                throw new ConfigurationException(fullPath, $"Cannot load configuration file {fullPath}: {ex.Message}", ex);
            }
        }
        else if (!isDefaultPath)
        {
            // User explicitly specified --config but file doesn't exist
            throw new ConfigurationException(fullPath, $"Configuration file not found: {fullPath}");
        }
        // else: aeromux.yaml doesn't exist - that's fine, use defaults

        // 4. Apply command-line overrides (highest priority)
        var cliKeys = new HashSet<string>(StringComparer.Ordinal);
        config = ApplyCommandLineOverrides(config, settings, cliKeys);

        return new ConfigurationResult(config, new ConfigurationOrigin(loadedPath, yamlKeys, cliKeys));
    }

    /// <summary>
    /// Gets the default configuration values.
    /// These are used when no YAML file exists or values are not specified.
    /// </summary>
    private static AeromuxConfig GetDefaults()
    {
        return new AeromuxConfig
        {
            Logging = new LoggingConfig
            {
                Level = LogEventLevel.Information,
                Console = new ConsoleLoggingConfig
                {
                    Enabled = false,
                    Colored = true
                },
                File = new FileLoggingConfig
                {
                    Enabled = true,
                    Path = "logs/aeromux-.log",
                    RollingInterval = RollingInterval.Day,
                    RetainedFileCount = 7,
                    FileSizeLimitMb = 100
                }
            },
            SdrSources =
            [
                new SdrSourceConfig
                {
                    Name = "default",
                    DeviceIndex = 0,
                    TunerGain = 49.6,
                    GainMode = TunerGainModes.Manual,
                    PpmCorrection = 0,
                    Enabled = true
                }
            ],
            Network = new NetworkConfig
            {
                BeastOutputPort = 30005,
                JsonOutputPort = 30006,
                SbsOutputPort = 30003,
                ApiPort = 8080,
                ApiEnabled = true,
                BindAddress = System.Net.IPAddress.Any,
                BeastOutputEnabled = true,
                JsonOutputEnabled = false,
                SbsOutputEnabled = false
            },
            Tracking = new TrackingConfig
            {
                AircraftTimeoutSeconds = 60,
                MaxHistorySize = 1000
            },
            Mlat = new MlatConfig
            {
                Enabled = true,
                InputPort = 30104
            },
            Database = new DatabaseConfig
            {
                Enabled = false,
                Path = null,
                AutoUpdate = new DatabaseAutoUpdateConfig()
            },
            Heatmap = new HeatmapConfig
            {
                Collect = true
            }
        };
    }

    /// <summary>
    /// Merges YAML configuration into the base configuration.
    /// YAML values override defaults, but CLI args (applied later) will override YAML.
    /// If a section is not specified in YAML (null), the base config section is preserved.
    /// </summary>
    private static AeromuxConfig MergeYamlIntoConfig(AeromuxConfig baseConfig, AeromuxConfig yamlConfig)
    {
        return new AeromuxConfig
        {
            Logging = yamlConfig.Logging ?? baseConfig.Logging,
            SdrSources = yamlConfig.SdrSources ?? baseConfig.SdrSources,
            BeastSources = yamlConfig.BeastSources ?? baseConfig.BeastSources,
            Network = yamlConfig.Network ?? baseConfig.Network,
            Tracking = yamlConfig.Tracking ?? baseConfig.Tracking,
            Receiver = yamlConfig.Receiver ?? baseConfig.Receiver,
            Mlat = yamlConfig.Mlat ?? baseConfig.Mlat,
            Database = yamlConfig.Database ?? baseConfig.Database,
            Heatmap = yamlConfig.Heatmap ?? baseConfig.Heatmap
        };
    }

    /// <summary>
    /// Applies command-line argument overrides to the configuration.
    /// CLI args have the highest priority and override both defaults and YAML.
    /// At this point, all config sections are guaranteed to be non-null from merge step.
    /// </summary>
    /// <param name="config">The merged configuration to override.</param>
    /// <param name="settings">Global settings holding the CLI overrides.</param>
    /// <param name="cliKeys">Receives the key path of every value an override sets.</param>
    private static AeromuxConfig ApplyCommandLineOverrides(
        AeromuxConfig config, IGlobalSettings settings, HashSet<string> cliKeys)
    {
        // Apply CLI overrides (highest priority)
        // All sections are non-null after merge, so use null-forgiving operator

        // Note: Network port overrides (--beast-output-port, --json-output-port, --sbs-output-port, --bind-address)
        // are daemon-specific and handled directly by DaemonConfigValidator.

        if (settings.LogLevel.HasValue)
        {
            config.Logging!.Level = settings.LogLevel.Value;
            cliKeys.Add("logging.level");
        }

        if (settings.DatabasePath != null)
        {
            config.Database!.Path = settings.DatabasePath;
            config.Database.Enabled = true;
            cliKeys.Add("database.path");
            cliKeys.Add("database.enabled");
        }

        return config;
    }
}
