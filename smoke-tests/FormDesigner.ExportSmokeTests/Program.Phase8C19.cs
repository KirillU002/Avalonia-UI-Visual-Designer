using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FormDesigner.EditorCommands;
using FormDesigner.Models;
using FormDesigner.ViewModels;
using FormDesigner.Views;
using System.Text.Json;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static int RunMultiGridSortChecks(string output, Func<string, MainWindowViewModel> scene,
        Action<DataGridColumnEditorViewModel, bool> configure)
    {
        const string left = "CustomerGrid", right = "ReviewGrid";
        const string asc = BindingFieldModel.SortDirectionAscending, desc = BindingFieldModel.SortDirectionDescending;
        var leftKeys = new DataGridSortKey[] { new("Enabled", asc), new("Name", desc), new("Email", asc) };
        var rightKeys = new DataGridSortKey[] { new("Name", asc), new("Enabled", desc), new("Email", desc) };
        int passed = 0, failed = 0;

        static DesignControlModel Grid(MainWindowViewModel vm, string name) => vm.Controls.Single(c => c.Name == name);
        static BindingSourceModel Source(MainWindowViewModel vm) => vm.BindingSources.Single();
        static DataGridColumnEditorViewModel Draft(MainWindowViewModel vm, string name) => new(vm, Grid(vm, name), Source(vm));
        static void SetKeys(MainWindowViewModel vm, string name, params DataGridSortKey[] keys)
        {
            using var draft = Draft(vm, name);
            draft.ClearInitialSort();
            foreach (var key in keys)
            {
                draft.AddSortLevel();
                draft.SelectedSortKey = draft.SortLevelChoices.Single(c => c.Sort == new DataGridInitialSort(key.Path, key.Direction));
            }
            draft.ApplyChanges();
            RequireCapability(Grid(vm, name).InitialSort == DataGridInitialSort.FromKeys(keys), "Wrong key sequence " + name);
        }

        Check("BackwardsCompatibleJson", vm =>
        {
            RequireCapability(!vm.ExportWorkspaceJson().Contains("\"InitialSort\""), "Legacy JSON acquired a key.");
            var grid = Grid(vm, left);
            grid.InitialSort = new("Email", desc);
            var json = vm.ExportWorkspaceJson();
            RequireCapability(!json.Contains("\"ThenBy\""), "Single-key contract changed.");
            vm.LoadDocumentJson(json);
            using (var draft = Draft(vm, left))
            {
                RequireCapability(draft.SortKeys.SequenceEqual(new DataGridSortKey[] { new("Email", desc) }), "8C.18 key lost.");
                draft.AddSortLevel();
                draft.ApplyChanges();
            }
            vm.LoadDocumentJson(vm.ExportWorkspaceJson());
            using (var draft = Draft(vm, left))
            {
                draft.SelectedSortLevelIndex = 1;
                draft.RemoveSortLevel();
                draft.ApplyChanges();
            }
            RequireCapability(Grid(vm, left).InitialSort == grid.InitialSort && !vm.ExportWorkspaceJson().Contains("\"ThenBy\""),
                "Removing a level did not restore the single-key shape.");
            SetKeys(vm, left);
            RequireCapability(!vm.ExportWorkspaceJson().Contains("\"InitialSort\"") && Grid(vm, left).DataGridColumns == null,
                "Clearing sort left a layout override.");
        });

        Check("HistoryAndIsolation", vm =>
        {
            SetKeys(vm, left, leftKeys);
            SetKeys(vm, right, rightKeys);
            var schema = JsonSerializer.Serialize(Source(vm).Fields);
            var json = vm.ExportWorkspaceJson();
            vm.LoadDocumentJson(json);
            var old = Grid(vm, left).InitialSort!;
            var other = Grid(vm, right).InitialSort!;
            using (var draft = Draft(vm, left))
            {
                draft.SelectedSortLevelIndex = 2;
                draft.MoveSortLevel(-1);
                draft.SelectedSortKey = draft.SortLevelChoices.Single(c => c.Sort == new DataGridInitialSort("Email", desc));
                draft.ApplyChanges();
            }
            var changed = Grid(vm, left).InitialSort!;
            RequireCapability(changed.Keys().SequenceEqual(new DataGridSortKey[] { leftKeys[0], new("Email", desc), leftKeys[1] }),
                "Secondary-key-only edit lost priority.");
            GridEditorUndo(vm);
            RequireCapability(Grid(vm, left).InitialSort == old && Grid(vm, right).InitialSort == other, "Undo lost an order.");
            GridEditorUndo(vm, redo: true);
            RequireCapability(Grid(vm, left).InitialSort == changed && Grid(vm, right).InitialSort == other &&
                JsonSerializer.Serialize(Source(vm).Fields) == schema, "Redo touched a sibling or source.");
        });

        Check("CancelDuplicateAndStale", vm =>
        {
            SetKeys(vm, left, leftKeys);
            using var stale = Draft(vm, left);
            RequireCapability(!stale.CanAddSortLevel && !stale.SortLevelChoices.Any(c => c.Sort?.Path == "Name"),
                "Editor offers an already used key.");
            stale.AddSortLevel();
            stale.MoveSortLevel(-1);
            RequireCapability(stale.SortKeys.SequenceEqual(leftKeys), "Invalid move/add changed the order.");
            using (var cancel = Draft(vm, left))
            {
                cancel.MoveSortLevel(1);
                cancel.ClearInitialSort();
                cancel.CancelChanges();
            }
            RequireCapability(Grid(vm, left).InitialSort!.Keys().SequenceEqual(leftKeys), "Cancel committed the draft.");
            stale.RemoveSortLevel();
            SetKeys(vm, left, leftKeys[0], leftKeys[2]);
            SetKeys(vm, left, leftKeys);
            try { stale.ApplyChanges(); throw new Exception("Stale draft accepted after ABA."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("изменились")) { }
            RequireCapability(Grid(vm, left).InitialSort!.Keys().SequenceEqual(leftKeys), "Stale draft caused a partial apply.");
        });

        foreach (var issue in new[] { "Missing", "Duplicate", "InvalidDirection", "Hidden", "Collision" })
            Check(issue + "SecondaryKey", vm =>
            {
                SetKeys(vm, left, leftKeys);
                var fields = Source(vm).Fields;
                var field = fields.Single(f => f.Path == "Email");
                switch (issue)
                {
                    case "Missing": fields.Remove(field); break;
                    case "Hidden": field.IsVisible = false; break;
                    case "Duplicate": Grid(vm, left).InitialSort = DataGridInitialSort.FromKeys(new[] { leftKeys[0], leftKeys[0] }); break;
                    case "InvalidDirection": Grid(vm, left).InitialSort = new("Name", asc) { ThenBy = new[] { new DataGridSortKey("Email", "Other") } }; break;
                    case "Collision": fields.Add(new() { Header = "Duplicate", Path = "E!mail" }); break;
                }
                vm.LoadDocumentJson(vm.ExportWorkspaceJson());
                var unchanged = Grid(vm, left).InitialSort;
                using (var draft = Draft(vm, left))
                {
                    draft.IndependentGridFilters = true;
                    try { draft.ApplyChanges(); throw new Exception("Invalid sort committed."); }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("сортиров")) { }
                }
                var folder = Path.Combine(output, issue);
                try { Pump(vm.ExportCurrentResultToProjectAsync(folder)); throw new Exception("Invalid sort published."); }
                catch (InvalidOperationException ex) when (ex.Message.Contains(left) && ex.Message.Contains("сортиров")) { }
                try { Pump(vm.ExportCurrentResultAsZipAsync(folder + ".zip")); throw new Exception("Invalid ZIP published."); }
                catch (InvalidOperationException ex) when (ex.Message.Contains(left) && ex.Message.Contains("сортиров")) { }
                RequireCapability(!Source(vm).IndependentGridFilters && Grid(vm, left).InitialSort == unchanged &&
                    !Directory.Exists(folder) && !File.Exists(folder + ".zip"), "Invalid draft changed state or published files.");
                SetKeys(vm, left, leftKeys[0]);
            });

        foreach (var global in new[] { false, true })
            Check(global ? "GlobalDemoBuild" : "SourceDemoBuild", vm =>
            {
                var source = Source(vm);
                source.SourceKind = "SqlServer";
                source.SourceTableName = "Customers";
                source.UseDemoData = !global;
                vm.IncludeSampleData = global;
                source.Fields.Add(new() { Path = "Amount", Header = "Amount", TypeName = "int", SampleValue = "42",
                    DbType = "int", IsNullable = true });
                SetKeys(vm, left, new("Name", asc), new("Amount", desc));
                var path = Path.GetFullPath(Path.Combine(output, global ? "GlobalDemo" : "LocalDemo"));
                Pump(vm.ExportCurrentResultToProjectAsync(path));
                var code = File.ReadAllText(Path.Combine(path, "MainWindow.axaml.cs"));
                RequireCapability(code.Contains(".ThenByDescending(item => item.Amount)") &&
                    code.Contains("SeedCustomerRow()"), "Missing secondary sort or explicit demo seed.");
                DotnetBuild(path);
            });

        foreach (var axaml in new[] { false, true })
            Check(axaml ? "AxamlPreview" : "LegacyPreview", vm =>
            {
                Source(vm).IndependentGridFilters = true;
                CheckMultiSortPreview(vm, axaml);
            });

        foreach (var layout in new[] { "Grid", "Canvas" })
            Check("ColumnsToRuntime" + layout, seed =>
            {
                using (var draft = Draft(seed, right))
                {
                    configure(draft, false);
                    draft.ApplyChanges();
                }
                Source(seed).Fields.Add(new() { Path = "Id", Header = "Id", TypeName = "int", IsVisible = false, IsPrimaryKey = true });
                using var f = new PointerFixture();
                var vm = f.Vm;
                vm.LoadDocumentJson(seed.ExportWorkspaceJson());
                vm.DataGridExportMode = MainWindowViewModel.DataGridExportModeReal;
                var ownerId = Grid(vm, right).Id;
                foreach (var name in new[] { left, right })
                {
                    var keys = name == left ? leftKeys : rightKeys;
                    var grid = Grid(vm, name);
                    vm.SelectSingleControl(grid);
                    f.Refresh();
                    RequireCapability(vm.TryExecuteEditorCommand(EditorCommandId.OpenColumnEditor), "Columns unavailable.");
                    Dispatcher.UIThread.RunJobs();
                    var dialog = f.Window.OwnedWindows.OfType<DataGridColumnEditorWindow>().Single(w => w.IsVisible);
                    var draft = (DataGridColumnEditorViewModel)dialog.DataContext!;
                    void Flush()
                    {
                        Dispatcher.UIThread.RunJobs();
                        dialog.UpdateLayout();
                        var index = dialog.FindControl<ComboBox>("SortLevelPicker")!.SelectedIndex;
                        var choice = dialog.FindControl<ComboBox>("SortKeyPicker")!.SelectedItem;
                        var first = dialog.FindControl<ComboBox>("InitialSortPicker")!.SelectedItem;
                        RequireCapability(index == draft.SelectedSortLevelIndex && Equals(choice, draft.SelectedSortKey) &&
                            Equals(first, draft.SelectedInitialSort),
                            $"Selection diverged in {name}: level {index}/{draft.SelectedSortLevelIndex}, key {choice}/{draft.SelectedSortKey}, first {first}/{draft.SelectedInitialSort}");
                    }
                    T Element<T>(string id) where T : Control
                    {
                        var element = dialog.FindControl<T>(id)!;
                        RequireCapability(element.IsEffectivelyVisible && element.IsEffectivelyEnabled && element.Bounds.Width > 0,
                            "Unavailable editor " + id);
                        return element;
                    }
                    void Click(string id)
                    {
                        Element<Button>(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Flush();
                    }
                    void Choose(string picker, DataGridSortKey key)
                    {
                        var combo = Element<ComboBox>(picker);
                        var choice = combo.Items.OfType<DataGridColumnEditorViewModel.SortChoice>()
                            .Single(c => c.Sort == new DataGridInitialSort(key.Path, key.Direction));
                        combo.SetCurrentValue(ComboBox.SelectedItemProperty, choice);
                        Flush();
                        RequireCapability(Equals(combo.SelectedItem, choice), "Picker lost " + key);
                    }
                    Flush();
                    if (name == left)
                    {
                        Element<CheckBox>("IndependentFiltersToggle").SetCurrentValue(CheckBox.IsCheckedProperty, true);
                        Element<ComboBox>("CrudOwnerPicker").SelectedIndex = 2;
                    }
                    Choose("InitialSortPicker", keys[1]);
                    Click("AddSortLevelButton");
                    Choose("SortKeyPicker", keys[0]);
                    Click("SortLevelUpButton");
                    Click("AddSortLevelButton");
                    Choose("SortKeyPicker", keys[2]);
                    Element<ComboBox>("SortLevelPicker").SelectedIndex = 1;
                    Flush();
                    Click("SortLevelDownButton");
                    RequireCapability(draft.SortKeys.SequenceEqual(new[] { keys[0], keys[2], keys[1] }),
                        "Changing priority did not move the key with its direction.");
                    Click("SortLevelUpButton");
                    Element<ComboBox>("SortLevelPicker").SelectedIndex = 2;
                    Flush();
                    Click("RemoveSortLevelButton");
                    RequireCapability(draft.SortKeys.SequenceEqual(keys.Take(2)), "Remove changed other levels.");
                    Click("AddSortLevelButton");
                    Choose("SortKeyPicker", keys[2]);
                    RequireCapability(draft.SortKeys.SequenceEqual(keys) && grid.InitialSort == null &&
                        !dialog.FindControl<Button>("AddSortLevelButton")!.IsEffectivelyEnabled,
                        $"Wrong draft in {name}, requested {string.Join(",", keys.AsEnumerable())}, got {string.Join(",", draft.SortKeys)}, " +
                        $"premature commit={grid.InitialSort != null}, add={dialog.FindControl<Button>("AddSortLevelButton")!.IsEffectivelyEnabled}.");
                    dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Применить"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    RequireCapability(!dialog.IsVisible && vm.SelectedControl == grid && grid.InitialSort!.Keys().SequenceEqual(keys) &&
                        Source(vm).IndependentGridFilters && Source(vm).CrudOwnerGridId == ownerId,
                        "Apply failed for " + name + ". " + dialog.FindControl<TextBlock>("EditorError")?.Text);
                }
                Grid(vm, right).Name = "OrdersOwner";
                var path = Path.Combine(output, layout + ".json");
                File.WriteAllText(path, vm.ExportWorkspaceJson());
                var restored = GridFirstVm();
                try
                {
                    restored.LoadDocumentJson(File.ReadAllText(path));
                    restored.DataGridExportMode = MainWindowViewModel.DataGridExportModeReal;
                    using var a = Draft(restored, left);
                    using var b = Draft(restored, "OrdersOwner");
                    RequireCapability(a.SortKeys.SequenceEqual(leftKeys) && b.SortKeys.SequenceEqual(rightKeys) &&
                        b.SelectedCrudOwner?.GridId == ownerId && Grid(restored, left).DataGridColumns == null &&
                        Grid(restored, "OrdersOwner").DataGridColumns?.Count == 3, "Reopen lost keys, layouts or CRUD owner.");
                    Pump(restored.ExportCurrentResultToProjectAsync(Path.Combine(output, layout)));
                }
                finally { Dispose5AProfileVm(restored); }
            }, layout);

        Console.WriteLine($"Phase 8C.19 checks: {passed}/{passed + failed}");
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
                Console.WriteLine("PASS MultiSort_" + name);
                passed++;
            }
            catch (Exception ex) { Console.WriteLine("FAIL MultiSort_" + name + ": " + ex); failed++; }
            finally { Dispose5AProfileVm(vm); }
        }
    }
}
