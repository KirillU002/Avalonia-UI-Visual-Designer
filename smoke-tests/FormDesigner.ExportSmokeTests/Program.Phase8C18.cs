using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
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
    private static int RunInitialGridSortChecks(string output, Func<string, MainWindowViewModel> scene,
        Action<DataGridColumnEditorViewModel, bool> configure)
    {
        const string left = "CustomerGrid", right = "ReviewGrid";
        const string asc = BindingFieldModel.SortDirectionAscending, desc = BindingFieldModel.SortDirectionDescending;
        int passed = 0, failed = 0;
        static DesignControlModel Grid(MainWindowViewModel vm, string name) => vm.Controls.Single(c => c.Name == name);
        static BindingSourceModel Source(MainWindowViewModel vm) => vm.BindingSources.Single();
        static DataGridColumnEditorViewModel Draft(MainWindowViewModel vm, string name) => new(vm, Grid(vm, name), Source(vm));
        static void Set(MainWindowViewModel vm, string name, DataGridInitialSort? sort)
        {
            using var draft = Draft(vm, name);
            draft.SelectedInitialSort = draft.InitialSortChoices.Single(c => c.Sort == sort);
            draft.ApplyChanges();
            RequireCapability(Grid(vm, name).InitialSort == sort, "Sort not committed for " + name);
        }

        static void VerifyBindings(MainWindowViewModel vm, bool splitViews, bool separateFilters, params string[] selected)
        {
            vm.DataGridExportMode = MainWindowViewModel.DataGridExportModeReal;
            vm.GenerateXaml();
            var xml = XElement.Parse(vm.GeneratedXaml);
            var grids = xml.Descendants().Where(e => e.Name.LocalName == "DataGrid").ToArray();
            var paths = grids.Select(e => e.Attribute("ItemsSource")!.Value).Distinct().ToArray();
            var filters = xml.Descendants().Where(e => e.Name.LocalName == "TextBox" &&
                e.Attribute("Watermark")?.Value.StartsWith("Фильтр: ") == true).Select(e => e.Attribute("Text")!.Value).ToArray();
            var owners = grids.Where(g => g.Attribute("SelectedItem")?.Value == "{Binding SelectedCustomerRow, Mode=TwoWay}")
                .Select(g => g.Attributes().Single(a => a.Name.LocalName == "Name").Value);
            RequireCapability(grids.Length == 2 && paths.Length == (splitViews ? 2 : 1) &&
                (splitViews || paths.Single() == "{Binding CustomersView}"), "Wrong projections: " + string.Join(", ", paths));
            RequireCapability(filters.Length == 6 && filters.Distinct().Count() == (separateFilters ? 6 : 3) &&
                (separateFilters || filters.GroupBy(f => f).All(g => g.Count() == 2)), "Sort changed filter sharing.");
            var bindings = grids.Select(g => g.Attribute("SelectedItem")?.Value ?? "").ToArray();
            RequireCapability(owners.Order().SequenceEqual(selected.Order()) && (!splitViews ||
                bindings.Distinct().Count() == 2 && bindings.All(b => b.StartsWith("{Binding Selected", StringComparison.Ordinal)
                    && b.EndsWith(", Mode=TwoWay}", StringComparison.Ordinal))),
                "Sort changed CRUD selection or shared the local selection.");
        }

        Check("LegacyNoMigrationAndReset", vm =>
        {
            var json = vm.ExportWorkspaceJson();
            RequireCapability(!json.Contains("\"InitialSort\""), "Legacy JSON acquired an initial sort.");
            vm.LoadDocumentJson(json);
            using (var draft = Draft(vm, left))
            {
                RequireCapability(draft.SelectedInitialSort is { Sort: null }, "Legacy default sort missing.");
                draft.ApplyChanges();
            }
            VerifyBindings(vm, false, false, left, right);
            Set(vm, left, new("Name", asc));
            Set(vm, left, null);
            VerifyBindings(vm, false, false, left, right);
            RequireCapability(!vm.ExportWorkspaceJson().Contains("\"InitialSort\"") && vm.Controls.All(c => c.DataGridColumns == null),
                "Reset retained an override or materialized inherited columns.");
        });

        Check("OppositeSortSharedFilters", vm =>
        {
            var schema = JsonSerializer.Serialize(Source(vm).Fields);
            Set(vm, left, new("Name", asc));
            Set(vm, right, new("Name", desc));
            vm.LoadDocumentJson(vm.ExportWorkspaceJson());
            VerifyBindings(vm, true, false, left);
            RequireCapability(!Source(vm).IndependentGridFilters && Source(vm).CrudOwnerGridId == null &&
                Source(vm).Fields.All(f => f.SortDirection == BindingFieldModel.SortDirectionNone) &&
                JsonSerializer.Serialize(Source(vm).Fields) == schema && Grid(vm, left).InitialSort == new DataGridInitialSort("Name", asc) &&
                Grid(vm, right).InitialSort == new DataGridInitialSort("Name", desc), "A per-grid sort modified the shared schema or owner.");
        });

        Check("PostgresCaseSensitiveKeys", vm =>
        {
            // Metadata only. Quoted PostgreSQL names can differ only by case.
            var source = Source(vm);
            source.SourceKind = "PostgreSql";
            source.Fields.Single(f => f.Path == "Name").Path = "email";
            Set(vm, left, new("email", asc));
            Set(vm, right, new("Email", desc));
            vm.GenerateXaml();
            var fields = XElement.Parse(vm.GeneratedXaml).Descendants().Where(e => e.Name.LocalName == "TextBox")
                .Select(t => t.Attribute("Text")?.Value).ToArray();
            foreach (var key in new[] { "Email", "Email2" })
                RequireCapability(fields.Count(f => f == "{Binding CustomerRow" + key + "Filter, Mode=TwoWay}") == 2 &&
                    vm.GeneratedCSharp.Contains("OnCustomerRow" + key + "FilterChanged("),
                    $"Incorrect shared filter mapping for {key}: {string.Join(", ", fields)}");
            RequireCapability(vm.GeneratedCSharp.Contains(".OrderBy(item => item.Email, StringComparer.OrdinalIgnoreCase)") &&
                vm.GeneratedCSharp.Contains(".OrderByDescending(item => item.Email2, StringComparer.OrdinalIgnoreCase)"),
                "Sort did not use the generated DTO property for each exact path.");
        });

        Check("AtomicOwnerColumnsSort", vm =>
        {
            var ownerId = Grid(vm, right).Id;
            var sort = new DataGridInitialSort("Name", asc);
            using (var draft = Draft(vm, left))
            {
                configure(draft, true);
                draft.SelectedInitialSort = draft.InitialSortChoices.Single(c => c.Sort == sort);
                draft.SelectedCrudOwner = draft.CrudOwners.Single(c => c.GridId == ownerId);
                draft.IndependentGridFilters = true;
                draft.ApplyChanges();
            }
            GridEditorUndo(vm);
            RequireCapability(Grid(vm, left).DataGridColumns == null && Grid(vm, left).InitialSort == null &&
                !Source(vm).IndependentGridFilters && Source(vm).CrudOwnerGridId == null, "Undo split a single Apply.");
            GridEditorUndo(vm, redo: true);
            RequireCapability(Grid(vm, left).DataGridColumns?.Count == 2 && Grid(vm, left).InitialSort == sort &&
                Source(vm).IndependentGridFilters && Source(vm).CrudOwnerGridId == ownerId &&
                Grid(vm, right).InitialSort == null, "Redo lost settings or touched the other grid.");
        });

        Check("CancelAndStaleSort", vm =>
        {
            using (var cancel = Draft(vm, left))
            {
                cancel.SelectedInitialSort = cancel.InitialSortChoices.Single(c => c.Sort == new DataGridInitialSort("Name", asc));
                cancel.CancelChanges();
            }
            RequireCapability(Grid(vm, left).InitialSort == null, "Cancel applied an initial sort.");
            using var stale = Draft(vm, left);
            stale.SelectedInitialSort = stale.InitialSortChoices.Single(c => c.Sort == new DataGridInitialSort("Email", desc));
            stale.FilteredFields.First().Field.Width = "333";
            Set(vm, left, new("Name", asc));
            Set(vm, left, null);
            try { stale.ApplyChanges(); throw new Exception("Stale editor accepted after a sort round trip."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("изменились")) { }
            RequireCapability(Grid(vm, left).InitialSort == null && Grid(vm, left).DataGridColumns == null,
                "Rejected editor partially changed its table.");
        });

        Check("SingleGridTwoAppliesTwoUndos", vm =>
        {
            vm.SelectSingleControl(Grid(vm, right));
            vm.DeleteSelectedCommand.Execute(null);
            vm.SelectSingleControl(Grid(vm, left));
            var originalHeader = Source(vm).Fields.Single(f => f.Path == "Name").Header;
            void Edit(string header, string direction)
            {
                using var draft = Draft(vm, left);
                RequireCapability(!draft.IsLocalLayout && draft.CanEditSchema, "Expected single-grid schema editor.");
                draft.FilteredFields.Single(item => item.Field.Path == "Name").Field.Header = header;
                draft.SelectedInitialSort = draft.InitialSortChoices.Single(c => c.Sort == new DataGridInitialSort("Name", direction));
                draft.ApplyChanges();
            }
            void Verify(string header, DataGridInitialSort? sort)
            {
                RequireCapability(vm.Controls.Count == 1 && Grid(vm, left).DataGridColumns == null &&
                    Grid(vm, left).InitialSort == sort && Source(vm).Fields.Single(f => f.Path == "Name").Header == header,
                    "Single-grid history lost a header/sort pair: " + header);
            }
            Edit("First", asc);
            Verify("First", new("Name", asc));
            Edit("Second", desc);
            Verify("Second", new("Name", desc));
            GridEditorUndo(vm);
            Verify("First", new("Name", asc));
            GridEditorUndo(vm);
            Verify(originalHeader, null);
            GridEditorUndo(vm, redo: true);
            Verify("First", new("Name", asc));
            GridEditorUndo(vm, redo: true);
            Verify("Second", new("Name", desc));
        });

        Check("UnavailableFields", vm =>
        {
            var fields = Source(vm).Fields;
            fields.Single(f => f.Path == "Email").AllowSort = false;
            fields.Single(f => f.Path == "Enabled").CanRead = false;
            fields.Single(f => f.Path == "Name").TypeName = "CustomType";
            using var draft = Draft(vm, left);
            RequireCapability(draft.InitialSortChoices.Single().Sort == null, "Unsupported field offered for sorting.");
        });

        Check("RemovedFieldBlocksExport", vm =>
        {
            Set(vm, left, new("Email", asc));
            var source = Source(vm);
            source.Fields.Remove(source.Fields.Single(f => f.Path == "Email"));
            vm.SelectSingleControl(Grid(vm, left));
            RequireCapability(vm.SelectedDataGridBindingWarning.Contains("Email"), "Missing sort warning in Inspector.");
            var folder = Path.Combine(output, "MissingSortField");
            var zip = folder + ".zip";
            try { Pump(vm.ExportCurrentResultToProjectAsync(folder)); throw new Exception("Folder published with a missing sort field."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains(left) && ex.Message.Contains("Email")) { }
            try { Pump(vm.ExportCurrentResultAsZipAsync(zip)); throw new Exception("ZIP published with a missing sort field."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains(left) && ex.Message.Contains("Email")) { }
            RequireCapability(!Directory.Exists(folder) && !File.Exists(zip) && Grid(vm, left).InitialSort?.Path == "Email",
                "Broken sort was silently reset or partially published.");
            Set(vm, left, null);
            RequireCapability(!vm.HasSelectedDataGridBindingWarning, "Reset did not clear the missing-field warning.");
            Pump(vm.ExportCurrentResultToProjectAsync(Path.Combine(output, "Repaired")));
            Pump(vm.ExportCurrentResultAsZipAsync(Path.Combine(output, "Repaired.zip")));
        });

        foreach (var axaml in new[] { false, true })
            Check(axaml ? "AxamlSharedFilter" : "LegacySharedFilter", vm =>
            {
                Set(vm, left, new("Name", asc));
                Set(vm, right, new("Name", desc));
                RequireCapability(vm.Controls.All(c => c.DataGridColumns == null), "Sort created a local layout.");
                CheckSortedPreviewViews(vm, axaml, numeric: false, sharedFilters: true);
            });

        foreach (var axaml in new[] { false, true })
        foreach (var numeric in new[] { false, true })
            Check((axaml ? "AxamlPreview" : "LegacyPreview") + (numeric ? "Number" : "Text"), vm =>
            {
                foreach (var name in new[] { left, right })
                {
                    using var draft = Draft(vm, name);
                    configure(draft, name == left);
                    var sort = new DataGridInitialSort("Name", name == left ? asc : desc);
                    draft.SelectedInitialSort = draft.InitialSortChoices.Single(c => c.Sort == sort);
                    draft.SelectedCrudOwner = draft.CrudOwners.Single(c => c.GridId == Grid(vm, right).Id);
                    draft.IndependentGridFilters = true;
                    draft.ApplyChanges();
                }
                if (numeric) CheckNumericSortPreview(vm, axaml);
                else CheckInitialSortPreview(vm, axaml);
            });

        foreach (var layout in new[] { "Grid", "Canvas" })
            Check("ColumnsToRuntime" + layout, seed =>
            {
                foreach (var name in new[] { left, right })
                {
                    using var draft = Draft(seed, name);
                    configure(draft, name == left);
                    draft.ApplyChanges();
                }
                Source(seed).Fields.Add(new() { Path = "Id", Header = "Id", TypeName = "int", IsVisible = false, IsPrimaryKey = true });
                using var f = new PointerFixture();
                var vm = f.Vm;
                vm.LoadDocumentJson(seed.ExportWorkspaceJson());
                vm.DataGridExportMode = MainWindowViewModel.DataGridExportModeReal;
                var owner = Grid(vm, right);
                var id = owner.Id;
                foreach (var name in new[] { left, right })
                {
                    var grid = Grid(vm, name);
                    vm.SelectSingleControl(grid);
                    f.Refresh();
                    RequireCapability(vm.TryExecuteEditorCommand(EditorCommandId.OpenColumnEditor), "Columns unavailable.");
                    Dispatcher.UIThread.RunJobs();
                    var dialog = f.Window.OwnedWindows.OfType<DataGridColumnEditorWindow>().Single(w => w.IsVisible);
                    dialog.UpdateLayout();
                    var picker = dialog.FindControl<ComboBox>("InitialSortPicker")!;
                    var sort = new DataGridInitialSort("Email", name == left ? asc : desc);
                    RequireCapability(picker.IsEffectivelyVisible && picker.IsEffectivelyEnabled && picker.Bounds.Width > 0 &&
                        picker.SelectedItem is DataGridColumnEditorViewModel.SortChoice { Sort: null }, "Initial sort picker missing.");
                    if (name == left)
                    {
                        RequireCapability(!picker.Items.OfType<DataGridColumnEditorViewModel.SortChoice>().Any(c => c.Sort?.Path == "Email"),
                            "Deleted local column offered before restoring inherited columns.");
                        dialog.FindControl<CheckBox>("IndependentFiltersToggle")!.SetCurrentValue(CheckBox.IsCheckedProperty, true);
                        dialog.FindControl<ComboBox>("CrudOwnerPicker")!.SelectedIndex = 2;
                        dialog.FindControl<CheckBox>("RestoreColumnsToggle")!.SetCurrentValue(CheckBox.IsCheckedProperty, true);
                        Dispatcher.UIThread.RunJobs();
                    }
                    var choices = picker.Items.Cast<DataGridColumnEditorViewModel.SortChoice>().ToList();
                    picker.SelectedIndex = choices.IndexOf(choices.Single(c => c.Sort == sort));
                    Dispatcher.UIThread.RunJobs();
                    dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Применить"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    RequireCapability(!dialog.IsVisible && vm.SelectedControl == grid && grid.InitialSort == sort &&
                        Source(vm).IndependentGridFilters && Source(vm).CrudOwnerGridId == id,
                        "Incorrect Apply for " + name + ". " + dialog.FindControl<TextBlock>("EditorError")?.Text);
                }
                RequireCapability(Grid(vm, left).DataGridColumns == null && owner.DataGridColumns?.Count == 3,
                    "Restore changed the other grid.");
                owner.Name = "OrdersOwner";
                vm.Controls.Move(1, 0);
                VerifyBindings(vm, true, true, owner.Name);
                vm.Controls.Move(0, 1);
                var file = Path.Combine(output, layout + ".json");
                File.WriteAllText(file, vm.ExportWorkspaceJson());
                var restored = GridFirstVm();
                try
                {
                    restored.LoadDocumentJson(File.ReadAllText(file));
                    VerifyBindings(restored, true, true, owner.Name);
                    foreach (var name in new[] { left, owner.Name })
                    {
                        using var draft = Draft(restored, name);
                        RequireCapability(draft.IndependentGridFilters && draft.SelectedCrudOwner?.GridId == id &&
                            draft.SelectedInitialSort?.Sort == new DataGridInitialSort("Email", name == left ? asc : desc) &&
                            Grid(restored, name).FilterMode == (name == left ? "StartsWith" : "Contains"),
                            "Lost saved sort, owner or filter settings for " + name);
                    }
                    Pump(restored.ExportCurrentResultToProjectAsync(Path.Combine(output, layout)));
                    using var shared = Draft(restored, left);
                    shared.IndependentGridFilters = false;
                    shared.ApplyChanges();
                    restored.LoadDocumentJson(restored.ExportWorkspaceJson());
                    VerifyBindings(restored, true, false, owner.Name);
                    Pump(restored.ExportCurrentResultToProjectAsync(Path.Combine(output, "Shared", layout)));
                }
                finally { Dispose5AProfileVm(restored); }
            }, layout);

        Console.WriteLine($"Phase 8C.18 checks: {passed}/{passed + failed}");
        return failed == 0 ? 0 : 1;

        void Check(string name, Action<MainWindowViewModel> test, string layout = "Grid")
        {
            var vm = scene(layout);
            try
            {
                foreach (var grid in vm.Controls) grid.ShowFilterRow = true;
                Grid(vm, left).FilterMode = DesignControlModel.DataGridFilterModeStartsWith;
                Grid(vm, right).FilterMode = DesignControlModel.DataGridFilterModeContains;
                test(vm);
                Console.WriteLine("PASS InitialSort_" + name);
                passed++;
            }
            catch (Exception ex) { Console.WriteLine("FAIL InitialSort_" + name + ": " + ex); failed++; }
            finally { Dispose5AProfileVm(vm); }
        }
    }
}
