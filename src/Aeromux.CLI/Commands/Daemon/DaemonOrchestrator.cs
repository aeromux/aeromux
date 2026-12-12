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

using Aeromux.CLI.Commands.Daemon.Api;
using Aeromux.Core.Configuration;
using Aeromux.Core.Tracking;
using Aeromux.Infrastructure.Database;
using Aeromux.Infrastructure.Photos;
using Aeromux.Infrastructure.Streaming;
using Microsoft.AspNetCore.Builder;
using Serilog;

namespace Aeromux.CLI.Commands.Daemon;

/// <summary>
/// Orchestrates the daemon service lifecycle: creates and starts ReceiverStream,
/// AircraftStateTracker, and BroadcasterCollection, and ensures ordered shutdown.
/// </summary>
/// <remarks>
/// CRITICAL SHUTDOWN ORDER enforced by DisposeAsync:
/// 0. Stop the statistics sampler (so no reading touches a stream being torn down) and the
///    database auto-updater (so a hot-swap cannot race connection disposal)
/// 1. Stop TCP broadcasters (unsubscribe from device stream)
/// 2. Stop REST API server
/// 3. Stop receiver stream (close RTL-SDR devices, complete broadcast channel)
/// 4. Dispose aircraft tracker (wait for consumer task, dispose cleanup timer)
/// 5. Close database connection (dispose the swappable enrichment lookup)
/// </remarks>
public sealed class DaemonOrchestrator : IAsyncDisposable
{
    private readonly DaemonValidatedConfig _config;
    private readonly DateTime _sessionStart;
    private SwappableAircraftDatabaseLookup? _databaseLookup;
    private DatabaseAutoUpdater? _autoUpdater;
    private ReceiverStream? _receiverStream;
    private DaemonStatisticsSampler? _statistics;
    private AircraftStateTracker? _aircraftTracker;
    private AircraftPhotoCache? _photoCache;
    private AircraftPhotoService? _photoService;
    private DaemonBroadcasterCollection? _broadcasters;
    private WebApplication? _webApp;
    private bool _disposed;

