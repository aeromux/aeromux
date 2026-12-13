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

using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Aeromux.Core.Configuration;
using YamlDotNet.Core;
using YamlDotNet.Serialization.NamingConventions;

namespace Aeromux.Infrastructure.Configuration;

/// <summary>
/// Turns YamlDotNet's exceptions about a configuration file into messages for the user: the
/// file, line and column, the setting, and what is wrong with it in plain words. YamlDotNet's
/// own messages name .NET types and parser states, and a user should not need to read those to
/// fix a typo.
/// </summary>
internal static partial class YamlConfigurationErrors
{
    // Edit distance up to which an unknown key is taken for a misspelling of a real one;
    // enough for a swapped or missing letter, short of guessing
    private const int MaxSuggestionDistance = 2;

    /// <summary>
    /// Describes a key that a mapping writes twice.
    /// </summary>
    public static ConfigurationException DuplicateKey(string filePath, YamlNodeEntry entry, Mark start)
    {
        string section = entry.ParentPath.Length == 0 ? "The file" : entry.ParentPath;
        return At(filePath, start, entry.Path, $"{section} has {entry.Text} twice.");
    }

    /// <summary>
    /// Describes text that is not valid YAML, keeping YamlDotNet's sentence, which is about
    /// the YAML itself and has no setting to name.
    /// </summary>
    public static ConfigurationException Syntax(string filePath, string yaml, YamlException ex)
    {
        string sentence = WithoutPosition(ex.Message);

        // YamlDotNet reports a tab in the indentation at line 1, column 1, wherever it is
        if (sentence.Contains("tab", StringComparison.OrdinalIgnoreCase)
            && FirstTabIndentedLine(yaml) is int tabLine)
        {
            return new ConfigurationException(
                filePath,
                Located(filePath, tabLine, 1, "The line is indented with a tab. YAML needs spaces."),
                ex,
                tabLine,
                1);
        }

        return At(filePath, ex.Start, keyPath: null, sentence, ex);
    }

    /// <summary>
    /// Describes a deserialization error, found through the key or value at the position
    /// YamlDotNet reports.
    /// </summary>
    public static ConfigurationException Deserialization(string filePath, YamlDocumentIndex index, YamlException ex)
    {
        IReadOnlyList<YamlNodeEntry> entries = index.At(ex.Start);

        // A section's value and its first key start at the same place. A value of the wrong
        // shape is the problem whenever there is one, since the deserializer stops there
        // before it reads any key inside it.
        foreach (YamlNodeEntry value in entries.Where(e => !e.IsKey))
        {
            if (ShapeProblem(value) is string shape)
            {
                return At(filePath, ex.Start, value.Path, shape, ex);
            }
        }

        foreach (YamlNodeEntry key in entries.Where(e => e.IsKey))
        {
            if (UnknownKeyProblem(key) is string unknown)
            {
                return At(filePath, ex.Start, key.Path, unknown, ex);
            }
        }

        foreach (YamlNodeEntry value in entries.Where(e => !e.IsKey && e.Kind == YamlNodeKind.Scalar))
        {
            if (SettingType(value.Path) is Type type)
            {
                return At(filePath, ex.Start, value.Path, ValueProblem(value, type, ex), ex);
            }
        }

        // Not seen in testing: no key or value at the reported position
        return At(filePath, ex.Start, keyPath: null, Innermost(ex).Message, ex);
    }

    /// <summary>
    /// A section, list or single value written where the setting takes another shape.
    /// </summary>
    private static string? ShapeProblem(YamlNodeEntry value)
    {
        if (SettingType(value.Path) is not Type type)
        {
            return null;
        }

        return (Shape(type), value.Kind) switch
        {
            (SettingShape.Section, YamlNodeKind.Scalar or YamlNodeKind.Sequence) =>
                $"{value.Path} is a section: put its settings on the lines below it, indented.",
            (SettingShape.List, YamlNodeKind.Scalar or YamlNodeKind.Mapping) =>
                $"{value.Path} is a list: start each item with '- '.",
            (SettingShape.Value, YamlNodeKind.Sequence) => $"{value.Path} takes a single value, not a list.",
            (SettingShape.Value, YamlNodeKind.Mapping) => $"{value.Path} takes a single value, not a section.",
            _ => null
        };
    }

    /// <summary>
    /// A key that is not a setting of its section, with the setting probably meant.
    /// </summary>
    private static string? UnknownKeyProblem(YamlNodeEntry key)
    {
        Type? parent = key.ParentPath.Length == 0 ? typeof(AeromuxConfig) : SettingType(key.ParentPath);
        if (parent is null || Shape(parent) != SettingShape.Section || key.Text is null)
        {
            return null;
        }

        List<string> names = SettingNames(parent);
        if (names.Contains(key.Text, StringComparer.Ordinal))
        {
            return null;
        }

        string? suggestion = names
            .Select(name => (name, distance: EditDistance(key.Text, name)))
            .Where(candidate => candidate.distance <= MaxSuggestionDistance)
            .OrderBy(candidate => candidate.distance)
            .Select(candidate => candidate.name)
            .FirstOrDefault();
        string hint = suggestion is null ? "" : $" Did you mean '{suggestion}'?";

        return key.ParentPath.Length == 0
            ? $"There is no section '{key.Text}'.{hint}"
            : $"{key.ParentPath} has no setting '{key.Text}'.{hint}";
    }

