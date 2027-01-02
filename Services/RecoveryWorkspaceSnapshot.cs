using FormDesigner.Models;
using System.Buffers;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace FormDesigner.Services;

// Capture the live graph on the dispatcher. History strings are immutable and can
// dwarf the rest of the project, so freeze their order without escaping them here.
internal sealed class RecoveryWorkspaceSnapshot
{
    private sealed record History(string Current, string Saved,
        ImmutableArray<string>? Undo, ImmutableArray<string>? Redo);

    private static readonly JsonSerializerOptions CaptureOptions = CreateCaptureOptions();
    private readonly JsonElement _workspace;
    private readonly ImmutableArray<History> _history;

    private static JsonSerializerOptions CreateCaptureOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(type =>
        {
            if (type.Type != typeof(DesignerFormDocument)) return;
            foreach (var property in type.Properties)
                if (property.Name is nameof(DesignerFormDocument.UndoSnapshots) or nameof(DesignerFormDocument.RedoSnapshots)
                    or nameof(DesignerFormDocument.CurrentSnapshot) or nameof(DesignerFormDocument.SavedSnapshot))
                    property.Get = static _ => null; // Keep the original position in the JSON object.
        });
        return new JsonSerializerOptions { TypeInfoResolver = resolver };
    }

    internal RecoveryWorkspaceSnapshot(WorkspaceModel source)
    {
        _workspace = JsonSerializer.SerializeToElement(source, CaptureOptions);
        _history = source.Project.Forms.Select(form => new History(form.CurrentSnapshot, form.SavedSnapshot,
            form.UndoSnapshots?.ToImmutableArray(), form.RedoSnapshots?.ToImmutableArray())).ToImmutableArray();
    }

    internal void WriteTo(IBufferWriter<byte> destination, JsonSerializerOptions options)
    {
        var root = JsonObject.Create(_workspace)!;
        var forms = root[nameof(WorkspaceModel.Project)]![nameof(DesignerProjectModel.Forms)]!.AsArray();
        for (int i = 0; i < forms.Count; i++)
        {
            var form = forms[i]!;
            var history = _history[i];
            form[nameof(DesignerFormDocument.CurrentSnapshot)] = history.Current;
            form[nameof(DesignerFormDocument.SavedSnapshot)] = history.Saved;
            form[nameof(DesignerFormDocument.UndoSnapshots)] = JsonValue.Create(history.Undo);
            form[nameof(DesignerFormDocument.RedoSnapshots)] = JsonValue.Create(history.Redo);
        }
        using var writer = new Utf8JsonWriter(destination, new JsonWriterOptions { Indented = options.WriteIndented });
        root.WriteTo(writer, options);
    }
}
