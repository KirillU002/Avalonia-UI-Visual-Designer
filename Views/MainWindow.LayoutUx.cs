using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.DesignerSystem.Metadata;
using FormDesigner.Models;
using FormDesigner.Services;
using FormDesigner.ViewModels;
using System;
using System.Linq;
using System.Text.Json;

namespace FormDesigner.Views;

public partial class MainWindow
{
    private MainWindowViewModel.NativeDropRenderChange? _nativeDropVisualChange;
    private string _nativeRenderedSelection = "";
    private int _nativeRenderedSelectionCount;
    private string _renderedPrimaryControlId="";
    private bool _hasPendingAuthoredDesignerChange;
    private bool _selectionOnlyRenderScheduled;
    private IPointer? _contextMenuPointer;
    private readonly System.Collections.Generic.Dictionary<string,string> _nativeContentKeys=new();
    private int _previewContentRevision;
    private static bool HasReusableDataPreview(DesignControlModel model)=>model.Type is "DataGrid" or "Eremex.DataGridControl" or "Eremex.TextEditor";
    private string? NativeContentKey(DesignControlModel model)
    {
        try
        {
            var copy=model.Clone();copy.Id=model.Id;copy.ParentId="";copy.X=copy.Y=0;copy.GridRow=copy.GridColumn=copy.StackOrder=0;copy.GridRowSpan=copy.GridColumnSpan=1;
            // Private, in-memory comparison only: never log or persist these values.
            return JsonSerializer.Serialize(new{Model=copy,Source=VM.GetBindingSource(model.BindingSourceId)?.Clone(),Revision=_previewContentRevision,
                Selected= model.Type=="DataGrid"&&VM.IsControlSelected(model)});
        }
        catch(Exception ex) when(ex is JsonException or NotSupportedException or ArgumentException){return null;}
    }
    private void InvalidateNativePreviewContent(){_previewContentRevision++;_nativeDropVisualChange=null;}
    private void CancelPendingContextMenu()
    {
        _pendingContextMenuControlId = "";
        var pointer = _contextMenuPointer; _contextMenuPointer = null;
        if (ReferenceEquals(pointer?.Captured, DesignerCanvas)) pointer.Capture(null);
    }
    private string NativeSelectionStamp() => VM.DocumentSessionId + ":" + VM.SelectedControl?.Id + ":" + string.Join(",", VM.SelectedControlIds.OrderBy(id => id));

    private bool TryAppendLegacyCanvasControl(DesignControlModel added)
    {
        using var stage=LayoutDropProfile.Stage("AppendCanvasWrapper");
        bool Plain(DesignControlModel c)=>c.Type is "Button" or "TextBox" or "TextBlock" && string.IsNullOrEmpty(c.BindingSourceId)&&string.IsNullOrEmpty(c.TextBindingPath);
        if(VM.UsesNativeLayout||VM.IsAxamlRoundTripDocument||VM.IsUserPreviewMode||!DesignerLayoutModes.IsAbsolute(VM.SurfaceLayoutMode)
            ||_nativeRenderedSelectionCount>1||added.ParentId.Length!=0||VM.Controls.Any(c=>c.ParentId.Length!=0||!Plain(c))
            ||_wrapperByControlId.Count!=VM.Controls.Count-1)return false;
        foreach(var model in VM.Controls.Where(c=>c.Id!=added.Id))
            if(!_wrapperByControlId.TryGetValue(model.Id,out var wrapper)||!ReferenceEquals(wrapper.Tag,model))return false;
        _designerRenderTimer.Stop();_isDesignerRenderScheduled=false;_hasPendingAuthoredDesignerChange=false;_nativeDropVisualChange=null;
        if(_wrapperByControlId.Count==0)DesignerCanvas.Children.Clear();
        // Exactly the same Rect as the existing Absolute branch of AddControlsToCanvas.
        AddRenderedControl(DesignerCanvas,added,new Rect(added.X,added.Y,added.Width,added.Height),false);
        if(_wrapperByControlId.TryGetValue(_renderedPrimaryControlId,out var previous)&&previous.Tag is DesignControlModel old)
        {RefreshNativeWrapperSelection(previous,old);previous.ZIndex=VM.GetCanvasVisualZIndex(old);LayoutDropProfile.Count("DesignerWrappersUpdated");}
        ClearGuideOverlay();RenderIdleSelectionOverlay();RenderControlNameBadge();RenderMiniMap();
        _nativeRenderedSelection=NativeSelectionStamp();_nativeRenderedSelectionCount=VM.SelectedControlIds.Count;_renderedPrimaryControlId=added.Id;
        VM.MarkCanvasRenderedDocument("CanvasDropAppend",_wrapperByControlId.Count,_previewRowsBySourceKey.Values.Sum(p=>p.Rows.Count));return true;
    }

