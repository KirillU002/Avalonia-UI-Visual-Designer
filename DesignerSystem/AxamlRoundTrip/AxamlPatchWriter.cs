using FormDesigner.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

/// <summary>
/// Produces minimal source edits for the subset imported by AxamlImportService.
/// It never serializes a complete document and treats unsupported syntax as opaque text.
/// </summary>
public sealed partial class AxamlPatchWriter
{
    public AxamlPatchResult CreatePatch(
        AxamlRoundTripDocument roundTripDocument,
        DesignerDocumentFileModel document,
        string? currentSourceText = null,
        Func<DesignerControlFileModel, string, string>? fragmentFactory = null)
    {
        ArgumentNullException.ThrowIfNull(roundTripDocument);
        ArgumentNullException.ThrowIfNull(document);

        var diagnostics = new List<AxamlRoundTripDiagnostic>();
        var source = roundTripDocument.OriginalText;
        if (currentSourceText is not null && roundTripDocument.HasExternalChanges(currentSourceText))
        {
            diagnostics.Add(new AxamlRoundTripDiagnostic("AXAML_EXTERNAL_CHANGE_DETECTED", AxamlDiagnosticSeverity.Warning, "checksum does not match imported source"));
            return AxamlPatchResult.ExternalChange(source, diagnostics);
        }

        if (!roundTripDocument.CapabilityReport.CanSafelyPatch)
        {
            diagnostics.Add(new AxamlRoundTripDiagnostic("AXAML_PATCH_BLOCKED", AxamlDiagnosticSeverity.Warning, $"capability={roundTripDocument.CapabilityReport.Level}"));
            return AxamlPatchResult.Unsafe(source, diagnostics);
        }

        if (NeedsStructuralPatch(roundTripDocument, document))
            return CreateStructuralPatch(roundTripDocument, document, fragmentFactory);

        var currentById = document.Controls
            .Where(control => !string.IsNullOrWhiteSpace(control.Id))
            .ToDictionary(control => control.Id, StringComparer.Ordinal);
        var edits = new List<AxamlTextEdit>();
        var referencedIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var reference in roundTripDocument.SourceMap.Controls)
        {
            referencedIds.Add(reference.ControlId);
            if (!currentById.TryGetValue(reference.ControlId, out var fileControl))
            {
                if (roundTripDocument.SourceMap.Controls.Any(r => r != reference && currentById.ContainsKey(r.ControlId)
                    && r.Element.ElementSpan.Start > reference.Element.ElementSpan.Start && r.Element.ElementSpan.End <= reference.Element.ElementSpan.End))
                {
                    diagnostics.Add(new("AXAML_PATCH_BLOCKED", AxamlDiagnosticSeverity.Warning, "reason=DeletionWouldRemoveRetainedChild"));
                    return AxamlPatchResult.Unsafe(source, diagnostics);
                }
                if (AxamlImportStructureReport.Descendants(reference.Element).Skip(1).Any(e =>
                    roundTripDocument.CapabilityReport.Elements.Any(c => c.Element == e && c.Mode == AxamlElementCapabilityMode.Opaque)))
                {
                    diagnostics.Add(new("AXAML_PATCH_BLOCKED", AxamlDiagnosticSeverity.Warning, "reason=DeletionContainsPreservedSubtree"));
                    return AxamlPatchResult.Unsafe(source, diagnostics);
                }
                if (roundTripDocument.SourceMap.Controls.Any(r => r != reference && !currentById.ContainsKey(r.ControlId)
                    && r.Element.ElementSpan.Start < reference.Element.ElementSpan.Start && r.Element.ElementSpan.End >= reference.Element.ElementSpan.End))
                    continue;
                edits.Add(new AxamlTextEdit(reference.Element.ElementSpan.Start, reference.Element.ElementSpan.Length, string.Empty));
                continue;
            }

            var control = ToRuntimeModel(fileControl);
            if (AxamlRoundTripPropertyMap.PropertiesFor(reference.PropertyType).Any(p => reference.Capability.CanEditProperty(p.Key) && !ExpressionManaged(reference,control,p)
                && reference.SnapshotValues.TryGetValue(p.Key, out var before) && p.Read(control) != before
                && !p.TryWrite(new DesignControlModel { UsesSourceLayout = true }, p.Read(control))))
            {
                diagnostics.Add(new("AXAML_PATCH_BLOCKED", AxamlDiagnosticSeverity.Warning, "reason=InvalidPropertyValue"));
                return AxamlPatchResult.Unsafe(source, diagnostics);
            }
            if (fileControl.Type != reference.ControlType || (fileControl.ParentId ?? "") != (reference.ParentId ?? "")
                || reference.SnapshotValues.TryGetValue("@ChildLayoutMode", out var layout) && layout != fileControl.ChildLayoutMode
                || AxamlRoundTripPropertyMap.PropertiesFor(reference.PropertyType).Any(property =>
                    !reference.Capability.CanEditProperty(property.Key) && !ExpressionManaged(reference,control,property)
                    && reference.SnapshotValues.TryGetValue(property.Key, out var original) && property.Read(control) != original))
            {
                diagnostics.Add(new("AXAML_PATCH_BLOCKED", AxamlDiagnosticSeverity.Warning, $"element={control.Name}; reason=OpaquePropertyOrHierarchyChange"));
                return AxamlPatchResult.Unsafe(source, diagnostics);
            }
            // A new x:Null literal requires the matching namespace in the original scope.
            // Do not generate an undefined prefix or regenerate the user's document.
            var addsNull = AxamlRoundTripPropertyMap.PropertiesFor(reference.PropertyType).Any(p =>
                !IsMetadataReset(p, reference, control) && p.Read(control) == "{x:Null}" && reference.SnapshotValues.TryGetValue(p.Key, out var beforeNull)
                    && (beforeNull != "{x:Null}" || AddsMetadataLocal(p, reference, control)));
            if (addsNull)
            {
                var scope = reference.Element;
                string? xNamespace = null;
                while (scope is not null)
                {
                    if (scope.FindAttribute("xmlns:x") is { } declaration) { xNamespace = declaration.Value; break; }
                    scope = scope.Parent;
                }
                if (xNamespace != "http://schemas.microsoft.com/winfx/2006/xaml")
                {
                    diagnostics.Add(new("AXAML_PATCH_BLOCKED", AxamlDiagnosticSeverity.Warning, "reason=NullNamespaceUnavailable; declare xmlns:x before using null"));
                    return AxamlPatchResult.Unsafe(source, diagnostics);
                }
            }
            try { AppendPropertyEdits(source, reference, control, edits); }
            catch (InvalidOperationException error)
            {
                diagnostics.Add(new("AXAML_EXPRESSION_PATCH_BLOCKED",AxamlDiagnosticSeverity.Warning,error.Message));
                return AxamlPatchResult.Unsafe(source,diagnostics);
            }
        }

