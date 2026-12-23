using FormDesigner.DesignerSystem.Metadata;
using FormDesigner.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

// A selection belongs to the source control ID, including before its first ACK.
// Store only a member name in the existing undo snapshot, never a runtime object.
internal sealed record AxamlGridItemsSource(string? Path, string Notice, IReadOnlyList<AxamlRowCollection> Choices)
{
    internal const string Key = "@Axaml.DataGrid.ItemsSource";

    internal static AxamlGridItemsSource Inspect(AxamlElementSyntax grid, AxamlTypeRecognition? recognition)
    {
        static AxamlGridItemsSource Locked(string reason) => new(null, reason, Array.Empty<AxamlRowCollection>());
        if (grid.Attributes.Any(a => a.Name != "ItemsSource" && !a.Name.StartsWith("xmlns:", StringComparison.Ordinal) &&
                (AxamlSyntaxDocument.GetLocalName(a.Name) == "ItemsSource" || a.Name.EndsWith(".ItemsSource", StringComparison.Ordinal))) ||
            grid.Children.Any(c => c.LocalName.EndsWith(".ItemsSource", StringComparison.Ordinal)))
            return Locked("ItemsSource уже задан в разметке. Измените его в AXAML.");
        if (AxamlControlMetadata.HasSourceValue(grid, "SelectedItem") ||
            AxamlControlMetadata.HasSourceValue(grid, "SelectedIndex") ||
            AxamlControlMetadata.HasSourceValue(grid, "RowDetailsTemplate"))
            return Locked("Смена источника может затронуть выбор или шаблон строки. Проверьте их в AXAML.");

        string? path = null;
        if (grid.FindAttribute("ItemsSource") is { } attr)
        {
            if (!TrySource(attr.Value, out var binding))
                return Locked("Выражение ItemsSource защищено. Измените его в AXAML.");
            path = binding.Path;
        }
        var choices = recognition?.DataGridCollections(grid) ?? Array.Empty<AxamlRowCollection>();
        if (choices.Count == 0)
            return Locked("Нет подтверждённых коллекций. Проверьте x:DataType и сборку проекта.");
        if (path != null && !choices.Any(c => c.Name == path))
            return Locked("Коллекция ItemsSource не подтверждена метаданными. Исходная привязка сохранена.");
        return new(path, "", choices);
    }

    private static bool TrySource(string value, out BindingEditorValue binding) =>
        AxamlStyleValues.TrySimpleColumnBinding(value, out binding) && binding.Mode is "Default" or "OneWay" &&
        IsMember(binding.Path);

    private static bool IsMember(string name) => name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') &&
        PropertyExpressions.TryBinding(new(name), out _, out _);

    internal static void Set(DesignerControlFileModel control, AxamlSourceReference reference, string name)
    {
        var properties = control.CustomProperties;
        properties.RemoveAll(p => p.Key == Key);
        if (reference.OriginalGridItemsSource is { } original && TrySource(original, out var binding) && binding.Path == name)
            return;
        properties.Add(new() { Key = Key, ValueJson = JsonSerializer.Serialize(name) });
    }

    internal static void AppendEdit(string source, AxamlSourceReference reference, DesignControlModel control,
        ICollection<AxamlTextEdit> edits, List<(string Name, string Value)> additions)
    {
        var attribute = reference.Element.FindAttribute("ItemsSource");
        var original = reference.OriginalGridItemsSource;
        var target = original;
        if (control.CustomProperties.FirstOrDefault(p => p.Key == Key) is { } selection)
        {
            var mode = "Default";
            if (original != null)
            {
                if (!TrySource(original, out var binding)) throw new InvalidOperationException("Исходный ItemsSource защищён.");
                mode = binding.Mode;
            }
            if (JsonSerializer.Deserialize<string>(selection.ValueJson) is not { } path || !IsMember(path) ||
                !AxamlStyleValues.TryEditColumnBinding(original ?? "", path, mode, out target))
                throw new InvalidOperationException("Недопустимый путь к коллекции DataGrid.");
        }
        if (target == attribute?.Value) return;
        if (attribute == null)
        {
            if (target != null) additions.Add(("ItemsSource", target));
            return;
        }
        if (target != null)
        {
            edits.Add(new(attribute.ValueSpan.Start, attribute.ValueSpan.Length, target));
            return;
        }
        // Only remove the one leading space and the attribute emitted by this writer.
        var span = attribute.FullSpan;
        if (span.Start == 0 || !TrySource(attribute.Value, out var generated) ||
            !source.AsSpan(span.Start - 1, span.Length + 1).SequenceEqual($" ItemsSource=\"{{Binding Path={generated.Path}}}\""))
            throw new InvalidOperationException("Изменилась запись добавленного ItemsSource.");
        edits.Add(new(span.Start - 1, span.Length + 1, ""));
    }
}
