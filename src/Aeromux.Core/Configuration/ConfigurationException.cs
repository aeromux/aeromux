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

namespace Aeromux.Core.Configuration;

/// <summary>
/// A configuration file that cannot be used. <see cref="Exception.Message"/> is the complete
/// text for the user: where the problem is and what is wrong, without exception jargon, so it
/// can be shown as it is. The cause, if any, stays in <see cref="Exception.InnerException"/>
/// for a bug report.
/// </summary>
public sealed class ConfigurationException : Exception
{
    /// <summary>
    /// Initializes a new instance with a generic message and no file.
    /// </summary>
    public ConfigurationException()
        : this("", "The configuration file is not valid.")
    {
    }

    /// <summary>
    /// Initializes a new instance with a message and no file.
    /// </summary>
    /// <param name="message">The complete message for the user.</param>
    public ConfigurationException(string message)
        : this("", message)
    {
    }

    /// <summary>
    /// Initializes a new instance with a message, its cause and no file.
    /// </summary>
    /// <param name="message">The complete message for the user.</param>
    /// <param name="innerException">The exception that caused the problem.</param>
    public ConfigurationException(string message, Exception innerException)
        : this("", message, innerException)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ConfigurationException"/> class.
    /// </summary>
    /// <param name="filePath">The absolute path of the configuration file.</param>
    /// <param name="message">The complete message for the user.</param>
    /// <param name="innerException">The exception that caused the problem, if any.</param>
    /// <param name="line">The line of the problem in the file, counted from 1.</param>
    /// <param name="column">The column of the problem on that line, counted from 1.</param>
    /// <param name="keyPath">The setting the problem is in, such as <c>logging.level</c>.</param>
    public ConfigurationException(
        string filePath,
        string message,
        Exception? innerException = null,
        int? line = null,
        int? column = null,
        string? keyPath = null)
        : base(message, innerException)
    {
        FilePath = filePath;
        Line = line;
        Column = column;
        KeyPath = keyPath;
    }

    /// <summary>
    /// Gets the absolute path of the configuration file.
    /// </summary>
    public string FilePath { get; }

    /// <summary>
    /// Gets the line of the problem in the file, counted from 1, when it has a position.
    /// </summary>
    public int? Line { get; }

    /// <summary>
    /// Gets the column of the problem on its line, counted from 1, when it has a position.
    /// </summary>
    public int? Column { get; }

    /// <summary>
    /// Gets the key path of the setting the problem is in, such as <c>logging.level</c> or
    /// <c>sdrSources[0].gainMode</c>, the same form the configuration origin uses.
    /// </summary>
    public string? KeyPath { get; }
}
