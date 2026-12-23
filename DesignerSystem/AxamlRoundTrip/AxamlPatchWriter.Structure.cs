using FormDesigner.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

public sealed partial class AxamlPatchWriter
{
    internal static bool NeedsStructuralPatch(AxamlRoundTripDocument source, DesignerDocumentFileModel document)
    {
        var current=document.Controls.ToDictionary(c=>c.Id);
        if(source.SourceMap.Controls.Any(r=>!current.TryGetValue(r.ControlId,out var c)||(c.ParentId??"")!=(r.ParentId??""))
            ||current.Keys.Any(id=>!source.SourceMap.ByControlId.ContainsKey(id)))return true;
        return source.SourceMap.Controls.GroupBy(r=>r.ParentId??"").Any(g=>!g.OrderBy(r=>r.Element.ElementSpan.Start).Select(r=>r.ControlId)
            .SequenceEqual(g.OrderBy(r=>current[r.ControlId].StackOrder).Select(r=>r.ControlId)));
    }
    private sealed record StructuralEdit(int Start,int Length,Fragment Value) { public int End=>Start+Length; }
    private sealed record Fragment(string Text, Dictionary<string,int> Starts);
    private sealed record SourceEntry(string Text,AxamlSourceReference Reference,IReadOnlyDictionary<string,AxamlSourceReference> References);
    private static bool Placement(string key)=>key is "X" or "Y" or "Canvas.Left" or "Canvas.Top" or "GridRow" or "GridColumn" or "GridRowSpan" or "GridColumnSpan" or "DockPanel.Dock";

