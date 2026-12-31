using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FormDesigner.EditorCommands;
using FormDesigner.Models;
using FormDesigner.ViewModels;
using FormDesigner.Views;
using System.Text.Json;
using System.Xml.Linq;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static int RunSharedJsonGridChecks(string output, bool testOwners = false, bool testFilters = false,
        bool testSort = false, bool testSqlSort = false, bool testMultiSort = false)
    {
        const string first = "CustomerGrid", second = "ReviewGrid";
        Directory.CreateDirectory(output);
        int passed = 0, failed = 0;

        static MainWindowViewModel Scene(string layout = "Grid")
        {
            var vm = GridFirstVm();
            if (layout == "Canvas")
            {
                vm.NewFormLayoutChoice = MainWindowViewModel.NewFormCanvasChoice;
                vm.NewProjectEditorCommand!.Execute(null);
            }
            else
            {
                vm.SurfaceLayoutRows = 2;
                vm.SurfaceGridRowDefinitions = "*,*";
                vm.SurfaceLayoutColumns = 1;
                vm.SurfaceGridColumnDefinitions = "*";
            }
            vm.DesignWidth = 680;
            vm.DesignHeight = 570;
            vm.DataGridExportMode = MainWindowViewModel.DataGridExportModeReal;
            var source = new BindingSourceModel { Name = "Customers", Path = "Customers", ItemTypeName = "CustomerRow" };
            source.Fields.Add(new() { Path = "Name", Header = "Customer", SampleValue = "Alice", ColumnKind = "Text", Width = "2*" });
            source.Fields.Add(new() { Path = "Enabled", Header = "Enabled", SampleValue = "true", TypeName = "bool", ColumnKind = "CheckBox", Width = "Auto" });
            source.Fields.Add(new() { Path = "Email", Header = "Email", SampleValue = "alice@test", ColumnKind = "Text", Width = "*" });
            vm.BindingSources.Add(source);
            for (var i = 0; i < 2; i++)
            {
                var grid = vm.CreateControl("DataGrid", 8, 8 + 265 * i);
                grid.Name = i == 0 ? first : second;
                grid.AutoGenerateColumns = false;
                grid.BindingSourceId = source.Id;
                grid.Width = 560;
                grid.Height = 240;
                grid.WidthMode = grid.HeightMode = "Fixed";
                if (layout == "Grid") grid.GridRow = i;
                grid.ShowFilterRow = grid.ShowGroupPanel = grid.AllowGrouping = false;
            }
            return vm;
        }

        static DesignControlModel Grid(MainWindowViewModel vm, string name) => vm.Controls.Single(c => c.Name == name);
        static DataGridColumnEditorViewModel Draft(MainWindowViewModel vm, string name) =>
            new(vm, Grid(vm, name), vm.BindingSources.Single(s => s.Id == Grid(vm, name).BindingSourceId));
        static string Schema(MainWindowViewModel vm) => JsonSerializer.Serialize(vm.BindingSources.Single().Fields);
        static BindingFieldModel Field(DataGridColumnEditorViewModel editor, string path) =>
            editor.FilteredFields.Single(item => item.Field.Path == path).Field;
        static void Configure(DataGridColumnEditorViewModel editor, bool primary)
        {
            RequireCapability(editor.IsLocalLayout && !editor.CanEditSchema, "Shared grid edits the source schema.");
            var name = Field(editor, "Name");
            var enabled = Field(editor, "Enabled");
            name.Width = primary ? "180" : "145";
            name.Header = primary ? "Редактор" : "Просмотр";
            name.ColumnBindingMode = primary ? "TwoWay" : "OneWay";
            name.IsColumnReadOnly = !primary;
            enabled.Width = primary ? "100" : "120";
            enabled.Header = primary ? "Enabled" : "Флаг";
            enabled.ColumnBindingMode = "TwoWay";
            if (primary)
            {
                editor.SelectedItem = editor.FilteredFields.Single(item => item.Field.Path == "Email");
                editor.DeleteSelectedColumn();
                RequireCapability(editor.CanAddColumn, "Removal did not make Email available for reinsertion.");
            }
            else
            {
                var email = Field(editor, "Email");
                email.Width = "140";
                email.IsColumnReadOnly = true;
                email.ColumnBindingMode = "OneWay";
                editor.SelectedItem = editor.FilteredFields.Single(item => item.Field.Path == "Name");
                editor.MoveSelectedColumn(1);
                editor.MoveSelectedColumn(1);
            }
        }

        static void Verify(MainWindowViewModel vm)
        {
            var source = vm.BindingSources.Single();
            foreach (var owner in new[] { first, second })
            {
                var grid = Grid(vm, owner);
                RequireCapability(grid.BindingSourceId == source.Id && grid.DataGridColumns != null,
                    "Grid lost its layout or copied the data source.");
                vm.SelectSingleControl(grid);
                var fields = vm.SelectedGridColumnsForControl;
                var expected = owner == first ? "Name:Редактор:180,Enabled:Enabled:100" : "Enabled:Флаг:120,Email:Email:140,Name:Просмотр:145";
                RequireCapability(string.Join(",", fields.Select(f => $"{f.Path}:{f.Header}:{f.Width}")) == expected &&
                    vm.SelectedDataGridColumnCountText == $"Columns: {fields.Count}/{fields.Count}", "Wrong grid columns " + owner);
                using var draft = Draft(vm, owner);
                RequireCapability(draft.FilteredFields.Select(i => i.Field.Path).SequenceEqual(fields.Select(f => f.Path)) &&
                    Field(draft, "Name").IsColumnReadOnly == (owner == second), "Reopened draft has the wrong column order or access.");
            }
            vm.GenerateXaml();
            var grids = XElement.Parse(vm.GeneratedXaml).Descendants().Where(n => n.Name.LocalName == "DataGrid").ToArray();
            RequireCapability(grids.Length == 2 && grids.Select(n => (string?)n.Attribute("ItemsSource")).Distinct().Single() == "{Binding CustomersView}" &&
                grids.Single(x => x.Attribute("SelectedItem") != null).Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == first),
                "A local layout duplicated the collection or shared the CRUD selection.");
        }

        if (testMultiSort) return RunMultiGridSortChecks(output, Scene, Configure);
        if (testSqlSort) return RunNullableSqlSortChecks(output, Scene);
        if (testSort) return RunInitialGridSortChecks(output, Scene, Configure);
        if (testFilters) return RunIndependentGridFilterChecks(output, Scene, Configure);
        if (testOwners) return RunSharedGridOwnerChecks(output, Scene, Configure);

        Check("LegacyNoMigrationOnOpenOrApply", vm =>
        {
            var json = vm.ExportWorkspaceJson();
            RequireCapability(!json.Contains("\"DataGridColumns\""), "Legacy JSON acquired an empty override.");
            vm.LoadDocumentJson(json);
            var original = Schema(vm);
            using (var draft = Draft(vm, second)) draft.ApplyChanges();
            using (var draft = Draft(vm, first)) { Configure(draft, true); draft.CancelChanges(); }
            vm.GenerateXaml();
            var grids = XElement.Parse(vm.GeneratedXaml).Descendants().Where(n => n.Name.LocalName == "DataGrid").ToArray();
            RequireCapability(grids.Length == 2 && grids.All(g => g.Attribute("SelectedItem")?.Value.Contains("SelectedCustomerRow") == true &&
                g.Descendants().Count(c => c.Name.LocalName is "DataGridTextColumn" or "DataGridCheckBoxColumn") == 3) &&
                !vm.ExportWorkspaceJson().Contains("\"DataGridColumns\"") && original == Schema(vm), "Old selection or fields changed without Apply.");
        });

        Check("IndependentSources", vm =>
        {
            var original = Schema(vm);
            var other = vm.BindingSources.Single().Clone();
            other.Id = Guid.NewGuid().ToString("N");
            other.Path = other.Name = "Other";
            vm.BindingSources.Add(other);
            Grid(vm, second).BindingSourceId = other.Id;
            using var draft = Draft(vm, second);
            RequireCapability(!draft.IsLocalLayout, "Detached source unexpectedly changed behavior.");
            Field(draft, "Name").Header = "Changed";
            draft.ApplyChanges();
            RequireCapability(other.Fields.First().Header == "Changed" && JsonSerializer.Serialize(vm.BindingSources.First().Fields) == original &&
                Grid(vm, second).DataGridColumns == null, "Separate source was modified.");
        });

        Check("TwoDialogsAndAtomicHistory", vm =>
        {
            var original = Schema(vm);
            var leftId = Grid(vm, first).Id;
            var rightId = Grid(vm, second).Id;
            vm.SelectSingleControl(Grid(vm, second));
            using var left = Draft(vm, first);
            using var right = Draft(vm, second);
            Configure(left, true);
            Configure(right, false);
            left.ApplyChanges();
            RequireCapability(Grid(vm, second).DataGridColumns == null && vm.SelectedControl?.Id == rightId &&
                Schema(vm) == original, "Editing the first grid mutated its sibling or stole selection.");
            right.ApplyChanges();
            Verify(vm);
            GridEditorUndo(vm);
            RequireCapability(Grid(vm, first).DataGridColumns?.Count == 2 && Grid(vm, second).DataGridColumns == null,
                "Two independent Apply operations were merged.");
            GridEditorUndo(vm);
            RequireCapability(Grid(vm, first).DataGridColumns == null && Grid(vm, second).DataGridColumns == null &&
                Schema(vm) == original, "Undo did not restore legacy inheritance.");
            GridEditorUndo(vm, redo: true);
            GridEditorUndo(vm, redo: true);
            Verify(vm);
            RequireCapability(Grid(vm, first).Id == leftId && Grid(vm, second).Id == rightId && Schema(vm) == original, "Redo remapped the data.");
        });

        Check("StaleSchemaAndLayout", vm =>
        {
            static void Rejected(DataGridColumnEditorViewModel editor)
            {
                try { editor.ApplyChanges(); }
                catch (InvalidOperationException) { return; }
                throw new Exception("Stale or invalid column configuration was saved.");
            }
            using var old = Draft(vm, first);
            using var current = Draft(vm, first);
            Configure(current, true);
            current.ApplyChanges();
            Field(old, "Name").Width = "333";
            Rejected(old);
            using var invalid = Draft(vm, second);
            var changed = Field(invalid, "Name");
            changed.Path = "Unknown";
            Rejected(invalid);
            changed.Path = "Enabled";
            Rejected(invalid);
            using var stale = Draft(vm, second);
            Configure(stale, false);
            vm.BindingSources.Single().Fields[0].CanWrite = false;
            Rejected(stale);
            using var readOnly = Draft(vm, first);
            Field(readOnly, "Name").Header = "test";
            Rejected(readOnly);
            RequireCapability(Grid(vm, second).DataGridColumns == null && Grid(vm, first).DataGridColumns!.First().Width == "180",
                "Rejected edits leaked into the document.");
        });

        Check("OneOverrideThreeTables", vm =>
        {
            var source = vm.BindingSources.Single();
            var third = vm.CreateControl("DataGrid", 8, 8);
            third.Name = "HistoryGrid";
            third.BindingSourceId = source.Id;
            using (var right = Draft(vm, second)) { Configure(right, false); right.ApplyChanges(); }
            source.Fields[0].Header = "Shared default";
            vm.LoadDocumentJson(vm.ExportWorkspaceJson());
            vm.GenerateXaml();
            var grids = XElement.Parse(vm.GeneratedXaml).Descendants().Where(n => n.Name.LocalName == "DataGrid").ToList();
            RequireCapability(grids.Count == 3 && grids.All(g => g.Attribute("ItemsSource")?.Value == "{Binding CustomersView}") &&
                grids.Single(g => g.Attribute("SelectedItem") != null).Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == first),
                "A secondary override made the wrong grid the CRUD owner.");
            foreach (var owner in new[] { first, second, "HistoryGrid" })
            {
                using var editor = Draft(vm, owner);
                RequireCapability(Field(editor, "Name").Header == (owner == second ? "Просмотр" : "Shared default") &&
                    (Grid(vm, owner).DataGridColumns != null) == (owner == second), "Default changes crossed local boundaries.");
            }
        });

        Check("StaleInlineAndWidth", vm =>
        {
            var old = Schema(vm);
            Grid(vm, first).AutoGenerateColumns = true;
            vm.SelectSingleControl(Grid(vm, first));
            var inline = vm.SelectedGridColumnsForControl;
            inline[0].Width = "182";
            inline[1].Width = "101";
            RequireCapability(!Grid(vm, first).AutoGenerateColumns && Grid(vm, first).DataGridColumns?.First().Width == "182" &&
                Grid(vm, first).DataGridColumns?[1].Width == "101" && Grid(vm, second).DataGridColumns == null, "Inline widths crossed grids.");
            vm.SelectSingleControl(Grid(vm, second));
            inline[0].Width = "300";
            RequireCapability(Grid(vm, first).DataGridColumns!.First().Width == "182" &&
                Schema(vm) == old && Grid(vm, second).DataGridColumns == null, "Late inline edit changed another selection.");
        });

        Check("SchemaRefreshBlocksBrokenExport", vm =>
        {
            using (var left = Draft(vm, first)) { Configure(left, true); left.ApplyChanges(); }
            vm.GenerateXaml();
            var source = vm.BindingSources.Single();
            var folder = Path.Combine(output, "orphan");
            var zip = folder + ".zip";
            source.Fields[0].Path = "Renamed";
            try { Pump(vm.ExportCurrentResultToProjectAsync(folder)); throw new Exception("Stale column exported."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains(first)) { }
            source.Fields[0].Path = "Name";
            source.Fields[0].CanWrite = false;
            try { Pump(vm.ExportCurrentResultAsZipAsync(zip)); throw new Exception("Stale TwoWay binding exported."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains(first)) { }
            RequireCapability(!Directory.Exists(folder) && !File.Exists(zip) && Grid(vm, first).DataGridColumns!.First().Path == "Name",
                "Invalid export left partial files or rewrote a local path.");
        });

        Check("ColumnRemovalAndRestore", vm =>
        {
            using (var left = Draft(vm, first)) { Configure(left, true); left.ApplyChanges(); }
            using var restore = Draft(vm, first);
            restore.CreateColumnsFromBindingSource();
            RequireCapability(!restore.CanAddColumn && Field(restore, "Email").SampleValue == "alice@test", "Cannot restore from the real schema.");
            Field(restore, "Email").IsVisible = false;
            restore.ApplyChanges();
            var before = Schema(vm);
            vm.LoadDocumentJson(vm.ExportWorkspaceJson());
            vm.SelectSingleControl(Grid(vm, first));
            RequireCapability(vm.SelectedDataGridColumnCountText == "Columns: 2/3" && !vm.SelectedGridColumnsForControl.Single(f => f.Path == "Email").IsVisible,
                "Hidden column not restored.");
            vm.SelectSingleControl(Grid(vm, second));
            RequireCapability(vm.SelectedDataGridColumnCountText == "Columns: 3/3" && Schema(vm) == before, "Visibility leaked into the source.");
            var clone = Grid(vm, first).Clone();
            clone.DataGridColumns!.First().Width = "222";
            RequireCapability(Grid(vm, first).DataGridColumns!.First().Width == "180", "Duplicate shares mutable column state.");
            clone.BindingSourceId = "different";
            RequireCapability(clone.DataGridColumns == null, "Rebinding inherited columns of the previous source.");
        });

        Check("DataTabRestoreOnlyThisGrid", vm =>
        {
            var source = vm.BindingSources.Single();
            source.Fields[2].IsVisible = false;
            var old = Schema(vm);
            vm.SelectSingleControl(Grid(vm, first));
            using (var left = Draft(vm, first)) { Configure(left, true); left.ApplyChanges(); }
            vm.CreateColumnsFromSelectedBindingSourceCommand.Execute(null);
            RequireCapability(Schema(vm) == old && Grid(vm, second).DataGridColumns == null &&
                vm.SelectedGridColumnsForControl.Count(f => f.IsVisible) == 3 &&
                vm.SelectedGridColumnsForControl.First().Header == "Редактор", "Data tab rewrote the shared schema or local overrides.");
            GridEditorUndo(vm);
            RequireCapability(Grid(vm, first).DataGridColumns?.Count == 2 && Schema(vm) == old, "Restore fields was not atomic.");
            GridEditorUndo(vm, redo: true);
            vm.SelectSingleControl(Grid(vm, second));
            RequireCapability(vm.SelectedDataGridColumnCountText == "Columns: 2/3" && Grid(vm, first).DataGridColumns?.Count == 3,
                "Restored hidden field migrated to the second grid.");
        });

        Check("LocalVisibilityFilter", vm =>
        {
            var source = vm.BindingSources.Single();
            source.Fields[2].IsVisible = false;
            Grid(vm, second).ShowFilterRow = true;
            using (var right = Draft(vm, second))
            {
                Field(right, "Email").IsVisible = true;
                right.ApplyChanges();
            }
            vm.GenerateXaml();
            RequireCapability(!source.Fields[2].IsVisible &&
                vm.GeneratedXaml.Contains("Binding CustomerRowEmailFilter") &&
                vm.GeneratedCSharp.Contains("private string customerRowEmailFilter ="),
                "Visible local column has no corresponding filter property.");
        });

        Check("TemplateSourceIdRemap", vm =>
        {
            using (var left = Draft(vm, first)) { Configure(left, true); left.ApplyChanges(); }
            using (var right = Draft(vm, second)) { Configure(right, false); right.ApplyChanges(); }
            var before = vm.CreatePreviewDocumentSnapshot();
            var oldId = vm.BindingSources.Single().Id;
            vm.InsertTemplateCommand.Execute(new ReusableTemplateModel { Controls = before.Controls, BindingSources = before.BindingSources });
            var copies = vm.Controls.Where(c => c.BindingSourceId != oldId).ToArray();
            RequireCapability(copies.Length == 2 && copies.All(c => c.BindingSourceId == vm.BindingSources.Single(s => s.Id != oldId).Id)
                && copies.Single(c => c.DataGridColumns?.Count == 2).DataGridColumns!.First().Header == "Редактор"
                && copies.Single(c => c.DataGridColumns?.Count == 3).DataGridColumns!.Single(f => f.Path == "Name").Header == "Просмотр",
                "Template source remap lost local columns.");
        });

        Check("DetachWithoutRebind", vm =>
        {
            var source = vm.BindingSources.Single();
            source.SourceAssemblyPath = Path.GetFullPath(Path.Combine(output, "SchemaOnly.dll"));
            using (var left = Draft(vm, first)) { Configure(left, true); left.ApplyChanges(); }
            vm.RemoveImportedDll(new ImportedDllInfoModel { AssemblyPath = source.SourceAssemblyPath, FileName = "SchemaOnly.dll" });
            vm.LoadDocumentJson(vm.ExportWorkspaceJson());
            var detached = vm.BindingSources.Single();
            RequireCapability(detached.Id != source.Id && detached.SourceKind == "ManualDetached"
                && vm.Controls.All(c => c.BindingSourceId == detached.Id)
                && Grid(vm, first).DataGridColumns?.First().Header == "Редактор" && Grid(vm, second).DataGridColumns == null,
                "Detaching the same schema lost the layout.");
        });

        Check("LegacyTemplateIsolation", vm =>
        {
            var template = Phase8BScene();
            try
            {
                var source = vm.BindingSources.Single();
                var field = template.BindingSources.Single().Fields.First();
                source.Fields[0] = field.Clone();
                var old = Schema(vm);
                using var draft = Draft(vm, first);
                var local = Field(draft, "Name");
                local.CellEditingTemplate!.Controls.Single().Name = "LocalEdit";
                draft.ApplyChanges();
                vm.LoadDocumentJson(vm.ExportWorkspaceJson());
                using var left = Draft(vm, first);
                using var right = Draft(vm, second);
                RequireCapability(Field(left, "Name").CellEditingTemplate!.Controls.Single().Name == "LocalEdit" &&
                    Field(right, "Name").CellEditingTemplate!.Controls.Single().Name != "LocalEdit" && Schema(vm) == old,
                    "Local template edited the shared template.");
            }
            finally { Dispose5AProfileVm(template); }
        });

        foreach (var axaml in new[] { false, true })
        Check(axaml ? "AxamlPreview" : "LegacyPreview", vm =>
        {
            vm.BindingSources.Single().UseDemoData = true;
            using (var left = Draft(vm, first)) { Configure(left, true); left.ApplyChanges(); }
            using (var right = Draft(vm, second)) { Configure(right, false); right.ApplyChanges(); }
            using var preview = ShowDataGridRegressionPreview(vm, axaml);
            var grids = preview.Window.GetVisualDescendants().OfType<DataGrid>().ToArray();
            RequireCapability(grids.Length == 2, "Two native preview controls required. " +
                string.Join(" ", preview.Window.GetVisualDescendants().OfType<TextBlock>().Take(8).Select(t => t.Text)));
            var a = grids.Single(g => g.Columns.Count == 2);
            var b = grids.Single(g => g.Columns.Count == 3);
            RequireCapability(ReferenceEquals(a.ItemsSource, b.ItemsSource) && a.ItemsSource != null &&
                a.Columns[0].Width.Value == 180 && b.Columns[0].Width.Value == 120 &&
                a.Columns[0].Header?.ToString() == "Редактор" && b.Columns[0].Header?.ToString() == "Флаг",
                "Preview shared the layout or copied the collection.");
            var rows = a.ItemsSource!.Cast<object>().Take(2).ToArray();
            RequireCapability(rows.Length == 2, "Missing demo rows.");
            a.SelectedItem = rows[0];
            b.SelectedItem = rows[1];
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            RequireCapability(a.SelectedItem == rows[0] && b.SelectedItem == rows[1] &&
                a.GetVisualDescendants().OfType<DataGridRow>().Any(r => r.DataContext == rows[0]) &&
                b.GetVisualDescendants().OfType<DataGridRow>().Any(r => r.DataContext == rows[0]),
                "Preview row references or selections crossed.");
        });

        foreach (var layout in new[] { "Grid", "Canvas" })
        Check("WindowSaveReopenExport" + layout, seed =>
        {
            using var f = new PointerFixture();
            var vm = f.Vm;
            vm.LoadDocumentJson(seed.ExportWorkspaceJson());
            var old = Schema(vm);
            foreach (var owner in new[] { first, second })
            {
                vm.SelectSingleControl(Grid(vm, owner));
                f.Refresh();
                RequireCapability(vm.TryExecuteEditorCommand(EditorCommandId.OpenColumnEditor), "Column command unavailable.");
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                var window = f.Window.OwnedWindows.OfType<DataGridColumnEditorWindow>().Single(w => w.IsVisible);
                window.UpdateLayout();
                Configure((DataGridColumnEditorViewModel)window.DataContext!, owner == first);
                var apply = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Применить"));
                RequireCapability(apply.IsEffectivelyVisible && apply.IsEffectivelyEnabled, "Apply unavailable.");
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                RequireCapability(!window.IsVisible && vm.SelectedControl?.Name == owner && Schema(vm) == old,
                    "Window did not apply independently. " + vm.StatusText);
            }
            var file = Path.Combine(output, layout + ".json");
            File.WriteAllText(file, vm.ExportWorkspaceJson());
            var restored = GridFirstVm();
            try
            {
                restored.LoadDocumentJson(File.ReadAllText(file));
                Verify(restored);
                RequireCapability(Schema(restored) == old, "Source schema changed after reopening.");
                Pump(restored.ExportCurrentResultToProjectAsync(Path.Combine(output, layout)));
                RequireCapability(File.Exists(Path.Combine(output, layout, "MainWindow.axaml")), restored.StatusText);
            }
            finally { Dispose5AProfileVm(restored); }
        }, layout);

        Console.WriteLine($"Phase 8C.15 checks: {passed}/{passed + failed}");
        return failed == 0 ? 0 : 1;

        void Check(string name, Action<MainWindowViewModel> test, string layout = "Grid")
        {
            try
            {
                var vm = Scene(layout);
                try { test(vm); }
                finally { Dispose5AProfileVm(vm); }
                Console.WriteLine("PASS SharedJson_" + name);
                passed++;
            }
            catch (Exception ex) { Console.WriteLine("FAIL SharedJson_" + name + ": " + ex); failed++; }
        }
    }
}
