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

using Aeromux.CLI.Commands.Daemon;
using Aeromux.Core.Configuration;
using Aeromux.Infrastructure.Streaming;
using Serilog;
using Spectre.Console.Cli;

namespace Aeromux.CLI.Commands;

/// <summary>
/// Main daemon command for running Aeromux as a continuous service.
/// Manages RTL-SDR devices, demodulates Mode S signals, decodes ADS-B messages,
/// and broadcasts data to multiple clients via TCP (Beast/JSON/SBS formats).
/// </summary>
/// <remarks>
/// Device management, demodulation, decoding, ICAO confidence tracking.
/// TCP broadcasting (Beast/JSON/SBS), multi-device support, network configuration.
/// Aircraft state tracking infrastructure.
/// </remarks>
public class DaemonCommand : AsyncCommand<DaemonSettings>
{
    /// <summary>
    /// Executes the daemon command to start the Aeromux service.
    /// Configuration is already loaded by ConfigurationInterceptor and available via ConfigurationProvider.Current.
    /// </summary>
    /// <param name="context">The command context from Spectre.Console.Cli.</param>
    /// <param name="settings">Command settings (unused - only for Spectre.Console.Cli framework).</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>Exit code: 0 for success, 1 for failure.</returns>
    public override async Task<int> ExecuteAsync(CommandContext context, DaemonSettings settings,
        CancellationToken cancellationToken)
    {
        // Validate settings parameter (required by CA1062)
        ArgumentNullException.ThrowIfNull(settings);

        // Handle Ctrl+C and SIGTERM from the very start: a signal that arrives while the
        // devices are still opening is recorded and acted on once startup has finished,
        // instead of ending the process with the devices open and no session summary
        using var shutdown = new ShutdownSignalCoordinator(cancellationToken);

        DaemonSessionSummaryReporter.LogSessionStart();
        Console.WriteLine("Aeromux daemon starting...");

        // Track session start time for the summary statistics and the REST API's uptime
        DateTime sessionStart = DateTime.UtcNow;

        try
        {
            // Get configuration loaded by ConfigurationInterceptor
            AeromuxConfig config = ConfigurationProvider.Current;

            // Validate and resolve all configuration
            DaemonValidatedConfig validatedConfig = DaemonConfigValidator.Validate(
                settings, config, ConfigurationProvider.Origin);

            // Create and start all daemon services (receiver stream, aircraft tracker, broadcasters)
            var orchestrator = new DaemonOrchestrator(validatedConfig, sessionStart);
            try
            {
                // Startup keeps the command's own token rather than the shutdown token: the
                // services hold on to it while they run, and canceling it would stop them
                // outside the ordered shutdown below
                await orchestrator.StartAsync(cancellationToken);

                if (shutdown.IsShutdownRequested)
                {
                    Log.Information("Shutdown was requested during startup, stopping now");
                }
                else
                {
                    // Print startup summary and running message
                    StartupSummaryPrinter.PrintDaemonSummary(validatedConfig);
                    string sourcesSummary = BuildSourcesSummary(validatedConfig);
                    Console.WriteLine($"Aeromux daemon running with {sourcesSummary}. Press Ctrl+C to stop.");
                }

                // Returns at once when the stop was requested during startup
                await shutdown.WaitForShutdownAsync();

                // Collect statistics before disposal (stream still alive)
                ReceiverStatistics? stats = orchestrator.GetReceiverStatistics();

                // Ordered shutdown: broadcasters -> stream -> tracker
                await orchestrator.DisposeAsync();

                // Log the session summary, one block per input source
                DaemonSessionSummaryReporter.LogSessionSummary(sessionStart, stats);
                DaemonSessionSummaryReporter.LogSessionEnd();

                return 0;
            }
            finally
            {
                // Ensures cleanup on exception paths (e.g., StartAsync or broadcaster failure)
                // Idempotent: no-op if DisposeAsync was already called above
                await orchestrator.DisposeAsync();
            }
        }
        catch (Exception ex)
        {
            return DaemonExceptionHandler.HandleException(ex);
        }
    }

    /// <summary>
    /// Builds a human-readable summary of active sources for the startup message.
    /// </summary>
    private static string BuildSourcesSummary(DaemonValidatedConfig config)
    {
        var parts = new List<string>();

        if (config.UseSdr)
        {
            parts.Add($"{config.EnabledSdrSources.Count} SDR source(s)");
        }

        if (config.UseBeast)
        {
            parts.Add($"{config.BeastSources.Count} Beast source(s)");
        }

        return string.Join(" and ", parts);
    }
}
