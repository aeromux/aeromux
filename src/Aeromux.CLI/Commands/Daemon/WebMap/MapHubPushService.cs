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

using System.Collections.Concurrent;
using System.Text.Json;
using Aeromux.CLI.Commands.Daemon.Api;
using Aeromux.Core.ModeS.ValueObjects;
using Aeromux.Core.Tracking;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace Aeromux.CLI.Commands.Daemon.WebMap;

/// <summary>
/// Background service that pushes real-time aircraft updates to connected MapHub clients.
/// Runs a 1-second push loop, computes per-client diffs based on viewport and change detection.
/// </summary>
public sealed class MapHubPushService : BackgroundService
{
    private static readonly TimeSpan ClientPushTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan DefaultPushInterval = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan HeatmapPruneInterval = TimeSpan.FromSeconds(60);

    // Cadence at which the shared heatmap snapshots are rebuilt. The overlay aggregates a
    // minutes-to-hours window, so it changes negligibly second-to-second; a longer interval
    // avoids re-binning the grid for a picture that looks identical. Interactive actions
    // (enable, cell-size/window change, pan) still refresh immediately, so this only paces the
    // periodic self-refresh of an untouched view.
    private static readonly TimeSpan HeatmapRefreshInterval = TimeSpan.FromSeconds(15);

    private readonly IAircraftStateTracker _tracker;
    private readonly IHubContext<MapHub> _hubContext;
    private readonly RangeOutlineTracker? _rangeOutlineTracker;
    private readonly HeatmapTracker? _heatmapTracker;
    private readonly SwappableAircraftDatabaseLookup? _databaseLookup;
    private readonly ConcurrentDictionary<string, MapHubClientState> _clientStates;
    private readonly TimeSpan _pushInterval;
    private DateTime _lastHeatmapPrune = DateTime.MinValue;

    // Shared heatmap snapshots keyed by (cell size, window): built once per configuration per
    // refresh and reused across every client on it. Touched only from the single push-loop
    // thread (RefreshHeatmapSnapshots and the client loop), so it needs no locking.
    private readonly Dictionary<(int CellSizeNm, long WindowTicks), (HeatmapSnapshot Snapshot, DateTime BuiltUtc)> _heatmapSnapshots = new();

    /// <summary>
    /// Initializes the push service with the aircraft tracker, hub context,
    /// optional range-outline and heatmap trackers, and the optional live database lookup.
    /// </summary>
    public MapHubPushService(
        IAircraftStateTracker tracker,
        IHubContext<MapHub> hubContext,
        RangeOutlineTracker? rangeOutlineTracker = null,
        HeatmapTracker? heatmapTracker = null,
        SwappableAircraftDatabaseLookup? databaseLookup = null)
        : this(tracker, hubContext, MapHub.ClientStates, rangeOutlineTracker, heatmapTracker, databaseLookup)
    {
    }

    /// <summary>
    /// Initializes the push service over a given set of client states instead of the hub's
    /// shared one. Lets tests run the service against clients no other instance can touch,
    /// and with a shorter interval between pushes than the one-second default.
    /// Not used by dependency injection, which only considers public constructors.
    /// </summary>
    internal MapHubPushService(
        IAircraftStateTracker tracker,
        IHubContext<MapHub> hubContext,
        ConcurrentDictionary<string, MapHubClientState> clientStates,
        RangeOutlineTracker? rangeOutlineTracker = null,
        HeatmapTracker? heatmapTracker = null,
        SwappableAircraftDatabaseLookup? databaseLookup = null,
        TimeSpan? pushInterval = null)
    {
        _tracker = tracker;
        _hubContext = hubContext;
        _clientStates = clientStates;
        _rangeOutlineTracker = rangeOutlineTracker;
        _heatmapTracker = heatmapTracker;
        _databaseLookup = databaseLookup;
        _pushInterval = pushInterval ?? DefaultPushInterval;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Ends normally when <paramref name="stoppingToken"/> is canceled, wherever the loop is,
    /// so the host never sees the stop as a failed service, however it stops the service.
    /// Any other failure of a push, a cancellation not caused by the stop included, is
    /// logged and the next push runs as usual: one bad tick must not stop the Web Map's
    /// updates for the rest of the session.
    /// </remarks>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PushUpdates(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "MapHubPushService push iteration failed");
            }

