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