    /// <summary>
    /// A single value the setting's type does not accept.
    /// </summary>
    private static string ValueProblem(YamlNodeEntry value, Type type, YamlException ex)
    {
        string text = value.Text ?? "";
        Type target = Nullable.GetUnderlyingType(type) ?? type;

        if (target.IsEnum)
        {
            string names = string.Join(", ", Enum.GetNames(target).Select(name => name.ToLowerInvariant()));
            return $"'{text}' is not a valid value for {value.Path}. Use one of: {names}.";
        }

        if (target == typeof(int) || target == typeof(long))
        {
            return Innermost(ex) is OverflowException
                ? $"'{text}' is too large for {value.Path}."
                : $"'{text}' is not a whole number, which {value.Path} needs.";
        }

        if (target == typeof(double))
        {
            return $"'{text}' is not a number, which {value.Path} needs.";
        }

        if (target == typeof(bool))
        {
            return $"'{text}' is not true or false, which {value.Path} needs.";
        }

        if (target == typeof(Guid))
        {
            return $"'{text}' is not a UUID, which {value.Path} needs (for example 123e4567-e89b-12d3-a456-426614174000).";
        }

        if (target == typeof(IPAddress))
        {
            return $"'{text}' is not an IP address, which {value.Path} needs.";
        }

        return $"Invalid value for {value.Path}: {Innermost(ex).Message}";
    }

    /// <summary>
    /// Resolves a key path to the type of the setting behind it, following the camelCase
    /// names the deserializer uses and stepping into a list's items for <c>[i]</c>. Null when
    /// the path is not a setting.
    /// </summary>
    private static Type? SettingType(string path)
    {
        Type current = typeof(AeromuxConfig);
        foreach (string segment in path.Split('.'))
        {
            Match match = IndexedSegment().Match(segment);
            string name = match.Groups["name"].Value;

            PropertyInfo? property = Settings(current)
                .FirstOrDefault(p => CamelCaseNamingConvention.Instance.Apply(p.Name) == name);
            if (property is null)
            {
                return null;
            }

            current = property.PropertyType;
            foreach (Capture _ in match.Groups["index"].Captures)
            {
                if (ListItemType(current) is not Type item)
                {
                    return null;
                }

                current = item;
            }
        }

        return current;
    }

    private static List<string> SettingNames(Type section) =>
        Settings(section).Select(p => CamelCaseNamingConvention.Instance.Apply(p.Name)).ToList();

    /// <summary>
    /// The properties the deserializer writes, in declaration order, so the first of two
    /// equally close suggestions is the one listed first in the class.
    /// </summary>
    private static IEnumerable<PropertyInfo> Settings(Type section) =>
        section.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite)
            .OrderBy(p => p.MetadataToken);

    private static SettingShape Shape(Type type)
    {
        Type target = Nullable.GetUnderlyingType(type) ?? type;
        if (ListItemType(target) is not null)
        {
            return SettingShape.List;
        }

        return target.IsClass && target != typeof(string) && target != typeof(IPAddress)
            ? SettingShape.Section
            : SettingShape.Value;
    }

    private static Type? ListItemType(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)
            ? type.GetGenericArguments()[0]
            : null;

    private static int EditDistance(string a, string b)
    {
        int[] previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (int i = 1; i <= a.Length; i++)
        {
            int[] current = new int[b.Length + 1];
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int substitution = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + substitution);
            }

            previous = current;
        }

        return previous[b.Length];
    }

    private static int? FirstTabIndentedLine(string yaml)
    {
        string[] lines = yaml.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string indentation = lines[i][..(lines[i].Length - lines[i].TrimStart(' ', '\t').Length)];
            if (indentation.Contains('\t', StringComparison.Ordinal))
            {
                return i + 1;
            }
        }

        return null;
    }

    private static Exception Innermost(Exception ex)
    {
        while (ex.InnerException is not null)
        {
            ex = ex.InnerException;
        }

        return ex;
    }

    /// <summary>
    /// YamlDotNet starts its messages with the position, "(Line: 2, Col: 10, Idx: 18) -
    /// (Line: 2, Col: 14, Idx: 22): ". The position is reported separately, so it goes.
    /// </summary>
    private static string WithoutPosition(string message) => PositionPrefix().Replace(message, "");

    private static ConfigurationException At(
        string filePath, Mark start, string? keyPath, string problem, Exception? cause = null)
    {
        int line = (int)start.Line;
        int column = (int)start.Column;
        return new ConfigurationException(filePath, Located(filePath, line, column, problem), cause, line, column, keyPath);
    }

    private static string Located(string filePath, int line, int column, string problem) =>
        $"Invalid configuration in {filePath}, line {line}, column {column}:\n{problem}";

    [GeneratedRegex(@"^(?<name>[^\[]*)(?:\[(?<index>\d+)\])*$")]
    private static partial Regex IndexedSegment();

    [GeneratedRegex(@"^\(Line: \d+, Col: \d+, Idx: \d+\) - \(Line: \d+, Col: \d+, Idx: \d+\): ")]
    private static partial Regex PositionPrefix();

    /// <summary>
    /// What a setting holds, as the YAML has to write it.
    /// </summary>
    private enum SettingShape
    {
        Value,
        List,
        Section
    }
}