    private AxamlPatchResult CreateStructuralPatch(AxamlRoundTripDocument source,DesignerDocumentFileModel document,
        Func<DesignerControlFileModel,string,string>? factory)
    {
        using var stage=FormDesigner.Services.LayoutDropProfile.Stage("AXAML.StructuralPatch");
        try
        {
            var models=document.Controls.ToDictionary(c=>c.Id,StringComparer.Ordinal);
            var namespacePlan = new AxamlInsertionNamespaces(source);
            var entries=source.RemovedSources.ToDictionary(p=>p.Key,p=>new SourceEntry(p.Value.Text,p.Value.Reference,p.Value.References),StringComparer.Ordinal);
            foreach(var r in source.SourceMap.Controls)entries[r.ControlId]=new(source.OriginalText,r,source.SourceMap.ByControlId);
            var children=models.Values.ToLookup(c=>c.ParentId??"");
            var restoredColumns = new Dictionary<string, AxamlTextEdit>(StringComparer.Ordinal);
            var styleEdits = AxamlStyleValues.Edits(source, document, restoredColumns)
                .Select(e => new StructuralEdit(e.Start, e.Length, new(e.NewText, new()))).ToList();
            var sourceChildren=new Dictionary<IReadOnlyDictionary<string,AxamlSourceReference>,ILookup<string,AxamlSourceReference>>(ReferenceEqualityComparer.Instance);
            string[] Desired(string id)=>children[id].OrderBy(c=>c.StackOrder).Select(c=>c.Id).ToArray();
            var visited=new HashSet<string>();
            foreach(var c in models.Values)
            {
                var chain=new HashSet<string>{c.Id};var parent=c.ParentId??"";
                while(parent.Length>0){if(!models.TryGetValue(parent,out var p)||!chain.Add(parent))throw new InvalidOperationException("Неоднозначный ParentId или цикл.");parent=p.ParentId??"";}
            }
            SourceEntry? ParentEntry(string parent)=>entries.GetValueOrDefault(parent);
            AxamlElementSyntax? Destination(string parent)=>ParentEntry(parent)?.Reference.Element??(parent.Length==0?source.SourceMap.CanvasElement:null);
            Fragment Raw(SourceEntry entry,AxamlTextSpan span)=>new(entry.Text.Substring(span.Start,span.Length),entry.References.Values
                .Where(r=>models.ContainsKey(r.ControlId)&&r.Element.OpeningTagSpan.Start>=span.Start&&r.Element.OpeningTagSpan.Start<span.End)
                .ToDictionary(r=>r.ControlId,r=>r.Element.OpeningTagSpan.Start-span.Start));
            List<StructuralEdit> Plan(string parent,SourceEntry? entry,AxamlElementSyntax element)
            {
                var text=entry?.Text??source.OriginalText;
                var references=entry?.References??source.SourceMap.ByControlId;
                var edits=new List<StructuralEdit>();
                if(entry is not null)
                {
                    var reference=entry.Reference;var file=models[parent];var runtime=ToRuntimeModel(file);
                    var moved=(file.ParentId??"")!=(reference.ParentId??"");
                    if(file.Type!=reference.ControlType)throw new InvalidOperationException("Изменение типа существующего AXAML узла запрещено.");
                    if(reference.SnapshotValues.TryGetValue("@ChildLayoutMode",out var mode)&&mode!=file.ChildLayoutMode)throw new InvalidOperationException("Изменение layout semantics существующего узла запрещено.");
                    foreach(var p in AxamlRoundTripPropertyMap.PropertiesFor(reference.PropertyType))
                    {
                        if(moved&&Placement(p.Key)||ExpressionManaged(reference,runtime,p))continue;
                        if(reference.SnapshotValues.TryGetValue(p.Key,out var before)&&p.Read(runtime)!=before
                            &&(!reference.Capability.CanEditProperty(p.Key)||!p.TryWrite(new DesignControlModel{UsesSourceLayout=true},p.Read(runtime))))
                            throw new InvalidOperationException("Небезопасное значение свойства: "+p.Key);
                    }
                    var scalar=new List<AxamlTextEdit>();AppendPropertyEdits(text,reference,runtime,scalar,moved);
                    edits.AddRange(scalar.Select(e=>new StructuralEdit(e.Start,e.Length,new(e.NewText,new()))));
                    if(moved)AppendPlacement(edits,element,file,Destination(file.ParentId??""));
                    if (restoredColumns.Remove(parent, out var body))
                        edits.Add(new(body.Start, body.Length, new(body.NewText, new())));
                    // Pending edits inside DataGrid move with the owner's fragment.
                    // Applying them at the old offsets would overlap the reorder.
                    if (element.LocalName == "DataGrid" && ReferenceEquals(references, source.SourceMap.ByControlId))
                    {
                        for (var i = styleEdits.Count - 1; i >= 0; i--)
                        {
                            var edit = styleEdits[i];
                            if (edit.Start <= element.ElementSpan.Start || edit.End > element.ElementSpan.End) continue;
                            edits.Add(edit);
                            styleEdits.RemoveAt(i);
                        }
                    }
                }
                var host=AxamlStructuralPolicy.Host(element)??element;
                if(!sourceChildren.TryGetValue(references,out var indexed))sourceChildren[references]=indexed=references.Values.OrderBy(r=>r.Element.ElementSpan.Start).ToLookup(r=>r.ParentId??"");
                var original=indexed[parent].Where(r=>r.Element.ElementSpan.Start>=host.ContentStart
                    &&r.Element.ElementSpan.End<=host.ElementSpan.End).OrderBy(r=>r.Element.ElementSpan.Start).ToArray();
                var desired=Desired(parent);
                var changed=!original.Select(r=>r.ControlId).SequenceEqual(desired);
                if(changed)
                {
                    // Validate against the source owning this fragment, including restored subtrees.
                    var local=new AxamlRoundTripDocument("",AxamlSyntaxDocument.Parse(text),new AxamlSourceMap(parent.Length==0?element:null),source.CapabilityReport);
                    foreach(var r in references.Values)local.SourceMap.Add(r);
                    var cap=AxamlStructuralPolicy.Inspect(local,parent);
                    if(AxamlStructuralPolicy.IsCollection(element.LocalName))
                    {
                        if(!cap.CanEditCollection)throw new InvalidOperationException("Source коллекция управляется выражением или имеет неподдерживаемую структуру.");
                        var itemType=AxamlStructuralPolicy.CollectionItemType(element.LocalName);
                        if(desired.Any(id=>(entries.TryGetValue(id,out var item)?item.Reference.Element.LocalName:source.PendingTypes.GetValueOrDefault(id)??models[id].Type)!=itemType))
                            throw new InvalidOperationException("Source коллекция принимает только "+itemType+".");
                    }
                    else if (desired.Except(original.Select(r => r.ControlId)).Any(id =>
                        AxamlStructuralPolicy.IsCollectionChild(entries.TryGetValue(id, out var item) ? item.Reference.Element.LocalName
                            : source.PendingTypes.GetValueOrDefault(id) ?? models[id].Type)))
                        throw new InvalidOperationException("Элемент коллекции требует подходящий ItemsControl.");
                    var extraction=desired.SequenceEqual(original.Where(r=>desired.Contains(r.ControlId)).Select(r=>r.ControlId));
                    if(AxamlStructuralPolicy.IsSingleChildHost(element.LocalName) && desired.Length > 1 && !extraction)
                        throw new InvalidOperationException(element.LocalName + " принимает только один Child или Content.");
                    if(!cap.CanAddChild&&!extraction)throw new InvalidOperationException(element.LocalName+" (parent="+parent+"): "+cap.Reason);
                    foreach(var old in original.Where(r=>!models.ContainsKey(r.ControlId)))
                    {
                        if (old.IsInsertedDataGrid && document.StyleSourceValues?.ContainsKey(AxamlColumnOrder.HistoryKey(old.ControlId)) != true &&
                            source.StyleCatalog.ColumnOrders.TryGetValue(old.Element, out var columns) && columns.OwnsInsertedBody(old.Element))
                        {
                            // Undo can cross both column creation and owner insertion
                            // before the next ACK. Removing the owner subsumes its body.
                            styleEdits.RemoveAll(e => e.Start > old.Element.ElementSpan.Start && e.End <= old.Element.ElementSpan.End);
                            continue;
                        }
                        if(AxamlImportStructureReport.Descendants(old.Element).Any(e=>source.CapabilityReport.Elements.Any(c=>c.Element==e&&c.Mode==AxamlElementCapabilityMode.Opaque)))
                            throw new InvalidOperationException("Удаление содержит opaque subtree; требуется явное редактирование source.");
                    }
                }
                for(var i=0;i<original.Length;i++)
                {
                    var old=original[i];
                    if(i<desired.Length&&old.ControlId==desired[i])edits.AddRange(Plan(desired[i],entries[desired[i]],old.Element));
                    else
                    {
                        var fragment=i<desired.Length?Render(desired[i],element,host,AxamlSyntaxDocument.GetLineIndent(text,old.Element.ElementSpan.Start)):new Fragment("",new());
                        edits.Add(new(old.Element.ElementSpan.Start,old.Element.ElementSpan.Length,fragment));
                    }
                }
                if(desired.Length>original.Length)
                {
                    var nl=source.Syntax.NewLine;var indent=AxamlSyntaxDocument.GetLineIndent(text,element.OpeningTagSpan.Start);
                    var childIndent=original.Length>0?AxamlSyntaxDocument.GetLineIndent(text,original[0].Element.OpeningTagSpan.Start):indent+source.Syntax.IndentUnit;
                    var value=new StringBuilder();var anchors=new Dictionary<string,int>();
                    foreach(var id in desired.Skip(original.Length))
                    {
                        var f=Render(id,element,host,childIndent);value.Append(nl).Append(childIndent);
                        foreach(var a in f.Starts)anchors[a.Key]=value.Length+a.Value;
                        value.Append(f.Text);
                    }
                    if(host.IsSelfClosing)
                    {
                        value.Insert(0,">");foreach(var id in anchors.Keys.ToArray())anchors[id]++;
                        value.Append(nl).Append(indent).Append("</").Append(host.Name).Append('>');
                        edits.Add(new(host.OpeningTagSpan.End-2,2,new(value.ToString(),anchors)));
                    }
                    else
                    {
                        var at=host.EndTagSpan.Start;var line=AxamlSyntaxDocument.GetLineStart(text,at);
                        if(string.IsNullOrWhiteSpace(text[line..at])){at=line;value.Remove(0,nl.Length);foreach(var id in anchors.Keys.ToArray())anchors[id]-=nl.Length;}
                        value.Append(nl);edits.Add(new(at,0,new(value.ToString(),anchors)));
                    }
                }
                return edits;
            }
            Fragment Render(string id,AxamlElementSyntax destination,AxamlElementSyntax host,string targetIndent)
            {
                if(!visited.Add(id))throw new InvalidOperationException("Повторная структурная ссылка.");
                if(entries.TryGetValue(id,out var entry))
                {
                    var moved=(models[id].ParentId??"")!=(entry.Reference.ParentId??"");
                    if (moved && AxamlTypeRecognition.FrameworkType(entry.Reference.Element.NamespaceUri,
                        entry.Reference.Element.LocalName) == typeof(Avalonia.Controls.GridSplitter))
                        ValidateGridSplitterPlacement(entry.Reference.Element, destination, models[id]);
                    var span=entry.Reference.Element.ElementSpan;
                    var archived = Raw(entry,span);
                    var restoring = !source.SourceMap.ByControlId.ContainsKey(id);
                    if (restoring) namespacePlan.RestoreMissing(entry.Reference.Element, host, archived.Text);
                    if((moved || restoring) && !AxamlStructuralPolicy.CompatibleNamespaceScope(
                        entry.Reference.Element,host,namespacePlan.Added))throw new InvalidOperationException("Namespace scope изменяется при переносе.");
                    return ApplyFragment(archived,span.Start,Plan(id,entry,entry.Reference.Element));
                }
                var file=models[id];var type=source.PendingTypes.GetValueOrDefault(id)??file.Type;
                var project = type.StartsWith("project-ui:", StringComparison.Ordinal)
                    ? source.Recognition.ProjectControls.FirstOrDefault(c => c.Id == type && c.CanInsert) : null;
                if(project == null && !AxamlStructuralPolicy.CanCreate(type, source.Recognition))throw new InvalidOperationException("Тип не поддерживает безопасную вставку: "+type);
                var raw=project != null ? CreateProjectFragment(source.Recognition, project.Identity, host, namespacePlan)
                    : factory?.Invoke(file,type)??CreateFragment(file,source.Syntax.NewLine,"",source.Syntax.IndentUnit,true);
                var scope=AxamlStructuralPolicy.Namespaces(host);
                foreach (var addition in namespacePlan.Added) scope.TryAdd(addition.Key, addition.Value);
                // Only new descriptor output is adapted; imported XML is never serialized.
                var wrapper="<Window xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\""
                    + (project == null ? "" : string.Concat(scope.Where(p => p.Key.StartsWith("xmlns:", StringComparison.Ordinal) && p.Key != "xmlns:x")
                        .Select(p => " " + p.Key + "=\"" + System.Security.SecurityElement.Escape(p.Value) + "\""))) + ">";
                var parsed=AxamlSyntaxDocument.Parse(wrapper+raw+"</Window>");var node=parsed.Root.Children.Single();
                if (type == "GridSplitter") ValidateGridSplitterPlacement(node, destination, file);
                var frameworkPrefix = scope.GetValueOrDefault("xmlns") == AxamlTypeRecognition.FrameworkUri ? ""
                    : namespacePlan.PrefixFor(host, "ava", AxamlTypeRecognition.FrameworkUri) + ":";
                var generated=new List<StructuralEdit>();
                AppendPlacement(generated,node,file,destination,rawOffset:wrapper.Length,layoutPrefix:frameworkPrefix);
                AppendGeneratedNameEdits(node, host, namespacePlan, frameworkPrefix, wrapper.Length, generated);
                var fragment=ApplyFragment(new(raw,new(){{id,raw.IndexOf('<')}}),0,generated);
                var lines=fragment.Text.Replace("\r\n","\n",StringComparison.Ordinal).Split('\n');
                var indentation=lines.Skip(1).Select(l=>l.TakeWhile(c=>c==' ').Count()).Where(n=>n>0).DefaultIfEmpty(4).Min();
                for(var i=1;i<lines.Length;i++)
                {var spaces=lines[i].TakeWhile(c=>c==' ').Count();lines[i]=targetIndent+string.Concat(Enumerable.Repeat(source.Syntax.IndentUnit,spaces/indentation))+lines[i].TrimStart(' ');}
                fragment=fragment with {Text=string.Join(source.Syntax.NewLine,lines)};
                if(Desired(id).Length>0)throw new InvalidOperationException("Вставьте контейнер, затем добавьте его дочерние элементы отдельным действием.");
                return fragment;
            }
            var root=source.SourceMap.CanvasElement??source.Syntax.Root;
            // The Window content root cannot be duplicated/reparented. Descend through its original slots.
            var edits=Plan("",null,root).Concat(styleEdits).ToList();
            if (restoredColumns.Count != 0) throw new InvalidOperationException("Не найден исходный фрагмент для колонок DataGrid.");
            if (namespacePlan.Added.Count > 0)
                edits.Add(new(source.Syntax.Root.OpeningTagSpan.Start + source.Syntax.Root.Name.Length + 1, 0,
                    new(namespacePlan.DeclarationText, new())));
            edits=edits.GroupBy(e=>e.Start).Select(group=>
            {
                var same=group.OrderBy(e=>e.Length).ToArray();
                if(same.Length==1)return same[0];
                if(same.Count(e=>e.Length>0)>1)throw new InvalidOperationException("Пересекающиеся structural edits.");
                var text=new StringBuilder();var starts=new Dictionary<string,int>();
                foreach(var edit in same){foreach(var a in edit.Value.Starts)starts[a.Key]=text.Length+a.Value;text.Append(edit.Value.Text);}
                return new StructuralEdit(group.Key,same.Max(e=>e.Length),new(text.ToString(),starts));
            }).ToList();
            var full=new Fragment(source.OriginalText,source.SourceMap.Controls.Where(r=>models.ContainsKey(r.ControlId)).ToDictionary(r=>r.ControlId,r=>r.Element.OpeningTagSpan.Start));
            var result=ApplyFragment(full,0,edits);
            if(ApplyEdits(source.OriginalText,edits.Select(e=>new AxamlTextEdit(e.Start,e.Length,e.Value.Text)))!=result.Text)
                throw new InvalidOperationException("Text edit application differs from source projection.");
            DesignerDocumentFormat.Validate(result.Text,DesignerDocumentKind.AxamlRoundTrip,nameof(CreateStructuralPatch));
            var parsed=AxamlSyntaxDocument.Parse(result.Text);
            var applied=AxamlPatchResult.Success(result.Text,edits.OrderByDescending(e=>e.Start).Select(e=>new AxamlTextEdit(e.Start,e.Length,e.Value.Text)).ToArray(),Array.Empty<AxamlRoundTripDiagnostic>());
            applied.ControlElementStarts=result.Starts;applied.ParsedSyntax=parsed;
            return FinalizeInsertionNamespaces(source, namespacePlan, applied, full, edits);
        }
        catch(Exception error)when(error is InvalidOperationException or ArgumentException or FormatException or XmlException or AxamlSyntaxException)
        {return AxamlPatchResult.Unsafe(source.OriginalText,new[]{new AxamlRoundTripDiagnostic("AXAML_STRUCTURE_BLOCKED",AxamlDiagnosticSeverity.Warning,error.Message)});}
    }

