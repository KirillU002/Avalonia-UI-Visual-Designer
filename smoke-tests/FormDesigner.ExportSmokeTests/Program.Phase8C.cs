using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.ViewModels;
using FormDesigner.Views;
using System.Text;
using System.Xml.Linq;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static int RunPhase8CChecks()
    {
        const string path = "Phase8C.axaml";
        var source = """
            <Window xmlns="https://github.com/avaloniaui" xmlns:q="urn:fixture">
              <DataGrid Name='Customers' AutoGenerateColumns="False">
                <DataGrid.Columns>
                  <!-- Keep the spelling, spacing and unknown attributes. -->
                  <DataGridTextColumn Binding='{Binding Name}'  q:Note='A &amp; B' />
                  <DataGridCheckBoxColumn Binding="{Binding Enabled}"></DataGridCheckBoxColumn>
                  <DataGridTemplateColumn Header='Status'>
                    <DataGridTemplateColumn.CellTemplate>
                      <DataTemplate><TextBlock Text="{CompiledBinding Status}"/></DataTemplate>
                    </DataGridTemplateColumn.CellTemplate>
                  </DataGridTemplateColumn>
                </DataGrid.Columns>
              </DataGrid>
            </Window>
            """.ReplaceLineEndings("\r\n");
        var passed = 0;
        var failed = 0;

        Check("TextColumn", f => EditColumn(f, 0, "DataGridTextColumn", "2*"));
        Check("CheckBoxColumn", f => EditColumn(f, 1, "DataGridCheckBoxColumn", "115"));
        Check("UserControl", f =>
        {
            var userControl = source.Replace("<Window ", "<UserControl ").Replace("</Window>", "</UserControl>");
            Load(f, userControl);
            var editor = OpenColumns(f);
            Field(editor, 1, "IsVisible").Text = "False";
            ClickAction(editor, "Применить");
            var changed = Text4C(f.Vm);
            RequireCapability(changed == userControl.Replace("Enabled}\"", "Enabled}\" IsVisible=\"False\""),
                "A UserControl root did not preserve the edited column.");
            f.Vm.MarkAxamlRoundTripSaved(path, changed);
            GridEditorUndo(f.Vm);
            RequireCapability(Text4C(f.Vm) == userControl, "UserControl Undo changed the original source.");
        });
        Check("OwnerChangedBeforeAck", f =>
        {
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Width").Text = "125";
            ClickAction(editor, "Применить");
            var boundary = vm.ActiveSession.LastHistoryMutationUtc;
            var sent = Text4C(vm);
            RequireCapability(vm.ActiveSession.LastHistoryMutationUtc == boundary, "Reading the patch reopened the Undo group.");
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            var owner = vm.SelectedControl!;
            RequireCapability(vm.CanEditAxamlProperty(owner, "Name"), "Name not editable.");
            var history = vm.ActiveSession.UndoSnapshots.Count;
            owner.Name = "Clients";
            RequireCapability(vm.ActiveSession.UndoSnapshots.Count == history + 1, "The rename merged with the column transaction.");
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            var renamed = Text4C(vm);
            RequireCapability(renamed == sent.Replace("Customers", "Clients"), "Renaming a DataGrid changed a pending column.");
            vm.MarkAxamlRoundTripSaved(path, renamed);
            RequireCapability(Text4C(vm) == renamed, "The column catalog lost its owner after ACK.");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == sent, "Undo of a rename changed a column.");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == source, "Undo of a column insertion lost the original owner.");
        });
        Check("DelayedAckAndEmptySource", f =>
        {
            const string empty = "<Window xmlns='https://github.com/avaloniaui' xmlns:a='https://github.com/avaloniaui'>" +
                "<DataGrid Name='Customers'><DataGrid.Columns><a:DataGridTextColumn  /></DataGrid.Columns></DataGrid></Window>";
            Load(f, empty);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Width").Text = "SizeToHeader";
            ClickAction(editor, "Применить");
            var sent = Text4C(vm);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            RequireCapability(sent == empty.Replace("Column  />", "Column Width=\"SizeToHeader\"  />"), "Wrong insertion in a bare prefixed tag.");
            editor = OpenColumns(f);
            Field(editor, 0, "Width").Text = "*";
            Field(editor, 0, "Header").Text = "Номер";
            ClickAction(editor, "Применить");
            var latest = Text4C(vm);
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            RequireCapability(Text4C(vm) == latest && latest == sent.Replace("\"SizeToHeader\"", "\"*\" Header=\"Номер\""),
                "Delayed ACK lost or reordered a newer change.");
            vm.MarkAxamlRoundTripSaved(path, latest);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == sent, "Undo removed the first acknowledged change.");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == empty, "Undo failed to restore the initial empty scalar catalog.");
            vm.MarkAxamlRoundTripSaved(path, empty);
            GridEditorUndo(vm, redo: true);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == latest, "Redo after two ACKs changed the attribute order.");
        });
        Check("OccupiedPropertiesAndAliases", f =>
        {
            const string opaque = """
                <Window xmlns="https://github.com/avaloniaui" xmlns:q="urn:fixture" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                  <DataGrid x:Name="Customers"><DataGrid.Columns>
                    <DataGridTextColumn Width="{DynamicResource W}" IsVisible="{Binding Shown}">
                      <DataGridColumn.Header><TextBlock Text="H"/></DataGridColumn.Header>
                    </DataGridTextColumn>
                    <DataGridTemplateColumn/>
                    <q:DataGridTextColumn/>
                    <DataGridCheckBoxColumn xmlns=""/>
                    <DataGridCheckBoxColumn Header='' q:Tag='T'/>
                  </DataGrid.Columns></DataGrid>
                </Window>
                """;
            Load(f, opaque);
            var editor = OpenColumns(f);
            var ids = editor.GetVisualDescendants().OfType<TextBox>().Select(AutomationProperties.GetAutomationId)
                .Where(id => id?.StartsWith("column/") == true).ToArray();
            RequireCapability(ids.Length == 5 && ids.Contains("column/Customers/0/IsReadOnly") &&
                ids.Count(id => id!.StartsWith("column/Customers/4/")) == 4, "An occupied or foreign property became writable.");
            Field(editor, 4, "Header").Text = "O'Brien";
            Field(editor, 4, "Width").Text = "SizeToCells";
            ClickAction(editor, "Применить");
            var changed = Text4C(f.Vm);
            RequireCapability(changed == opaque.Replace("Header='' q:Tag='T'", "Header='O&apos;Brien' q:Tag='T' Width='SizeToCells'"),
                "Existing empty header was duplicated or opaque content changed.");
            f.Vm.MarkAxamlRoundTripSaved(path, changed);
            GridEditorUndo(f.Vm);
            RequireCapability(Text4C(f.Vm) == opaque, "Undo lost an explicit empty Header.");
        });
        Check("StaleEditor", f =>
        {
            var stale = OpenColumns(f);
            Field(stale, 0, "Header").Text = "Устаревший черновик";
            var changed = source.Replace("<DataGrid.Columns>", "<DataGrid.Columns><DataGridTextColumn/>");
            Load(f, changed);
            ClickAction(stale, "Применить");
            RequireCapability(stale.IsVisible && Text4C(f.Vm) == changed, "An editor wrote to a replacement column with the same index.");
            ClickAction(stale, "Отмена");
        });
        Check("UndoBeforeAck", f =>
        {
            const string first = "<DataGridTextColumn Binding='{Binding First}'/>";
            const string second = "<DataGridTextColumn Binding='{Binding Other}'/>";
            const string original = "<Window xmlns='https://github.com/avaloniaui'><DataGrid Name='Customers'><DataGrid.Columns>" +
                first + second + "</DataGrid.Columns></DataGrid></Window>";
            Load(f, original);
            var editor = OpenColumns(f);
            Field(editor, 1, "Header").Text = "B";
            ClickAction(editor, "Применить");
            var vm = f.Vm;
            var sent = Text4C(vm);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            var swapped = original.Replace(first + second, second + first);
            RequireCapability(sent == original.Replace("Other}'", "Other}' Header='B'") &&
                vm.CreateActiveAxamlPatch(swapped) is { CanApply: false, ExternalChangeDetected: true, Edits.Count: 0 },
                "A same-length change at the same column index was not rejected.");
            GridEditorUndo(vm);
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            RequireCapability(Text4C(vm) == original && vm.HasUnsavedChanges, "An in-flight ACK overwrote Undo.");
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == sent, "Redo after the delayed ACK targeted the wrong column.");
        });
        Check("UntouchedFieldsAndCancel", f =>
        {
            var editor = OpenColumns(f);
            ClickAction(editor, "Применить");
            RequireCapability(!editor.IsVisible && Text4C(f.Vm) == source, "Apply wrote untouched defaults.");
            editor = OpenColumns(f);
            Field(editor, 0, "Header").Text = "Черновик";
            Field(editor, 1, "IsVisible").Text = "False";
            ClickAction(editor, "Отмена");
            RequireCapability(!editor.IsVisible && Text4C(f.Vm) == source, "Cancel wrote pending attributes.");
        });
        Check("InvalidBatch", f =>
        {
            var editor = OpenColumns(f);
            Field(editor, 0, "Header").Text = "Имя";
            Field(editor, 1, "Width").Text = "-20";
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && Text4C(f.Vm) == source, "Invalid width partially committed the batch.");
            Field(editor, 1, "Width").Text = "Auto";
            ClickAction(editor, "Применить");
            var changed = Text4C(f.Vm);
            var xml = XElement.Parse(changed);
            RequireCapability(!editor.IsVisible &&
                xml.Descendants().Single(e => e.Name.LocalName == "DataGridTextColumn").Attribute("Header")?.Value == "Имя" &&
                xml.Descendants().Single(e => e.Name.LocalName == "DataGridCheckBoxColumn").Attribute("Width")?.Value == "Auto",
                "Correcting the width lost a draft or changed the wrong column.");
            f.Vm.MarkAxamlRoundTripSaved(path, changed);
            GridEditorUndo(f.Vm);
            RequireCapability(Text4C(f.Vm) == source, "One Undo did not reverse both columns.");
        });

        const string nameColumn = "<DataGridTextColumn Header='Item' Binding='{Binding Name}' Width='110'  custom:Unknown=\"KEEP\" />";
        const string flagColumn = "<DataGridCheckBoxColumn Header=\"Item\" Binding=\"{Binding Enabled}\"></DataGridCheckBoxColumn>";
        const string codeColumn = "<DataGridTextColumn Header='Item' Width='70' Binding='{Binding Code}'/>";
        var originalOrder = MoveDocument(nameColumn, flagColumn, codeColumn);
        var movedOrder = MoveDocument(flagColumn, codeColumn, nameColumn);

        Check("MoveIdenticalBeforeAck", f =>
        {
            const string a = "<DataGridTextColumn Header='A'/>";
            const string b = "<DataGridTextColumn Header='B'/>";
            var initial = MoveDocument(a, b, "");
            var identical = MoveDocument(b, b, "");
            Load(f, initial);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Header").Text = "B";
            ClickAction(editor, "Применить");
            RequireCapability(Text4C(vm) == identical, "Setup did not produce identical column XML.");
            var before = vm.ActiveSession.CurrentSnapshot;
            editor = OpenColumns(f);
            Click(MoveButton(editor, 0, up: false));
            ClickAction(editor, "Применить");
            RequireCapability(vm.ActiveSession.CurrentSnapshot == before && Text4C(vm) == identical,
                "A byte-identical swap created an extra history entry before ACK.");
            if (editor.IsVisible) ClickAction(editor, "Отмена");
            vm.MarkAxamlRoundTripSaved(path, identical, before);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == initial, "A no-op swap broke Undo of the previous field edit.");
        });
        Check("MoveAndRenameOwner", f =>
        {
            Load(f, originalOrder);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Click(MoveButton(editor, 0, up: false));
            ClickAction(editor, "Применить");
            var sent = Text4C(vm);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            vm.SelectedControl!.Name = "Clients";
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            var renamed = sent.Replace("Customers", "Clients");
            RequireCapability(Text4C(vm) == renamed, "The pending owner rename changed a column.");
            vm.MarkAxamlRoundTripSaved(path, renamed);
            editor = OpenColumns(f);
            Field(editor, 0, "Width").Text = "124";
            ClickAction(editor, "Применить");
            RequireCapability(Text4C(vm) == MoveDocument(flagColumn, nameColumn.Replace("110", "124"), codeColumn)
                .Replace("Customers", "Clients"), "Renaming a moved column's owner invalidated its field ID.");
        });

        Check("MoveSaveInPlace", f =>
        {
            var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c2", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "Columns.axaml");
            var encoding = new UTF8Encoding(true);
            File.WriteAllText(file, originalOrder, encoding);
            var originalBytes = File.ReadAllBytes(file);
            var imported = new AxamlImportService().Import(originalOrder, file);
            imported.RoundTripDocument.SetTextEncoding(encoding);
            f.Vm.LoadAxamlImportedDocument(imported, file);
            f.Vm.SelectSingleControl(f.Vm.Controls.Single(c => c.Name == "Customers"));
            bool Save()
            {
                var save = (Task<bool>)typeof(MainWindow).GetMethod("SaveAxamlDocumentToPathAsync",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(f.Window, new object[] { file })!;
                Pump(save);
                return save.GetAwaiter().GetResult();
            }
            var editor = OpenColumns(f);
            Click(MoveButton(editor, 1, up: true));
            ClickAction(editor, "Применить");
            RequireCapability(Save() && File.ReadAllText(file) == MoveDocument(flagColumn, nameColumn, codeColumn),
                "Standalone Save failed after reorder. " + f.Vm.StatusText);
            GridEditorUndo(f.Vm);
            RequireCapability(Save() && File.ReadAllBytes(file).SequenceEqual(originalBytes), "Undo/Save changed source bytes.");
            GridEditorUndo(f.Vm, redo: true);
            var external = MoveDocument(codeColumn, flagColumn, nameColumn);
            File.WriteAllText(file, external, encoding);
            RequireCapability(!Save() && File.ReadAllText(file) == external, "Standalone overwrote an externally reordered document.");
        });
        Check("MoveDelayedAckAndConflict", f =>
        {
            Load(f, originalOrder);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Click(MoveButton(editor, 1, up: true));
            ClickAction(editor, "Применить");
            var sent = Text4C(vm);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            var swapped = MoveDocument(codeColumn, flagColumn, nameColumn);
            RequireCapability(vm.CreateActiveAxamlPatch(swapped) is { CanApply: false, ExternalChangeDetected: true, Edits.Count: 0 },
                "A same-length reorder in the buffer was overwritten.");
            editor = OpenColumns(f);
            Click(MoveButton(editor, 0, up: false));
            Field(editor, 0, "Width").Text = "222";
            ClickAction(editor, "Применить");
            var latest = movedOrder.Replace("Width='110'", "Width='222'");
            var rejected = false;
            try { vm.MarkAxamlRoundTripSaved(path, swapped, snapshot); }
            catch (InvalidOperationException) { rejected = true; }
            RequireCapability(rejected && Text4C(vm) == latest, "An unrelated ACK overwrote the latest draft.");
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            RequireCapability(Text4C(vm) == latest && vm.HasUnsavedChanges, "An older ACK overwrote the newer order.");
            vm.MarkAxamlRoundTripSaved(path, latest);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == sent, "Undo of an in-flight batch did not restore the first ACK.");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == originalOrder, "Undo of the first batch lost the original order.");
        });
        Check("StaleMoveOnlyDraft", f =>
        {
            Load(f, originalOrder);
            var stale = OpenColumns(f);
            Click(MoveButton(stale, 0, up: false));
            var other = OpenColumns(f);
            Click(MoveButton(other, 2, up: true));
            ClickAction(other, "Применить");
            var accepted = MoveDocument(nameColumn, codeColumn, flagColumn);
            RequireCapability(Text4C(f.Vm) == accepted, "Second editor did not submit its draft.");
            f.Vm.MarkAxamlRoundTripSaved(path, accepted);
            ClickAction(stale, "Применить");
            RequireCapability(stale.IsVisible && Text4C(f.Vm) == accepted && !f.Vm.HasUnsavedChanges,
                "A stale move-only draft committed against a newer revision.");
            ClickAction(stale, "Отмена");
        });
        Check("MoveNestedXmlAndUndoBeforeAck", f =>
        {
            const string nested = """
                <a:DataGridTextColumn xmlns:a="https://github.com/avaloniaui" Binding='{Binding Name}'>
                    <a:DataGridColumn.Header><!-- inside --><a:TextBlock Text="{DynamicResource Title}"/></a:DataGridColumn.Header>
                </a:DataGridTextColumn>
                """;
            const string template = "<DataGridTemplateColumn><DataGridTemplateColumn.CellTemplate><DataTemplate>" +
                "<TextBlock Text='{CompiledBinding Status}'/></DataTemplate></DataGridTemplateColumn.CellTemplate></DataGridTemplateColumn>";
            var original = MoveDocument(nested, flagColumn, template).Replace("Window", "UserControl");
            var moved = MoveDocument(flagColumn, nested, template).Replace("Window", "UserControl");
            Load(f, original);
            var editor = OpenColumns(f);
            RequireCapability(!MoveButton(editor, 1, up: false).IsEnabled, "Template was not a fixed boundary.");
            Click(MoveButton(editor, 1, up: true));
            ClickAction(editor, "Применить");
            var vm = f.Vm;
            RequireCapability(Text4C(vm) == moved, "Move changed local namespace, nested XML, template or comments.");
            var sentSnapshot = vm.ActiveSession.CurrentSnapshot;
            GridEditorUndo(vm);
            vm.MarkAxamlRoundTripSaved(path, moved, sentSnapshot);
            RequireCapability(Text4C(vm) == original && vm.HasUnsavedChanges, "An older ACK overwrote the pending Undo.");
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == moved, "Redo after the ACK changed the nested column.");
        });
        Check("MoveNoScalars", f =>
        {
            const string text = "<DataGridTextColumn/>";
            const string check = "<DataGridCheckBoxColumn/>";
            var initial = MoveDocument(text, check, "");
            var moved = MoveDocument(check, text, "");
            Load(f, initial);
            var editor = OpenColumns(f);
            Click(MoveButton(editor, 1, up: true));
            ClickAction(editor, "Применить");
            RequireCapability(Text4C(f.Vm) == moved, "A move required an existing attribute.");
            f.Vm.MarkAxamlRoundTripSaved(path, moved);
            GridEditorUndo(f.Vm);
            RequireCapability(Text4C(f.Vm) == initial, "Undo ignored an empty initial catalog.");
        });

        Check("MoveBoundariesAndCancel", f =>
        {
            Load(f, originalOrder);
            var editor = OpenColumns(f);
            RequireCapability(!MoveButton(editor, 0, up: true).IsEffectivelyEnabled &&
                !MoveButton(editor, 2, up: false).IsEffectivelyEnabled, "An end column can leave its collection.");
            Click(MoveButton(editor, 1, up: true));
            editor.UpdateLayout();
            var top = Field(editor, 1, "Header").TranslatePoint(default, editor);
            var next = Field(editor, 0, "Header").TranslatePoint(default, editor);
            RequireCapability(top?.Y < next?.Y, "Column groups did not change positions in the actual editor.");
            RequireCapability(!MoveButton(editor, 1, up: true).IsEffectivelyEnabled &&
                MoveButton(editor, 0, up: true).IsEffectivelyEnabled && Text4C(f.Vm) == originalOrder,
                "The draft did not update its boundaries or wrote through before Apply.");
            ClickAction(editor, "Отмена");
            RequireCapability(Text4C(f.Vm) == originalOrder, "Cancel committed the draft order.");
        });
        Check("MoveOpaqueBarriers", f =>
        {
            foreach (var barrier in new[] { "<DataGridTemplateColumn/>", "<custom:DataGridTextColumn/>", "<DataGridTextColumn DisplayIndex='1'/>" })
            {
                var blocked = MoveDocument(nameColumn, barrier, flagColumn);
                Load(f, blocked);
                var editor = OpenColumns(f);
                RequireCapability(Field(editor, 0, "Header").Text == "Item" &&
                    !MoveButton(editor, 0, up: false).IsEnabled && !MoveButton(editor, 2, up: true).IsEnabled,
                    "A move could cross " + barrier);
                ClickAction(editor, "Отмена");
                RequireCapability(Text4C(f.Vm) == blocked, "Inspecting unsupported moves changed the source.");
            }
        });
        Check("MoveDuplicateHeadersAndEditAfterAck", f =>
        {
            Load(f, originalOrder);
            var vm = f.Vm;
            var ownerId = vm.SelectedControl!.Id;
            var editor = OpenColumns(f);
            Click(MoveButton(editor, 0, up: false));
            Click(MoveButton(editor, 0, up: false));
            RequireCapability(!MoveButton(editor, 0, up: false).IsEffectivelyEnabled, "The moved column did not reach the end.");
            ClickAction(editor, "Применить");
            RequireCapability(!editor.IsVisible && Text4C(vm) == movedOrder && vm.CreateActiveAxamlPatch(originalOrder).Edits.Count == 3,
                "Moving three slots changed XML between columns or lost a binding.");
            vm.MarkAxamlRoundTripSaved(path, movedOrder);
            var native = (DataGrid)AxamlPhase4Projection.Create(vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[ownerId],
                vm.SelectedControl!, isDesignMode: true)!;
            RequireCapability(vm.SelectedControl?.Id == ownerId && native.Columns.Count == 3 &&
                native.Columns[0] is DataGridCheckBoxColumn && native.Columns[1] is DataGridTextColumn { Width.Value: 70 } &&
                native.Columns[2] is DataGridTextColumn { Width.Value: 110 }, "Native column order or selection diverged after ACK.");
            editor = OpenColumns(f);
            RequireCapability(Field(editor, 0, "Binding").Text == "{Binding Name}" && Field(editor, 2, "Binding").Text == "{Binding Code}",
                "The editor rebound stable IDs to physical indexes after ACK.");
            Field(editor, 0, "Width").Text = "130";
            ClickAction(editor, "Применить");
            var edited = movedOrder.Replace("Width='110'", "Width='130'");
            RequireCapability(Text4C(vm) == edited, "Editing a moved column changed a same-header sibling.");
            vm.MarkAxamlRoundTripSaved(path, edited);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == movedOrder, "Undo of the width changed the order.");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == originalOrder, "One Undo did not restore both moves and exact CRLF source.");
            vm.MarkAxamlRoundTripSaved(path, originalOrder);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == movedOrder, "Redo after ACK did not restore both moves.");
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == edited, "Redo targeted the wrong physical slot.");
        });
        Check("MoveAndLiteralAreAtomic", f =>
        {
            Load(f, originalOrder);
            var editor = OpenColumns(f);
            Field(editor, 1, "Width").Text = "-2";
            Click(MoveButton(editor, 1, up: true));
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && Text4C(f.Vm) == originalOrder, "An invalid field partially committed the move.");
            Field(editor, 1, "Width").Text = "2*";
            ClickAction(editor, "Применить");
            var changed = MoveDocument(flagColumn.Replace("Enabled}\"", "Enabled}\" Width=\"2*\""), nameColumn, codeColumn);
            RequireCapability(!editor.IsVisible && Text4C(f.Vm) == changed && f.Vm.CreateActiveAxamlPatch(originalOrder).Edits.Count == 2,
                "Moving and inserting a field produced overlapping patches or changed the wrong column.");
            f.Vm.MarkAxamlRoundTripSaved(path, changed);
            GridEditorUndo(f.Vm);
            RequireCapability(Text4C(f.Vm) == originalOrder, "One Undo did not restore the order and remove the inserted attribute.");
        });

        try
        {
            const string ipc = """
                <Window xmlns="https://github.com/avaloniaui" xmlns:custom="urn:fixture">
                  <DataGrid Name="Customers"><DataGrid.Columns><!-- KEEP -->
                    <DataGridTextColumn custom:Unknown="KEEP"/>
                    <DataGridTextColumn Binding="{Binding Number}"/>
                  </DataGrid.Columns></DataGrid>
                </Window>
                """;
            var vm = GridFirstVm();
            try
            {
                AssertAxamlIpcEdits(vm, ipc, new[] { ("Customers", "Width", "3*"), ("Customers", "Header", "Номер") },
                    (window, name, key, value) =>
                    {
                        var editor = OpenVsColumns(window, vm, name);
                        Field(editor, 1, key).Text = value;
                        ClickAction(editor, "Применить");
                        RequireCapability(!editor.IsVisible, "VsHost rejected a column edit.");
                    }, ipc.Replace("Number}\"/>", "Number}\" Width=\"3*\" Header=\"Номер\"/>"));
            }
            finally { Dispose5AProfileVm(vm); }
            Console.WriteLine("PASS Phase8C_VsHostColumnsIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_VsHostColumnsIpc: " + ex); failed++; }

        try
        {
            var vm = GridFirstVm();
            try
            {
                AssertAxamlIpcEdits(vm, originalOrder, new[] { ("Customers", "MoveDown", "0"), ("Customers", "MoveDown", "0") },
                    (window, name, direction, id) =>
                    {
                        var editor = OpenVsColumns(window, vm, name);
                        Click(MoveButton(editor, int.Parse(id), up: direction == "MoveUp"));
                        ClickAction(editor, "Применить");
                        RequireCapability(!editor.IsVisible, "VsHost rejected a column move.");
                    }, movedOrder, expectedEditCount: 2);
            }
            finally { Dispose5AProfileVm(vm); }
            Console.WriteLine("PASS Phase8C_VsHostMoveIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_VsHostMoveIpc: " + ex); failed++; }

        Console.WriteLine($"Phase 8C.2 checks: {passed}/{passed + failed}");
        return failed == 0 ? 0 : 1;

        static string MoveDocument(string a, string b, string c) => $"""
            <Window xmlns="https://github.com/avaloniaui" xmlns:custom="urn:fixture">
              <DataGrid Name="Customers" AutoGenerateColumns="False"><DataGrid.Columns>
                {a}  <!-- KEEP -->
                  {b}
                {c}
              </DataGrid.Columns></DataGrid>
            </Window>
            """.ReplaceLineEndings("\r\n");

        static void Load(PointerFixture f, string text)
        {
            var result = new AxamlImportService().Import(text, path);
            result.RoundTripDocument.SetTextEncoding(new UTF8Encoding(true));
            f.Vm.LoadAxamlImportedDocument(result, path);
            f.Vm.SelectSingleControl(f.Vm.Controls.Single(c => c.Name == "Customers"));
        }

        void Check(string name, Action<PointerFixture> test)
        {
            try
            {
                using var f = new PointerFixture();
                Load(f, source);
                test(f);
                Console.WriteLine("PASS Phase8C_" + name);
                passed++;
            }
            catch (Exception ex) { Console.WriteLine("FAIL Phase8C_" + name + ": " + ex); failed++; }
        }

        void EditColumn(PointerFixture f, int index, string type, string width)
        {
            var vm = f.Vm;
            var selected = vm.SelectedControl!.Id;
            var editor = OpenColumns(f);
            const string header = "А & Б \"тест\"";
            Field(editor, index, "Header").Text = header;
            Field(editor, index, "Width").Text = width;
            Field(editor, index, "IsReadOnly").Text = "True";
            Field(editor, index, "IsVisible").Text = "False";
            ClickAction(editor, "Применить");
            RequireCapability(!editor.IsVisible, "Valid column edit was rejected.");

            var changed = Text4C(vm);
            var column = XElement.Parse(changed).Descendants().Single(e => e.Name.LocalName == type);
            RequireCapability(column.Attribute("Header")?.Value == header && column.Attribute("Width")?.Value == width &&
                column.Attribute("IsReadOnly")?.Value == "True" && column.Attribute("IsVisible")?.Value == "False",
                "Edited values were missing or incorrectly escaped. " + changed);
            var edit = vm.CreateActiveAxamlPatch(source).Edits.Single();
            RequireCapability(edit.Length == 0 && changed.Remove(edit.Start, edit.NewText.Length) == source,
                "Writing four absent attributes rewrote existing source.");

            var shifted = source.Replace("<DataGrid.Columns>", "<DataGrid.Columns><" + type + " Header='Other'/>");
            var conflict = vm.CreateActiveAxamlPatch(shifted);
            RequireCapability(!conflict.CanApply && conflict.ExternalChangeDetected && conflict.Edits.Count == 0,
                "External insertion before the target column allowed a stale patch.");
            var rejected = false;
            try { vm.MarkAxamlRoundTripSaved(path, shifted); }
            catch (InvalidOperationException) { rejected = true; }
            RequireCapability(rejected && Text4C(vm) == changed, "Mismatched ACK altered the pending edit.");
            vm.MarkAxamlRoundTripSaved(path, changed);
            RequireCapability(vm.SelectedControl?.Id == selected && vm.ActiveAxamlSourceDocument!.TextEncoding.GetPreamble().Length == 3,
                "ACK lost selection or the BOM metadata.");
            var native = (DataGrid)AxamlPhase4Projection.Create(vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[selected],
                vm.SelectedControl!, isDesignMode: true)!;
            var projected = native.Columns[index];
            RequireCapability(projected.GetType().Name == type && Equals(projected.Header, header) && projected.IsReadOnly &&
                !projected.IsVisible && (index == 0 ? projected.Width.IsStar && projected.Width.Value == 2 :
                    projected.Width.IsAbsolute && projected.Width.Value == 115), "Native column values did not match the edited source.");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == source, "One Undo failed to restore absent attributes and exact CRLF source.");
            vm.MarkAxamlRoundTripSaved(path, source);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == changed, "One Redo after Undo ACK failed to restore the complete edit.");
        }

        static void ExpandColumns(MainWindowViewModel vm)
        {
            foreach (var category in vm.PropertyGridCategories.Where(c => c.Rows.Any(r => r.Key == "DataGrid.Columns")))
                category.IsExpanded = true;
        }

        static DataGridColumnEditorWindow OpenColumns(PointerFixture f)
        {
            ExpandColumns(f.Vm);
            f.Refresh();
            return ClickColumns(f.Window);
        }

        static DataGridColumnEditorWindow OpenVsColumns(MainWindow window, MainWindowViewModel vm, string name)
        {
            vm.SelectSingleControl(vm.Controls.Single(c => c.Name == name));
            ExpandColumns(vm);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            return ClickColumns(window);
        }

        static DataGridColumnEditorWindow ClickColumns(MainWindow window)
        {
            var inspector = window.GetVisualDescendants().OfType<DesignerPropertyInspector>().Single();
            var action = inspector.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("property-action")
                && b.DataContext is PropertyGridRowViewModel { Key: "DataGrid.Columns" } row
                && Equals(b.Content, row.ActionText) && b.IsEffectivelyVisible);
            var previous = window.OwnedWindows.OfType<DataGridColumnEditorWindow>().ToHashSet();
            Click(action);
            var editor = window.OwnedWindows.OfType<DataGridColumnEditorWindow>().Single(w => w.IsVisible && !previous.Contains(w));
            editor.UpdateLayout();
            return editor;
        }

        static TextBox Field(DataGridColumnEditorWindow editor, int index, string property) =>
            editor.GetVisualDescendants().OfType<TextBox>().Single(b =>
                AutomationProperties.GetAutomationId(b) == $"column/Customers/{index}/{property}");

        static Button MoveButton(DataGridColumnEditorWindow editor, int index, bool up) =>
            editor.GetVisualDescendants().OfType<Button>().Single(b =>
                AutomationProperties.GetAutomationId(b) == $"column/Customers/{index}/" + (up ? "MoveUp" : "MoveDown"));

        static void ClickAction(DataGridColumnEditorWindow editor, string caption) =>
            Click(editor.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, caption)));

        static void Click(Button button)
        {
            RequireCapability(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, "Editor action is unavailable.");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
    }
}