    /// <summary>
    /// Creates a new daemon orchestrator with the specified validated configuration.
    /// </summary>
    /// <param name="config">Validated daemon configuration.</param>
    /// <param name="sessionStart">UTC time the daemon session started, before any device or
    /// service; the REST API reports uptime from it, so it agrees with the session summary.</param>
    public DaemonOrchestrator(DaemonValidatedConfig config, DateTime sessionStart)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        _sessionStart = sessionStart;
    }

    /// <summary>
    /// Number of enabled RTL-SDR devices.
    /// </summary>
    public int DeviceCount => _config.EnabledSdrSources.Count;

    /// <summary>
    /// Creates and starts all daemon services in the correct order.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>Number of broadcasters started.</returns>
    public async Task<int> StartAsync(CancellationToken cancellationToken)
    {
        // Create ReceiverStream with SDR and/or Beast sources (uninitialized - not started yet)
        _receiverStream = new ReceiverStream(
            _config.UseSdr ? _config.EnabledSdrSources : null,
            _config.Config.Tracking!,
            _config.Config.Receiver,
            _config.MlatConfig,
            _config.UseBeast ? _config.BeastSources : null,
            _config.BindAddress);

        Log.Information("Receiver stream created. SDR={SdrCount}, Beast={BeastCount}",
            _config.EnabledSdrSources.Count, _config.BeastSources.Count);

        // CRITICAL STARTUP ORDER:
        // Start ReceiverStream FIRST (opens RTL-SDR devices and begins internal broadcasting)
        // This MUST complete before TcpBroadcasters call Subscribe()
        // ReceiverStream.StartAsync() initializes the internal broadcaster task and makes Subscribe() available
        await _receiverStream.StartAsync(cancellationToken);
        Log.Information("Device stream started");

        // Read the stream's statistics once a second from now on, so rates and source
        // health have a history by the time the REST API is asked for them
        _statistics = new DaemonStatisticsSampler(() => _receiverStream?.GetReceiverStatistics());
        _statistics.Start(cancellationToken);

        // Create the enrichment lookup. When database enrichment is enabled we always create a
        // swappable wrapper, even if no database file exists yet, so the auto-updater can
        // download one and hot-swap it in live (first-run) without a restart. When enrichment is
        // disabled we leave it null exactly as before.
        DatabaseConfig? databaseConfig = _config.Config.Database;
        bool enrichmentEnabled = databaseConfig?.Enabled == true && !string.IsNullOrWhiteSpace(databaseConfig.Path);
        if (enrichmentEnabled)
        {
            AircraftDatabaseLookupService? inner = DatabaseLookupFactory.TryCreate(databaseConfig, out string? version);
            _databaseLookup = new SwappableAircraftDatabaseLookup(inner, version);
        }

        // Create centralized aircraft state tracker for all devices
        // Tracks aircraft across multiple RTL-SDR devices (automatic deduplication by ICAO)
        _aircraftTracker = new AircraftStateTracker(_config.Config.Tracking!, _databaseLookup);

        // Subscribe to aircraft lifecycle events for operational visibility
        // Logs new aircraft to track what's being received and help diagnose coverage issues
        _aircraftTracker.OnAircraftAdded += (sender, e) =>
        {
            Aircraft aircraft = e.Aircraft;
            Log.Information("New aircraft: ICAO={Icao}, Callsign={Callsign}",
                aircraft.Identification.ICAO,
                aircraft.Identification.Callsign ?? "Unknown");
        };

        // Log significant updates (typically for debug, currently does nothing)
        _aircraftTracker.OnAircraftUpdated += (previous, updated) =>
        {
            // Example
            //
            // Aircraft prev = e.Previous;
            // Aircraft curr = e.Updated;
            //
            // bool positionChanged = prev.Position.Coordinate != curr.Position.Coordinate ||
            //                       prev.Position.BarometricAltitude != curr.Position.BarometricAltitude;
            // bool velocityChanged = prev.Velocity.GroundSpeed != curr.Velocity.GroundSpeed ||
            //                       prev.Velocity.Speed != curr.Velocity.Speed;
            //
            // if (positionChanged || velocityChanged)
            // {
            //     Log.Debug("Aircraft update: ICAO={Icao}, Position={Position}, Alt={Altitude}, Speed={Velocity}",
            //         curr.Identification.ICAO,
            //         curr.Position.Coordinate,
            //         curr.Position.BarometricAltitude,
            //         curr.Velocity.GroundSpeed ?? curr.Velocity.Speed);
            // }
        };

        // IMPORTANT: Tracker runs in background, consuming frames automatically
        _aircraftTracker.StartConsuming(_receiverStream.Subscribe(), cancellationToken);
        Log.Information("Aircraft state tracker started");

        // Photo metadata cache + Planespotters lookup service. The service
        // subscribes to AircraftStateTracker.OnAircraftExpired in its
        // constructor, so it must be created after the tracker and disposed
        // before it (see DisposeAsync ordering).
        _photoCache = new AircraftPhotoCache();
        IPlanespottersApiClient planespottersClient = new PlanespottersApiClient();
        _photoService = new AircraftPhotoService(planespottersClient, _photoCache, _aircraftTracker);
        Log.Information("Aircraft photo service started (Planespotters metadata cache, cap {Cap})",
            _photoCache.Capacity);

        // Start database auto-update (daemon-only). Gated on enrichment being enabled, a writable
        // directory, and the auto-update flag. Failures here never abort daemon startup.
        StartDatabaseAutoUpdate(databaseConfig, cancellationToken);

        // Start REST API server (if enabled)
        if (_config.ApiEnabled)
        {
            _webApp = DaemonApiServer.Build(_config, _aircraftTracker, _photoService,
                _statistics, () => OutputClientCounts.For(_config, _broadcasters), _sessionStart, _databaseLookup);
            await _webApp.StartAsync(cancellationToken);
            Log.Information("REST API listening on http://{Bind}:{Port}/api/v1",
                _config.BindAddress, _config.ApiPort);
        }
        else
        {
            Log.Information("REST API disabled");
        }

        // Create and start TCP broadcasters
        _broadcasters = new DaemonBroadcasterCollection();
        return await _broadcasters.StartBroadcastersAsync(_config, _receiverStream, _aircraftTracker, cancellationToken);
    }

    /// <summary>
    /// Starts the daemon database auto-updater when all preconditions hold: enrichment enabled with a
    /// path (implied by a non-null <see cref="_databaseLookup"/>), the auto-update flag on, and the
    /// directory writable. Each dormant reason is logged once; the daemon is never blocked.
    /// </summary>
    private void StartDatabaseAutoUpdate(DatabaseConfig? databaseConfig, CancellationToken cancellationToken)
    {
        if (_databaseLookup is not null)
        {
            // Enrichment is enabled and a path is set (that is what created the wrapper).
            var autoUpdate = DatabaseAutoUpdateConfig.Resolve(databaseConfig!.AutoUpdate);
            if (!autoUpdate.Enabled)
            {
                return;
            }

            string? writeError = DatabaseDirectory.ValidateWritable(databaseConfig.Path!);
            if (writeError is null)
            {
                _autoUpdater = new DatabaseAutoUpdater(databaseConfig, autoUpdate, _databaseLookup, new DatabaseUpdateService());
                _autoUpdater.Start(cancellationToken);
            }
            else
            {
                Log.Warning(
                    "Database auto-update requested but {Path} is not writable — auto-update disabled. " +
                    "To fix, run: sudo chown aeromux:aeromux {Path}",
                    databaseConfig.Path, databaseConfig.Path);
            }
        }
        else if (databaseConfig?.AutoUpdate is null || databaseConfig.AutoUpdate.Enabled)
        {
            // Auto-update wanted (default on) but enrichment cannot run: report the accurate reason.
            if (databaseConfig is { Enabled: true } && string.IsNullOrWhiteSpace(databaseConfig.Path))
            {
                Log.Warning("Database auto-update requested but no database.path is configured — auto-update disabled.");
            }
            else
            {
                Log.Debug("Database auto-update dormant: database enrichment is off (database.enabled is false).");
            }
        }
    }

    /// <summary>
    /// Gets a reading of every input source, the one <c>/api/v1/stats</c> is built from.
    /// </summary>
    /// <returns>The reading, or null if the stream hasn't started.</returns>
    public ReceiverStatistics? GetReceiverStatistics() => _receiverStream?.GetReceiverStatistics();

    /// <summary>
    /// Performs ordered shutdown of all daemon services.
    /// CRITICAL: Shutdown order must be broadcasters -> stream -> tracker to ensure
    /// clean resource cleanup and prevent data loss.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        Console.WriteLine();
        Console.WriteLine("Shutting down TCP broadcasters, tracker, and device stream...");
        Log.Information("Shutting down TCP broadcasters, tracker, and device stream...");

        // Step 0: Stop the statistics sampler before anything else, so no reading touches the
        // receiver stream while it is torn down (Step 3).
        if (_statistics != null)
        {
            await _statistics.DisposeAsync();
        }

        // Stop the database auto-updater too, so a hot-swap can never race the disposal of the
        // enrichment connection (Step 6) or the tracker's consumer (Step 5).
        if (_autoUpdater != null)
        {
            await _autoUpdater.DisposeAsync();
        }

        // Step 1: Stop TCP broadcasters first (null-safe disposal)
        // Each DisposeAsync waits for background tasks then disposes clients
        // This unsubscribes from device stream and stops consuming data
        if (_broadcasters != null)
        {
            await _broadcasters.DisposeAsync();
        }

        // Step 2: Stop REST API server
        if (_webApp != null)
        {
            // Announce the stop before disposing. The web host runs without a console
            // lifetime, so nothing else does: without it the Web Map push service's
            // cancellation is logged as a failed background service, and SignalR does not
            // close its connections ahead of the disposal.
            _webApp.Lifetime.StopApplication();
            await _webApp.DisposeAsync();
            Log.Information("REST API stopped");
        }

        // Step 3: Stop device stream
        // Closes RTL-SDR devices and completes internal broadcast channel
        // This will complete the trackerChannel, causing the tracker's consumer task to finish
        if (_receiverStream != null)
        {
            await _receiverStream.DisposeAsync();
        }

        // Step 4: Dispose photo service first (it has a subscription to the tracker;
        // unsubscribe before the tracker goes away).
        _photoService?.Dispose();

        // Step 5: Dispose aircraft tracker
        // Tracker.Dispose() waits for consumer task to complete, then disposes cleanup timer
        if (_aircraftTracker != null)
        {
            _aircraftTracker.Dispose();
            Log.Information("Aircraft state tracker stopped");
        }

        // Step 6: Close database connection
        _databaseLookup?.Dispose();

        Console.WriteLine("All device workers and TCP broadcasters stopped.");
        Log.Information("All device workers and TCP broadcasters stopped");
    }
}