    private static void ValidateGridSplitterPlacement(AxamlElementSyntax splitter, AxamlElementSyntax destination,
        DesignerControlFileModel model)
    {
        var validTrack = splitter.GetAttributeValue("ResizeDirection") switch
        {
            "Columns" => AxamlStructuralPolicy.IsGridSplitterTrack(destination, "Columns", model.GridColumn, model.GridColumnSpan),
            "Rows" => AxamlStructuralPolicy.IsGridSplitterTrack(destination, "Rows", model.GridRow, model.GridRowSpan),
            _ => false
        };
        if (!validTrack || splitter.GetAttributeValue("ResizeBehavior") != "PreviousAndNext")
            throw new InvalidOperationException(AxamlStructuralPolicy.GridSplitterPlacementHint + " Требуется ResizeBehavior=PreviousAndNext.");
    }

    private static void AppendGeneratedNameEdits(AxamlElementSyntax node, AxamlElementSyntax host,
        AxamlInsertionNamespaces plan, string frameworkPrefix, int offset, List<StructuralEdit> edits)
    {
        string? directive = null;
        foreach (var item in AxamlImportStructureReport.Descendants(node))
        {
            var prefix = item.Name.StartsWith("x:", StringComparison.Ordinal)
                ? (directive ??= plan.PrefixFor(host, "x", AxamlInsertionNamespaces.XamlUri)) + ":"
                : item.Name.Contains(':') ? null : frameworkPrefix;
            if (!string.IsNullOrEmpty(prefix))
            {
                var name = prefix + AxamlSyntaxDocument.GetLocalName(item.Name);
                Add(item.OpeningTagSpan.Start + 1, item.Name.Length, name);
                if (!item.IsSelfClosing) Add(item.EndTagSpan.Start + 2, item.Name.Length, name);
            }
            foreach (var attribute in item.Attributes)
            {
                if (attribute.Name.StartsWith("x:", StringComparison.Ordinal))
                    Add(attribute.FullSpan.Start, 2, (directive ??= plan.PrefixFor(host, "x", AxamlInsertionNamespaces.XamlUri)) + ":");
                else if (frameworkPrefix.Length != 0 && attribute.Name.Contains('.') && !attribute.Name.Contains(':')
                    && !edits.Any(edit => edit.Start == attribute.FullSpan.Start - offset && edit.Length > 0))
                    Add(attribute.FullSpan.Start, 0, frameworkPrefix);
            }
        }
        void Add(int start, int length, string value) => edits.Add(new(start - offset, length, new(value, new())));
    }

