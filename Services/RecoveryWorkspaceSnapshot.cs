using FormDesigner.Models;
using System;
using System.Buffers;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace FormDesigner.Services;

// Capture the live graph on the dispatcher. History strings are immutable and can
// dwarf the rest of the project, so freeze their order without escaping them here.
internal sealed class RecoveryWorkspaceSnapshot
{
    private sealed record FormSnapshot(string Document, string Current, string Saved,
        ImmutableArray<string>? Undo, ImmutableArray<string>? Redo);

    private static readonly JsonSerializerOptions CaptureOptions = CreateCaptureOptions();
    private readonly JsonElement _workspace;
    private readonly ImmutableArray<FormSnapshot> _forms;

    private static JsonSerializerOptions CreateCaptureOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(type =>
        {
            if (type.Type != typeof(DesignerFormDocument)) return;
            foreach (var property in type.Properties)
                if (property.Name is nameof(DesignerFormDocument.Document)
                    or nameof(DesignerFormDocument.UndoSnapshots) or nameof(DesignerFormDocument.RedoSnapshots)
                    or nameof(DesignerFormDocument.CurrentSnapshot) or nameof(DesignerFormDocument.SavedSnapshot))
                    property.Get = static _ => null; // Keep the original position in the JSON object.
        });
        return new JsonSerializerOptions { TypeInfoResolver = resolver };
    }

    internal RecoveryWorkspaceSnapshot(WorkspaceModel source, JsonSerializerOptions documentOptions)
    {
        _workspace = JsonSerializer.SerializeToElement(source, CaptureOptions);
        // Even inactive forms can differ from their history. Freeze each actual
        // document independently and build its JSON tree on the worker.
        _forms = source.Project.Forms.Select(form => new FormSnapshot(
            CaptureDocument(form.Document, form.CurrentSnapshot, documentOptions), form.CurrentSnapshot, form.SavedSnapshot,
            form.UndoSnapshots?.ToImmutableArray(), form.RedoSnapshots?.ToImmutableArray())).ToImmutableArray();
    }

    // Direct model edits need not advance the session revision. Compare the actual
    // serialized content before reusing a large immutable snapshot on the UI thread.
    internal static string CaptureDocument(DesignerDocumentFileModel document, string? current, JsonSerializerOptions options)
    {
        if (current is not { Length: >= 42_500 }) // Compare only large object heap candidates.
            return JsonSerializer.Serialize(document, options);
        var comparison = new SnapshotComparison(current);
        using (var writer = new Utf8JsonWriter(comparison, new JsonWriterOptions
               { Indented = options.WriteIndented, Encoder = options.Encoder }))
            JsonSerializer.Serialize(writer, document, options);
        return comparison.IsMatch ? current : JsonSerializer.Serialize(document, options);
    }

    private sealed class SnapshotComparison : IBufferWriter<byte>
    {
        private readonly string _current;
        private byte[] _buffer = new byte[16 * 1024];
        private int _matched;

        public SnapshotComparison(string current) => _current = current;
        public bool IsMatch => _matched == _current.Length;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            if (_buffer.Length < sizeHint) _buffer = new byte[sizeHint];
            return _buffer;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public void Advance(int count)
        {
            if (_matched < 0) return;
            // The default JSON encoder escapes non-ASCII. Anything else falls
            // back to the regular serializer, including a different length.
            if (count > _current.Length - _matched ||
                !Ascii.Equals(_buffer.AsSpan(0, count), _current.AsSpan(_matched, count)))
                _matched = -1;
            else
                _matched += count;
        }
    }

    internal void WriteTo(IBufferWriter<byte> destination, JsonSerializerOptions options)
    {
        var root = JsonObject.Create(_workspace)!;
        var forms = root[nameof(WorkspaceModel.Project)]![nameof(DesignerProjectModel.Forms)]!.AsArray();
        for (int i = 0; i < forms.Count; i++)
        {
            var form = forms[i]!;
            var snapshot = _forms[i];
            form[nameof(DesignerFormDocument.Document)] = JsonNode.Parse(snapshot.Document);
            form[nameof(DesignerFormDocument.CurrentSnapshot)] = snapshot.Current;
            form[nameof(DesignerFormDocument.SavedSnapshot)] = snapshot.Saved;
            form[nameof(DesignerFormDocument.UndoSnapshots)] = JsonValue.Create(snapshot.Undo);
            form[nameof(DesignerFormDocument.RedoSnapshots)] = JsonValue.Create(snapshot.Redo);
        }
        using var writer = new Utf8JsonWriter(destination, new JsonWriterOptions { Indented = options.WriteIndented });
        root.WriteTo(writer, options);
    }
}
