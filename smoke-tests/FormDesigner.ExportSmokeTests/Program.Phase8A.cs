using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.ViewModels;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private const string Phase8AGrid = """
        <Window xmlns="https://github.com/avaloniaui" Width="600" Height="400">
          <Grid Name="Root" ColumnDefinitions='100, 2*, *' RowDefinitions='80, *'>
            <!-- Keep this comment and the unknown attached property in source. -->
            <Button Name="Action" Grid.Row='1' Grid.ColumnSpan='2' Tag="{Binding Marker}" />
            <TextBlock Name="Header" Text="Header" />
          </Grid>
        </Window>
        """;

    private static MainWindowViewModel OpenPhase8AGrid(string text = Phase8AGrid, MainWindowViewModel? target = null)
    {
        var vm = target ?? CreateViewModel("Phase8AGrid");
        var result = new AxamlImportService().Import(text, "Phase8AGrid.axaml");
        result.RoundTripDocument.SetTextEncoding(new UTF8Encoding(true));
        vm.LoadAxamlImportedDocument(result, "Phase8AGrid.axaml");
        vm.SelectSingleControl(vm.Controls.Single(c => c.Name == "Root"));
        return vm;
    }

    private static int RunPhase8AChecks()
    {
        var passed = 0;
        var failed = 0;

        Check("InsertRemapsImplicitIndexesAndReversesOnAck", () =>
        {
            var source = Phase8AGrid.ReplaceLineEndings("\r\n");
            var vm = OpenPhase8AGrid(source);
            var selected = vm.SelectedControl!.Id;
            RequireCapability(vm.CanEditGridRows && vm.CanEditGridColumns, "Compact source axes were not enabled.");
            vm.InsertGridTrack(true, 0);
            var expected = source.Replace("RowDefinitions='80, *'", "RowDefinitions='*,80,*'")
                .Replace("Grid.Row='1'", "Grid.Row='2'")
                .Replace("Text=\"Header\" />", "Text=\"Header\"  Grid.Row=\"1\"/>");
            var patch = vm.CreateActiveAxamlPatch(source);
            RequireCapability(patch.CanApply && patch.Edits.Count == 3 && patch.PatchedText == expected, vm.StatusText + "\n" + patch.PatchedText);
            RequireCapability(!vm.CreateActiveAxamlPatch(source + "\r\n").CanApply, "Stale source checksum accepted.");
            vm.MarkAxamlRoundTripSaved("Phase8AGrid.axaml", expected);
            RequireCapability(vm.SelectedControl?.Id == selected && vm.ActiveAxamlSourceDocument!.TextEncoding.GetPreamble().Length == 3,
                "ACK lost selection or the BOM metadata.");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == source, "Undo after ACK did not recover exact CRLF, spelling or absent attached attribute.");
            vm.MarkAxamlRoundTripSaved("Phase8AGrid.axaml", source);
            GridEditorUndo(vm, true);
            RequireCapability(Text4C(vm) == expected, "Redo after Undo ACK changed source spelling.");
        });

        Check("ImplicitAxisAddAndUndo", () =>
        {
            var source = Phase8AGrid.Replace(" RowDefinitions='80, *'", "").Replace(" Grid.Row='1'", "");
            var vm = OpenPhase8AGrid(source);
            RequireCapability(vm.LayoutGridRows.Count == 1, "Implicit Grid has more than one visual row.");
            vm.AddGridRowDefinitionCommand.Execute(null);
            var added = Text4C(vm);
            RequireCapability(added.Contains("RowDefinitions=\"*,*\"") && vm.LayoutGridRows.Count == 2, vm.StatusText);
            vm.MarkAxamlRoundTripSaved("Phase8AGrid.axaml", added);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == source, "Undo left an empty or explicit implicit-axis attribute.");
        });

        Check("RemoveOccupiedColumnConfirmsAndRestoresSpan", () =>
        {
            var vm = OpenPhase8AGrid();
            vm.DeleteLayoutGridColumnCommand.Execute(vm.LayoutGridColumns[0]);
            RequireCapability(vm.HasPendingGridRemoval && Text4C(vm) == Phase8AGrid, "Occupied removal changed source before confirmation.");
            vm.ConfirmGridTrackRemovalCommand.Execute(null);
            var patched = Text4C(vm);
            RequireCapability(patched.Contains("ColumnDefinitions='2*,*'") && patched.Contains("Grid.ColumnSpan='1'"), vm.StatusText);
            vm.MarkAxamlRoundTripSaved("Phase8AGrid.axaml", patched);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == Phase8AGrid, "Definition and span must return in one Undo.");
        });

        Check("ReorderAndResizeUseNativeBounds", () =>
        {
            var vm = OpenPhase8AGrid();
            vm.MoveLayoutGridRowUpCommand.Execute(vm.LayoutGridRows[1]);
            RequireCapability(Text4C(vm).Contains("RowDefinitions='*,80'") && vm.Controls.Single(c => c.Name == "Action").GridRow == 0,
                vm.StatusText);
            GridEditorUndo(vm);
            RequireCapability(vm.BeginGridTrackResize(true, 0, 80, 320), "Pixel grip could not start.");
            vm.UpdateGridTrackResize(35);
            RequireCapability(Text4C(vm) == Phase8AGrid, "Pointer move wrote a patch before release.");
            vm.FinishGridTrackResize(true);
            var source = vm.ActiveAxamlSourceDocument!;
            var (root, native) = AxamlLayoutProjection.CreateNativeTree(source, vm.Controls);
            root.Measure(new Size(600, 400));
            root.Arrange(new Rect(0, 0, 600, 400));
            var grid = (Grid)native[vm.SelectedControl!.Id];
            Near(grid.RowDefinitions[0].ActualHeight, 115, "Native Grid Pixel after designer resize");
            RequireCapability(grid.ColumnDefinitions[1].Width.IsStar && Text4C(vm).Contains("RowDefinitions='115,*'"),
                "Grid resize changed unrelated adaptive sizing.");
        });

        Check("ProtectPropertyElementsAndChildExpressions", () =>
        {
            var source = Phase8AGrid.Replace(" RowDefinitions='80, *'", "")
                .Replace("<!-- Keep", "<Grid.RowDefinitions><RowDefinition Height=\"*\" MinHeight=\"25\" /></Grid.RowDefinitions><!-- Keep")
                .Replace("Grid.ColumnSpan='2'", "Grid.ColumnSpan='{Binding Span}'");
            var vm = OpenPhase8AGrid(source);
            RequireCapability(!vm.CanEditGridRows && vm.CanEditGridColumns, "Axis capability is not local to the axis.");
            vm.AddGridRowDefinitionCommand.Execute(null);
            vm.InsertGridTrack(false, 0);
            RequireCapability(Text4C(vm) == source && !vm.HasPendingGridRemoval, "An opaque range or property element was overwritten.");
        });

        Check("PreserveQualifiedAttachedAttribute", () =>
        {
            var source = Phase8AGrid.Replace("Width=\"600\"", "xmlns:ava=\"https://github.com/avaloniaui\" Width=\"600\"")
                .Replace("Grid.Row='1'", "ava:Grid.Row='1'");
            var vm = OpenPhase8AGrid(source);
            vm.InsertGridTrack(true, 0);
            RequireCapability(Text4C(vm) == source && vm.LayoutGridRows.Count == 2,
                "A qualified attached attribute was shadowed by a generated unqualified attribute.");
        });

        Check("RulerUsesZoomAndDoesNotMutateBeforeRelease", () =>
        {
            using var f = new PointerFixture();
            OpenPhase8AGrid(target: f.Vm);
            typeof(FormDesigner.Views.MainWindow).GetMethod("SetSurfaceZoom", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(f.Window, new object?[] { 1.25, null });
            f.Refresh();
            var p = GridEditorHandlePoint(f, "GridRowBoundary_0");
            var moved = p + new Vector(0, 25);
            f.Down(p);
            f.ExpectMode(FormDesigner.Models.DesignerInteractionMode.ResizingGridRow);
            f.Move(moved);
            RequireCapability(Text4C(f.Vm) == Phase8AGrid, "Ruler changed source during pointer move.");
            f.Up(moved);
            f.AssertIdle();
            RequireCapability(Text4C(f.Vm).Contains("RowDefinitions='100,*'"), f.Vm.StatusText);
        });

        Check("ReparentTargetsMeasuredNonUniformGridCell", () =>
        {
            var text = Phase8AGrid.Replace("Text=\"Header\" />", "Text=\"Header\" /><StackPanel Name=\"Panel\" Grid.Column=\"2\" />");
            var vm = OpenPhase8AGrid(text);
            var source = vm.ActiveAxamlSourceDocument!;
            vm.AxamlLayoutBounds = AxamlLayoutProjection.Arrange(source, vm.Controls, 600, 400);
            var root = vm.SelectedControl!;
            var action = vm.Controls.Single(c => c.Name == "Action");
            var stack = vm.Controls.Single(c => c.Name == "Panel");
            RequireCapability(vm.ReparentAxamlControl(action.Id, root.Id, 110, 150), vm.StatusText);
            RequireCapability(action.GridColumn == 1 && action.GridRow == 1, "Commit missed the non-uniform cell.");
            RequireCapability(vm.ReparentAxamlControl(action.Id, stack.Id, 450, 15), vm.StatusText);
            RequireCapability(action.ParentId == stack.Id && Text4C(vm).Contains("{Binding Marker}"), "Reparent lost source identity or expression.");
            GridEditorUndo(vm);
            RequireCapability(action.Id == vm.SelectedControl?.Id && Text4C(vm).Contains("Grid.Column=\"1\""), "Undo failed to restore Grid placement.");
        });

        Check("PointerDropCommitsTheIndicatedCell", () =>
        {
            using var f = new PointerFixture();
            var source = Phase8AGrid.Replace("Name=\"Action\"", "Name=\"Action\" Width=\"140\" Height=\"42\" Content=\"Drag me\"");
            OpenPhase8AGrid(source, f.Vm);
            f.Refresh();
            var action = f.Vm.Controls.Single(c => c.Name == "Action");
            var destination = f.CanvasPoint(110, 150);
            f.Down(f.ControlPoint(action));
            f.Move(destination);
            RequireCapability(f.Surface.GuideOverlay.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "Grid cell 1,1"),
                "The pointer hint disagrees with the measured cell.");
            RequireCapability(Text4C(f.Vm) == source, "The pointer move modified source before Drop.");
            f.Up(destination);
            f.AssertIdle();
            RequireCapability(action.GridColumn == 1 && action.GridRow == 1 && Text4C(f.Vm).Contains("Grid.Column=\"1\""),
                "The authored placement disagrees with the indicated cell.");
        });

        Console.WriteLine($"Phase 8A checks: {passed}/{passed + failed}");
        return failed == 0 ? 0 : 1;

        void Check(string name, Action test)
        {
            try { test(); Console.WriteLine("PASS Phase8A_" + name); passed++; }
            catch (Exception ex) { Console.WriteLine("FAIL Phase8A_" + name + ": " + ex); failed++; }
        }
    }

    private static int ProfilePhase8AGridResize(int count, string outputPath)
    {
        using var fixture = new PointerFixture();
        var document = DropSeed(count, "ToolboxGrid");
        document.DesignWidth = 640;
        document.DesignHeight = 400;
        document.SurfaceGridRowDefinitions = string.Join(",", Enumerable.Repeat("*", document.SurfaceLayoutRows).Prepend("80").SkipLast(1));
        fixture.Vm.LoadDocumentJson(JsonSerializer.Serialize(document));
        fixture.Refresh();

        var point = GridEditorHandlePoint(fixture, "GridRowBoundary_0");
        var moves = new List<object>(30);
        var layoutPasses = 0;
        using var process = Process.GetCurrentProcess();
        fixture.Window.LayoutUpdated += CountLayout;
        try
        {
            fixture.Down(point);
            fixture.ExpectMode(FormDesigner.Models.DesignerInteractionMode.ResizingGridRow);
            for (var index = -5; index < 30; index++)
            {
                var previousLayoutPasses = layoutPasses;
                var gen0 = GC.CollectionCount(0);
                var gen1 = GC.CollectionCount(1);
                var gen2 = GC.CollectionCount(2);
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var start = Stopwatch.GetTimestamp();
                fixture.Move(point + new Vector(0, 5 + index + 5));
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                if (index >= 0)
                    moves.Add(new { Milliseconds = elapsed, AllocatedBytes = allocated, LayoutUpdated = layoutPasses - previousLayoutPasses,
                        Gen0 = GC.CollectionCount(0) - gen0, Gen1 = GC.CollectionCount(1) - gen1, Gen2 = GC.CollectionCount(2) - gen2 });
            }
            fixture.Escape();
            fixture.AssertIdle();
            RequireCapability(fixture.Vm.SurfaceGridRowDefinitions == document.SurfaceGridRowDefinitions,
                "Cancel changed the authored document while profiling resize.");
        }
        finally
        {
            fixture.Window.LayoutUpdated -= CountLayout;
        }
        process.Refresh();
        File.WriteAllText(outputPath, JsonSerializer.Serialize(new { Controls = count, process.PeakWorkingSet64, Moves = moves },
            new JsonSerializerOptions { WriteIndented = true }));
        return 0;

        void CountLayout(object? sender, EventArgs e) => layoutPasses++;
    }
}
