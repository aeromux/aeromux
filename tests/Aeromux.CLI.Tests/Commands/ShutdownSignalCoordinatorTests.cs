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

using System.Runtime.InteropServices;
using Aeromux.CLI.Commands;
using FluentAssertions;

namespace Aeromux.CLI.Tests.Commands;

/// <summary>
/// Tests for <see cref="ShutdownSignalCoordinator"/>. The handlers are captured through a
/// fake registration and invoked directly, so no real signal is sent to the test process.
/// </summary>
public class ShutdownSignalCoordinatorTests
{
    // Long enough never to fire on a working coordinator, short enough that a broken one
    // fails the test instead of hanging the run
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void Constructor_RegistersEveryStopSignal()
    {
        var registrations = new FakeRegistrations();

        using var coordinator = new ShutdownSignalCoordinator(CancellationToken.None, registrations.Register);

        registrations.Signals.Should().BeEquivalentTo(
            [PosixSignal.SIGINT, PosixSignal.SIGQUIT, PosixSignal.SIGTERM, PosixSignal.SIGHUP]);
    }

    [Theory]
    [InlineData(PosixSignal.SIGINT)]
    [InlineData(PosixSignal.SIGQUIT)]
    [InlineData(PosixSignal.SIGTERM)]
    [InlineData(PosixSignal.SIGHUP)]
    public async Task FirstSignal_CancelsDefaultHandlingAndRequestsShutdown(PosixSignal signal)
    {
        var registrations = new FakeRegistrations();
        using var coordinator = new ShutdownSignalCoordinator(CancellationToken.None, registrations.Register);
        Task wait = coordinator.WaitForShutdownAsync();

        PosixSignalContext context = registrations.Raise(signal);

        context.Cancel.Should().BeTrue("the process must keep running to stop the normal way");
        coordinator.IsShutdownRequested.Should().BeTrue();
        await wait.WaitAsync(WaitTimeout);
    }

    [Fact]
    public void SecondSignalOfTheSameKind_LetsDefaultHandlingEndTheProcess()
    {
        var registrations = new FakeRegistrations();
        using var coordinator = new ShutdownSignalCoordinator(CancellationToken.None, registrations.Register);
        registrations.Raise(PosixSignal.SIGINT);

        PosixSignalContext second = registrations.Raise(PosixSignal.SIGINT);

        second.Cancel.Should().BeFalse();
        coordinator.IsShutdownRequested.Should().BeTrue();
    }

    [Fact]
    public void SecondSignalOfAnotherKind_LetsDefaultHandlingEndTheProcess()
    {
        var registrations = new FakeRegistrations();
        using var coordinator = new ShutdownSignalCoordinator(CancellationToken.None, registrations.Register);
        registrations.Raise(PosixSignal.SIGTERM);

        PosixSignalContext second = registrations.Raise(PosixSignal.SIGINT);

        second.Cancel.Should().BeFalse();
        coordinator.IsShutdownRequested.Should().BeTrue();
    }

    // --- SIGHUP, a closed terminal ---

    [Fact]
    public void FirstSighup_DropsTerminalOutputBeforeStopping()
    {
        var registrations = new FakeRegistrations();
        int terminalClosedCalls = 0;
        bool stopRequestedWhenCalled = true;
        ShutdownSignalCoordinator? coordinator = null;
        coordinator = new ShutdownSignalCoordinator(CancellationToken.None, registrations.Register, () =>
        {
            terminalClosedCalls++;
            stopRequestedWhenCalled = coordinator!.IsShutdownRequested;
        });

        using (coordinator)
        {
            registrations.Raise(PosixSignal.SIGHUP);

            terminalClosedCalls.Should().Be(1);
            stopRequestedWhenCalled.Should().BeFalse(
                "the stop writes to the console, so the closed terminal must be dropped first");
            coordinator.IsShutdownRequested.Should().BeTrue();
        }
    }

    [Fact]
    public void SecondSighup_IsAbsorbed()
    {
        // A closed terminal often delivers SIGHUP twice, from the shell and from the kernel;
        // the second must not end the stop the first one started
        var registrations = new FakeRegistrations();
        int terminalClosedCalls = 0;
        using var coordinator = new ShutdownSignalCoordinator(
            CancellationToken.None, registrations.Register, () => terminalClosedCalls++);
        registrations.Raise(PosixSignal.SIGHUP);

        PosixSignalContext second = registrations.Raise(PosixSignal.SIGHUP);

        second.Cancel.Should().BeTrue();
        terminalClosedCalls.Should().Be(1);
    }