        foreach (var siblings in roundTripDocument.SourceMap.Controls.GroupBy(r => r.ParentId ?? ""))
        {
            // StackOrder has layout semantics only in ordered panels, not in Canvas/Grid.
            if (!roundTripDocument.SourceMap.TryGet(siblings.Key, out var parent)
                || !(parent.Element.LocalName is "StackPanel" or "DockPanel" or "WrapPanel"
                    || AxamlControlMetadata.Find(parent.Element.LocalName)?.ContainerKind == AxamlContainerKind.Items)) continue;
            var surviving = siblings.Where(r => currentById.ContainsKey(r.ControlId)).OrderBy(r => r.Element.ElementSpan.Start).ToList();
            if (!surviving.Select(r => r.ControlId).SequenceEqual(surviving.OrderBy(r => currentById[r.ControlId].StackOrder).Select(r => r.ControlId)))
            {
                diagnostics.Add(new("AXAML_PATCH_BLOCKED", AxamlDiagnosticSeverity.Warning, "reason=SourceOrderChangeNotSupported"));
                return AxamlPatchResult.Unsafe(source, diagnostics);
            }
        }

        var addedControls = document.Controls.Where(control => !referencedIds.Contains(control.Id)).ToList();
        if (addedControls.Count > 0)
        {
            if (!roundTripDocument.SourceMap.CanInsertControls || addedControls.Any(c =>
                !AxamlRoundTripPropertyMap.CanInsertControl(c.Type) || !string.IsNullOrEmpty(c.ParentId)))
            {
                diagnostics.Add(new("AXAML_PATCH_BLOCKED", AxamlDiagnosticSeverity.Warning, "reason=NoSafeInsertionTargetOrUnsupportedControl"));
                return AxamlPatchResult.Unsafe(source, diagnostics);
            }
            AppendNewControlInsert(source, roundTripDocument, addedControls, edits);
        }

