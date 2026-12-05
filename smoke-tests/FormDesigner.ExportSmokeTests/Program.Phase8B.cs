using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.DesignerSystem.Metadata;
using FormDesigner.Models;
using FormDesigner.ViewModels;
using FormDesigner.Views;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static MainWindowViewModel Phase8BScene(string layout = "Grid")
    {
        var vm = GridFirstVm();
        if (layout == "Canvas")
        {
            vm.NewFormLayoutChoice = MainWindowViewModel.NewFormCanvasChoice;
            vm.NewProjectEditorCommand!.Execute(null);
        }
        vm.DataGridExportMode = MainWindowViewModel.DataGridExportModeReal;
        var appearance = vm.AppearanceDraft();
        appearance.Resources.Add(new("CustomersAccent", "SolidColorBrush", "#2468AC", "Light"));
        appearance.Resources.Add(new("CustomersAccent", "SolidColorBrush", "#AC6824", "Dark"));
        appearance.Resources.Add(new("CustomerFontSize", "Double", "19"));
        vm.SaveAppearance(vm.ActiveDocumentId, appearance);
        var source = new BindingSourceModel { Name = "Customers", Path = "Customers", ItemTypeName = "CustomerRow" };
        source.Fields.Add(new() { Header = "Customer", Path = "Name", SampleValue = "Alice", ColumnKind = "Template", Width = "2*" });
        source.Fields.Add(new() { Header = "Enabled", Path = "Enabled", SampleValue = "true", TypeName = "bool", ColumnKind = "CheckBox", Width = "Auto" });
        source.Fields.Add(new() { Header = "Email", Path = "Email", SampleValue = "alpha@example.test", ColumnKind = "Text", Width = "*" });
        vm.BindingSources.Add(source);
        var grid = vm.CreateControl("DataGrid", 0, 0);
        grid.Name = "CustomerGrid";
        grid.AutoGenerateColumns = false;
        grid.BindingSourceId = source.Id;
        grid.Width = 560;
        grid.Height = 300;
        grid.WidthMode = grid.HeightMode = "Fixed";
        grid.ShowFilterRow = false;
        grid.ShowGroupPanel = false;
        var rows = source.Fields.ToArray();
        using var display = new CellDraftLease(vm.OpenDataGridCellTemplate(null, rows));
        var stack = display.Vm.CreateControl("StackPanel", 0, 0);
        var title = display.Vm.CreateControl("TextBlock", 0, 0, stack.Id);
        title.Name = "CellTitle";
        display.Vm.SelectSingleControl(title);
        Commit6A(display.Vm, PropertyValueKind.Binding, "{Binding Name}");
        Commit6A(display.Vm, PropertyValueKind.DynamicResource, "{DynamicResource CustomersAccent}", "Foreground");
        Commit6A(display.Vm, PropertyValueKind.StaticResource, "{StaticResource CustomerFontSize}", "FontSize");
        var subtitle = display.Vm.CreateControl("TextBlock", 0, 0, stack.Id);
        subtitle.Name = "CellEmail";
        display.Vm.SelectSingleControl(subtitle);
        Commit6A(display.Vm, PropertyValueKind.Binding, "{Binding Path=Email, TargetNullValue='(нет email)'}");
        source.Fields[0].CellTemplate = display.Vm.CaptureDataGridCellTemplate();
        using var editor = new CellDraftLease(vm.OpenDataGridCellTemplate(null, rows));
        var input = editor.Vm.CreateControl("TextBox", 0, 0);
        input.Name = "CellInput";
        editor.Vm.SelectSingleControl(input);
        Commit6A(editor.Vm, PropertyValueKind.Binding, "{Binding Path=Name, Mode=TwoWay}");
        source.Fields[0].CellEditingTemplate = editor.Vm.CaptureDataGridCellTemplate();

        var detail = vm.CreateControl("TextBlock", 0, 330);
        detail.Name = "CustomerDetail";
        if (layout == "Grid")
        {
            vm.SurfaceGridRowDefinitions = "*,50";
            vm.SurfaceLayoutRows = 2;
            detail.GridRow = 1;
        }
        vm.SelectSingleControl(detail);
        var textRow = vm.PropertyGridCategories.SelectMany(c => c.Rows).Single(r => r.Key == "Text" && r.CanEditExpression);
        var master = vm.OpenPropertyExpressionEditor(textRow)!.SelectedRowPaths.Single(p => p.Path == "SelectedItem.Name");
        RequireCapability(master.ElementName == grid.Name && PropertyExpressions.TryBinding(master, out _, out _), "Master-detail fields missing.");
        PropertyExpressions.TryBinding(master, out var expression, out _);
        Commit6A(vm, PropertyValueKind.Binding, expression);
        return vm;
    }

    private sealed class CellDraftLease(MainWindowViewModel vm) : IDisposable
    {
        public MainWindowViewModel Vm { get; } = vm;
        public void Dispose() => Vm.CloseItemTemplate();
    }

    private static int RunPhase8BChecks()
    {
        var passed = 0;
        var failed = 0;
        Check("CellTemplatesJSONAndMasterDetail", () =>
        {
            var vm = Phase8BScene();
            var restored = GridFirstVm();
            try
            {
                restored.LoadDocumentJson(vm.ExportWorkspaceJson());
                restored.GenerateXaml();
                var doc = XElement.Parse(restored.GeneratedXaml);
                var names = doc.Descendants().Select(e => e.Name.LocalName).ToArray();
                RequireCapability(names.Contains("DataGridTemplateColumn.CellTemplate") && names.Contains("DataGridTemplateColumn.CellEditingTemplate")
                    && names.Contains("DataGridTextColumn") && names.Contains("DataGridCheckBoxColumn"), "Column types or template slots lost after JSON.");
                RequireCapability(restored.GeneratedXaml.Contains("SelectedItem.Name") && restored.GeneratedXaml.Contains("Mode=TwoWay"), "Binding semantics lost.");
            }
            finally { Dispose5AProfileVm(restored); Dispose5AProfileVm(vm); }
        });
        Check("ColumnEditorBatch", () =>
        {
            var vm = Phase8BScene();
            try
            {
                var source = vm.BindingSources.Single();
                using var editor = new DataGridColumnEditorViewModel(vm, vm.Controls.Single(c => c.Type == "DataGrid"), source);
                editor.SelectedItem!.Field.Header = "Changed";
                editor.MoveSelectedColumn(1);
                editor.ApplyChanges();
                RequireCapability(source.Fields.Any(f => f.Header == "Changed" && f.CellEditingTemplate != null), "Editor lost template while reordering.");
                GridEditorUndo(vm);
                RequireCapability(vm.BindingSources.Single().Fields.Any(f => f.Header == "Customer" && f.CellTemplate != null), "Undo did not restore header and templates.");
                GridEditorUndo(vm, redo: true);
                RequireCapability(vm.BindingSources.Single().Fields.Any(f => f.Header == "Changed"), "Redo did not restore header.");
            }
            finally { Dispose5AProfileVm(vm); }
        });
        Check("ColumnDialogUsesSharedDesignerAndAppliesTemplate", () =>
        {
            using var fixture = new PointerFixture();
            var seed = Phase8BScene();
            try { fixture.Vm.LoadDocumentJson(seed.ExportWorkspaceJson()); }
            finally { Dispose5AProfileVm(seed); }
            var grid = fixture.Vm.Controls.Single(c => c.Type == "DataGrid");
            fixture.Vm.SelectSingleControl(grid);
            fixture.Refresh();
            var columns = new DataGridColumnEditorWindow(fixture.Vm, grid, fixture.Vm.BindingSources.Single())
                { ShowActivated = false, ShowInTaskbar = false };
            try
            {
                columns.Show(fixture.Window);
                NativeItemsUiWait(100);
                Click(columns, "CellEditingTemplate…");
                var workspace = fixture.Window.FindControl<Control>("TemplateWorkspace")!;
                RequireCapability(workspace.IsVisible && !columns.IsVisible && workspace.DataContext is MainWindowViewModel,
                    "Column action did not open the shared template workspace.");
                var draft = (MainWindowViewModel)workspace.DataContext!;
                draft.Controls.Single(c => c.Type == "TextBox").Name = "RevisedCellInput";
                Click(workspace, "Применить");
                RequireCapability(!workspace.IsVisible && columns.IsVisible, "Template Apply did not restore the column editor.");
                Click(columns, "Применить");
                var applied = fixture.Vm.BindingSources.Single().Fields.Single(f => f.Path == "Name").CellEditingTemplate!;
                RequireCapability(applied.Controls.Single().Name == "RevisedCellInput" && fixture.Vm.SelectedControl?.Id == grid.Id,
                    "Column Apply lost the edited template or selected DataGrid.");
            }
            finally { if (columns.IsVisible) columns.Close(); }

            static void Click(Control host, string label)
            {
                var button = host.GetVisualDescendants().OfType<Button>().Single(control => Equals(control.Content, label));
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                NativeItemsUiWait(60);
            }
        });
        foreach (var axaml in new[] { false, true })
            Check(axaml ? "AxamlPreviewCell" : "LegacyPreviewCell", () =>
            {
                var vm = Phase8BScene();
                try
                {
                    vm.BindingSources.Single().UseDemoData = true;
                    using var preview = ShowDataGridRegressionPreview(vm, axaml);
                    var grid = preview.Window.GetVisualDescendants().OfType<DataGrid>().SingleOrDefault()
                        ?? throw new InvalidOperationException(string.Join(" | ", preview.Window.GetVisualDescendants().OfType<TextBlock>()
                            .Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).Take(14)));
                    var column = grid.Columns.OfType<DataGridTemplateColumn>().Single();
                    RequireCapability(column.CellTemplate != null && column.CellEditingTemplate != null, "Preview templates are absent.");
                    RequireCapability(grid.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Name == "CellTitle"
                        && !string.IsNullOrWhiteSpace(label.Text) && label.FontSize == 19), "No resolved row binding or font resource in Preview.");
                }
                finally { Dispose5AProfileVm(vm); }
            });
        Check("ImportedColumnBindingLiteralAndExactUndo", () =>
        {
            const string text = "<Window xmlns='https://github.com/avaloniaui'><DataGrid Name='Customers'><DataGrid.Columns><!--keep-->"
                + "<DataGridTextColumn Header='Имя' Binding='{Binding Name}' IsReadOnly='False' Width='Auto'/>"
                + "<DataGridTemplateColumn Header='Status'><DataGridTemplateColumn.CellTemplate><DataTemplate><TextBlock Text='{CompiledBinding Status}'/></DataTemplate></DataGridTemplateColumn.CellTemplate></DataGridTemplateColumn>"
                + "</DataGrid.Columns></DataGrid></Window>";
            var vm = GridFirstVm();
            try
            {
                vm.LoadAxamlImportedDocument(new AxamlImportService().Import(text, "Phase8B.axaml"), "Phase8B.axaml");
                var owner = vm.Controls.Single(c => c.Name == "Customers");
                vm.SelectSingleControl(owner);
                RequireCapability(vm.PropertyGridCategories.SelectMany(c => c.Rows).Any(r => r.Key == "DataGrid.Columns"
                    && r.Editor == PropertyGridEditorKind.ColumnCollection), "Imported DataGrid has no Inspector action for the column editor.");
                var binding = vm.StyleFields.Single(f => f.Property == "Binding");
                var width = vm.StyleFields.Single(f => f.Property == "Width");
                var save = typeof(MainWindowViewModel).GetMethod("SaveSourceDataGridColumns", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .CreateDelegate<Action<string, DesignControlModel, IReadOnlyList<(StyleSourceValue Field, string Value)>>>(vm);
                try
                {
                    save(vm.ActiveDocumentId, owner, new[] { (binding, "{Binding Email}"), (width, "-20") });
                    throw new Exception("Invalid column width should block the complete batch.");
                }
                catch (InvalidOperationException) { }
                RequireCapability(Text4C(vm) == text, "A rejected batch partially applied the binding.");
                save(vm.ActiveDocumentId, owner, new[] { (binding, "{Binding Email}"), (width, "2*") });
                var changed = text.Replace("{Binding Name}", "{Binding Email}").Replace("Width='Auto'", "Width='2*'");
                RequireCapability(Text4C(vm) == changed && !vm.CreateActiveAxamlPatch(text + " ").CanApply, "Source patch changed unrelated template or ignored conflict.");
                vm.MarkAxamlRoundTripSaved("Phase8B.axaml", changed);
                GridEditorUndo(vm);
                RequireCapability(Text4C(vm) == text, "Undo after ACK changed opaque content.");
                GridEditorUndo(vm, redo: true);
                RequireCapability(Text4C(vm) == changed, "One Redo did not restore the entire batch.");
            }
            finally { Dispose5AProfileVm(vm); }
        });
        Console.WriteLine($"Phase 8B checks: {passed}/{passed + failed}");
        return failed == 0 ? 0 : 1;

        void Check(string name, Action test)
        {
            try { test(); Console.WriteLine("PASS Phase8B_" + name); passed++; }
            catch (Exception ex) { Console.WriteLine("FAIL Phase8B_" + name + ": " + ex); failed++; }
        }
    }

    private static int ExportPhase8BFixtures(string output)
    {
        foreach (var layout in new[] { "Grid", "Canvas" })
        {
            var vm = Phase8BScene(layout);
            try
            {
                var json = vm.ExportWorkspaceJson();
                vm.LoadDocumentJson(json);
                Pump(vm.ExportCurrentResultToProjectAsync(Path.Combine(output, layout)));
            }
            finally { Dispose5AProfileVm(vm); }
        }
        return 0;
    }

    private static int ProfilePhase8BColumns(string output)
    {
        var samples = new List<object>();
        foreach (var count in new[] { 5, 20, 50 })
        {
            var vm = GridFirstVm();
            try
            {
                var grid = vm.CreateControl("DataGrid", 0, 0);
                var source = new BindingSourceModel { Name = "Profile" };
                for (var index = 0; index < count; index++)
                    source.Fields.Add(new() { Path = "Field" + index, Header = "Column " + index });
                vm.BindingSources.Add(source);
                grid.BindingSourceId = source.Id;
                for (var iteration = -5; iteration < 30; iteration++)
                {
                    var bytes = GC.GetAllocatedBytesForCurrentThread();
                    var collections = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
                    var start = Stopwatch.GetTimestamp();
                    var window = new DataGridColumnEditorWindow(vm, grid, source);
                    var editor = (DataGridColumnEditorViewModel)window.DataContext!;
                    var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    var allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    RequireCapability(editor.FilteredFields.Count == count, "Editor did not show all schema fields.");
                    if (iteration >= 0)
                    {
                        using var process = Process.GetCurrentProcess();
                        samples.Add(new { Columns = count, Milliseconds = elapsed, AllocatedBytes = allocated,
                            GC = Enumerable.Range(0, 3).Select(g => GC.CollectionCount(g) - collections[g]).ToArray(),
                            process.PeakWorkingSet64 });
                    }
                    editor.Dispose();
                    window.Close();
                }
            }
            finally { Dispose5AProfileVm(vm); }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(samples));
        return 0;
    }
}