    [Fact]
    public void SighupAfterCtrlC_IsAbsorbedAndDropsTerminalOutput()
    {
        // The terminal was closed while the command was already stopping
        var registrations = new FakeRegistrations();
        int terminalClosedCalls = 0;
        using var coordinator = new ShutdownSignalCoordinator(
            CancellationToken.None, registrations.Register, () => terminalClosedCalls++);
        registrations.Raise(PosixSignal.SIGINT);

        PosixSignalContext hangup = registrations.Raise(PosixSignal.SIGHUP);

        hangup.Cancel.Should().BeTrue();
        terminalClosedCalls.Should().Be(1);
    }

    [Fact]
    public void SigtermAfterSighup_LetsDefaultHandlingEndTheProcess()
    {
        var registrations = new FakeRegistrations();
        using var coordinator = new ShutdownSignalCoordinator(
            CancellationToken.None, registrations.Register, () => { });
        registrations.Raise(PosixSignal.SIGHUP);

        PosixSignalContext second = registrations.Raise(PosixSignal.SIGTERM);

        second.Cancel.Should().BeFalse();
    }

    [Theory]
    [InlineData(PosixSignal.SIGINT)]
    [InlineData(PosixSignal.SIGQUIT)]
    [InlineData(PosixSignal.SIGTERM)]
    public void OtherSignals_LeaveTerminalOutputAlone(PosixSignal signal)
    {
        var registrations = new FakeRegistrations();
        int terminalClosedCalls = 0;
        using var coordinator = new ShutdownSignalCoordinator(
            CancellationToken.None, registrations.Register, () => terminalClosedCalls++);

        registrations.Raise(signal);
        registrations.Raise(signal);

        terminalClosedCalls.Should().Be(0);
    }

    // --- Lifetime ---

    [Fact]
    public async Task SignalBeforeWaiting_WaitCompletesAtOnce()
    {
        // A signal during startup arrives before the command starts waiting
        var registrations = new FakeRegistrations();
        using var coordinator = new ShutdownSignalCoordinator(CancellationToken.None, registrations.Register);
        registrations.Raise(PosixSignal.SIGTERM);

        Task wait = coordinator.WaitForShutdownAsync();

        wait.IsCompleted.Should().BeTrue();
        await wait.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task CancelledExternalToken_RequestsShutdownWithoutCountingAsSignal()
    {
        var registrations = new FakeRegistrations();
        using var external = new CancellationTokenSource();
        using var coordinator = new ShutdownSignalCoordinator(external.Token, registrations.Register);
        Task wait = coordinator.WaitForShutdownAsync();

        await external.CancelAsync();

        await wait.WaitAsync(WaitTimeout);
        coordinator.IsShutdownRequested.Should().BeTrue();
        registrations.Raise(PosixSignal.SIGINT).Cancel.Should().BeTrue(
            "a signal after the external token is still the first stop request");
    }

    [Fact]
    public void NoSignal_ShutdownIsNotRequested()
    {
        var registrations = new FakeRegistrations();

        using var coordinator = new ShutdownSignalCoordinator(CancellationToken.None, registrations.Register);

        coordinator.IsShutdownRequested.Should().BeFalse();
        coordinator.ShutdownToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void Dispose_DisposesEveryRegistration()
    {
        var registrations = new FakeRegistrations();
        var coordinator = new ShutdownSignalCoordinator(CancellationToken.None, registrations.Register);

        coordinator.Dispose();

        registrations.DisposedCount.Should().Be(registrations.Signals.Count);
    }

    [Fact]
    public void SignalAfterDispose_DoesNotThrow()
    {
        // A signal can race the command finishing; the handler must not fail on the
        // disposed token
        var registrations = new FakeRegistrations();
        var coordinator = new ShutdownSignalCoordinator(CancellationToken.None, registrations.Register);
        coordinator.Dispose();

        Action raise = () => registrations.Raise(PosixSignal.SIGTERM);

        raise.Should().NotThrow();
    }

    /// <summary>
    /// Stands in for <see cref="PosixSignalRegistration.Create"/>: keeps each handler so a
    /// test can raise the signal, and counts the registrations that were disposed.
    /// </summary>
    private sealed class FakeRegistrations
    {
        private readonly Dictionary<PosixSignal, Action<PosixSignalContext>> _handlers = [];

        public IReadOnlyCollection<PosixSignal> Signals => _handlers.Keys;

        public int DisposedCount { get; private set; }

        public IDisposable Register(PosixSignal signal, Action<PosixSignalContext> handler)
        {
            _handlers.Add(signal, handler);
            return new Registration(this);
        }

        public PosixSignalContext Raise(PosixSignal signal)
        {
            var context = new PosixSignalContext(signal);
            _handlers[signal](context);
            return context;
        }

        private sealed class Registration(FakeRegistrations owner) : IDisposable
        {
            public void Dispose() => owner.DisposedCount++;
        }
    }
}
