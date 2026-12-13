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
using Serilog;

namespace Aeromux.CLI.Commands;

/// <summary>
/// Turns Ctrl+C (SIGINT), Ctrl+\ (SIGQUIT), SIGTERM and a closed terminal (SIGHUP) into a
/// request to stop a long-running command.
/// </summary>
/// <remarks>
/// <para>
/// Created as the first thing a command does, so a signal that arrives while the command
/// is still starting is recorded instead of ending the process. The command checks
/// <see cref="IsShutdownRequested"/> once it has started and then stops the normal way.
/// </para>
/// <para>
/// Only the first signal is a stop request. A second Ctrl+C, Ctrl+\ or SIGTERM gets the
/// default handling and ends the process at once, so a start or stop that hangs can still
/// be interrupted from the terminal. This only works if nothing else in the process
/// cancels the default handling of these signals, which is why the REST API's web host
/// runs without ASP.NET Core's console lifetime.
/// </para>
/// <para>
/// SIGHUP is the exception: it never ends the process by itself. A closed terminal often
/// delivers it twice, once from the shell and once from the kernel, and nobody at a closed
/// terminal can use a second signal anyway, so a repeated SIGHUP must not cut short the
/// stop the first one started. After a hangup every write to the terminal fails, so the
/// first SIGHUP also replaces the console writers that pointed at it with ones that drop
/// their output, before anything is logged or stopped. A process started under
/// <c>nohup</c> never sees SIGHUP: .NET does not handle a signal that was ignored when
/// the process started.
/// </para>
/// <para>
/// The handlers are registered whether or not standard input is redirected: a daemon
/// without a terminal can still be sent SIGINT, for example by <c>docker run</c> without
/// <c>-i</c>.
/// </para>
/// </remarks>
public sealed class ShutdownSignalCoordinator : IDisposable
{
    private static readonly PosixSignal[] HandledSignals =
    [
        PosixSignal.SIGINT,
        PosixSignal.SIGQUIT,
        PosixSignal.SIGTERM,
        PosixSignal.SIGHUP
    ];

    private readonly CancellationTokenSource _shutdownCts;
    private readonly List<IDisposable> _registrations = [];
    private readonly Action _onTerminalClosed;
    private int _requestCount;
    private int _terminalClosed;

    /// <summary>
    /// Creates a coordinator and registers the signal handlers.
    /// </summary>
    /// <param name="externalCancellationToken">
    /// A token whose cancellation also requests a stop, without counting as a signal.
    /// </param>
    public ShutdownSignalCoordinator(CancellationToken externalCancellationToken)
        : this(externalCancellationToken, PosixSignalRegistration.Create, CreateTerminalSilencer())
    {
    }

    /// <summary>
    /// Creates a coordinator that registers its handlers through <paramref name="register"/>,
    /// so tests can capture the handlers instead of registering real ones.
    /// </summary>
    /// <param name="externalCancellationToken">
    /// A token whose cancellation also requests a stop, without counting as a signal.
    /// </param>
    /// <param name="register">Registers a handler for a signal and returns its registration.</param>
    /// <param name="onTerminalClosed">
    /// Called once, on the first SIGHUP, before anything is logged or stopped. Does nothing
    /// when null, so tests never touch the process-wide console.
    /// </param>
    internal ShutdownSignalCoordinator(
        CancellationToken externalCancellationToken,
        Func<PosixSignal, Action<PosixSignalContext>, IDisposable> register,
        Action? onTerminalClosed = null)
    {
        ArgumentNullException.ThrowIfNull(register);

        _shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken);
        _onTerminalClosed = onTerminalClosed ?? (() => { });

        foreach (PosixSignal signal in HandledSignals)
        {
            // Cancel the default handling unless this signal must end the process: see
            // RequestShutdown
            _registrations.Add(register(signal, context => context.Cancel = RequestShutdown(context.Signal)));
        }
    }

    /// <summary>
    /// Token that is canceled when a stop has been requested, by a signal or by the
    /// external token.
    /// </summary>
    public CancellationToken ShutdownToken => _shutdownCts.Token;

    /// <summary>
    /// Whether a stop has been requested, by a signal or by the external token.
    /// </summary>
    public bool IsShutdownRequested => _shutdownCts.IsCancellationRequested;

    /// <summary>
    /// Completes when a stop has been requested; at once if it already has been.
    /// </summary>
    public async Task WaitForShutdownAsync()
    {
        Log.Debug("Entering wait loop for cancellation");

        try
        {
            await Task.Delay(Timeout.Infinite, _shutdownCts.Token);
        }
        catch (OperationCanceledException)
        {
            Log.Information("Shutdown signal received");
        }
    }

    /// <summary>
    /// Records a stop request made by <paramref name="signal"/>.
    /// </summary>
    /// <param name="signal">The signal that was received.</param>
    /// <returns>
    /// True when the default handling of the signal must be canceled, so the command can
    /// stop the normal way: for the first request, and for every SIGHUP. False for a
    /// Ctrl+C, Ctrl+\ or SIGTERM after an earlier request, meaning the default handling
    /// must run and end the process.
    /// </returns>
    internal bool RequestShutdown(PosixSignal signal)
    {
        string name = Describe(signal);
        bool hangup = signal == PosixSignal.SIGHUP;

        // First, because from here on writing to the closed terminal would throw, and the
        // log lines below and the whole stop write to the console
        if (hangup && Interlocked.Exchange(ref _terminalClosed, 1) == 0)
        {
            _onTerminalClosed();
        }

        if (Interlocked.Increment(ref _requestCount) > 1)
        {
            if (hangup)
            {
                Log.Debug("{Signal} received, already stopping", name);
                return true;
            }

            Log.Warning("{Signal} received again, stopping immediately", name);
            return false;
        }

        Log.Information("{Signal} received, requesting shutdown", name);

        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The coordinator was disposed while the signal was being handled: the command
            // has already finished stopping.
        }

        return true;
    }

    /// <summary>
    /// Unregisters the signal handlers, so a later signal gets the default handling, and
    /// releases the token.
    /// </summary>
    public void Dispose()
    {
        foreach (IDisposable registration in _registrations)
        {
            registration.Dispose();
        }

        _registrations.Clear();
        _shutdownCts.Dispose();
    }

    /// <summary>
    /// Returns the action that drops console output meant for a closed terminal.
    /// </summary>
    /// <remarks>
    /// Whether standard output and standard error are a terminal is read now, while the
    /// terminal is certainly open; once it has gone away, the answer may no longer say so.
    /// Output that goes to a file, a pipe or the systemd journal is left alone.
    /// </remarks>
    private static Action CreateTerminalSilencer()
    {
        bool outputIsTerminal = !Console.IsOutputRedirected;
        bool errorIsTerminal = !Console.IsErrorRedirected;

        return () =>
        {
            if (outputIsTerminal)
            {
                Console.SetOut(TextWriter.Null);
            }

            if (errorIsTerminal)
            {
                Console.SetError(TextWriter.Null);
            }
        };
    }

    /// <summary>
    /// Names a signal the way a user knows it from the terminal.
    /// </summary>
    private static string Describe(PosixSignal signal) => signal switch
    {
        PosixSignal.SIGINT => "Ctrl+C (SIGINT)",
        PosixSignal.SIGQUIT => "Ctrl+\\ (SIGQUIT)",
        PosixSignal.SIGTERM => "SIGTERM",
        PosixSignal.SIGHUP => "SIGHUP (terminal closed)",
        _ => signal.ToString()
    };
}
