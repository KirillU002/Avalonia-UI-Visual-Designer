using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaDesigner.VsHost;
using FormDesigner.Controls;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.Models;
using FormDesigner.Views;
using System.Text.Json;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static int RunInspectorNavigationChecks()
    {
        var failures = 0;
        foreach (var vs in new[] { false, true })
        foreach (var scenario in new[] { "Select", "Rejected", "Blur", "Form", "FormInvalid", "Delete", "DeleteInvalid",
            "DeleteOther", "DeleteCommand", "Undo", "Redo", "History", "Late", "LostFocus", "Escape", "Source",
            "SourceInvalid", "Correct", "FormTab", "FormLate", "FormClose", "Pointer", "PointerInvalid", "PointerClean", "DropOnB" })
        {
            if (!vs && scenario.StartsWith("Source", StringComparison.Ordinal)) continue;
            if (vs && scenario == "DropOnB") continue;
            var id = $"INSPECTOR_NAV_{(vs ? "VsHost" : "Standalone")}_{scenario}";
            try { CheckInspectorNavigation(vs, scenario); Console.WriteLine("PASS " + id); }
            catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL {id} {ex}"); }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void CheckInspectorNavigation(bool vs, string scenario)
    {
        const string axaml = "<Window xmlns='https://github.com/avaloniaui'><Canvas><!-- keep -->" +
            "<TextBox Name='First' Width='200' Text='Before'/><TextBox Name='Second' Width='160' Text='Other' Canvas.Top='60'/>" +
            "</Canvas></Window>";
        var vm = GridFirstVm();
        MainWindow window = null!;
        var services = CreateClosingHost(() => window);
        window = vs ? new VsHostWindow(services) : new MainWindow(services);
        window.DataContext = vm;
        window.ShowInTaskbar = false;
        try
        {
            window.Show();
            vm.CloseStartScreenCommand.Execute(null);
            if (vs) vm.LoadAxamlImportedDocument(new AxamlImportService().Import(axaml, "Navigation.axaml"), "Navigation.axaml");
            else vm.LoadDocumentJson(JsonSerializer.Serialize(new DesignerDocumentFileModel
            {
                FormTitle = "Navigation",
                Controls = new()
                {
                    new() { Id = "first", Name = "First", Type = "TextBox", Width = 200, Height = 32, Text = "Before" },
                    new() { Id = "second", Name = "Second", Type = "TextBox", Width = 160, Height = 32, Y = 60, Text = "Other" }
                }
            }));
            var form = scenario.StartsWith("Form", StringComparison.Ordinal);
            var source = scenario.StartsWith("Source", StringComparison.Ordinal);
            var document = vm.ActiveDocumentId;
            if (form)
            {
                vm.CreateNewForm("Canvas");
                if (scenario == "FormLate")
                {
                    var twin = vm.CreateControl("TextBox", 0, 0);
                    twin.Name = "First";
                    twin.Text = "Separate";
                }
                vm.OpenFormDocument(document);
            }
            vm.ShowAxamlSourceTree = source;
            var first = Named4C(vm, "First");
            var second = Named4C(vm, "Second");
            var pointerSelection = scenario.StartsWith("Pointer", StringComparison.Ordinal);
            if (!pointerSelection) vm.SelectSingleControl(first);
            void Layout()
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            Layout();
            var tabs = window.GetVisualDescendants().OfType<TabControl>().Single(t =>
                t.Items.OfType<TabItem>().Any(item => item.Header as string == "Структура"));
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(item =>
                item.Header as string == (form ? vm.Texts.Explorer : "Структура"));
            Layout();
            var tree = window.GetVisualDescendants().OfType<TreeView>().Single(t => t.IsEffectivelyVisible &&
                (form ? ReferenceEquals(t.ItemsSource, vm.ProjectExplorerItems) :
                    source ? t.ItemsSource is IEnumerable<AxamlElementSyntax> : t.Name == "TemplateStructureTree"));
            static IEnumerable<StructureTreeItemModel> Walk(IEnumerable<StructureTreeItemModel> items) =>
                items.SelectMany(x => Walk(x.Children).Prepend(x));
            StructureTreeItemModel Node(string id) => Walk(vm.StructureTreeItems).First(x => x.Control?.Id == id);
            object Target(string id) => source
                ? vm.ActiveAxamlSourceDocument!.SourceMap.Controls.First(c => c.ControlId == id).Element : Node(id);
            void Select(string id)
            {
                if (pointerSelection)
                {
                    var target = tree.GetVisualDescendants().OfType<TreeViewItem>().Single(t => t.DataContext == Target(id));
                    using var pointer = new Avalonia.Input.Pointer(1, PointerType.Mouse, true);
                    target.RaiseEvent(new PointerPressedEventArgs(target, pointer, target, new Point(1, 1), 0,
                        new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
                    target.Focus(NavigationMethod.Pointer);
                }
                else tree.SetCurrentValue(TreeView.SelectedItemProperty, Target(id));
                Layout();
                if (pointerSelection)
                    Console.WriteLine($"click {id}: tree={(tree.SelectedItem as StructureTreeItemModel)?.Control?.Name} vm={vm.SelectedStructureItem?.Control?.Name} selected={vm.SelectedControl?.Name}");
            }
            if (source || pointerSelection) Select(first.Id);
            void SwitchForm(string id)
            {
                var item = vm.ProjectExplorerItems.SelectMany(i => i.Children).Single(i => i.TargetId == id);
                tree.SetCurrentValue(TreeView.SelectedItemProperty, item);
                InspectorKey(tree, Key.Enter);
                Layout();
            }
            PropertyGridTextEditor Field(string key) => window.GetVisualDescendants().OfType<PropertyGridTextEditor>()
                .Single(x => x.IsEffectivelyVisible && x.Row?.Key == key && x.Row.ContextControlId == vm.SelectedControl!.Id);
            if (scenario == "DropOnB")
            {
                var original = vm.CaptureLiveDocumentSnapshot();
                var formB = vm.CreateNewForm("Absolute");
                using var fixture = new PointerFixture(window);
                fixture.DropToolbox(new Point(120, 80));
                fixture.Refresh();
                var sibling = vm.Controls.Single();
                var siblingWidth = sibling.Width;
                fixture.DropToolbox(new Point(120, 200));
                fixture.Refresh();
                var dropped = vm.Controls.Single(c => c.Id != sibling.Id);
                RequireCapability(vm.ActiveDocumentId == formB.Id && vm.SelectedControl == dropped && dropped.Width != 217,
                    "Second Toolbox drop did not select the new component on form B");
                var prior = vm.CaptureLiveDocumentSnapshot();
                var depth = vm.ActiveSession.UndoSnapshots.Count;
                EnterText(Field("Width"), "217");
                Select(sibling.Id);
                RequireCapability(vm.SelectedControl == sibling && sibling.Width == siblingWidth, "Draft moved to the sibling");
                Select(dropped.Id);
                RequireCapability(vm.SelectedControl == dropped && dropped.Width == 217 && Field("Width").Text == "217" &&
                    !vm.IsUndoBatchActive && vm.ActiveSession.UndoSnapshots.Count == depth + 1 &&
                    vm.ActiveSession.UndoSnapshots.Peek() == prior, "Selection did not commit exactly one edit on form B");
                var edited = vm.CaptureLiveDocumentSnapshot();
                vm.UndoCommand.Execute(null);
                Layout();
                RequireCapability(vm.ActiveDocumentId == formB.Id && vm.CaptureLiveDocumentSnapshot() == prior,
                    "Undo failed to restore the complete post-drop state on form B");
                vm.RedoCommand.Execute(null);
                Layout();
                RequireCapability(vm.ActiveDocumentId == formB.Id && vm.CaptureLiveDocumentSnapshot() == edited,
                    "Redo changed the wrong control on form B");
                RequireCapability(vm.OpenFormDocument(document) && vm.CaptureLiveDocumentSnapshot() == original &&
                    !vm.ActiveSession.CanUndo && !vm.ActiveSession.CanRedo, "Form B edits changed form A or its history");
                return;
            }
            void Trace(string label)
            {
                Console.WriteLine($"{scenario} {label} doc={vm.ActiveDocumentId} selected={vm.SelectedControl?.Name} " +
                    $"first={vm.GetControl(first.Id)?.Text} second={vm.GetControl(second.Id)?.Text} batch={vm.IsUndoBatchActive} " +
                    $"undo={vm.ActiveSession.UndoSnapshots.Count} redo={vm.ActiveSession.RedoSnapshots.Count} status={vm.StatusText}");
            }
            var session = vm.ActiveSession;
            var count = session.UndoSnapshots.Count;
            var rejected = scenario is "Rejected" or "Blur" or "FormInvalid" or "DeleteInvalid" or "DeleteOther"
                or "SourceInvalid" or "Correct" or "FormTab" or "FormClose" or "PointerInvalid";
            var input = Field(rejected ? "Width" : "Text");
            var oldRow = input.Row!;
            if (scenario is "Undo" or "Redo" or "History")
            {
                EnterText(input, "Accepted");
                InspectorKey(input, Key.Enter);
                if (scenario == "Redo") { vm.UndoCommand.Execute(null); Layout(); }
                input = Field("Text");
                var before = vm.CaptureLiveDocumentSnapshot();
                var undo = session.UndoSnapshots.Count;
                var redo = session.RedoSnapshots.Count;
                EnterText(input, "Draft");
                void ChangeHistory()
                {
                    if (scenario == "Redo") vm.RedoCommand.Execute(null);
                    else if (scenario == "History") vm.RestoreHistoryStateCommand.Execute(vm.UndoRedoHistoryItems.First(h => !h.IsCurrent));
                    else vm.UndoCommand.Execute(null);
                }
                ChangeHistory();
                Layout();
                Trace("history");
                RequireCapability(vm.CaptureLiveDocumentSnapshot() == before && input.Text == "Draft" &&
                    session.UndoSnapshots.Count == undo && session.RedoSnapshots.Count == redo, "History moved under a draft");
                InspectorKey(input, Key.Escape);
                ChangeHistory();
                Layout();
                RequireCapability(Named4C(vm, "First").Text == (scenario == "Redo" ? "Accepted" : "Before"), "History after Esc");
                return;
            }

            if (scenario == "PointerClean")
            {
                foreach (var target in new[] { second, first, second, first })
                {
                    Select(target.Id);
                    RequireCapability(vm.SelectedControl == target && tree.SelectedItem == Target(target.Id) &&
                        Field("Text").Text == target.Text && session.UndoSnapshots.Count == count, "Click left a stale selection");
                }
                return;
            }
            EnterText(input, rejected ? "oops" : "Local");
            if (scenario is "Blur" or "LostFocus")
            {
                var button = window.GetVisualDescendants().OfType<Button>()
                    .First(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled && b.Focusable && b.Content is string);
                button.Focus();
                Layout();
                RequireCapability(!input.IsFocused && !vm.IsUndoBatchActive && input.Row!.HasValidationError == rejected,
                    "Expected a real focus transition");
            }
            else if (scenario == "Escape") InspectorKey(input, Key.Escape);
            else if (rejected && scenario != "Rejected" && !pointerSelection) InspectorKey(input, Key.Enter);
            else if (scenario == "Late") InspectorKey(input, Key.Enter);
            var other = form ? vm.CurrentProject.Forms.Single(f => f.Id != document).Id : "";
            var delete = scenario.StartsWith("Delete", StringComparison.Ordinal);
            if (scenario == "FormTab") vm.SwitchDocumentCommand.Execute(vm.DocumentTabs.Single(t => t.DocumentId == other));
            else if (scenario == "FormClose") vm.CloseDocumentTabCommand.Execute(vm.DocumentTabs.Single(t => t.DocumentId == document));
            else if (form) SwitchForm(other);
            else if (scenario == "DeleteCommand") vm.DeleteSelectedCommand.Execute(null);
            else if (delete) vm.DeleteStructureTreeItemCommand.Execute(Node(scenario == "DeleteOther" ? second.Id : first.Id));
            else Select(second.Id);
            Layout();
            Trace("attempt");
            if (rejected)
            {
                RequireCapability(vm.ActiveSession == session && vm.SelectedControl == first && first.Width == 200 &&
                    vm.GetControl(second.Id) == second && second.Width == 160 && session.UndoSnapshots.Count == count &&
                    input.Text == "oops" && input.Row!.HasValidationError &&
                    vm.StatusText.Contains("Width") && vm.StatusText.Contains("Esc"), "Rejected input lost or operation not blocked");
                if (!form && !delete)
                    RequireCapability(ReferenceEquals(tree.SelectedItem, Target(first.Id)), "Tree points to the wrong item");
                var hint = vm.StatusText;
                if (scenario == "Correct")
                {
                    EnterText(input, "250");
                    Select(second.Id);
                    RequireCapability(vm.StatusText != hint, "Stale validation hint after correction");
                    RequireCapability(vm.SelectedControl == second && first.Width == 250 && second.Width == 160 &&
                        session.UndoSnapshots.Count == count + 1, "Correction was not a single edit on First");
                    Select(first.Id);
                    RequireCapability(Field("Width").Text == "250", "Incorrect width after correction");
                    vm.UndoCommand.Execute(null);
                    Layout();
                    RequireCapability(Field("Width").Text == "200", "Correction undo failed");
                    vm.RedoCommand.Execute(null);
                    Layout();
                    RequireCapability(Field("Width").Text == "250", "Correction redo failed");
                    return;
                }
                input.Focus();
                if (scenario == "Blur") vm.StatusText = "Newer status";
                InspectorKey(input, Key.Escape);
                RequireCapability(input.Text == "200" && !input.Row!.HasValidationError, "Esc did not restore Width");
                RequireCapability(vm.StatusText != hint && (scenario != "Blur" || vm.StatusText == "Newer status"),
                    "Esc left a stale hint or cleared a newer status");
                if (form) SwitchForm(other);
                else if (delete) vm.DeleteStructureTreeItemCommand.Execute(Node(first.Id));
                else Select(second.Id);
                Layout();
            }

            if (form)
            {
                RequireCapability(vm.ActiveDocumentId == other && vm.GetControl(first.Id) == null, "Form switch failed");
                if (scenario == "FormLate")
                {
                    var twin = Named4C(vm, "First");
                    vm.SelectSingleControl(twin);
                    Layout();
                    var current = Field("Text");
                    EnterText(current, "New draft");
                    vm.BeginPropertyGridTextEdit(oldRow, "Late");
                    vm.CommitPropertyGridTextEdit(oldRow, "Late");
                    RequireCapability(vm.IsUndoBatchActive && current.Text == "New draft" && twin.Text == "Separate",
                        "A late callback interrupted a different form");
                    InspectorKey(current, Key.Escape);
                }
                SwitchForm(document);
                vm.SelectSingleControl(vm.GetControl(first.Id));
                Layout();
            }
            else if (delete)
            {
                RequireCapability(vm.GetControl(first.Id) == null && vm.GetControl(second.Id)?.Text == "Other", "Deleted wrong item");
                vm.UndoCommand.Execute(null);
                Layout();
                RequireCapability(vm.GetControl(first.Id) != null, "Delete Undo failed");
                vm.SelectSingleControl(vm.GetControl(first.Id));
                Layout();
            }
            else
            {
                RequireCapability(vm.SelectedControl == second && Field("Text").Text == "Other" && Field("Width").Text == "160",
                    "Incorrect second Inspector");
                RequireCapability(tree.SelectedItem == Target(second.Id), "Second missing in tree selection");
                Select(first.Id);
            }

            Trace("return");
            var expected = rejected || scenario == "Escape" ? "Before" : "Local";
            RequireCapability(vm.ActiveDocumentId == document && vm.SelectedControl?.Id == first.Id &&
                vm.GetControl(first.Id)?.Text == expected && vm.GetControl(second.Id)?.Text == "Other" &&
                Field("Text").Text == expected && Field("Width").Text == "200" && !vm.IsUndoBatchActive, "Return lost original field");
            if (scenario == "Late")
            {
                vm.CommitPropertyGridEdit(oldRow, "Late");
                RequireCapability(vm.GetControl(first.Id)?.Text == expected && vm.GetControl(second.Id)?.Text == "Other",
                    "A stale editor changed the current projection");
            }
            if (scenario == "Escape") RequireCapability(session.UndoSnapshots.Count == count, "Esc changed history");
            else if (!rejected)
            {
                RequireCapability(vm.ActiveSession.UndoSnapshots.Count == count + 1, "Edit did not have a separate Undo");
                vm.UndoCommand.Execute(null);
                Layout();
                RequireCapability(vm.GetControl(first.Id)?.Text == "Before", "Edit undo failed");
                vm.RedoCommand.Execute(null);
                Layout();
                RequireCapability(vm.GetControl(first.Id)?.Text == "Local", "Edit redo failed");
            }
            if (delete)
            {
                vm.RedoCommand.Execute(null);
                Layout();
                RequireCapability(vm.GetControl(first.Id) == null && vm.GetControl(second.Id)?.Text == "Other", "Delete redo failed");
            }
        }
        finally
        {
            window.CloseForExternalHost();
            Dispose5AProfileVm(vm);
        }
    }
}