    private bool TryUpdateNativeDropVisuals(MainWindowViewModel.NativeDropRenderChange change)
    {
        using var stage = LayoutDropProfile.Stage("UpdateExistingWrappers");
        bool Reject(string reason){LayoutDropProfile.Count("ReuseRejected_"+reason);return false;}
        // Data/plugin/item previews can refresh independently of placement (for
        // example an async row cache). Preserve their existing full refresh path.
        if (VM.Controls.Any(c => !VM.CanHostChildren(c)&&!HasReusableDataPreview(c)
            && (c.Type is not (DesignerControlTypes.Button or DesignerControlTypes.TextBox or DesignerControlTypes.TextBlock)
                || !string.IsNullOrEmpty(c.BindingSourceId) || !string.IsNullOrEmpty(c.TextBindingPath)))) return Reject("ContentKind");
        var refreshData=VM.Controls.Where(HasReusableDataPreview).Where(c=>!_nativeContentKeys.TryGetValue(c.Id,out var key)||key!=NativeContentKey(c)).Select(c=>c.Id).ToHashSet();
        Canvas? Host(string parentId)
        {
            if(parentId.Length==0)return DesignerCanvas;
            return _wrapperByControlId.TryGetValue(parentId,out var parent)&&parent.Child is Canvas root
                ?root.Children.OfType<Canvas>().FirstOrDefault()?.Children.OfType<Canvas>().LastOrDefault():null;
        }
        var create=new System.Collections.Generic.List<DesignControlModel>();
        var remove=new System.Collections.Generic.List<string>();
        Border? reparent=null;
        // Only leaf wrappers may be replaced/moved. Changing a container's own
        // geometry or an authored edit still requires the existing full renderer.
        var ids=VM.Controls.Select(c=>c.Id).ToHashSet();
        if(_wrapperByControlId.Keys.Any(id=>!ids.Contains(id)))return false;
        foreach (var model in VM.Controls)
        {
            var positive = VM.NativeLayoutBounds.TryGetValue(model.Id, out var bounds) && bounds.Width > 0 && bounds.Height > 0;
            var exists=_wrapperByControlId.TryGetValue(model.Id,out var wrapper);
            if(model.Id==change.AddedControlId&&exists)return false;
            if(!positive)
            {if(exists){if(VM.CanHostChildren(model))return false;remove.Add(model.Id);}continue;}
            if(!exists)
            {if(model.Id!=change.AddedControlId&&VM.CanHostChildren(model))return false;create.Add(model);continue;}
            if(!ReferenceEquals(wrapper!.Tag,model))return false;
            if(wrapper.Width!=bounds.Width||wrapper.Height!=bounds.Height||refreshData.Contains(model.Id))
            {if(VM.CanHostChildren(model))return Reject("ContainerSize");remove.Add(model.Id);create.Add(model);continue;}
            var parent = wrapper.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Tag is DesignControlModel);
            if ((parent?.Tag as DesignControlModel)?.Id != (model.ParentId.Length == 0 ? null : model.ParentId))
            {if(model.Id!=change.MovedControlId||VM.CanHostChildren(model)||Host(model.ParentId) is null)return false;reparent=wrapper;}
        }
        if(create.Any(m=>Host(m.ParentId) is null))return false;
        foreach(var id in remove)
        {
            var wrapper=_wrapperByControlId[id];(wrapper.Parent as Canvas)?.Children.Remove(wrapper);_wrapperByControlId.Remove(id);
            _nativeContentKeys.Remove(id);
            LayoutDropProfile.Count("DesignerWrappersReplaced");
        }
        if(reparent is not null){(reparent.Parent as Canvas)!.Children.Remove(reparent);Host(((DesignControlModel)reparent.Tag!).ParentId)!.Children.Add(reparent);}
        if(_wrapperByControlId.Count==0)DesignerCanvas.Children.Clear();
        foreach(var model in create)AddRenderedControl(Host(model.ParentId)!,model,VM.NativeLayoutBounds[model.Id],false);
        foreach (var pair in _wrapperByControlId)
        {
            if (!VM.NativeLayoutBounds.TryGetValue(pair.Key, out var bounds)) return false;
            Canvas.SetLeft(pair.Value, bounds.X); Canvas.SetTop(pair.Value, bounds.Y);
            if ((change.AddedControlId.Length > 0||pair.Key==change.MovedControlId) && pair.Value.Tag is DesignControlModel model)
                RefreshNativeWrapperSelection(pair.Value,model);
            LayoutDropProfile.Count("DesignerWrappersUpdated");
            LayoutDropProfile.Affect(pair.Key);
        }
        var siblings = GetActiveChildControls(change.Parent).Where(c => _wrapperByControlId.ContainsKey(c.Id)).ToArray();
        if (siblings.FirstOrDefault() is { } first && _wrapperByControlId[first.Id].Parent is Canvas host)
            for (var i = 0; i < siblings.Length; i++)
            {
                var wrapper = _wrapperByControlId[siblings[i].Id];
                var index = host.Children.IndexOf(wrapper);
                if (index != i) host.Children.Move(index, i);
            }
        return true;
    }

    private bool TryRefreshCanvasEdit(MainWindowViewModel.InspectorRenderChange edit)
    {
        var source = VM.ActiveAxamlSourceDocument;
        if (VM.SelectedControl is not { } target || target.Id != edit.ControlId || edit.Session != VM.DocumentSessionId ||
            VM.CanvasRenderedDocumentId != VM.ActiveDocumentId || _nativeRenderedSelection != NativeSelectionStamp() ||
            VM.HasMultipleSelection || VM.IsUndoBatchActive || VM.IsUserPreviewMode || VM.UsesNativeLayout ||
            !ReferenceEquals(edit.SourceMap, source?.SourceMap) || !DesignerLayoutModes.IsAbsolute(VM.SurfaceLayoutMode) ||
            _templateDraft is not null || _inlineCanvasEditor is not null || _nativePreviewPermission is not null ||
            _gridDragAnnounced || _nativeDropVisualChange is not null || _isApplyingTextChanges ||
            target.Type is not ("Button" or "TextBox" or "TextBlock" or "MaskedTextBox"))
            return false;

        // Only a flat absolute Canvas. Managed layouts, nested children and background
        // borders can change the bounds or stacking order of other elements.
        if (VM.Controls.Count != DesignerCanvas.Children.Count ||
            VM.Controls.Count != _wrapperByControlId.Count)
            return false;
        if (source is null ? VM.AxamlLayoutBounds.Count != 0 : !IsFlatImportedCanvas(source))
            return false;
        RefreshPreviewMetrics();
        var chrome = VM.FormHasSystemDecorations ? DesignPreviewChromeHeight : 0;
        if (_isDesignerRenderScheduled || DesignSurfaceHost.Width != VM.PreviewFormWidth ||
            DesignSurfaceHost.Height != VM.PreviewFormHeight + chrome || Canvas.GetTop(DesignerCanvas) != chrome ||
            DesignSurfaceTitleBar.IsVisible != VM.FormHasSystemDecorations)
            return false;

        var index = -1;
        for (var i = 0; i < VM.Controls.Count; i++)
        {
            var model = VM.Controls[i];
            if ((source is null && model.Type is not ("Button" or "TextBox" or "TextBlock" or "MaskedTextBox" or "DataGrid")) ||
                (!string.IsNullOrEmpty(model.DescriptorId) && model.DescriptorId != model.Type) ||
                !string.IsNullOrEmpty(model.ParentId) || model.IsTemplateInstance || model.ItemTemplate is not null ||
                !string.IsNullOrEmpty(model.BindingSourceId) || !string.IsNullOrEmpty(model.TextBindingPath) ||
                !_wrapperByControlId.TryGetValue(model.Id, out var wrapper) || !ReferenceEquals(wrapper.Tag, model) ||
                !ReferenceEquals(DesignerCanvas.Children[i], wrapper) || wrapper.ZIndex != i)
                return false;
            if (source is not null)
            {
                if (!VM.AxamlLayoutBounds.TryGetValue(model.Id, out var old) ||
                    Canvas.GetLeft(wrapper) != old.X || Canvas.GetTop(wrapper) != old.Y ||
                    wrapper.Width != old.Width || wrapper.Height != old.Height)
                    return false;
            }
            else if (Canvas.GetLeft(wrapper) != model.X || Canvas.GetTop(wrapper) != model.Y ||
                     wrapper.Height != model.Height || (model != target && wrapper.Width != model.Width))
                return false;
            if (model == target) index = i;
        }
        if (index < 0) return false;

        using var stage = LayoutDropProfile.Stage("RefreshCanvasEdit");
        var frame = new Rect(target.X, target.Y, target.Width, target.Height);
        if (source is not null)
        {
            // Canvas measures its children independently. Use the same projection as a
            // full render for Auto dimensions, margins, constraints and layout rounding.
            var measured = AxamlLayoutProjection.Arrange(source, [target], VM.PreviewFormWidth, VM.PreviewFormHeight);
            if (!measured.TryGetValue(target.Id, out frame) || !(frame.Width > 0 && frame.Height > 0))
                return false;
            VM.AxamlLayoutBounds = new System.Collections.Generic.Dictionary<string, Rect>(VM.AxamlLayoutBounds)
            {
                [target.Id] = frame
            };
        }
        _hasPendingAuthoredDesignerChange = false;
        _isApplyingTextChanges = true;
        try
        {
            var replacement = CreateDesignerWrapper(target, frame.Width, frame.Height);
            Canvas.SetLeft(replacement, frame.X);
            Canvas.SetTop(replacement, frame.Y);
            replacement.ZIndex = index;
            DesignerCanvas.Children[index] = replacement;
            _wrapperByControlId[target.Id] = replacement;
            LayoutDropProfile.Count("DesignerWrappersReplaced");
            ClearGuideOverlay();
            RenderIdleSelectionOverlay();
            RenderControlNameBadge();
            RenderMiniMap();
            VM.MarkCanvasRenderedDocument("InspectorEdit", _wrapperByControlId.Count, _previewRowsBySourceKey.Values.Sum(item => item.Rows.Count));
            return true;
        }
        finally { _isApplyingTextChanges = false; }
    }

    private bool IsFlatImportedCanvas(AxamlRoundTripDocument source)
    {
        static bool HasMarkup(AxamlElementSyntax element) =>
            element.Attributes.Any(a => a.Value.Contains('{') || a.Value.Contains("&#", StringComparison.Ordinal));

        var map = source.SourceMap;
        if (map.CanvasElement is not { } canvas || canvas.Parent != source.Syntax.Root ||
            source.Syntax.Root.Children.Count != 1 || canvas.Children.Count != VM.Controls.Count ||
            map.Controls.Count != VM.Controls.Count || VM.AxamlLayoutBounds.Count != VM.Controls.Count ||
            source.MeasuredGridTracks.Count != 0 || !source.CapabilityReport.CanSafelyPatch ||
            HasMarkup(source.Syntax.Root) || HasMarkup(canvas))
            return false;

        foreach (var model in VM.Controls)
        {
            if (!map.TryGet(model.Id, out var reference) || reference.ProjectComponent is not null ||
                reference.Element.Parent != canvas || !string.IsNullOrEmpty(reference.ParentId) || reference.ControlType != model.Type ||
                reference.Element.Children.Count != 0 || HasMarkup(reference.Element) || reference.ExpressionValues.Count != 0 ||
                model.CustomProperties.Any(p => p.Key.StartsWith(PropertyExpressions.Prefix, StringComparison.Ordinal)))
                return false;

            // Unbound, empty tables and masks can be passive siblings only.
            // The importer's Group alias alone is not proof of the source type.
            var type = reference.Element.LocalName;
            if (type is "Button" or "TextBox" or "TextBlock" && type == model.Type)
                continue;
            if (type is not ("MaskedTextBox" or "DataGrid") || model == VM.SelectedControl ||
                reference.Element.Attributes.Any(a => a.Name is not ("Name" or "x:Name" or "Width" or "Height" or "Canvas.Left" or "Canvas.Top")))
                return false;
        }
        return true;
    }

    private bool TryRefreshSingleSelection()
    {
        if (_hasPendingAuthoredDesignerChange || _nativeDropVisualChange is not null || _templateDraft is not null ||
            _gridDragAnnounced || _inlineCanvasEditor is not null ||
            _nativePreviewPermission is not null || VM.IsUserPreviewMode || VM.IsUndoBatchActive ||
            VM.CanvasRenderedDocumentId != VM.ActiveDocumentId || _nativeRenderedSelectionCount > 1 || VM.HasMultipleSelection)
            return false;

        var previous = VM.GetControl(_renderedPrimaryControlId);
        var current = VM.SelectedControl;
        if (_renderedPrimaryControlId.Length != 0 && previous is null) return false;

        // AXAML item containers and template content may own their own selection chrome.
        bool CanRefresh(DesignControlModel? model) => model is null ||
            (_wrapperByControlId.TryGetValue(model.Id, out var wrapper) && ReferenceEquals(wrapper.Tag, model)
             && wrapper.Child is Canvas && wrapper.Parent is Canvas);
        if (!CanRefresh(previous) || !CanRefresh(current)) return false;

        using var stage = LayoutDropProfile.Stage("RefreshSingleSelection");
        void Refresh(DesignControlModel model)
        {
            var wrapper = _wrapperByControlId[model.Id];
            // A bound table builds column grips and hit targets inside its preview.
            if (model.Type == DesignerControlTypes.DataGrid && GetActiveBindingSource(model.BindingSourceId) is not null)
            {
                var host = (Canvas)wrapper.Parent!;
                var replacement = CreateDesignerWrapper(model, wrapper.Width, wrapper.Height);
                Canvas.SetLeft(replacement, Canvas.GetLeft(wrapper));
                Canvas.SetTop(replacement, Canvas.GetTop(wrapper));
                replacement.ZIndex = wrapper.ZIndex;
                host.Children[host.Children.IndexOf(wrapper)] = replacement;
                _wrapperByControlId[model.Id] = replacement;
                LayoutDropProfile.Count("DesignerWrappersReplaced");
            }
            else
            {
                RefreshNativeWrapperSelection(wrapper, model);
                LayoutDropProfile.Count("DesignerWrappersUpdated");
            }
        }

        if (previous is not null && previous != current) Refresh(previous);
        if (current is not null) Refresh(current);
        ClearGuideOverlay();
        RenderIdleSelectionOverlay();
        RenderControlNameBadge();
        RenderNativeGridEditorOverlay();
        RenderMiniMap();
        _nativeRenderedSelection = NativeSelectionStamp();
        _nativeRenderedSelectionCount = VM.SelectedControlIds.Count;
        _renderedPrimaryControlId = current?.Id ?? "";
        return true;
    }

    private void RefreshNativeWrapperSelection(Border wrapper, DesignControlModel model)
    {
        if (wrapper.Child is not Canvas root) return;
        var selected = VM.IsControlSelected(model); var primary = VM.SelectedControl?.Id == model.Id;
        wrapper.BorderBrush = new SolidColorBrush(Color.Parse(selected ? (model.IsLocked ? "#0F766E" : "#2563EB") : (model.IsLocked ? "#64748B" : "#66CBD5E1")));
        if(!VM.UsesNativeLayout)wrapper.BorderThickness=new Thickness(selected?(primary?2:1.5):1);
        if (VM.UsesNativeLayout && root.Children.OfType<Avalonia.Controls.Shapes.Rectangle>().LastOrDefault() is { } frame)
        { frame.Stroke = wrapper.BorderBrush; frame.StrokeThickness = selected ? 2 : 1; }
        foreach (var outline in root.Children.OfType<Avalonia.Controls.Shapes.Rectangle>().Where(r=>r.StrokeDashArray?.Count > 0)) outline.StrokeThickness=selected?2.5:1.5;
        foreach (var grip in root.Children.OfType<Border>().Where(b => (b.Width == 18 && b.Height == 18) || (b.Width == 11 && b.Height == 11)))
            grip.IsVisible = primary && CanResizeControl(model);
    }

    private void RenderControlNameBadge()
    {
        if (VM.IsUserPreviewMode || VM.SelectedControl is not { } model || !_wrapperByControlId.TryGetValue(model.Id, out var wrapper)) return;
        // New wrappers have not been arranged yet. Use the measured document bounds,
        // not TranslatePoint on an unarranged (0,0) visual.
        var absolute = VM.GetAbsolutePosition(model);
        var origin = new Point(absolute.X, absolute.Y);
        if (!new Rect(0,0,VM.PreviewFormWidth,VM.PreviewFormHeight).Intersects(new Rect(origin,new Size(wrapper.Width,wrapper.Height)))) return;
        // One primary-selection label, outside its frame. Names of other controls
        // remain available on hover and in the Inspector/structure tree.
        var label = new Border { Name = "DesignerControlNameBadge", IsHitTestVisible = false,
            Background = new SolidColorBrush(Color.Parse("#0F172A")), CornerRadius = new CornerRadius(6), Padding = new Thickness(6,2),
            Child = new TextBlock { Text = model.Name, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis } };
        // Measure inside its actual style/font scope, so even short names do not
        // get ellipsized because of detached font metrics.
        SelectionOverlayCanvas.Children.Add(label);
        label.Measure(new Size(Math.Min(220, Math.Max(24, VM.PreviewFormWidth)), 24));
        var width = Math.Min(label.DesiredSize.Width, Math.Min(220, VM.PreviewFormWidth));
        var height = label.DesiredSize.Height;
        var x = Math.Clamp(origin.X, 0, Math.Max(0, VM.PreviewFormWidth-width));
        var y = origin.Y >= height+4 ? origin.Y-height-4 : origin.Y+wrapper.Height+12;
        // If there is no spare space below, use the adjacent side, never the resize grip.
        if (y+height > VM.PreviewFormHeight)
        {
            x = origin.X+wrapper.Width+12;
            if (x+width > VM.PreviewFormWidth) { x=origin.X-width-12; if(x<0) { SelectionOverlayCanvas.Children.Remove(label); return; } }
            y = Math.Clamp(origin.Y,0,Math.Max(0,VM.PreviewFormHeight-height));
        }
        label.Width=width; Canvas.SetLeft(label,x); Canvas.SetTop(label,y);
    }
}
