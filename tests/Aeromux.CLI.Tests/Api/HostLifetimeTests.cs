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
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Aeromux.CLI.Tests.Api;

/// <summary>
/// Tests that the REST API's web host leaves process signals to the daemon.
/// </summary>
public class HostLifetimeTests : IAsyncLifetime
{
    private ApiTestFixture _fixture = null!;

    public async Task InitializeAsync() => _fixture = await ApiTestFixture.CreateAsync();

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public void WebHost_UsesLifetimeWithoutSignalHandlers()
    {
        // The default console lifetime registers SIGINT, SIGQUIT and SIGTERM handlers that
        // swallow the signals the daemon's own coordinator must receive
        IHostLifetime lifetime = _fixture.Services.GetRequiredService<IHostLifetime>();

        lifetime.Should().BeOfType<NoSignalHostLifetime>();
    }
}