    private static AxamlPatchResult FinalizeInsertionNamespaces(AxamlRoundTripDocument source, AxamlInsertionNamespaces plan,
        AxamlPatchResult patch, Fragment original, List<StructuralEdit> edits)
    {
        if (source.GeneratedNamespaces.Count != 0)
        {
            var unused = plan.RemoveUnused(patch.ParsedSyntax!).ToArray();
            if (unused.Length != 0)
            {
                edits.AddRange(unused.Select(edit => new StructuralEdit(edit.Start, edit.Length, new(edit.NewText, new()))));
                patch = FromEdits(edits);
            }
        }

        var oldCount = source.SourceMap.Controls.Count;
        var newCount = patch.ControlElementStarts.Count;
        if (source.InsertionUndo is { } history &&
            (history.RestoredStarts is null ? oldCount > newCount : oldCount + history.RestoredStarts.Count == newCount &&
                history.RestoredStarts.Keys.All(patch.ControlElementStarts.ContainsKey))
            && XNode.DeepEquals(ParseForComparison(patch.PatchedText),
                ParseForComparison(ApplyEdits(source.OriginalText, history.Edits))))
        {
            patch = FromEdits(history.Edits.Select(edit => new StructuralEdit(edit.Start, edit.Length, new(edit.NewText, new()))));
            if (history.RestoredStarts is { } restored)
                patch.ControlElementStarts = patch.ControlElementStarts.Concat(restored).ToDictionary(item => item.Key, item => item.Value);
            patch.InsertionUndo = history.Previous;
        }
        else if (oldCount < newCount && patch.Edits.All(edit => edit.Length == 0 || edit.Length == 2 &&
            source.OriginalText.AsSpan(edit.Start, 2).SequenceEqual("/>") && edit.NewText.StartsWith('>')))
        {
            patch.InsertionUndo = new(InverseEdits(), source.InsertionUndo);
        }
        else if (oldCount > newCount && patch.Edits.All(edit => edit.NewText.Length == 0))
        {
            // Removing a tag keeps its indentation in the buffer. On exact Undo the
            // original span restores that tag without adding a fresh blank line.
            var removed = source.SourceMap.Controls.Where(reference => !patch.ControlElementStarts.ContainsKey(reference.ControlId))
                .ToDictionary(reference => reference.ControlId, reference => reference.Element.OpeningTagSpan.Start);
            patch.InsertionUndo = new(InverseEdits(), source.InsertionUndo, removed);
        }
        patch.GeneratedNamespaces = plan.Added;
        return patch;

        List<AxamlTextEdit> InverseEdits()
        {
            var inverse = new List<AxamlTextEdit>();
            var shift = 0;
            foreach (var edit in patch.Edits.OrderBy(edit => edit.Start))
            {
                inverse.Add(new(edit.Start + shift, edit.NewText.Length, source.OriginalText.Substring(edit.Start, edit.Length)));
                shift += edit.NewText.Length - edit.Length;
            }
            return inverse;
        }

        static XDocument ParseForComparison(string text)
        {
            var document = XDocument.Parse(text);
            foreach (var element in document.Descendants())
                if (!element.IsEmpty && !element.Nodes().Any()) element.RemoveNodes();
            return document;
        }

        AxamlPatchResult FromEdits(IEnumerable<StructuralEdit> changes)
        {
            var ordered = changes.OrderByDescending(edit => edit.Start).ToArray();
            var result = ApplyFragment(original, 0, ordered);
            var rebuilt = AxamlPatchResult.Success(result.Text, ordered.Select(edit =>
                new AxamlTextEdit(edit.Start, edit.Length, edit.Value.Text)).ToArray(), Array.Empty<AxamlRoundTripDiagnostic>());
            rebuilt.ParsedSyntax = AxamlSyntaxDocument.Parse(result.Text);
            rebuilt.ControlElementStarts = result.Starts;
            return rebuilt;
        }
    }