            try
            {
                await Task.Delay(_pushInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Runs one push tick: feeds the coverage trackers, then sends each connected client
    /// the changes for its viewport, its selected aircraft, and its overlays.
    /// </summary>
    /// <param name="cancellationToken">Stops the tick between clients.</param>
    internal async Task PushUpdates(CancellationToken cancellationToken)
    {
        DateTime nowUtc = DateTime.UtcNow;
        IReadOnlyList<Aircraft> allAircraft = _tracker.GetAllAircraft();
        int totalCount = allAircraft.Count;
        bool hasClients = !_clientStates.IsEmpty;

        // Live enrichment-database state for the Web Map header subtitle (read once per tick so
        // every client sees the same value; reflects a hot-swap on the next tick).
        string? databaseVersion = _databaseLookup?.CurrentVersion;
        bool databaseEnabled = databaseVersion is not null;

        // Single pass over all aircraft:
        //   - Feed positions into the range-outline and heatmap trackers (always, regardless
        //     of clients, whenever either tracker is registered).
        //   - Project + change-hash each positioned aircraft once per tick, shared across
        //     all clients. Skipped entirely when no client is connected so an idle daemon
        //     does no per-aircraft mapping work.
        var snapshot = new List<(string Icao, AircraftListItem Item, int Hash)>(hasClients ? allAircraft.Count : 0);
        if (_rangeOutlineTracker is not null || _heatmapTracker is not null || hasClients)
        {
            foreach (Aircraft aircraft in allAircraft)
            {
                if (aircraft.Position.Coordinate is null)
                {
                    continue;
                }

                _rangeOutlineTracker?.RecordPosition(aircraft.Position.Coordinate);
                _heatmapTracker?.RecordPosition(aircraft.Identification.ICAO, aircraft.Position.Coordinate);

                if (hasClients)
                {
                    AircraftListItem item = DaemonApiMapper.ToListItem(aircraft);
                    snapshot.Add((aircraft.Identification.ICAO, item, ComputeListItemHash(item)));
                }
            }
        }

        // Periodically prune stale heatmap entries (once per minute, independent of clients).
        if (_heatmapTracker is not null && nowUtc - _lastHeatmapPrune > HeatmapPruneInterval)
        {
            _heatmapTracker.Prune();
            _lastHeatmapPrune = nowUtc;
        }

        // Rebuild the shared heatmap snapshots (throttled) so each client only projects below.
        if (_heatmapTracker is not null)
        {
            RefreshHeatmapSnapshots(nowUtc);
        }

        // Compute the coverage outline once for all clients.
        List<RangeOutlineCoordinate>? outline = _rangeOutlineTracker?.GetOutline();
        int outlineHash = outline is not null ? ComputeHash(outline) : 0;

        foreach ((string connectionId, MapHubClientState state) in _clientStates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            clientCts.CancelAfter(ClientPushTimeout);

            try
            {
                await PushToClient(connectionId, state, snapshot, totalCount, databaseEnabled, databaseVersion, outline, outlineHash, clientCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Log.Warning("MapHubPushService: client {ConnectionId} push timed out after {Timeout}s, skipping",
                    connectionId, ClientPushTimeout.TotalSeconds);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "MapHubPushService failed to push to client {ConnectionId}", connectionId);
            }
        }
    }

    private async Task PushToClient(
        string connectionId,
        MapHubClientState state,
        IReadOnlyList<(string Icao, AircraftListItem Item, int Hash)> snapshot,
        int totalCount,
        bool databaseEnabled,
        string? databaseVersion,
        List<RangeOutlineCoordinate>? outline,
        int outlineHash,
        CancellationToken cancellationToken)
    {
        IClientProxy client = _hubContext.Clients.Client(connectionId);

        // Filter the shared snapshot by this client's viewport and diff against
        // its last-pushed hashes. Each item/hash was computed once per tick in
        // PushUpdates and is reused across all clients here.
        HashSet<string> visibleIcaos = new();

        foreach ((string icao, AircraftListItem item, int hash) in snapshot)
        {
            GeographicCoordinate coordinate = item.Coordinate!; // non-null by snapshot construction
            if (!IsInViewport(coordinate.Latitude, coordinate.Longitude, state))
            {
                continue;
            }

            visibleIcaos.Add(icao);

            if (!state.LastPushedAircraft.TryGetValue(icao, out int lastHash) || lastHash != hash)
            {
                await client.SendAsync("AircraftUpdated", item, cancellationToken);
                state.LastPushedAircraft[icao] = hash;
            }
        }

        // Compute diffs: remove aircraft that left the viewport or expired.
        // The selected aircraft is excluded; its lifecycle is managed by the detail push block below.
        List<string> toRemove = new();
        foreach (string icao in state.LastPushedAircraft.Keys)
        {
            if (!visibleIcaos.Contains(icao) && icao != state.SelectedIcao)
            {
                await client.SendAsync("AircraftRemoved", icao, cancellationToken);
                toRemove.Add(icao);
            }
        }

        foreach (string icao in toRemove)
        {
            state.LastPushedAircraft.Remove(icao);
        }

        // Push detail for selected aircraft
        if (state.SelectedIcao is not null)
        {
            Aircraft? selectedAircraft = _tracker.GetAircraft(state.SelectedIcao);
            if (selectedAircraft is not null)
            {
                Dictionary<string, object?> detail = BuildDetailResponse(selectedAircraft);
                // The detail carries its own Timestamp, so this hash differs every tick and the
                // detail is re-sent each second. The Web Map relies on that: every detail push
                // adds a point to the flight-profile chart.
                int detailHash = ComputeHash(detail);

                if (detailHash != state.LastPushedDetailHash)
                {
                    await client.SendAsync("AircraftDetailUpdated", detail, cancellationToken);
                    state.LastPushedDetailHash = detailHash;
                }
            }
            else
            {
                // Aircraft expired: notify client, and forget it as pushed so the next tick's
                // diff does not send the same removal again once it is no longer selected
                await client.SendAsync("AircraftRemoved", state.SelectedIcao, cancellationToken);
                state.LastPushedAircraft.Remove(state.SelectedIcao);
                state.SelectedIcao = null;
                state.LastPushedDetailHash = 0;
            }
        }

        // Push metadata
        await client.SendAsync("Metadata",
            new { TotalAircraftCount = totalCount, DatabaseEnabled = databaseEnabled, DatabaseVersion = databaseVersion },
            cancellationToken);

        // Push range outline if changed
        if (outline is not null && outlineHash != state.LastPushedOutlineHash)
        {
            await client.SendAsync("RangeOutlineUpdated", outline, cancellationToken);
            state.LastPushedOutlineHash = outlineHash;
        }

        // Push heatmap for this client if enabled (and collection is running). Project from the
        // shared snapshot only when it has been rebuilt since this client last projected, or the
        // client has panned. An idle, unchanged view does no work here.
        if (_heatmapTracker is not null && state.HeatmapEnabled &&
            _heatmapSnapshots.TryGetValue((state.HeatmapCellSizeNm, state.HeatmapWindow.Ticks),
                out (HeatmapSnapshot Snapshot, DateTime BuiltUtc) entry))
        {
            bool viewportChanged = state.ViewportBounds != state.HeatmapLastViewport;
            bool snapshotAdvanced = entry.BuiltUtc != state.HeatmapLastSnapshotUtc;
            if (viewportChanged || snapshotAdvanced)
            {
                HeatmapResult result = _heatmapTracker.Project(
                    entry.Snapshot, state.ViewportBounds, state.HeatmapLastScaleMax);
                state.HeatmapLastScaleMax = result.ScaleMax; // smoothing continuity

                var heatmap = new
                {
                    CellSizeNm = state.HeatmapCellSizeNm,
                    WindowMinutes = (int)state.HeatmapWindow.TotalMinutes,
                    result.ScaleMax,
                    result.MaxCount,
                    result.Cells
                };
                int heatmapHash = ComputeHeatmapHash(
                    state.HeatmapCellSizeNm, (int)state.HeatmapWindow.TotalMinutes,
                    result.ScaleMax, result.MaxCount, result.Cells);
                if (heatmapHash != state.LastPushedHeatmapHash)
                {
                    await client.SendAsync("HeatmapUpdated", heatmap, cancellationToken);
                    state.LastPushedHeatmapHash = heatmapHash;
                }

                state.HeatmapLastSnapshotUtc = entry.BuiltUtc;
                state.HeatmapLastViewport = state.ViewportBounds;
            }
        }
    }

    /// <summary>
    /// Rebuilds the shared heatmap snapshots for the configurations currently in use, throttled to
    /// <see cref="HeatmapRefreshInterval"/>, and drops any that no client needs. One build per distinct
    /// (cell size, window) serves every client on it, so additional viewers do not multiply the cost.
    /// </summary>
    /// <param name="nowUtc">The current tick time, shared with the rest of the push loop.</param>
    private void RefreshHeatmapSnapshots(DateTime nowUtc)
    {
        // Collect the distinct configurations in use, so each is built once below and shared by
        // every client on it rather than rebuilt per client.
        var needed = new HashSet<(int, long)>();
        foreach ((_, MapHubClientState state) in _clientStates)
        {
            if (state.HeatmapEnabled)
            {
                needed.Add((state.HeatmapCellSizeNm, state.HeatmapWindow.Ticks));
            }
        }

        // Drop cached snapshots no client needs this tick, so the cache tracks only live configs.
        if (_heatmapSnapshots.Count > 0)
        {
            foreach ((int, long) key in _heatmapSnapshots.Keys.Where(k => !needed.Contains(k)).ToList())
            {
                _heatmapSnapshots.Remove(key);
            }
        }

        // Build or refresh each needed configuration, throttled by the refresh interval.
        foreach ((int CellSizeNm, long WindowTicks) key in needed)
        {
            if (_heatmapSnapshots.TryGetValue(key, out (HeatmapSnapshot Snapshot, DateTime BuiltUtc) entry) &&
                nowUtc - entry.BuiltUtc < HeatmapRefreshInterval)
            {
                continue; // still fresh
            }
            HeatmapSnapshot snapshot = _heatmapTracker!.BuildSnapshot(key.CellSizeNm, TimeSpan.FromTicks(key.WindowTicks));
            _heatmapSnapshots[key] = (snapshot, nowUtc);
        }
    }

    private static Dictionary<string, object?> BuildDetailResponse(Aircraft aircraft)
    {
        return new Dictionary<string, object?>
        {
            ["Timestamp"] = DateTime.UtcNow,
            ["Identification"] = DaemonApiMapper.ToIdentification(aircraft),
            ["DatabaseRecord"] = DaemonApiMapper.ToDatabaseRecord(aircraft),
            ["Status"] = DaemonApiMapper.ToStatus(aircraft),
            ["Position"] = DaemonApiMapper.ToPosition(aircraft),
            ["VelocityAndDynamics"] = DaemonApiMapper.ToVelocityAndDynamics(aircraft),
            ["Autopilot"] = DaemonApiMapper.ToAutopilot(aircraft),
            ["Meteorology"] = DaemonApiMapper.ToMeteorology(aircraft),
            ["Acas"] = DaemonApiMapper.ToAcas(aircraft),
            ["Capabilities"] = DaemonApiMapper.ToCapabilities(aircraft),
            ["DataQuality"] = DaemonApiMapper.ToDataQuality(aircraft)
        };
    }

    /// <summary>
    /// Computes a hash by JSON-serializing the object and hashing the resulting string.
    /// Trades a short-lived string allocation for simple, reliable deep-equality detection.
    /// Used for the cold detail and outline paths.
    /// </summary>
    /// <param name="obj">The object to hash; serialized with the same settings the push itself uses.</param>
    /// <returns>An ordinal hash of the object's JSON representation.</returns>
    private int ComputeHash(object obj)
    {
        string json = JsonSerializer.Serialize(obj, DaemonJsonOptions.Default);
        return json.GetHashCode(StringComparison.Ordinal);
    }

    /// <summary>
    /// Allocation-free structural hash of the heatmap payload's render-affecting fields, used to
    /// decide whether the overlay actually changed before pushing it. Order-independent so that a
    /// differing cell iteration order between rebuilds does not read as a change and trigger a
    /// needless re-push of an identical overlay.
    /// </summary>
    /// <param name="cellSizeNm">Display cell size in nautical miles.</param>
    /// <param name="windowMinutes">Rolling window in minutes.</param>
    /// <param name="scaleMax">Smoothed color anchor.</param>
    /// <param name="maxCount">Busiest-cell count.</param>
    /// <param name="cells">The colored cells within the client's viewport.</param>
    /// <returns>An order-independent hash over the payload's render-affecting fields.</returns>
    private static int ComputeHeatmapHash(int cellSizeNm, int windowMinutes, int scaleMax, int maxCount, IReadOnlyList<HeatmapCell> cells)
    {
        int cellsAcc = 0;
        foreach (HeatmapCell c in cells)
        {
            cellsAcc += HashCode.Combine(c.South, c.West, c.North, c.East, c.Count); // commutative → order-independent
        }
        return HashCode.Combine(cellSizeNm, windowMinutes, scaleMax, maxCount, cells.Count, cellsAcc);
    }

    /// <summary>
    /// Computes an allocation-free change hash for a list item over its render-affecting
    /// fields. Deliberately excludes <see cref="AircraftListItem.SignalStrength"/>,
    /// <see cref="AircraftListItem.TotalMessages"/>, and <see cref="AircraftListItem.LastSeen"/>
    /// so per-message telemetry churn does not trigger a push for an otherwise-unchanged
    /// aircraft. Any change to a rendered field still sends the full item, so moving aircraft
    /// stay fully fresh; the detail panel keeps those fields live for the selected aircraft.
    /// </summary>
    /// <param name="i">The list item to hash.</param>
    /// <returns>An allocation-free hash over the item's render-affecting fields.</returns>
    private static int ComputeListItemHash(AircraftListItem i)
    {
        HashCode hash = new();
        hash.Add(i.ICAO);
        hash.Add(i.Callsign);
        hash.Add(i.Squawk);
        hash.Add(i.Category);
        hash.Add(i.Coordinate);
        hash.Add(i.BarometricAltitude);
        hash.Add(i.GeometricAltitude);
        hash.Add(i.IsOnGround);
        hash.Add(i.Speed);
        hash.Add(i.Track);
        hash.Add(i.SpeedOnGround);
        hash.Add(i.TrackOnGround);
        hash.Add(i.VerticalRate);
        hash.Add(i.DatabaseEnabled);
        hash.Add(i.Registration);
        hash.Add(i.TypeCode);
        hash.Add(i.TypeIcaoClass);
        hash.Add(i.TypeWtc);
        hash.Add(i.OperatorName);
        hash.Add(i.Military);
        hash.Add(i.Ladd);
        hash.Add(i.Pia);
        return hash.ToHashCode();
    }

    private static bool IsInViewport(double lat, double lon, MapHubClientState state)
    {
        if (state.ViewportBounds is null)
        {
            return false;
        }

        return state.ViewportBounds.Value.Contains(lat, lon);
    }
}
