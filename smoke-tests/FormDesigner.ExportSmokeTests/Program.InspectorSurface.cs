using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaDesigner.VsHost;
using FormDesigner.Controls;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.Models;
using FormDesigner.Views;
using System.Reflection;
using System.Text.Json;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static int RunInspectorSurfaceChecks()
    {
        var failures = 0;
        foreach (var scenario in new[] { "Canvas", "Grid", "VsHost", "Table", "PendingEdit", "Multiple", "Switch",
                     "GridDrag", "QuickSelect", "GridClick", "GridTrack" })
        {
            try { CheckInspectorSurface(scenario); Console.WriteLine("PASS INSPECTOR_SURFACE_" + scenario); }
            catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL INSPECTOR_SURFACE_{scenario} {ex}"); }
        }
        return failures == 0 ? 0 : 1;
    }

    private static int RunInspectorEditSurfaceChecks()
    {
        var failures = 0;
        foreach (var scenario in new[] { "Width", "Text", "Clamp", "UndoBeforeFrame", "TwoEdits", "SameBatch",
                     "ChangeSelection", "Grid", "Border", "Form", "Invalid", "OtherProperty", "EscapeBeforeFrame", "BlurThenEscape",
                     "SnapshotHistory", "SnapshotDirty", "SnapshotDocument", "SnapshotRoundTrip",
                     "AxamlWidth", "AxamlText", "AxamlMargin", "AxamlTableSibling", "AxamlBound", "AxamlColumns",
                     "AxamlGrid", "AxamlNested", "AxamlPending", "AxamlUndo", "AxamlRebase", "AxamlAuto" })
        {
            try
            {
                if (scenario.StartsWith("Axaml", StringComparison.Ordinal)) CheckImportedInspectorEdit(scenario);
                else CheckInspectorEditSurface(scenario);
                Console.WriteLine("PASS INSPECTOR_EDIT_" + scenario);
            }
            catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL INSPECTOR_EDIT_{scenario} {ex}"); }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void CheckImportedInspectorEdit(string scenario)
    {
        var vm = GridFirstVm();
        MainWindow window = null!;
        window = new VsHostWindow(CreateClosingHost(() => window)) { DataContext = vm, ShowInTaskbar = false };
        try
        {
            window.Show();
            vm.CloseStartScreenCommand.Execute(null);
            var panel = scenario == "AxamlGrid" ? "Grid" : "Canvas";
            var margin = scenario == "AxamlMargin" ? "Margin='7,4,0,0' MaxWidth='141'" : "";
            var extra = scenario switch
            {
                "AxamlTableSibling" => "<DataGrid Name='Table' Width='100' Height='40'/><MaskedTextBox Width='80' Height='25'/>",
                "AxamlBound" => "<TextBlock Text='{Binding Title}' Width='80' Height='25'/>",
                "AxamlColumns" => "<DataGrid Width='110' Height='50'><DataGrid.Columns><DataGridTextColumn Header='Name'/></DataGrid.Columns></DataGrid>",
                "AxamlNested" => "<Canvas Width='100' Height='60'><Button Width='90' Height='30'/></Canvas>",
                _ => ""
            };
            var size = scenario == "AxamlAuto" ? "" : "Width='105' Height='35'";
            var xml = $"<Window xmlns='https://github.com/avaloniaui' Width='600' Height='400'><{panel}>" +
                $"<Button Name='First' Width='100' Height='35' Canvas.Left='15' Canvas.Top='8' {margin}/><!-- keep -->" +
                $"<TextBox Name='Second' Text='Old' {size} Canvas.Left='200'/>{extra}</{panel}></Window>";
            vm.LoadAxamlImportedDocument(new AxamlImportService().Import(xml, "Test.axaml"), "Test.axaml");
            var text = scenario is "AxamlText" or "AxamlAuto";
            var target = Named4C(vm, text ? "Second" : "First");
            vm.SelectSingleControl(target);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var scheduled = typeof(MainWindow).GetField("_isDesignerRenderScheduled", flags)!;
            void Flush()
            {
                Dispatcher.UIThread.RunJobs();
                DropPumpUntil(() => !(bool)scheduled.GetValue(window)!, "Imported Inspector edit");
                DropFrame(window);
            }
            Flush();
            var before = DropWrappers(window).ToDictionary(p => p.Key, p => p.Value);
            var prior = vm.CaptureLiveDocumentSnapshot();
            var key = text ? "Text" : "Width";
            var field = window.GetVisualDescendants().OfType<PropertyGridTextEditor>()
                .Single(x => x.IsEffectivelyVisible && x.Row?.Key == key && x.Row.ContextControlId == target.Id);
            EnterText(field, text ? "Edited" : "164");
            InspectorKey(field, Key.Enter);
            if (scenario == "AxamlUndo") vm.UndoCommand.Execute(null);
            if (scenario == "AxamlPending") Named4C(vm, "Second").Width = 160;
            if (scenario == "AxamlRebase")
            {
                var previous = vm.ActiveAxamlSourceDocument!.SourceMap;
                vm.MarkAxamlRoundTripSaved("Test.axaml", xml.Replace("Width='100'", "Width='164'"), vm.ActiveSession.CurrentSnapshot);
                RequireCapability(previous != vm.ActiveAxamlSourceDocument.SourceMap && !vm.HasUnsavedChanges, "Missing source rebase");
            }
            Flush();
            var wrappers = DropWrappers(window);
            var replaced = before.Count(p => !ReferenceEquals(wrappers[p.Key], p.Value));
            var partial = scenario is "AxamlWidth" or "AxamlText" or "AxamlAuto" or "AxamlMargin" or "AxamlTableSibling";
            RequireCapability(replaced == (partial ? 1 : before.Count) && !ReferenceEquals(before[target.Id], wrappers[target.Id]),
                $"Recreated {replaced}/{before.Count} wrappers, expected partial={partial}");
            var edited = vm.CaptureLiveDocumentSnapshot();
            if (scenario == "AxamlUndo") RequireCapability(edited == prior, "Stale edit survived Undo");
            else if (text) RequireCapability(wrappers[target.Id].GetVisualDescendants().OfType<TextBox>().Any(t => t.Text == "Edited"),
                "Missing TextBox edit");
            else RequireCapability(target.Width == 164, "Missing Width edit");
            var rendered = wrappers.ToDictionary(p => p.Key, p => (p.Value.Bounds, p.Value.ZIndex, vm.AxamlLayoutBounds[p.Key]));
            typeof(MainWindow).GetMethod("RenderDesigner", flags)!.Invoke(window, null);
            Flush();
            var full = DropWrappers(window);
            RequireCapability(rendered.Count == full.Count && rendered.All(p => p.Value ==
                (full[p.Key].Bounds, full[p.Key].ZIndex, vm.AxamlLayoutBounds[p.Key])), "Projection differs from full layout");
            if (!partial) return;
            vm.UndoCommand.Execute(null);
            Flush();
            RequireCapability(vm.CaptureLiveDocumentSnapshot() == prior, "Wrong imported Undo");
            vm.RedoCommand.Execute(null);
            Flush();
            RequireCapability(vm.CaptureLiveDocumentSnapshot() == edited, "Wrong imported Redo");
        }
        finally
        {
            window.CloseForExternalHost();
            Dispose5AProfileVm(vm);
        }
    }

    private static void CheckInspectorEditSurface(string scenario)
    {
        var vm = GridFirstVm();
        MainWindow window = null!;
        window = new MainWindow(CreateClosingHost(() => window)) { DataContext = vm, ShowInTaskbar = false };
        try
        {
            window.Show();
            vm.CloseStartScreenCommand.Execute(null);
            var document = DropSeed(30, scenario == "Grid" ? "ToolboxGrid" : "ToolboxCanvas");
            var item = document.Controls[1];
            item.Type = item.DescriptorId = "TextBox";
            if (scenario == "Clamp") item.X = document.DesignWidth - 95;
            if (scenario == "Border") document.Controls[2].Type = document.Controls[2].DescriptorId = "Border";
            if (scenario == "Text") document.Controls[3].Type = document.Controls[3].DescriptorId = "DataGrid";
            bool snapshotScenario = scenario.StartsWith("Snapshot", StringComparison.Ordinal);
            if (snapshotScenario)
                document.StyleSourceValues = new() { ["Marker"] = "original" };
            vm.LoadDocumentJson(JsonSerializer.Serialize(document));
            // Start the byte comparison from a workspace saved with the editor's normalized window settings.
            if (snapshotScenario) vm.LoadDocumentJson(vm.ExportDocumentJson());
            var selected = Named4C(vm, "Item1");
            var neighbor = Named4C(vm, "Item0");
            var scheduled = typeof(MainWindow).GetField("_isDesignerRenderScheduled", BindingFlags.Instance | BindingFlags.NonPublic)!;
            void Flush()
            {
                Dispatcher.UIThread.RunJobs();
                DropPumpUntil(() => !(bool)scheduled.GetValue(window)!, "Inspector edit surface");
                DropFrame(window);
            }
            Border Wrapper(DesignControlModel model) => DropWrappers(window)[model.Id];
            PropertyGridTextEditor Field(string key) => window.GetVisualDescendants().OfType<PropertyGridTextEditor>()
                .Single(x => x.IsEffectivelyVisible && x.Row?.Key == key && x.Row.ContextControlId == vm.SelectedControl!.Id);
            void Enter(string key, string value)
            {
                var field = Field(key);
                EnterText(field, value);
                InspectorKey(field, Key.Enter);
            }
            vm.SelectSingleControl(selected);
            Flush();
            var old = Wrapper(selected);
            var other = Wrapper(neighbor);
            var otherBounds = other.Bounds;
            var index = ((Canvas)old.Parent!).Children.IndexOf(old);
            var before = vm.CaptureLiveDocumentSnapshot();
            var undo = vm.ActiveSession.UndoSnapshots.Count;
            if (snapshotScenario)
            {
                var session = vm.ActiveSession;
                var form = vm.ActiveFormDocument!;
                // A one-shot subscriber can change nested data without another session revision.
                void ChangeStyle(object? sender, EventArgs args)
                {
                    session.HistoryChanged -= ChangeStyle;
                    session.DirtyStateChanged -= ChangeStyle;
                    session.DocumentChanged -= ChangeStyle;
                    session.Document.StyleSourceValues!["Marker"] = "changed";
                }
                if (scenario == "SnapshotHistory") session.HistoryChanged += ChangeStyle;
                if (scenario == "SnapshotDirty") session.DirtyStateChanged += ChangeStyle;
                if (scenario == "SnapshotDocument") session.DocumentChanged += ChangeStyle;

                void CheckState(string expected, bool dirty)
                {
                    RequireCapability(session.CurrentSnapshot == expected && form.CurrentSnapshot == expected &&
                        vm.CaptureLiveDocumentSnapshot() == expected && form.SavedSnapshot == before &&
                        session.IsDirty == dirty && form.IsDirty == dirty, "History, live form and dirty state diverged");
                }
                CheckState(before, false);
                Enter("Width", "122");
                var committed = vm.CaptureLiveDocumentSnapshot();
                CheckState(committed, true);
                var marker = scenario == "SnapshotRoundTrip" ? "original" : "changed";
                RequireCapability(JsonSerializer.Deserialize<DesignerDocumentFileModel>(committed)!.StyleSourceValues!["Marker"] == marker &&
                    selected.Width == 122 && session.UndoSnapshots.Count == undo + 1 &&
                    session.UndoSnapshots.Peek() == before && form.UndoSnapshots.Last() == before,
                    "Enter lost the original snapshot or a change from a session callback");
                if (scenario == "SnapshotRoundTrip")
                {
                    Flush();
                    Enter("Width", "75");
                    CheckState(before, false);
                    RequireCapability(session.UndoSnapshots.Count == undo + 2 && session.UndoSnapshots.Peek() == committed,
                        "Returning to the saved value merged two distinct edits");
                    vm.UndoCommand.Execute(null);
                    CheckState(committed, true);
                }
                vm.UndoCommand.Execute(null);
                CheckState(before, false);
                RequireCapability(session.RedoSnapshots.Peek() == committed && form.RedoSnapshots.Last() == committed,
                    "Undo recorded a stale Redo snapshot");
                vm.RedoCommand.Execute(null);
                CheckState(committed, true);
                return;
            }
            if (scenario == "Invalid")
            {
                var field = Field("Width");
                EnterText(field, "oops");
                InspectorKey(field, Key.Enter);
                Flush();
                RequireCapability(field.Text == "oops" && field.Row!.HasValidationError &&
                    vm.CaptureLiveDocumentSnapshot() == before && vm.ActiveSession.UndoSnapshots.Count == undo,
                    "Rejected width was committed or lost");
                InspectorKey(field, Key.Escape);
                Flush();
            }
            if (scenario == "SameBatch")
            {
                var field = Field("Width");
                EnterText(field, "122");
                neighbor.Width = 91;
                InspectorKey(field, Key.Enter);
            }
            else if (scenario == "BlurThenEscape") EnterText(Field("Width"), "122");
            else if (scenario == "Text") Enter("Text", "New caption");
            else if (scenario == "OtherProperty") Enter("Height", "56");
            else Enter("Width", "122");

            if (scenario == "Form")
            {
                vm.CreateNewForm("Canvas");
                var newControl = vm.CreateControl("Button", 20, 40);
                Flush();
                RequireCapability(DropWrappers(window).Count == 1 && ReferenceEquals(Wrapper(newControl).Tag, newControl),
                    "Pending Inspector render crossed the form boundary");
                return;
            }
            if (scenario == "UndoBeforeFrame")
            {
                vm.UndoCommand.Execute(null);
                Flush();
                RequireCapability(vm.CaptureLiveDocumentSnapshot() == before && Wrapper(Named4C(vm, "Item1")).Width == 75,
                    "Pending Inspector render overrode Undo");
                return;
            }
            if (scenario == "ChangeSelection") vm.SelectSingleControl(neighbor);
            if (scenario == "TwoEdits") Enter("Text", "New caption");
            if (scenario is "EscapeBeforeFrame" or "BlurThenEscape")
            {
                var next = Field("Text");
                EnterText(next, "Discard me");
                Flush();
                RequireCapability(vm.IsPropertyEditorFocused && next.Text == "Discard me" && selected.Width == 122 &&
                    vm.ActiveSession.UndoSnapshots.Count == undo + 1, "New draft was lost or prior width was not committed");
                InspectorKey(next, Key.Escape);
                RequireCapability(selected.Text == item.Text && !vm.IsPropertyEditorFocused, "Escape committed the draft");
            }
            Flush();
            var current = Wrapper(selected);
            var text = scenario is "Text" or "TwoEdits";
            if (text) RequireCapability(current.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "New caption")
                && Field("Text").Text == selected.Text, "Text was not refreshed in Preview and Inspector");
            if (scenario == "Clamp")
                RequireCapability(selected.X == item.X && selected.Width == 95 && current.Bounds.Right == vm.PreviewFormWidth,
                    "Canvas did not cap width at the right edge");
            else if (scenario == "OtherProperty") RequireCapability(current.Height == 56, "Height not applied");
            else if (scenario != "Text" && scenario != "Grid")
                RequireCapability(selected.Width == 122 && current.Bounds.Width == 122 && current.Bounds.X == selected.X,
                    $"Expected width 122, got model={selected.Width}, visual={current.Bounds.Width}, x={current.Bounds.X}/{selected.X}");
            if (scenario == "SameBatch") RequireCapability(Wrapper(neighbor).Width == 91, "Lost simultaneous change");
            if (scenario == "ChangeSelection")
                RequireCapability(vm.SelectedControl == neighbor && Field("Width").Text == "75", "Field moved to wrong selection");
            if (scenario is "Width" or "Text" or "Invalid")
                RequireCapability(ReferenceEquals(other, Wrapper(neighbor)) && other.Bounds == otherBounds &&
                    ((Canvas)current.Parent!).Children.IndexOf(current) == index && current.ZIndex == old.ZIndex &&
                    current.GetVisualDescendants().OfType<Border>().Any(b => b.Width == 18 && b.IsEffectivelyVisible && b.Tag == selected),
                    "Single Inspector commit rebuilt a sibling or lost order, bounds or grip");
            if (scenario is "Grid" or "Border" or "SameBatch" or "OtherProperty" or "Clamp")
                RequireCapability(!ReferenceEquals(other, Wrapper(neighbor)), "Unsafe partial update");
            var steps = scenario == "TwoEdits" ? 2 : 1;
            var after = vm.CaptureLiveDocumentSnapshot();
            RequireCapability(vm.HasUnsavedChanges && after != before && vm.ActiveSession.UndoSnapshots.Count == undo + steps,
                "Unexpected edit history");
            for (int i = 0; i < steps; i++) vm.UndoCommand.Execute(null);
            Flush();
            RequireCapability(vm.CaptureLiveDocumentSnapshot() == before, "Undo lost initial state");
            for (int i = 0; i < steps; i++) vm.RedoCommand.Execute(null);
            Flush();
            RequireCapability(vm.CaptureLiveDocumentSnapshot() == after, "Redo lost edited state");
        }
        finally
        {
            window.CloseForExternalHost();
            Dispose5AProfileVm(vm);
        }
    }

    private static void CheckInspectorSurface(string scenario)
    {
        var vm = GridFirstVm();
        MainWindow window = null!;
        var services = CreateClosingHost(() => window);
        window = scenario == "VsHost" ? new VsHostWindow(services) : new MainWindow(services);
        window.DataContext = vm;
        window.ShowInTaskbar = false;
        try
        {
            window.Show();
            vm.CloseStartScreenCommand.Execute(null);
            if (scenario == "VsHost")
            {
                const string xml = "<Window xmlns='https://github.com/avaloniaui'><Canvas><!-- keep -->" +
                    "<Button Name='Item0' Width='75'/><TextBox Name='Item1' Canvas.Left='100' Width='75'/>" +
                    "<TextBlock Name='Item2' Canvas.Top='50' Width='75' Height='32' Text='{Binding Value}'/></Canvas></Window>";
                vm.LoadAxamlImportedDocument(new AxamlImportService().Import(xml, "Inspector.axaml"), "Inspector.axaml");
            }
            else
            {
                var document = DropSeed(30, scenario.StartsWith("Grid", StringComparison.Ordinal) ? "ToolboxGrid" : "ToolboxCanvas");
                document.Controls[1].Type = document.Controls[1].DescriptorId = scenario == "Table" ? "DataGrid" : "TextBox";
                if (scenario == "Table")
                {
                    document.BindingSources.Add(new BindingSourceFileModel
                    {
                        Id = "rows", Fields = new() { new() { Header = "Title", Path = "Title" } }
                    });
                    document.Controls[1].BindingSourceId = "rows";
                    document.Controls[1].Width = 240;
                    document.Controls[1].Height = 120;
                }
                vm.LoadDocumentJson(JsonSerializer.Serialize(document));
            }
            var scheduled = typeof(MainWindow).GetField("_isDesignerRenderScheduled", BindingFlags.Instance | BindingFlags.NonPublic)!;
            void Flush()
            {
                Dispatcher.UIThread.RunJobs();
                DropPumpUntil(() => !(bool)scheduled.GetValue(window)!, "Inspector surface");
                DropFrame(window);
            }
            Flush();
            var first = Named4C(vm, "Item0");
            var second = Named4C(vm, "Item1");
            var other = Named4C(vm, "Item2");
            Border Wrapper(DesignControlModel model) => DropWrappers(window)[model.Id];
            bool Grip(DesignControlModel model) => Wrapper(model).GetVisualDescendants().OfType<Border>()
                .Any(b => b.Width == 18 && b.Height == 18 && b.IsEffectivelyVisible && ReferenceEquals(b.Tag, model));
            bool Columns() => Wrapper(second).GetVisualDescendants().OfType<Border>()
                .Any(b => b.Width == 12 && b.Child is Border { Width: 2 } && b.IsEffectivelyVisible);
            void CheckSelection(DesignControlModel model)
            {
                var inspector = window.GetVisualDescendants().OfType<DesignerPropertyInspector>().Single(i => i.IsEffectivelyVisible);
                var fields = inspector.GetVisualDescendants().OfType<PropertyGridTextEditor>().Where(f => f.IsEffectivelyVisible).ToArray();
                RequireCapability(vm.SelectedControl == model && fields.Length > 0 && fields.All(f => f.Row?.ContextControlId == model.Id)
                    && Grip(model) && !Grip(model == first ? second : first), "Stale editor or resize handle");
            }
            vm.SelectSingleControl(first);
            Flush();
            CheckSelection(first);
            var untouched = Wrapper(other);
            var bounds = untouched.Bounds;
            var firstBounds = Wrapper(first).Bounds;
            var secondBounds = Wrapper(second).Bounds;
            var snapshot = vm.CaptureLiveDocumentSnapshot();
            var undo = vm.ActiveSession.UndoSnapshots.Count;
            if (scenario == "GridTrack")
            {
                vm.SelectGridTrack(false, 1);
                Flush();
                RequireCapability(vm.SelectedLayoutGridColumn?.Index == 1 && ReferenceEquals(untouched, Wrapper(other)),
                    "Changing the ruler selection rebuilt the surface");
                vm.InsertGridColumnBeforeCommand.Execute(null);
                Flush();
                RequireCapability(vm.LayoutGridColumns.Count == 11 && Wrapper(second).Bounds.X > secondBounds.X,
                    "Actual grid definition change did not move the control");
                vm.UndoCommand.Execute(null);
                Flush();
                RequireCapability(vm.LayoutGridColumns.Count == 10 && Wrapper(Named4C(vm, "Item1")).Bounds == secondBounds,
                    "Grid definition Undo did not restore the layout");
                return;
            }
            if (scenario == "GridClick")
            {
                using var pointer = new PointerFixture(window);
                untouched = Wrapper(other);
                var point = pointer.ControlPoint(second);
                pointer.Down(point);
                pointer.Up(point);
                Flush();
                pointer.AssertIdle();
                CheckSelection(second);
                RequireCapability(ReferenceEquals(untouched, Wrapper(other)) && vm.CaptureLiveDocumentSnapshot() == snapshot,
                    "Plain pointer selection rebuilt another control or changed the document");
                return;
            }
            if (scenario == "GridDrag")
            {
                using var pointer = new PointerFixture(window);
                var end = pointer.ControlPoint(other);
                pointer.Down(pointer.ControlPoint(second));
                pointer.Move(end);
                Flush();
                RequireCapability(pointer.Surface.GuideOverlay.Children.Count > 0, "Selection render cleared the drop target");
                pointer.Escape();
                pointer.Up(end);
                Flush();
                pointer.AssertIdle();
                RequireCapability(vm.CaptureLiveDocumentSnapshot() == snapshot, "Cancelled drag changed the document");
                return;
            }
            if (scenario == "PendingEdit")
            {
                var field = window.GetVisualDescendants().OfType<PropertyGridTextEditor>().Single(f =>
                    f.IsEffectivelyVisible && f.Row?.Key == "Width" && f.Row.ContextControlId == first.Id);
                EnterText(field, "122");
                InspectorKey(field, Key.Enter);
                vm.SelectSingleControl(second);
                Flush();
                CheckSelection(second);
                RequireCapability(Wrapper(first).Width == 122 && first.Width == 122 && vm.HasUnsavedChanges &&
                    vm.ActiveSession.UndoSnapshots.Count == undo + 1, "Selection masked a pending Inspector edit");
                vm.UndoCommand.Execute(null);
                Flush();
                RequireCapability(Wrapper(Named4C(vm, "Item0")).Width == 75 && vm.CaptureLiveDocumentSnapshot() == snapshot,
                    "Undo did not restore the surface");
                return;
            }
            if (scenario == "Switch")
            {
                var original = vm.ActiveDocumentId;
                vm.SelectSingleControl(second);
                vm.CreateNewForm("Canvas");
                var newControl = vm.CreateControl("Button", 20, 40);
                Flush();
                RequireCapability(DropWrappers(window).Count == 1 && ReferenceEquals(Wrapper(newControl).Tag, newControl),
                    "Previous form leaked into a different session");
                vm.OpenFormDocument(original);
                Flush();
                RequireCapability(DropWrappers(window).Count == 30 && ReferenceEquals(Wrapper(Named4C(vm, "Item0")).Tag, Named4C(vm, "Item0")),
                    "Wrong wrappers after returning to the document");
                return;
            }
            if (scenario == "Multiple")
            {
                vm.SelectControls(new[] { first, second }, second);
                Flush();
                RequireCapability(Wrapper(first).GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "Выбран"), "Missing group marker");
                vm.SelectSingleControl(second);
                Flush();
                CheckSelection(second);
                RequireCapability(!Wrapper(first).GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "Выбран"), "Group marker remained");
                return;
            }
            if (scenario == "QuickSelect") vm.SelectSingleControl(other);
            vm.SelectSingleControl(second);
            Flush();
            CheckSelection(second);
            RequireCapability(!Grip(other) && Wrapper(first).Bounds == firstBounds && Wrapper(second).Bounds == secondBounds,
                "Stale selection or changed control geometry");
            if (scenario == "Table") RequireCapability(Columns(), "Selected grid has no column grip");
            vm.SelectSingleControl(first);
            Flush();
            CheckSelection(first);
            if (scenario == "Table") RequireCapability(!Columns(), "Deselected grid kept a column grip");
            RequireCapability(vm.CaptureLiveDocumentSnapshot() == snapshot && vm.ActiveSession.UndoSnapshots.Count == undo,
                "Selection changed the document or history");
            RequireCapability(ReferenceEquals(untouched, Wrapper(other)) && untouched.Bounds == bounds,
                "Selection rebuilt an unrelated control or changed its bounds");
        }
        finally
        {
            window.CloseForExternalHost();
            Dispose5AProfileVm(vm);
        }
    }
}
