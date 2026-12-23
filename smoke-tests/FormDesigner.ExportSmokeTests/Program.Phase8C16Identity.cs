using FormDesigner.EditorCommands;
using FormDesigner.Models;
using FormDesigner.ViewModels;
using System.Xml.Linq;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Action<MainWindowViewModel> Test)> SharedGridIdentityChecks()
    {
        static void Run(EditorCommand command)
        {
            command.RefreshState();
            RequireCapability(command.CanExecute(null), command.Title + " disabled: " + command.DisabledReason);
            command.Execute(null);
        }

        static DesignControlModel Review(MainWindowViewModel vm) => vm.Controls.Single(c => c.Name == "ReviewGrid");
        static string Layout(DesignControlModel grid) => string.Join("|", grid.DataGridColumns!
            .OrderBy(f => f.VisibleIndex).Select(f => $"{f.Path}:{f.Header}:{f.Width}"));

        static void VerifyOwners(MainWindowViewModel vm, params DesignControlModel[] owners)
        {
            var snapshot = vm.CreatePreviewDocumentSnapshot();
            RequireCapability(snapshot.BindingSources.Count(s => s.CrudOwnerGridId != string.Empty) == owners.Length,
                "Unexpected source count or an explicitly unassigned owner reverted to legacy selection.");
            foreach (var owner in owners)
            {
                var source = snapshot.BindingSources.Single(s => s.Id == owner.BindingSourceId);
                RequireCapability(source.CrudOwnerGridId == owner.Id &&
                    snapshot.Controls.Single(c => c.Id == owner.Id).BindingSourceId == source.Id,
                    "The saved owner no longer belongs to its source: " + owner.Name);
            }
            vm.DataGridExportMode = MainWindowViewModel.DataGridExportModeReal;
            vm.GenerateXaml();
            var grids = XElement.Parse(vm.GeneratedXaml).Descendants().Where(e => e.Name.LocalName == "DataGrid").ToArray();
            RequireCapability(grids.Length == vm.Controls.Count(c => c.Type == DesignerControlTypes.DataGrid) &&
                grids.All(g => g.Attribute("ItemsSource") != null), "Export lost a DataGrid or its collection.");
            var selected = grids.Where(e => e.Attribute("SelectedItem") != null)
                .Select(e => e.Attributes().Single(a => a.Name.LocalName == "Name").Value).Order();
            RequireCapability(selected.SequenceEqual(owners.Select(g => g.Name).Order()),
                "The exported SelectedItem bindings do not match the saved owners. Expected=" + string.Join(",", owners.Select(g => g.Name))
                + " Actual=" + string.Join(",", selected) + " ID=" + string.Join(",",vm.BindingSources.Select(s=>s.CrudOwnerGridId)));
        }

        static void DuplicateForm(MainWindowViewModel vm)
        {
            var originalForm = vm.ActiveDocumentId;
            vm.SelectedProjectExplorerItem = FlattenExplorerItems(vm.ProjectExplorerItems)
                .Single(item => item.Source is DesignerFormDocument form && form.Id == originalForm);
            Run(vm.DuplicateFormEditorCommand!);
            RequireCapability(vm.ActiveDocumentId != originalForm, "Duplicate Form did not open the copy.");
        }

        yield return ("DuplicateFormRemapsOwner", vm =>
        {
            var originalForm = vm.ActiveDocumentId;
            var owner = Review(vm);
            DuplicateForm(vm);
            var copy = Review(vm);
            RequireCapability(copy.Id != owner.Id &&
                copy.BindingSourceId != owner.BindingSourceId && Layout(copy) == Layout(owner),
                "Duplicate Form reused an original ID or lost the owner's columns.");
            VerifyOwners(vm, copy);
            SwitchToForm(vm, originalForm);
            RequireCapability(Review(vm).Id == owner.Id, "Original form lost its owner.");
            VerifyOwners(vm, Review(vm));
        });

        yield return ("DuplicateFormWithoutOwner", vm =>
        {
            vm.SelectSingleControl(Review(vm));
            vm.DeleteSelectedCommand.Execute(null);
            DuplicateForm(vm);
            RequireCapability(vm.Controls.Single().Name == "CustomerGrid" &&
                vm.BindingSources.Single().CrudOwnerGridId == string.Empty, "A removed owner was silently reassigned.");
            VerifyOwners(vm);
        });

        foreach (var paste in new[] { false, true })
            yield return (paste ? "PasteKeepsOriginalOwner" : "DuplicateKeepsOriginalOwner", vm =>
            {
                var owner = Review(vm);
                vm.SelectSingleControl(owner);
                if (paste) Run(vm.CopyEditorCommand!);
                Run(paste ? vm.PasteEditorCommand! : vm.DuplicateEditorCommand!);
                RequireCapability(vm.Controls.Count == 3 && vm.SelectedControl is { } copy && copy.Id != owner.Id &&
                    copy.BindingSourceId == owner.BindingSourceId && Layout(copy) == Layout(owner),
                    "Copying the owner did not create an independent grid on the original source.");
                VerifyOwners(vm, owner);
            });

        yield return ("PasteToNewFormRemapsOwner", vm =>
        {
            var originalForm = vm.ActiveDocumentId;
            var owner = Review(vm);
            vm.SelectAllControls();
            Run(vm.CopyEditorCommand!);
            vm.CreateNewForm(DesignerLayoutModes.Grid);
            Run(vm.PasteEditorCommand!);
            var copy = vm.Controls.Single(c => Layout(c) == Layout(owner));
            RequireCapability(vm.Controls.Count == 2 && copy.Id != owner.Id &&
                vm.Controls.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2,
                "Paste reused an original grid ID or assigned duplicate names.");
            VerifyOwners(vm, copy);
            SwitchToForm(vm, originalForm);
            VerifyOwners(vm, Review(vm));
        });

        yield return ("TemplateRemapsOwner", vm =>
        {
            var owner = Review(vm);
            var document = vm.CreatePreviewDocumentSnapshot();
            vm.InsertTemplateCommand.Execute(new ReusableTemplateModel
                { Controls = document.Controls, BindingSources = document.BindingSources });
            var copies = vm.Controls.Where(c => c.BindingSourceId != owner.BindingSourceId).ToArray();
            var copy = copies.Single(c => Layout(c) == Layout(owner));
            RequireCapability(copies.Length == 2 && copy.Id != owner.Id &&
                document.BindingSources.Single().CrudOwnerGridId == owner.Id, "Template or original ID was overwritten.");
            VerifyOwners(vm, owner, copy);
        });

        yield return ("PartialTemplateDoesNotCaptureOwner", vm =>
        {
            var owner = Review(vm);
            var document = vm.CreatePreviewDocumentSnapshot();
            vm.InsertTemplateCommand.Execute(new ReusableTemplateModel
            {
                Controls = document.Controls.Where(c => c.Id != owner.Id).ToList(),
                BindingSources = document.BindingSources
            });
            var other = vm.BindingSources.Single(s => s.Id != owner.BindingSourceId);
            RequireCapability(other.CrudOwnerGridId == string.Empty &&
                vm.BindingSources.Single(s => s.Id == owner.BindingSourceId).CrudOwnerGridId == owner.Id,
                "The partial template captured another source's CRUD owner.");
            VerifyOwners(vm, owner);
        });

        yield return ("DetachDllKeepsOwner", vm =>
        {
            var owner = Review(vm);
            var source = vm.BindingSources.Single();
            source.SourceAssemblyPath = Path.Combine(AppContext.BaseDirectory, "SchemaOnly.dll");
            vm.RemoveImportedDll(new ImportedDllInfoModel { AssemblyPath = source.SourceAssemblyPath, FileName = "SchemaOnly.dll" });
            vm.LoadDocumentJson(vm.ExportWorkspaceJson());
            var detached = vm.BindingSources.Single();
            RequireCapability(detached.Id != source.Id && detached.SourceKind == "ManualDetached" &&
                vm.Controls.All(c => c.BindingSourceId == detached.Id) && Review(vm).Id == owner.Id,
                "DLL detach changed the owner's ID or disconnected a grid.");
            VerifyOwners(vm, Review(vm));
        });
    }
}
