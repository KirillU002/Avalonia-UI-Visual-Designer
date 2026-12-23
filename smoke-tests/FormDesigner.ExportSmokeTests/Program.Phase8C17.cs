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
    private static int RunIndependentGridFilterChecks(string output, Func<string, MainWindowViewModel> scene,
        Action<DataGridColumnEditorViewModel, bool> configure)
    {
        const string left = "CustomerGrid", right = "ReviewGrid";
        int passed = 0, failed = 0;
        static DesignControlModel Grid(MainWindowViewModel vm, string name) => vm.Controls.Single(c => c.Name == name);
        static BindingSourceModel Source(MainWindowViewModel vm) => vm.BindingSources.Single();
        static DataGridColumnEditorViewModel Draft(MainWindowViewModel vm, string name = left) => new(vm, Grid(vm, name), Source(vm));
        static void Set(MainWindowViewModel vm, bool enabled)
        {
            using var draft = Draft(vm);
            draft.IndependentGridFilters = enabled;
            draft.ApplyChanges();
            RequireCapability(Source(vm).IndependentGridFilters == enabled, "Filter mode not applied.");
        }
        static void Verify(MainWindowViewModel vm, bool independent, string owner = left, int filters = 6)
        {
            vm.DataGridExportMode = MainWindowViewModel.DataGridExportModeReal;
            vm.GenerateXaml();
            var xml = XElement.Parse(vm.GeneratedXaml);
            var grids = xml.Descendants().Where(e => e.Name.LocalName == "DataGrid").ToArray();
            var paths = grids.Select(e => e.Attribute("ItemsSource")!.Value).Distinct().ToArray();
            var text = xml.Descendants().Where(e => e.Name.LocalName == "TextBox" &&
                e.Attribute("Watermark")?.Value.StartsWith("Фильтр: ") == true).Select(e => e.Attribute("Text")!.Value).ToArray();
            var selected = grids.Where(g => g.Attribute("SelectedItem") != null)
                .Select(g => g.Attributes().Single(a => a.Name.LocalName == "Name").Value).ToArray();
            RequireCapability(grids.Length == 2 && paths.Length == (independent ? 2 : 1) && text.Length == filters,
                "ItemsSource/filter row mismatch: " + string.Join(", ", paths) + " / " + text.Length);
            if (independent)
                RequireCapability(text.Distinct().Count() == filters && selected.SequenceEqual(new[] { owner }),
                    "A filter or SelectedItem is still shared.");
            else
                RequireCapability(paths.Single() == "{Binding CustomersView}" && text.Distinct().Count() == 3 &&
                    text.Contains("{Binding CustomerRowNameFilter, Mode=TwoWay}") && selected.Length == 2,
                    "Legacy paths or selection changed.");
        }

        Check("LegacyAndOptOut", vm =>
        {
            var json = vm.ExportWorkspaceJson();
            RequireCapability(!json.Contains("\"IndependentGridFilters\""), "Legacy JSON acquired a flag.");
            vm.LoadDocumentJson(json);
            Verify(vm, false);
            Set(vm, true);
            Verify(vm, true);
            RequireCapability(Source(vm).CrudOwnerGridId == null && vm.Controls.All(g => g.DataGridColumns == null),
                "Automatic owner or inherited columns silently changed.");
            Set(vm, false);
            Verify(vm, false);
            RequireCapability(!vm.ExportWorkspaceJson().Contains("\"IndependentGridFilters\""), "Opt-out did not restore old JSON.");
        });

        Check("UndoAndRedo", vm =>
        {
            var schema = JsonSerializer.Serialize(Source(vm).Fields);
            var id = Grid(vm, right).Id;
            using (var draft = Draft(vm))
            {
                draft.SelectedCrudOwner = draft.CrudOwners.Single(c => c.GridId == id);
                draft.IndependentGridFilters = true;
                configure(draft, true);
                draft.ApplyChanges();
            }
            Verify(vm, true, right, 5);
            GridEditorUndo(vm);
            RequireCapability(!Source(vm).IndependentGridFilters && Source(vm).CrudOwnerGridId == null &&
                Grid(vm, left).DataGridColumns == null, "Undo split the source settings and layout.");
            Verify(vm, false);
            GridEditorUndo(vm, redo: true);
            Verify(vm, true, right, 5);
            RequireCapability(Source(vm).CrudOwnerGridId == id && JsonSerializer.Serialize(Source(vm).Fields) == schema,
                "Redo replaced the source schema or owner.");
        });

        Check("CancelAndStaleEditor", vm =>
        {
            using (var cancel = Draft(vm))
            {
                cancel.IndependentGridFilters = true;
                cancel.CancelChanges();
            }
            Verify(vm, false);
            using var stale = Draft(vm, right);
            stale.FilteredFields.First().Field.Width = "399";
            Set(vm, true);
            Set(vm, false);
            try { stale.ApplyChanges(); throw new Exception("Stale settings accepted."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("изменились")) { }
            RequireCapability(Grid(vm, right).DataGridColumns == null, "Stale editor changed the layout.");
            Verify(vm, false);
        });

        Check("HiddenAndDisabledFields", vm =>
        {
            Source(vm).Fields.Single(f => f.Path == "Email").AllowFilter = false;
            Grid(vm, left).ShowFilterRow = false;
            Set(vm, true);
            Verify(vm, true, filters: 2);
            Grid(vm, right).ShowFilterRow = false;
            Verify(vm, true, filters: 0);
        });

        Check("SameSanitizedName", vm =>
        {
            Set(vm, true);
            Grid(vm, right).Name = "CustomerGrid!";
            Verify(vm, true);
        });

        foreach (var axaml in new[] { false, true })
            Check(axaml ? "AxamlPreview" : "LegacyPreview", vm =>
            {
                foreach (var name in new[] { left, right })
                {
                    using var draft = Draft(vm, name);
                    configure(draft, name == left);
                    draft.SelectedCrudOwner = draft.CrudOwners.Single(c => c.GridId == Grid(vm, right).Id);
                    draft.IndependentGridFilters = true;
                    draft.ApplyChanges();
                }
                CheckIndependentPreview(vm, axaml);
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
                using var f = new PointerFixture();
                var vm = f.Vm;
                vm.LoadDocumentJson(seed.ExportWorkspaceJson());
                vm.DataGridExportMode = MainWindowViewModel.DataGridExportModeReal;
                vm.SelectSingleControl(Grid(vm, left));
                f.Refresh();
                RequireCapability(vm.TryExecuteEditorCommand(EditorCommandId.OpenColumnEditor), "Columns unavailable.");
                Dispatcher.UIThread.RunJobs();
                var dialog = f.Window.OwnedWindows.OfType<DataGridColumnEditorWindow>().Single(w => w.IsVisible);
                dialog.UpdateLayout();
                var toggle = dialog.FindControl<CheckBox>("IndependentFiltersToggle")!;
                RequireCapability(toggle.IsEffectivelyVisible && toggle.IsEffectivelyEnabled && toggle.IsChecked == false &&
                    toggle.Bounds.Width > 0, "Missing filter mode toggle.");
                toggle.SetCurrentValue(CheckBox.IsCheckedProperty, true);
                dialog.FindControl<ComboBox>("CrudOwnerPicker")!.SelectedIndex = 2;
                dialog.FindControl<CheckBox>("RestoreColumnsToggle")!.SetCurrentValue(CheckBox.IsCheckedProperty, true);
                Dispatcher.UIThread.RunJobs();
                dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Применить"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                var owner = Grid(vm, right);
                var id = owner.Id;
                RequireCapability(!dialog.IsVisible && Source(vm).IndependentGridFilters && Source(vm).CrudOwnerGridId == id &&
                    vm.SelectedControl == Grid(vm, left) && Grid(vm, left).DataGridColumns == null, "Incorrect Apply.");
                Verify(vm, true, right);
                owner.Name = "OrdersOwner";
                vm.Controls.Move(1, 0);
                Verify(vm, true, owner.Name);
                vm.Controls.Move(0, 1);
                var file = Path.Combine(output, layout + ".json");
                File.WriteAllText(file, vm.ExportWorkspaceJson());
                var restored = GridFirstVm();
                try
                {
                    restored.LoadDocumentJson(File.ReadAllText(file));
                    Verify(restored, true, owner.Name);
                    using var draft = Draft(restored, owner.Name);
                    RequireCapability(draft.IndependentGridFilters && draft.SelectedCrudOwner?.GridId == id &&
                        Grid(restored, owner.Name).FilterMode == "Contains" && Grid(restored, left).FilterMode == "StartsWith",
                        "Saved settings or IDs lost.");
                    Pump(restored.ExportCurrentResultToProjectAsync(Path.Combine(output, layout)));
                }
                finally { Dispose5AProfileVm(restored); }
            }, layout);

        Console.WriteLine($"Phase 8C.17 checks: {passed}/{passed + failed}");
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
                Console.WriteLine("PASS IndependentFilters_" + name);
                passed++;
            }
            catch (Exception ex) { Console.WriteLine("FAIL IndependentFilters_" + name + ": " + ex); failed++; }
            finally { Dispose5AProfileVm(vm); }
        }
    }
}
