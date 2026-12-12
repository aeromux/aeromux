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

using Microsoft.Extensions.Hosting;

namespace Aeromux.CLI.Commands.Daemon.Api;

/// <summary>
/// Host lifetime for the REST API's web host that leaves the process signals alone.
/// </summary>
/// <remarks>
/// <para>
/// The default lifetime of a web host, ASP.NET Core's console lifetime, registers its own
/// handlers for SIGINT, SIGQUIT and SIGTERM. Each cancels the default handling of the
/// signal and asks the host to stop, but the daemon starts and stops the web host itself
/// and never waits on that request. The signal would be swallowed: the daemon kept
/// running, and a second Ctrl+C could no longer end the process.
/// </para>
/// <para>
/// The daemon's <see cref="ShutdownSignalCoordinator"/> owns those signals instead, and
/// stops the web host as part of the ordered shutdown.
/// </para>
/// </remarks>
internal sealed class NoSignalHostLifetime : IHostLifetime
{
    /// <inheritdoc />
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
