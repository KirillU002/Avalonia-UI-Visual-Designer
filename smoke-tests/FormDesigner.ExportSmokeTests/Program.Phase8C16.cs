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
    private static int RunSharedGridOwnerChecks(string output, Func<string, MainWindowViewModel> scene,
        Action<DataGridColumnEditorViewModel, bool> configure)
    {
        const string first = "CustomerGrid", second = "ReviewGrid";
        int passed = 0, failed = 0;
        static DesignControlModel Grid(MainWindowViewModel vm, string name) => vm.Controls.Single(c => c.Name == name);
        static BindingSourceModel Source(MainWindowViewModel vm) => vm.BindingSources.Single();
        static DataGridColumnEditorViewModel Draft(MainWindowViewModel vm, string name) =>
            new(vm, Grid(vm, name), vm.BindingSources.Single(s => s.Id == Grid(vm, name).BindingSourceId));
        static void SetOwner(MainWindowViewModel vm, string? name, string editor = first)
        {
            using var draft = Draft(vm, editor);
            var expected = name == null ? null : Grid(vm, name).Id;
            draft.SelectedCrudOwner = draft.CrudOwners.Single(c => c.GridId == expected);
            draft.ApplyChanges();
            RequireCapability(Source(vm).CrudOwnerGridId == expected, "Owner change was not committed.");
        }
        static void VerifyBinding(MainWindowViewModel vm, params string[] expected)
        {
            vm.GenerateXaml();
            var grids = XElement.Parse(vm.GeneratedXaml).Descendants().Where(n => n.Name.LocalName == "DataGrid").ToList();
            var targets = grids.Where(g => g.Attribute("SelectedItem") != null).ToList();
            RequireCapability(grids.Count == vm.Controls.Count(c => c.Type == "DataGrid") &&
                grids.All(g => g.Attribute("ItemsSource")?.Value == "{Binding CustomersView}") &&
                targets.All(g => g.Attribute("SelectedItem")?.Value == "{Binding SelectedCustomerRow, Mode=TwoWay}") &&
                targets.Select(g => g.Attributes().Single(a => a.Name.LocalName == "Name").Value).Order().SequenceEqual(expected.Order()),
                "Generated selection does not match the saved table. Mode=" + vm.DataGridExportMode +
                " Expected=" + string.Join(",",expected) + " Actual=" + string.Join(" | ",grids.Select(g =>
                    string.Join(" ",g.Attributes().Where(a => a.Name.LocalName is "Name" or "ItemsSource" or "SelectedItem")))));
        }
        static string Columns(DesignControlModel grid) => JsonSerializer.Serialize(grid.DataGridColumns);
        static string Schema(MainWindowViewModel vm) => JsonSerializer.Serialize(Source(vm).Fields);
        static void Blocked(DataGridColumnEditorViewModel draft)
        {
            try { draft.ApplyChanges(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Stale draft accepted.");
        }

        Check("LegacyNoMigration", vm =>
        {
            vm.LoadDocumentJson(vm.ExportWorkspaceJson());
            using (var draft = Draft(vm, first)) draft.ApplyChanges();
            VerifyBinding(vm, first, second);
            RequireCapability(!vm.ExportWorkspaceJson().Contains("\"CrudOwnerGridId\""), "Legacy JSON acquired an owner.");
            SetOwner(vm, second);
            VerifyBinding(vm, second);
            RequireCapability(vm.Controls.All(c => c.DataGridColumns == null), "Selecting owner created a layout.");
            SetOwner(vm, null);
            VerifyBinding(vm, first, second);
            RequireCapability(!vm.ExportWorkspaceJson().Contains("\"CrudOwnerGridId\""), "Auto mode did not restore old JSON.");
        }, configured: false);

        Check("AutomaticLocalMode", vm =>
        {
            SetOwner(vm, null);
            VerifyBinding(vm, first);
            using (var draft = Draft(vm, second)) draft.ApplyChanges();
            vm.LoadDocumentJson(vm.ExportWorkspaceJson());
            VerifyBinding(vm, first);
            RequireCapability(!vm.ExportWorkspaceJson().Contains("\"CrudOwnerGridId\""), "Automatic mode persisted an explicit ID.");
        });

        Check("OwnerAndResetSingleUndo", vm =>
        {
            var a = Columns(Grid(vm, first));
            var b = Columns(Grid(vm, second));
            var schema = Schema(vm);
            var id = Grid(vm, second).Id;
            vm.SelectSingleControl(Grid(vm, second));
            using (var draft = Draft(vm, first))
            {
                draft.SelectedCrudOwner = draft.CrudOwners.Single(c => c.GridId == Grid(vm, first).Id);
                draft.RestoreSourceColumns = true;
                draft.FilteredFields.First().Field.Width = "404";
                draft.ApplyChanges();
            }
            VerifyBinding(vm, first);
            RequireCapability(Grid(vm, first).DataGridColumns == null && Columns(Grid(vm, second)) == b &&
                vm.SelectedControl?.Id == id && schema == Schema(vm), "Reset affected the sibling, selection or source.");
            GridEditorUndo(vm);
            VerifyBinding(vm, second);
            RequireCapability(Columns(Grid(vm, first)) == a && Columns(Grid(vm, second)) == b && Source(vm).CrudOwnerGridId == id,
                "Undo did not restore the full local layout and ownership together.");
            GridEditorUndo(vm, redo: true);
            VerifyBinding(vm, first);
            RequireCapability(Grid(vm, first).DataGridColumns == null && Columns(Grid(vm, second)) == b && schema == Schema(vm),
                "Redo changed unrelated fields.");
            Source(vm).Fields[0].Header = "New default";
            using var inherited = Draft(vm, first);
            RequireCapability(!inherited.CanRestoreSourceColumns && inherited.FilteredFields.First().Field.Header == "New default",
                "Reset copied a snapshot instead of inheriting the source.");
        });

        Check("CancelAndNoOp", vm =>
        {
            static string Snapshot(MainWindowViewModel vm)
            {
                var json = System.Text.Json.Nodes.JsonNode.Parse(vm.ExportWorkspaceJson())!;
                // PersistActiveFormDocumentState stamps the form even on a read.
                json["Project"]!["Forms"]![0]!.AsObject().Remove("UpdatedUtc");
                return json.ToJsonString();
            }
            var before = Snapshot(vm);
            using (var draft = Draft(vm, first))
            {
                draft.RestoreSourceColumns = true;
                draft.SelectedCrudOwner = draft.CrudOwners.First();
                draft.CancelChanges();
            }
            using (var draft = Draft(vm, second)) draft.ApplyChanges();
            RequireCapability(before == Snapshot(vm), "Cancel or no-op changed the project or history.");
            VerifyBinding(vm, second);
        });

        Check("OwnerAndColumnEdit", vm =>
        {
            using var draft = Draft(vm, first);
            draft.SelectedCrudOwner = draft.CrudOwners.Single(c => c.GridId == Grid(vm, first).Id);
            draft.FilteredFields.First().Field.Header = "Changed together";
            draft.ApplyChanges();
            VerifyBinding(vm, first);
            GridEditorUndo(vm);
            VerifyBinding(vm, second);
            RequireCapability(Grid(vm, first).DataGridColumns!.First().Header == "Редактор", "Undo split the edit.");
            GridEditorUndo(vm, redo: true);
            VerifyBinding(vm, first);
            RequireCapability(Grid(vm, first).DataGridColumns!.First().Header == "Changed together", "Lost the column edit.");
        });

        Check("StaleOwnerLayoutAndReload", vm =>
        {
            var original = Columns(Grid(vm, first));
            using var stale = Draft(vm, first);
            stale.RestoreSourceColumns = true;
            SetOwner(vm, first);
            SetOwner(vm, second);
            Blocked(stale);
            RequireCapability(Columns(Grid(vm, first)) == original, "Stale editor reset a newer configuration.");
            using var fresh = Draft(vm, first);
            using (var replacement = Draft(vm, first)) { replacement.RestoreSourceColumns = true; replacement.ApplyChanges(); }
            fresh.SelectedCrudOwner = fresh.CrudOwners.First();
            Blocked(fresh);
            using var old = Draft(vm, second);
            old.RestoreSourceColumns = true;
            vm.LoadDocumentJson(vm.ExportWorkspaceJson());
            Blocked(old);
            VerifyBinding(vm, second);
        });

        Check("DeletedOwnerMustBeReassigned", vm =>
        {
            using var draft = Draft(vm, first);
            draft.RestoreSourceColumns = true;
            vm.SelectSingleControl(Grid(vm, second));
            vm.DeleteSelectedCommand.Execute(null);
            Blocked(draft);
            VerifyBinding(vm);
            RequireCapability(Source(vm).CrudOwnerGridId == string.Empty && Grid(vm, first).DataGridColumns != null, "Deleted owner migrated.");
            GridEditorUndo(vm);
            VerifyBinding(vm, second);
            GridEditorUndo(vm, redo: true);
            vm.LoadDocumentJson(vm.ExportWorkspaceJson());
            VerifyBinding(vm);
            var folder = Path.Combine(output, "orphan");
            try { Pump(vm.ExportCurrentResultToProjectAsync(folder)); throw new Exception("Invalid owner silently published."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("основную таблицу")) { }
            RequireCapability(!Directory.Exists(folder), "Broken project published.");
            SetOwner(vm, first);
            VerifyBinding(vm, first);
        });

        Check("UnrelatedRemovalAndOwnerRebind", vm =>
        {
            var id = Grid(vm, second).Id;
            vm.SelectSingleControl(Grid(vm, first));
            vm.DeleteSelectedCommand.Execute(null);
            VerifyBinding(vm, second);
            GridEditorUndo(vm);
            RequireCapability(Source(vm).CrudOwnerGridId == id, "Deleting a sibling changed ownership.");
            var other = new BindingSourceModel { Name = "Other", Path = "Other" };
            other.Fields.Add(new() { Path = "Name" });
            vm.BindingSources.Add(other);
            Grid(vm, second).BindingSourceId = other.Id;
            RequireCapability(vm.BindingSources.Single(s => s.Name == "Customers").CrudOwnerGridId == string.Empty &&
                other.CrudOwnerGridId == null, "Rebinding a grid exported its owner to another source.");
        });

        Check("UnrelatedListSelection", vm =>
        {
            var list = vm.CreateControl("ListBox", 0, 0);
            list.BindingSourceId = Source(vm).Id;
            VerifyBinding(vm, second);
            RequireCapability(XElement.Parse(vm.GeneratedXaml).Descendants().Single(n => n.Name.LocalName == "ListBox")
                .Attribute("SelectedItem") == null, "Automatic ListBox selection can redirect the CRUD target.");
            var authored = list.CustomProperties.FirstOrDefault(p => p.Key == "SelectedItem");
            if (authored == null) list.CustomProperties.Add(new() { Key = "SelectedItem", ValueJson = JsonSerializer.Serialize("{Binding OtherChoice}") });
            else authored.ValueJson = JsonSerializer.Serialize("{Binding OtherChoice}");
            VerifyBinding(vm, second);
            RequireCapability(XElement.Parse(vm.GeneratedXaml).Descendants().Single(n => n.Name.LocalName == "ListBox")
                .Attribute("SelectedItem")?.Value == "{Binding OtherChoice}", "An explicit ListBox binding was overwritten.");
        });

        Check("WrongSourceCannotOwnGrid", vm =>
        {
            var source = Source(vm);
            var other = new BindingSourceModel { Name = "Other", Path = "Other" };
            other.Fields.Add(new() { Path = "Name" });
            vm.BindingSources.Add(other);
            var third = vm.CreateControl("DataGrid", 8, 8);
            third.BindingSourceId = other.Id;
            source.CrudOwnerGridId = third.Id;
            vm.LoadDocumentJson(vm.ExportWorkspaceJson());
            using var draft = Draft(vm, first);
            RequireCapability(draft.CrudOwners.Count == 3 && draft.SelectedCrudOwner == null, "Foreign owner accepted after load.");
            Blocked(draft);
            var zip = Path.Combine(output, "foreign.zip");
            try { Pump(vm.ExportCurrentResultAsZipAsync(zip)); throw new Exception("Foreign owner silently published."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("основную таблицу")) { }
            RequireCapability(!File.Exists(zip), "Zip published before validating owner.");
            draft.SelectedCrudOwner = draft.CrudOwners.Single(c => c.GridId == Grid(vm, second).Id);
            draft.ApplyChanges();
            RequireCapability(vm.BindingSources.Single(s => s.Name == "Customers").CrudOwnerGridId == Grid(vm, second).Id &&
                vm.BindingSources.Single(s => s.Name == "Other").CrudOwnerGridId == null, "Repair changed another source.");
        });

        Check("OwnerOnlyUndo", vm =>
        {
            var a = Columns(Grid(vm, first));
            var b = Columns(Grid(vm, second));
            SetOwner(vm, first);
            VerifyBinding(vm, first);
            GridEditorUndo(vm);
            VerifyBinding(vm, second);
            GridEditorUndo(vm, redo: true);
            VerifyBinding(vm, first);
            RequireCapability(a == Columns(Grid(vm, first)) && b == Columns(Grid(vm, second)), "Ownership altered columns.");
        });

        foreach (var (name, test) in SharedGridIdentityChecks()) Check(name, test);

        foreach (var axaml in new[] { false, true })
        Check(axaml ? "AxamlPreviewAfterReset" : "LegacyPreviewAfterReset", vm =>
        {
            foreach (var name in new[] { first, second })
            {
                using var draft = Draft(vm, name);
                draft.RestoreSourceColumns = true;
                draft.ApplyChanges();
            }
            Source(vm).UseDemoData = true;
            VerifyBinding(vm, second);
            RequireCapability(vm.Controls.All(c => c.DataGridColumns == null), "Reset did not remove local layouts.");
            using var preview = ShowDataGridRegressionPreview(vm, axaml);
            var window = preview.Window;
            object? previous = null;
            foreach (var action in new[] { "", "Reset", "Reload" })
            {
                if (action.Length > 0)
                {
                    window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, action))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var deadline = DateTime.UtcNow.AddSeconds(20);
                    do { NativeItemsUiWait(40); } while (window.FindControl<Border>("LoadingOverlay")!.IsVisible && DateTime.UtcNow < deadline);
                    window.UpdateLayout();
                }
                var grids = window.GetVisualDescendants().OfType<DataGrid>().ToArray();
                RequireCapability(grids.Length == 2 && grids.All(g => g.Columns.Count == 3 && g.Columns[0].Header?.ToString() == "Customer")
                    && ReferenceEquals(grids[0].ItemsSource, grids[1].ItemsSource) &&
                    !ReferenceEquals(previous, grids[0].ItemsSource), "Preview lost shared rows or inherited columns. " + action);
                previous = grids[0].ItemsSource;
                var rows = grids[0].ItemsSource!.Cast<object>().Take(2).ToArray();
                grids[0].SelectedItem = rows[0];
                grids[1].SelectedItem = rows[1];
                Dispatcher.UIThread.RunJobs();
                RequireCapability(grids[0].SelectedItem == rows[0] && grids[1].SelectedItem == rows[1] &&
                    grids.All(g => g.GetVisualDescendants().OfType<DataGridRow>().Any(r => r.DataContext == rows[0])),
                    "Selections crossed or rows not realized. " + action);
            }
        });

        foreach (var layout in new[] { "Grid", "Canvas" })
        Check("WindowReorderAndExport" + layout, seed =>
        {
            SetOwner(seed, null);
            using var f = new PointerFixture();
            var vm = f.Vm;
            vm.LoadDocumentJson(seed.ExportWorkspaceJson());
            vm.DataGridExportMode = MainWindowViewModel.DataGridExportModeReal;
            var target = Grid(vm, second);
            var id = target.Id;
            var schema = Schema(vm);
            var ownerLayout = Columns(target);
            vm.SelectSingleControl(Grid(vm, first));
            f.Refresh();
            RequireCapability(vm.TryExecuteEditorCommand(EditorCommandId.OpenColumnEditor), "Column command unavailable.");
            Dispatcher.UIThread.RunJobs();
            var dialog = f.Window.OwnedWindows.OfType<DataGridColumnEditorWindow>().Single(w => w.IsVisible);
            dialog.UpdateLayout();
            var picker = dialog.FindControl<ComboBox>("CrudOwnerPicker")!;
            var reset = dialog.FindControl<CheckBox>("RestoreColumnsToggle")!;
            RequireCapability(picker.IsEffectivelyVisible && picker.IsEffectivelyEnabled && picker.Items.Count == 3 &&
                picker.SelectedIndex == 0 && reset.IsEffectivelyVisible && reset.IsEffectivelyEnabled,
                "Owner selection or reset unavailable in Inspector.");
            picker.SelectedIndex = 2;
            reset.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            Dispatcher.UIThread.RunJobs();
            var apply = dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Применить"));
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            RequireCapability(!dialog.IsVisible && Source(vm).CrudOwnerGridId == id &&
                Grid(vm, first).DataGridColumns == null && Columns(target) == ownerLayout &&
                vm.SelectedControl == Grid(vm, first) && Schema(vm) == schema, "Actual Apply changed wrong table.");
            VerifyBinding(vm, second);
            target.Name = "OrdersOwner";
            vm.Controls.Move(vm.Controls.IndexOf(target), 0);
            VerifyBinding(vm, "OrdersOwner");
            vm.Controls.Move(0, 1);
            VerifyBinding(vm, "OrdersOwner");
            var file = Path.Combine(output, layout + ".json");
            File.WriteAllText(file, vm.ExportWorkspaceJson());
            var restored = GridFirstVm();
            try
            {
                restored.LoadDocumentJson(File.ReadAllText(file));
                restored.DataGridExportMode = MainWindowViewModel.DataGridExportModeReal;
                VerifyBinding(restored, "OrdersOwner");
                RequireCapability(Source(restored).CrudOwnerGridId == id && Grid(restored, "OrdersOwner").Id == id &&
                    Columns(Grid(restored, "OrdersOwner")) == ownerLayout && Grid(restored, first).DataGridColumns == null &&
                    Schema(restored) == schema, "Owner or columns migrated when reopening the saved file.");
                Pump(restored.ExportCurrentResultToProjectAsync(Path.Combine(output, layout)));
                var emitted = XElement.Load(Path.Combine(output, layout, "MainWindow.axaml"));
                var nameColumn = emitted.Descendants().Single(n => n.Name.LocalName == "DataGridTextColumn" && n.Attribute("Header")?.Value == "Customer");
                RequireCapability(nameColumn.Attribute("Binding")?.Value == "{Binding Path=Name}" && nameColumn.Attribute("Width")?.Value == "2*",
                    "Reset did not restore the implicit mode and original size.");
            }
            finally { Dispose5AProfileVm(restored); }
        }, layout);

        Console.WriteLine($"Phase 8C.16 checks: {passed}/{passed + failed}");
        return failed == 0 ? 0 : 1;

        void Check(string name, Action<MainWindowViewModel> test, string layout = "Grid", bool configured = true)
        {
            try
            {
                var vm = scene(layout);
                try
                {
                    if (configured)
                    {
                        foreach (var grid in new[] { first, second })
                        {
                            using var draft = Draft(vm, grid);
                            configure(draft, grid == first);
                            draft.ApplyChanges();
                        }
                        SetOwner(vm, second);
                    }
                    test(vm);
                }
                finally { Dispose5AProfileVm(vm); }
                Console.WriteLine("PASS SharedOwner_" + name);
                passed++;
            }
            catch (Exception ex) { Console.WriteLine("FAIL SharedOwner_" + name + ": " + ex); failed++; }
        }
    }
}
