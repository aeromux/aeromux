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

namespace Aeromux.CLI.Commands;

/// <summary>
/// Explains why the native RTL-SDR library (librtlsdr) could not be loaded.
/// </summary>
/// <remarks>
/// RtlSdrManager throws <see cref="DllNotFoundException"/> in two different situations: librtlsdr
/// is not installed, or <c>RTLSDR_LIBRARY_PATH</c> names a file that is missing, cannot be
/// loaded, or is not librtlsdr. The second needs a different remedy, and the library's own
/// message already names the path, the reason and the fix, so it is shown as is. The .NET
/// message for the first is long and generic, so a short install hint replaces it.
/// </remarks>
internal static class RtlSdrLibraryError
{
    /// <summary>
    /// Environment variable that points RtlSdrManager at a specific librtlsdr file.
    /// </summary>
    private const string LibraryPathVariable = "RTLSDR_LIBRARY_PATH";

    /// <summary>
    /// Builds the one-line error message shown to the user.
    /// </summary>
    /// <param name="ex">The exception thrown by the first use of the RTL-SDR device manager.</param>
    /// <returns>The message, starting with <c>Error:</c>.</returns>
    public static string Describe(DllNotFoundException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        // An empty or blank value counts as unset, as it does for RtlSdrManager.
        return string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(LibraryPathVariable))
            ? "Error: RTL-SDR library not found. Install librtlsdr and ensure it is available on the system path."
            : $"Error: {ex.Message}";
    }
}