        var namespacePlan = new AxamlInsertionNamespaces(roundTripDocument);
        try
        {
            foreach (var edit in AxamlStyleValues.Edits(roundTripDocument, document, null, namespacePlan))
            {
                // A new owner attribute and expansion of its '/>' share one
                // offset. The VS text buffer requires one edit at this point.
                var insertion = edit.Length > 0 && source[edit.Start] is '/' or '>'
                    ? edits.FindIndex(e => e.Start == edit.Start && e.Length == 0) : -1;
                if (insertion < 0) edits.Add(edit);
                else edits[insertion] = edit with { NewText = edits[insertion].NewText + edit.NewText };
            }
            namespacePlan.CompleteScalarEdits(edits);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or System.Xml.XmlException or OverflowException)
        {
            diagnostics.Add(new("AXAML_STYLE_PATCH_BLOCKED",AxamlDiagnosticSeverity.Warning,ex.Message));
            return AxamlPatchResult.Unsafe(source,diagnostics);
        }
        if (HasOverlaps(edits))
        {
            diagnostics.Add(new AxamlRoundTripDiagnostic("AXAML_PATCH_BLOCKED", AxamlDiagnosticSeverity.Error, "generated edits overlap"));
            return AxamlPatchResult.Unsafe(source, diagnostics);
        }