    private static string CreateProjectFragment(AxamlTypeRecognition recognition, AxamlTypeIdentity identity,
        AxamlElementSyntax destination, AxamlInsertionNamespaces namespaces)
    {
        XmlConvert.VerifyNCName(identity.Name);
        var uri = "clr-namespace:" + identity.Namespace + ";assembly=" + identity.AssemblyName;
        if (recognition.Resolve(uri, identity.Name) != identity)
            throw new InvalidOperationException("CLR-имя компонента неоднозначно.");
        var prefix = namespaces.PrefixFor(destination, "project", uri, value => recognition.Resolve(value, identity.Name) == identity);
        return "<" + prefix + ":" + identity.Name + "/>";
    }

    private static Fragment ApplyFragment(Fragment original,int offset,IEnumerable<StructuralEdit> changes)
    {
        var edits=changes.OrderBy(e=>e.Start).ThenBy(e=>e.Length).ToArray();var output=new StringBuilder();var anchors=new Dictionary<string,int>();var cursor=0;
        void Copy(int end)
        {foreach(var a in original.Starts.Where(a=>a.Value>=cursor&&a.Value<end))anchors[a.Key]=output.Length+a.Value-cursor;output.Append(original.Text,cursor,end-cursor);cursor=end;}
        foreach(var e in edits)
        {
            var at=e.Start-offset;if(at<cursor||at+e.Length>original.Text.Length)throw new InvalidOperationException("Пересекающиеся source spans.");
            Copy(at);foreach(var a in e.Value.Starts)anchors[a.Key]=output.Length+a.Value;
            output.Append(e.Value.Text);cursor=at+e.Length;
        }
        Copy(original.Text.Length);return new(output.ToString(),anchors);
    }
    private static void AppendPlacement(List<StructuralEdit> edits,AxamlElementSyntax element,DesignerControlFileModel model,AxamlElementSyntax? parent,int rawOffset=0,string layoutPrefix="")
    {
        if(parent is null)throw new InvalidOperationException("Нет поддерживаемого source parent.");
        var namespaces=AxamlStructuralPolicy.Namespaces(element);
        bool IsLayout(string name)
        {
            if(AxamlSyntaxDocument.GetLocalName(name) is not ("Canvas.Left" or "Canvas.Top" or "Grid.Row" or "Grid.Column" or "Grid.RowSpan" or "Grid.ColumnSpan" or "DockPanel.Dock"))return false;
            var colon=name.IndexOf(':');
            return colon<0||namespaces.TryGetValue("xmlns:"+name[..colon],out var ns)&&ns=="https://github.com/avaloniaui";
        }
        if(element.Children.Any(e=>IsLayout(e.Name)))
            throw new InvalidOperationException("Attached property element при переносе пока read-only.");
        var type=parent.LocalName;
        string Num(double n)=>n.ToString("0.###",System.Globalization.CultureInfo.InvariantCulture);
        foreach(var a in element.Attributes.Where(a=>IsLayout(a.Name)))
        {
            if(a.Value.TrimStart().StartsWith('{'))throw new InvalidOperationException("Attached layout expression нельзя удалять при переносе.");
            edits.Add(new(a.FullSpan.Start-rawOffset,a.FullSpan.Length,new("",new())));
        }
        var values=type=="Canvas"?$" {layoutPrefix}Canvas.Left=\"{Num(model.X)}\" {layoutPrefix}Canvas.Top=\"{Num(model.Y)}\""
            :type=="Grid"?$" {layoutPrefix}Grid.Row=\"{model.GridRow}\" {layoutPrefix}Grid.Column=\"{model.GridColumn}\" {layoutPrefix}Grid.RowSpan=\"{model.GridRowSpan}\" {layoutPrefix}Grid.ColumnSpan=\"{model.GridColumnSpan}\""
            :type=="DockPanel"?$" {layoutPrefix}DockPanel.Dock=\"{LayoutPlacementProperties.GetDock(ToRuntimeModel(model))}\"":"";
        if(values.Length>0)edits.Add(new(element.OpeningTagSpan.End-(element.IsSelfClosing?2:1)-rawOffset,0,new(values,new())));
    }
}
