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

using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Aeromux.Infrastructure.Configuration;

/// <summary>
/// The shape of a node in the YAML text.
/// </summary>
internal enum YamlNodeKind
{
    /// <summary>A single value.</summary>
    Scalar,

    /// <summary>A list.</summary>
    Sequence,

    /// <summary>A section with keys.</summary>
    Mapping,

    /// <summary>A reference to an anchor.</summary>
    Alias
}

/// <summary>
/// A key or a value in the YAML text, with the key path it belongs to.
/// </summary>
/// <param name="Path">The key path, such as <c>logging.level</c> or <c>sdrSources[0]</c>.</param>
/// <param name="ParentPath">The path of the mapping holding the key; empty at the top.</param>
/// <param name="IsKey">Whether the node is the key itself rather than its value.</param>
/// <param name="Kind">The node's shape.</param>
/// <param name="Text">The text of a scalar, without quotes; otherwise null.</param>
internal sealed record YamlNodeEntry(string Path, string ParentPath, bool IsKey, YamlNodeKind Kind, string? Text);

/// <summary>
/// Indexes the first document of a YAML text by the position where each key and value
/// starts, and collects the key paths it writes. YamlDotNet reports a deserialization error
/// at the start of the node it failed on, so the position finds the key or value, and with
/// it the setting, the error is about. Built from parser events rather than the
/// representation model, which keeps a mapping's keys in a dictionary and so cannot hold the
/// position of a duplicate key.
/// </summary>
internal sealed class YamlDocumentIndex
{
    private readonly Dictionary<(long Line, long Column), List<YamlNodeEntry>> _entries = [];
    private readonly HashSet<string> _keyPaths = new(StringComparer.Ordinal);

    private YamlDocumentIndex()
    {
    }

    /// <summary>
    /// Gets every mapping key path the document writes, sections included (see
    /// <c>ConfigurationOrigin</c>). Mapping items of a sequence are recorded as
    /// <c>path[i]</c>; a sequence of scalars stays a single path.
    /// </summary>
    public IReadOnlySet<string> KeyPaths => _keyPaths;

    /// <summary>
    /// Gets the first key in the document that a mapping writes twice, with its position,
    /// or null when every key is unique.
    /// </summary>
    public (YamlNodeEntry Entry, Mark Start)? FirstDuplicateKey { get; private set; }

    /// <summary>
    /// Parses the text and indexes its first document.
    /// </summary>
    /// <param name="yaml">The YAML text.</param>
    /// <returns>The index.</returns>
    /// <exception cref="YamlException">The text is not valid YAML.</exception>
    public static YamlDocumentIndex Build(string yaml)
    {
        var index = new YamlDocumentIndex();
        var parser = new Parser(new StringReader(yaml));
        var frames = new Stack<Frame>();

        while (parser.MoveNext())
        {
            ParsingEvent current = parser.Current!;

            if (current is DocumentEnd)
            {
                // Only the first document is configuration, as for the deserializer
                break;
            }

            switch (current)
            {
                case MappingStart:
                    index.Node(frames, current.Start, YamlNodeKind.Mapping, text: null, out string mappingPath);
                    frames.Push(Frame.ForMapping(mappingPath));
                    break;

                case SequenceStart:
                    index.Node(frames, current.Start, YamlNodeKind.Sequence, text: null, out string sequencePath);
                    frames.Push(Frame.ForSequence(sequencePath));
                    break;

                case MappingEnd:
                case SequenceEnd:
                    frames.Pop();
                    break;

                case Scalar scalar:
                    index.Node(frames, current.Start, YamlNodeKind.Scalar, scalar.Value, out _);
                    break;

                case AnchorAlias:
                    index.Node(frames, current.Start, YamlNodeKind.Alias, text: null, out _);
                    break;
            }
        }

        return index;
    }

    /// <summary>
    /// Gets the keys and values that start at a position. A section's first key and the
    /// section's value start at the same place, so there can be more than one.
    /// </summary>
    /// <param name="start">The position, as YamlDotNet reports it.</param>
    /// <returns>The entries at the position, possibly none.</returns>
    public IReadOnlyList<YamlNodeEntry> At(Mark start) =>
        _entries.TryGetValue((start.Line, start.Column), out List<YamlNodeEntry>? entries) ? entries : [];

    /// <summary>
    /// Records a node as a key or a value, depending on where the parser is: a mapping
    /// alternates key and value, a sequence holds only values.
    /// </summary>
    private void Node(Stack<Frame> frames, Mark start, YamlNodeKind kind, string? text, out string path)
    {
        path = "";
        if (frames.Count == 0)
        {
            // The document's root node: not a setting itself
            return;
        }

        Frame frame = frames.Peek();
        if (frame.IsMapping && frame.ExpectingKey)
        {
            // Only scalar keys name settings; anything else is still consumed as the key
            string key = kind == YamlNodeKind.Scalar ? text ?? "" : "";
            path = frame.Path.Length == 0 ? key : $"{frame.Path}.{key}";
            var entry = new YamlNodeEntry(path, frame.Path, IsKey: true, kind, text);
            Add(start, entry);

            if (kind == YamlNodeKind.Scalar)
            {
                _keyPaths.Add(path);
                if (!frame.Keys.Add(key) && FirstDuplicateKey is null)
                {
                    FirstDuplicateKey = (entry, start);
                }
            }

            frame.CurrentKeyPath = path;
            frame.ExpectingKey = false;
            return;
        }

        if (frame.IsMapping)
        {
            path = frame.CurrentKeyPath;
            Add(start, new YamlNodeEntry(path, frame.Path, IsKey: false, kind, text));
            frame.ExpectingKey = true;
            return;
        }

        // A sequence item: mapping items are recorded as their own path, as the key paths of
        // the configuration origin do; scalar items stay part of the sequence's path
        path = $"{frame.Path}[{frame.NextIndex++}]";
        if (kind == YamlNodeKind.Mapping)
        {
            _keyPaths.Add(path);
        }

        Add(start, new YamlNodeEntry(path, frame.Path, IsKey: false, kind, text));
    }

    private void Add(Mark start, YamlNodeEntry entry)
    {
        (long, long) position = (start.Line, start.Column);
        if (!_entries.TryGetValue(position, out List<YamlNodeEntry>? list))
        {
            list = [];
            _entries[position] = list;
        }

        list.Add(entry);
    }

    /// <summary>
    /// A mapping or sequence the parser is inside of.
    /// </summary>
    private sealed class Frame
    {
        private Frame(string path, bool isMapping)
        {
            Path = path;
            IsMapping = isMapping;
        }

        public string Path { get; }

        public bool IsMapping { get; }

        public bool ExpectingKey { get; set; } = true;

        public string CurrentKeyPath { get; set; } = "";

        public HashSet<string> Keys { get; } = new(StringComparer.Ordinal);

        public int NextIndex { get; set; }

        public static Frame ForMapping(string path) => new(path, isMapping: true);

        public static Frame ForSequence(string path) => new(path, isMapping: false);
    }
}