        var patched = ApplyEdits(source, edits);
        if(roundTripDocument.SourceMap.Controls.Any(r=>r.ExpressionValues.Count>0)
            ||document.Controls.Any(c=>c.CustomProperties.Any(p=>p.Key.StartsWith(FormDesigner.DesignerSystem.Metadata.PropertyExpressions.Prefix,StringComparison.Ordinal))))
        {
            try
            {
                using var reader=System.Xml.XmlReader.Create(new System.IO.StringReader(patched),new System.Xml.XmlReaderSettings
                    { DtdProcessing=System.Xml.DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=16*1024*1024 });
                while(reader.Read()){}
            }
            catch(System.Xml.XmlException error)
            {diagnostics.Add(new("AXAML_EXPRESSION_XML_BLOCKED",AxamlDiagnosticSeverity.Warning,error.Message));return AxamlPatchResult.Unsafe(source,diagnostics);}
        }
        diagnostics.Add(new AxamlRoundTripDiagnostic("AXAML_PATCH_CREATED", AxamlDiagnosticSeverity.Information, $"edits count={edits.Count}"));
        var result = AxamlPatchResult.Success(patched, edits.OrderBy(edit => edit.Start).ToList(), diagnostics);
        result.GeneratedNamespaces = namespacePlan.Added;
        if (result.HasChanges && roundTripDocument.InsertionUndo is { } history &&
            result.Edits.All(edit => roundTripDocument.SourceMap.Controls.Any(r => r.IsInsertedDataGrid &&
                r.Element.ElementSpan.Start < edit.Start && edit.End <= r.Element.ElementSpan.End)))
            result.InsertionUndo = history.Rebase(result.Edits);
        return result;
    }

    public static string ApplyEdits(string source, IEnumerable<AxamlTextEdit> edits)
    {
        var result = source;
        foreach (var edit in edits.OrderByDescending(edit => edit.Start))
        {
            if (edit.Start < 0 || edit.Length < 0 || edit.End > result.Length)
                throw new ArgumentOutOfRangeException(nameof(edits), "AXAML patch is outside source bounds.");
            result = result.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
        }

        return result;
    }

    private static void AppendPropertyEdits(string source, AxamlSourceReference reference, DesignControlModel current, ICollection<AxamlTextEdit> edits, bool skipPlacement = false)
    {
        var additions = new List<(string Name, string Value)>();
        if (reference.PropertyType == "DataGrid")
            AxamlGridItemsSource.AppendEdit(source, reference, current, edits, additions);
        AppendExpressionEdits(reference,current,edits,additions);
        foreach (var property in AxamlRoundTripPropertyMap.PropertiesFor(reference.PropertyType))
        {
            if (ExpressionManaged(reference,current,property)
                || skipPlacement && Placement(property.Key) || !reference.Capability.CanEditProperty(property.Key))
                continue;

            if (IsMetadataReset(property, reference, current))
            {
                var span = reference.PropertyElements.TryGetValue(property.Key, out var resetElement)
                    ? resetElement.Element.ElementSpan : property.ResolveExistingAttribute(reference.Element)!.FullSpan;
                edits.Add(new AxamlTextEdit(span.Start, span.Length, string.Empty));
                continue;
            }
            var currentValue = property.Read(current);
            if (!reference.SnapshotValues.TryGetValue(property.Key, out var originalValue)
                || string.Equals(currentValue, originalValue, StringComparison.Ordinal) && !AddsMetadataLocal(property, reference, current))
                continue;

            var attribute = property.ResolveExistingAttribute(reference.Element);
            if (attribute is not null && reference.GridEditOrigins?.TryGetValue(property.Key, out var origin) == true
                && currentValue == origin.Value)
            {
                if (origin.RawAttributeValue is { } raw)
                    edits.Add(new AxamlTextEdit(attribute.ValueSpan.Start, attribute.ValueSpan.Length, raw));
                else
                {
                    // This writer added exactly one leading space with the attribute.
                    var span = attribute.FullSpan;
                    var start = span.Start > 0 && source[span.Start - 1] == ' ' ? span.Start - 1 : span.Start;
                    edits.Add(new AxamlTextEdit(start, span.End - start, string.Empty));
                }
                continue;
            }
            if (reference.PropertyElements.TryGetValue(property.Key, out var scalar) && scalar.ValueSpan is { } valueSpan)
                edits.Add(new AxamlTextEdit(valueSpan.Start, valueSpan.Length, EscapeAttributeValue(currentValue)));
            else if (attribute is not null)
                edits.Add(new AxamlTextEdit(attribute.ValueSpan.Start, attribute.ValueSpan.Length, EscapeAttributeValue(currentValue, attribute.Quote)));
            else
                additions.Add((property.PreferredAttributeName, currentValue));
        }

        if (additions.Count == 0)
            return;

        var insertion = reference.Element.IsSelfClosing
            ? reference.Element.OpeningTagSpan.End - 2
            : reference.Element.OpeningTagSpan.End - 1;
        var addedText = string.Concat(additions.Select(item => $" {item.Name}=\"{EscapeAttributeValue(item.Value)}\""));
        edits.Add(new AxamlTextEdit(insertion, 0, addedText));
    }

    private static bool IsMetadataReset(AxamlRoundTripProperty property, AxamlSourceReference reference, DesignControlModel current) =>
        property.Metadata is not null && reference.Capability.CanEditProperty(property.Key)
        && (property.ResolveExistingAttribute(reference.Element) is not null || reference.PropertyElements.ContainsKey(property.Key))
        && !current.CustomProperties.Any(p => p.Key == property.Key);

    private static bool AddsMetadataLocal(AxamlRoundTripProperty property, AxamlSourceReference reference, DesignControlModel current) =>
        property.Metadata is not null && current.CustomProperties.Any(p => p.Key == property.Key)
        && reference.Capability.CanEditProperty(property.Key) && property.ResolveExistingAttribute(reference.Element) is null
        && !reference.PropertyElements.ContainsKey(property.Key);

    private static void AppendNewControlInsert(
        string source,
        AxamlRoundTripDocument roundTripDocument,
        IReadOnlyList<DesignerControlFileModel> controls,
        ICollection<AxamlTextEdit> edits)
    {
        var canvas = roundTripDocument.SourceMap.CanvasElement;
        if (canvas is null || !roundTripDocument.SourceMap.CanInsertControls)
            throw new InvalidOperationException("Cannot insert a control into a self-closing Canvas.");

        var canvasIndent = AxamlSyntaxDocument.GetLineIndent(source, canvas.OpeningTagSpan.Start);
        var childIndent = canvas.Children.Count > 0
            ? AxamlSyntaxDocument.GetLineIndent(source, canvas.Children[0].OpeningTagSpan.Start)
            : canvasIndent + roundTripDocument.Syntax.IndentUnit;
        var insertion = AxamlSyntaxDocument.GetLineStart(source, canvas.EndTagSpan.Start);
        if (!string.IsNullOrWhiteSpace(source[insertion..canvas.EndTagSpan.Start]))
            insertion = canvas.EndTagSpan.Start;
        var fragments = controls.Select(control => CreateFragment(
            control,
            roundTripDocument.Syntax.NewLine,
            childIndent,
            childIndent + roundTripDocument.Syntax.IndentUnit,
            canvas.Parent?.FindAttribute("xmlns:x") is not null));
        var text = string.Join(roundTripDocument.Syntax.NewLine, fragments) + roundTripDocument.Syntax.NewLine;
        edits.Add(new AxamlTextEdit(insertion, 0, text));
    }

    private static string CreateFragment(
        DesignerControlFileModel fileControl,
        string newLine,
        string elementIndent,
        string attributeIndent,
        bool supportsXName)
    {
        var control = ToRuntimeModel(fileControl);
        var attributes = new List<(string Name, string Value)>
        {
            (supportsXName ? "x:Name" : "Name", control.Name),
            ("Width", control.Width.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
            ("Height", control.Height.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
            ("Canvas.Left", control.X.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
            ("Canvas.Top", control.Y.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture))
        };

        // A newly inserted node must carry its supported template values in the first patch.
        // Otherwise reimport after ACK sees them as unsent changes and creates a phantom patch.
        var defaults = AxamlImportService.CreateSourceControlDefaults(control.Type);
        foreach (var property in AxamlRoundTripPropertyMap.PropertiesFor(control.Type))
        {
            if (property.Key is "Name" or "Width" or "Height" or "Canvas.Left" or "Canvas.Top"
                or "GridRow" or "GridColumn" or "GridRowSpan" or "GridColumnSpan") continue;
            var value = property.Read(control);
            if (property.Key == "Text" || value != property.Read(defaults))
                attributes.Add((property.PreferredAttributeName, value));
        }

        var body = string.Join(newLine, attributes.Select(attribute => attributeIndent + attribute.Name + "=\"" + EscapeAttributeValue(attribute.Value) + "\""));
        return elementIndent + "<" + control.Type + newLine + body + " />";
    }

    private static bool HasOverlaps(IEnumerable<AxamlTextEdit> edits)
    {
        var previousEnd = -1;
        foreach (var edit in edits.OrderBy(edit => edit.Start).ThenBy(edit => edit.Length))
        {
            if (edit.Start < previousEnd)
                return true;
            previousEnd = Math.Max(previousEnd, edit.End);
        }

        return false;
    }

    private static string EscapeAttributeValue(string value, char quote = '"') =>
        (value ?? string.Empty).Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace(quote.ToString(), quote == '\'' ? "&apos;" : "&quot;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    private static DesignControlModel ToRuntimeModel(DesignerControlFileModel control)
    {
        var model = new DesignControlModel
        {
        UsesSourceLayout = true,
        Id = control.Id,
        Type = control.Type,
        ParentId = control.ParentId,
        GridRow = control.GridRow, GridColumn = control.GridColumn,
        GridRowSpan = control.GridRowSpan, GridColumnSpan = control.GridColumnSpan,
        GridRowDefinitions = control.GridRowDefinitions, GridColumnDefinitions = control.GridColumnDefinitions,
        LayoutOrientation = control.LayoutOrientation, LayoutSpacing = control.LayoutSpacing,
        Name = control.Name,
        Text = control.Text,
        PlaceholderText = control.PlaceholderText,
        Background = control.Background,
        Foreground = control.Foreground,
        BorderBrush = control.BorderBrush,
        BorderThickness = control.BorderThickness,
        CornerRadius = control.CornerRadius,
        FontFamily = control.FontFamily,
        FontSize = control.FontSize,
        FontWeight = control.FontWeight,
        Opacity = control.Opacity,
        Padding = control.Padding,
        Margin = control.Margin,
        HorizontalAlignment = control.HorizontalAlignment,
        VerticalAlignment = control.VerticalAlignment,
        IsVisible = control.IsVisible,
        X = control.X,
        Y = control.Y,
        Width = control.Width,
        Height = control.Height
        };
        foreach (var property in control.CustomProperties)
            model.CustomProperties.Add(new DesignPropertyValueModel { Key = property.Key, ValueJson = property.ValueJson });
        return model;
    }
}
