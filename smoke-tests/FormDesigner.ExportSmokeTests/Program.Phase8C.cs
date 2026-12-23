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

        const string titleBinding = "{Binding Title, Mode=TwoWay}";
        const string flagBinding = "{Binding Approved, Mode=TwoWay}";
        const string bindingNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        var gridProject = new Lazy<AxamlTypeRecognition>(() => ProjectAssemblyDiscovery.Discover(new ProjectAssemblyContext(
            Path.Combine(FindRepositoryRoot(), "FormDesigner.csproj"), typeof(MainWindow).Assembly.Location,
            "", "FormDesigner", "net8.0", "obj/project.assets.json")));

        static bool OffersBinding(DataGridColumnEditorWindow editor, int id) =>
            editor.GetVisualDescendants().OfType<TextBox>().Any(b => AutomationProperties.GetAutomationId(b) == $"column/Customers/{id}/Binding");

        static void ApplyBinding(DataGridColumnEditorWindow editor)
        {
            ClickAction(editor, "Применить");
            if (editor.IsVisible) throw new Exception(string.Join(" ", editor.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text)));
        }

        static PropertyExpressionEditorWindow OpenBinding(DataGridColumnEditorWindow editor, object index, string owner = "Customers")
        {
            Click(ColumnAction(editor, index, "EditBinding", owner));
            var dialog = editor.OwnedWindows.OfType<PropertyExpressionEditorWindow>().Single(w => w.IsVisible);
            dialog.UpdateLayout();
            RequireCapability(dialog.PathEditor.IsEffectivelyVisible && dialog.BindingModeEditor.IsEffectivelyVisible,
                "The column binding dialog has no visible path or mode.");
            return dialog;
        }

        static Button BindingAction(PropertyExpressionEditorWindow dialog, string caption) =>
            dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, caption));

        static void SetBinding(DataGridColumnEditorWindow editor, object index, string newPath, string mode, string owner = "Customers")
        {
            var dialog = OpenBinding(editor, index, owner);
            dialog.PathEditor.Text = newPath;
            dialog.BindingModeEditor.SelectedItem = mode;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var preview = dialog.ExpressionPreview.Text;
            RequireCapability(preview?.Contains(newPath) == true && (mode == "Default" || preview.Contains(mode)),
                "Missing live binding preview: " + dialog.ErrorText.Text);
            Click(BindingAction(dialog, "Применить"));
            RequireCapability(!dialog.IsVisible && Field(editor, index, "Binding", owner).Text == preview,
                "The nested editor did not return the expression to the draft.");
        }

        static void SetBoth(DataGridColumnEditorWindow editor, string mode)
        {
            SetBinding(editor, 0, "DisplayTitle", mode, "DataGrid1");
            SetBinding(editor, 1, "Confirmed", mode, "DataGrid1");
            ApplyBinding(editor);
        }

        var rowSource = """
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:Phase8C10" x:Class="Phase8C10.MainWindow" x:DataType="local:ScreenModel"
                    Width="640" Height="360">
              <Grid>
                <DataGrid x:Name="DataGrid1" ItemsSource="{Binding Rows}" AutoGenerateColumns="False">
                  <DataGrid.Columns>
                    <DataGridTextColumn Header='Row' x:CompileBindings='False' Binding = '{Binding Title, Mode=TwoWay}' />
                    <!-- KEEP -->
                    <DataGridCheckBoxColumn x:CompileBindings='False' Header="Row" Binding="{Binding Path=Approved, Mode=TwoWay}" />
                  </DataGrid.Columns>
                </DataGrid>
              </Grid>
            </Window>
            """.ReplaceLineEndings("\r\n");
        var readOnlySource = rowSource.Replace("Binding Title,", "Binding Caption,")
            .Replace("Path=Approved,", "Path=Active,").Replace("Mode=TwoWay", "Mode=OneWay");

        static string RowFolder(string phase = "universal-phase8c10")
        {
            var folder = Path.Combine(FindRepositoryRoot(), "artifacts", phase, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            return folder;
        }

        static void SaveRowRuntime(string label, byte[] bytes)
        {
            var folder = RowFolder();
            File.WriteAllBytes(Path.Combine(folder, "MainWindow.axaml"), bytes);
            PrepareColumnBindingRuntime(folder, label.StartsWith("GRID_", StringComparison.Ordinal), "Phase8C10");
            Console.WriteLine("PHASE8C10_" + label + " " + Path.GetFileName(folder));
        }

        var rowProject = new Lazy<(string Folder, AxamlTypeRecognition Catalog)>(() =>
        {
            var folder = RowFolder();
            PrepareColumnBindingRuntime(folder, true, "Phase8C10");
            File.WriteAllText(Path.Combine(folder, "MainWindow.axaml"), rowSource);
            File.WriteAllText(Path.Combine(folder, "Nested.cs"), """
                public class CommonBase { public string Unrelated { get; set; } }
                namespace Phase8C10
                {
                    public class Outer { public class CommonBase { } }
                    public class NestedRow : Outer.CommonBase { public string Title { get; set; } }
                    public class NestedModel { public NestedRow[] Rows { get; } }
                }
                """);
            return BuildRowProject(folder, "Phase8C10");
        });

        static (string Folder, AxamlTypeRecognition Catalog) BuildRowProject(string folder, string phase)
        {
            var build = RunProcess("dotnet", $"build {phase}.csproj -c Release -m:1", folder);
            RequireCapability(build.ExitCode == 0, build.Output);
            var target = Path.Combine(folder, "bin", "Release", "net8.0", phase + ".dll");
            var catalog = ProjectAssemblyDiscovery.Discover(new ProjectAssemblyContext(
                Path.Combine(folder, phase + ".csproj"), target, "", phase, "net8.0", "obj/project.assets.json"));
            RequireCapability(catalog.Resolve("using:" + phase, "ScreenModel") != null, string.Join(" ", catalog.Diagnostics));
            return (folder, catalog);
        }

        void OpenRowGrid(PointerFixture f, string text, string file = path, AxamlTypeRecognition? catalog = null)
        {
            var result = new AxamlImportService().Import(text, file, recognition: catalog ?? rowProject.Value.Catalog);
            result.RoundTripDocument.SetTextEncoding(new UTF8Encoding(true));
            f.Vm.LoadAxamlImportedDocument(result, file);
            f.Vm.SelectSingleControl(Named4C(f.Vm, "DataGrid1"));
        }

        static ComboBox? RowFields(PropertyExpressionEditorWindow dialog) =>
            dialog.GetVisualDescendants().OfType<ComboBox>().SingleOrDefault(b =>
                AutomationProperties.GetAutomationId(b) == "ColumnBinding.RowFields");

        static string RowNotice(PropertyExpressionEditorWindow dialog) =>
            dialog.GetVisualDescendants().OfType<TextBlock>().Single(b =>
                AutomationProperties.GetAutomationId(b) == "ColumnBinding.Schema").Text ?? "";

        static void ChooseRowField(PropertyExpressionEditorWindow dialog, string name)
        {
            var picker = RowFields(dialog) ?? throw new Exception(RowNotice(dialog));
            var item = picker.Items.Cast<string>().Single(s => s.StartsWith(name + " · ", StringComparison.Ordinal));
            picker.SelectedItem = item;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            RequireCapability(picker.IsEffectivelyVisible && dialog.PathEditor.Text == name,
                "Choosing a property did not change the path to " + name);
        }

        static void BindRow(DataGridColumnEditorWindow editor, bool readOnly, object title, object flag)
        {
            foreach (var (index, name) in new[] { (title, readOnly ? "Caption" : "Title"), (flag, readOnly ? "Active" : "Approved") })
            {
                var dialog = OpenBinding(editor, index, "DataGrid1");
                ChooseRowField(dialog, name);
                if (!readOnly) dialog.BindingModeEditor.SelectedItem = "TwoWay";
                RequireCapability(Equals(dialog.BindingModeEditor.SelectedItem, readOnly ? "OneWay" : "TwoWay"),
                    "Unsafe binding mode for " + name);
                Click(BindingAction(dialog, "Применить"));
            }
            ApplyBinding(editor);
        }

        static ComboBox? SourcePicker(DataGridColumnEditorWindow editor) =>
            editor.GetVisualDescendants().OfType<ComboBox>().SingleOrDefault(b =>
                AutomationProperties.GetAutomationId(b) == "DataGrid.ItemsSource");

        static void ChooseCollection(DataGridColumnEditorWindow editor, string name = "Rows")
        {
            var picker = SourcePicker(editor) ?? throw new Exception("Collection picker unavailable.");
            picker.SelectedItem = picker.Items.Cast<string>().Single(s => s.StartsWith(name + " · ", StringComparison.Ordinal));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            RequireCapability(picker.IsEffectivelyVisible && picker.IsEffectivelyEnabled && picker.SelectedIndex >= 0,
                "Cannot select " + name);
        }

        static void ConfigureNewGrid(DataGridColumnEditorWindow editor)
        {
            ChooseCollection(editor);
            var text = AddDraft(editor, "AddText", "DataGrid1");
            var flag = AddDraft(editor, "AddCheckBox", "DataGrid1");
            BindRow(editor, false, text, flag);
        }

        static string SourceFolder()
        {
            var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c11", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            return folder;
        }

        static void RuntimeSource(string label, byte[] bytes, string phase = "Phase8C10")
        {
            var folder = SourceFolder();
            File.WriteAllBytes(Path.Combine(folder, "MainWindow.axaml"), bytes);
            PrepareColumnBindingRuntime(folder, label.StartsWith("GRID_", StringComparison.Ordinal), phase);
            Console.WriteLine("PHASE8C11_" + label + " " + Path.GetFileName(folder));
        }

        const string rowsAttribute = " ItemsSource=\"{Binding Rows}\"";
        var noCollection = rowSource.Replace(rowsAttribute, "");
        var noColumns = noCollection[..noCollection.IndexOf("<DataGrid.Columns>", StringComparison.Ordinal)] +
            noCollection[(noCollection.IndexOf("</DataGrid.Columns>", StringComparison.Ordinal) + "</DataGrid.Columns>".Length)..];
        var blank = rowSource[..rowSource.IndexOf("<Grid>", StringComparison.Ordinal)] + "<!-- KEEP -->\r\n  <Grid x:Name=\"Host\" />\r\n</Window>";

        Lazy<(string Folder, AxamlTypeRecognition Catalog)> GenerationProject(string phase, string? markup = null) => new(() =>
        {
            var folder = RowFolder("universal-" + phase.ToLowerInvariant());
            PrepareColumnBindingRuntime(folder, true, phase);
            File.WriteAllText(Path.Combine(folder, "MainWindow.axaml"), markup ?? noColumns.Replace("Phase8C10", phase));
            return BuildRowProject(folder, phase);
        });

        var generationProject = GenerationProject("Phase8C12");
        var nullableProject = GenerationProject("Phase8C13");

        static void SaveGeneration(string layout, byte[] bytes, string phase = "Phase8C12")
        {
            var folder = RowFolder("universal-" + phase.ToLowerInvariant());
            File.WriteAllBytes(Path.Combine(folder, "MainWindow.axaml"), bytes);
            PrepareColumnBindingRuntime(folder, layout.StartsWith("GRID", StringComparison.Ordinal), phase);
            Console.WriteLine(phase.ToUpperInvariant() + "_" + layout + " " + Path.GetFileName(folder));
        }

        static CheckBox? Suggestion(DataGridColumnEditorWindow editor, string name) =>
            editor.GetVisualDescendants().OfType<CheckBox>().SingleOrDefault(c =>
                AutomationProperties.GetAutomationId(c) == "DataGrid.Generate." + name);

        static void Pick(DataGridColumnEditorWindow editor, params string[] names)
        {
            foreach (var name in names)
            {
                var field = Suggestion(editor, name) ?? throw new Exception("Missing field " + name);
                field.BringIntoView();
                editor.UpdateLayout();
                RequireCapability(field.IsEffectivelyEnabled && field.IsEffectivelyVisible && field.Bounds.Width > 0 &&
                    field.Bounds.Height > 0 && field.IsChecked != true, "Unavailable field " + name);
                field.IsChecked = true;
            }
        }

        const string leftGrid = "LeftGrid", rightGrid = "RightGrid";
        var pairSource = """
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:ava="https://github.com/avaloniaui" xmlns:q="urn:fixture">
              <Grid>
                <DataGrid x:Name="LeftGrid" ItemsSource="{Binding Rows}">
                  <DataGrid.Columns>
                    <DataGridTextColumn Header='Name' Width="91" Binding="{Binding Title}"/>
                  </DataGrid.Columns>
                </DataGrid>
                <!-- KEEP -->
                <ava:DataGrid x:Name="RightGrid" ItemsSource="{Binding Rows}">
                  <ava:DataGrid.Columns>
                    <ava:DataGridTextColumn Header='Name' Width="93" Binding="{Binding Title, Converter={StaticResource Label}}" q:Hint='A &amp; B'/>
                    <ava:DataGridTemplateColumn Header="Name">
                      <ava:DataGridTemplateColumn.CellTemplate>
                        <DataTemplate><TextBlock Text="{CompiledBinding Caption}"/></DataTemplate>
                      </ava:DataGridTemplateColumn.CellTemplate>
                    </ava:DataGridTemplateColumn>
                  </ava:DataGrid.Columns>
                </ava:DataGrid>
              </Grid>
            </Window>
            """.ReplaceLineEndings("\r\n");

        static void OpenPair(PointerFixture f, string text)
        {
            f.Vm.LoadAxamlImportedDocument(new AxamlImportService().Import(text, path), path);
            f.Vm.SelectSingleControl(Named4C(f.Vm, leftGrid));
        }

        Check("SharedRowsKeepInspectorOwner", f =>
        {
            OpenPair(f, pairSource);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Width", leftGrid).Text = "190";
            var right = Named4C(vm, rightGrid).Id;
            vm.SelectSingleControl(Named4C(vm, rightGrid));
            f.Refresh();
            ApplyBinding(editor);
            var changed = pairSource.Replace("Width=\"91\"", "Width=\"190\"");
            CheckBuffer(vm, pairSource, changed);
            RequireCapability(vm.SelectedControl?.Id == right, "Applying the left dialog stole the right selection.");
            void CommitRight(string property, string input)
            {
                var row = vm.PropertyGridCategories.SelectMany(c => c.Rows).Single(r => r.Key == "column/RightGrid/0/" + property);
                vm.CommitPropertyGridTextEdit(row, input);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                RequireCapability(!row.HasValidationError && vm.SelectedControl?.Id == right,
                    property + " failed: " + row.ValidationMessage);
            }
            CommitRight("Width", "230");
            var resized = changed.Replace("Width=\"93\"", "Width=\"230\"");
            CheckBuffer(vm, pairSource, resized);
            CommitRight("Header", "Second");
            CheckBuffer(vm, pairSource, resized.Replace("Header='Name' Width=\"230\"", "Header='Second' Width=\"230\""));
            GridEditorUndo(vm);
            CheckBuffer(vm, pairSource, resized);
            GridEditorUndo(vm);
            CheckBuffer(vm, pairSource, changed);
            GridEditorUndo(vm);
            CheckBuffer(vm, pairSource, pairSource);
            RequireCapability(vm.SelectedControl?.Id == right, "Undo selected the other DataGrid.");
        });

        foreach (var unnamedFirst in new[] { true, false })
        Check("SharedRowsUnnamedOwner" + (unnamedFirst ? "First" : "Last"), f =>
        {
            var text = pairSource.Replace(unnamedFirst ? "x:Name=\"LeftGrid\" " : "x:Name=\"RightGrid\" ", "")
                .Replace(unnamedFirst ? "RightGrid" : "LeftGrid", "DataGrid");
            var vm = f.Vm;
            vm.LoadAxamlImportedDocument(new AxamlImportService().Import(text, path), path);
            var grids = vm.Controls.Where(c => vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[c.Id].Element.LocalName == "DataGrid").ToArray();
            var unnamed = grids[unnamedFirst ? 0 : 1];
            var named = grids[unnamedFirst ? 1 : 0];
            vm.SelectSingleControl(unnamed);
            f.Refresh();
            const string key = "column/DataGrid/0/Width";
            RequireCapability(!vm.CanEditAxamlProperty(unnamed, key) &&
                !vm.PropertyGridCategories.SelectMany(c => c.Rows).Any(r => r.Key.StartsWith("column/")),
                "The unnamed grid exposed its sibling's columns.");
            // A plain save and a structural ACK use different source-map refresh paths.
            vm.MarkAxamlRoundTripSaved(path, text);
            RequireCapability(vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[unnamed.Id].Element.FindAttribute("x:Name") == null &&
                vm.ActiveAxamlSourceDocument.SourceMap.ByControlId[named.Id].Element.GetAttributeValue("x:Name") == "DataGrid",
                "A plain save merged the grid identities.");
            vm.SelectSingleControl(named);
            var editor = OpenColumns(f);
            Field(editor, 0, "Width", "DataGrid").Text = "177";
            ApplyBinding(editor);
            var changed = text.Replace(unnamedFirst ? "Width=\"93\"" : "Width=\"91\"", "Width=\"177\"");
            CheckBuffer(vm, text, changed);
            vm.MarkAxamlRoundTripSaved(path, changed);
            RequireCapability(vm.SelectedControl?.Id == named.Id && vm.CanEditAxamlProperty(vm.SelectedControl, key) &&
                !vm.CanEditAxamlProperty(vm.Controls.Single(c => c.Id == unnamed.Id), key),
                "An ACK confused the explicit name with the display name.");
            GridEditorUndo(vm);
            CheckBuffer(vm, changed, text);
        });

        Check("SharedRowsMultipleSelection", f =>
        {
            OpenPair(f, pairSource);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Header", leftGrid).Text = "Name & Title";
            var left = Named4C(vm, leftGrid);
            var right = Named4C(vm, rightGrid);
            vm.SelectControls([left, right], right);
            f.Refresh();
            ApplyBinding(editor);
            var changed = pairSource.Replace("Header='Name' Width=\"91\"", "Header='Name &amp; Title' Width=\"91\"");
            CheckBuffer(vm, pairSource, changed);
            vm.MarkAxamlRoundTripSaved(path, changed);
            RequireCapability(vm.SelectedControl?.Id == right.Id && vm.SelectedControlIds.ToHashSet().SetEquals([left.Id, right.Id]),
                "Saving a column collapsed the current multi-selection.");
        });

        Check("SharedRowsStaleDialog", f =>
        {
            OpenPair(f, pairSource);
            var vm = f.Vm;
            var old = OpenColumns(f);
            Field(old, 0, "Header", leftGrid).Text = "discard this edit";
            vm.SelectSingleControl(Named4C(vm, rightGrid));
            var current = OpenColumns(f);
            Field(current, 0, "Width", rightGrid).Text = "207";
            ApplyBinding(current);
            var changed = pairSource.Replace("Width=\"93\"", "Width=\"207\"");
            CheckBuffer(vm, pairSource, changed);
            vm.MarkAxamlRoundTripSaved(path, changed);
            ClickAction(old, "Применить");
            RequireCapability(old.IsVisible && vm.SelectedControl?.Name == rightGrid && !vm.HasUnsavedChanges &&
                old.GetVisualDescendants().OfType<TextBlock>().Any(b => b.Text?.Contains("изменился") == true),
                "A stale editor applied across two grids or the conflict was silent.");
            ClickAction(old, "Отмена");
            CheckBuffer(vm, changed, changed);
            GridEditorUndo(vm);
            CheckBuffer(vm, changed, pairSource);
        });

        static string EmptyPair(bool canvas)
        {
            var layout = canvas ? "Canvas" : "Grid";
            var tracks = canvas ? "" : " ColumnDefinitions=\"*,*\"";
            var location = canvas ? "Canvas.Left=\"510\"" : "Grid.Column=\"1\"";
            return $"""
                <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        xmlns:ava="https://github.com/avaloniaui" xmlns:local="using:Phase8C14"
                        x:Class="Phase8C14.MainWindow" x:DataType="local:ScreenModel" Width="1020" Height="360">
                  <{layout}{tracks}>
                    <DataGrid x:Name="LeftGrid" Width="480" Height="240" AutoGenerateColumns="False" />
                    <!-- KEEP -->
                    <ava:DataGrid x:Name="RightGrid" Width="480" Height="240" {location} AutoGenerateColumns="False" />
                  </{layout}>
                </Window>
                """.ReplaceLineEndings("\r\n");
        }

        var sharedProject = GenerationProject("Phase8C14", EmptyPair(false));

        static void ConfigurePair(DataGridColumnEditorWindow editor, string name)
        {
            ChooseCollection(editor);
            if (name == leftGrid) Pick(editor, "Title", "Approved");
            else Pick(editor, "Title", "Approved", "Caption");
            ApplyBinding(editor);
        }

        string? sharedCanvas = null;
        try
        {
            AssertSharedGridIpc(sharedProject.Value.Folder, EmptyPair(true),
                (window, vm, owner) => ConfigurePair(OpenVsColumns(window, vm, owner), owner),
                text => sharedCanvas = text);
            Console.WriteLine("PASS Phase8C_SharedRowsVsHostIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_SharedRowsVsHostIpc: " + ex); failed++; }

        foreach (var canvas in new[] { false, true })
        Check("SharedRows" + (canvas ? "Canvas" : "Grid"), f =>
        {
            var vm = f.Vm;
            var original = canvas ? sharedCanvas ?? throw new Exception("Missing two-grid ACK.") : EmptyPair(false);
            var file = Path.Combine(RowFolder("universal-phase8c14"), "MainWindow.axaml");
            File.WriteAllText(file, original, new UTF8Encoding(true));
            var initial = File.ReadAllBytes(file);
            void Reopen()
            {
                var result = new AxamlImportService().Import(File.ReadAllText(file), file, recognition: sharedProject.Value.Catalog);
                result.RoundTripDocument.SetTextEncoding(new UTF8Encoding(true));
                vm.LoadAxamlImportedDocument(result, file);
            }

            DataGridColumnEditorWindow Edit(string owner)
            {
                vm.SelectSingleControl(Named4C(vm, owner));
                return OpenColumns(f);
            }

            Reopen();
            var owners = new[] { leftGrid, rightGrid }.ToDictionary(name => name, name => Named4C(vm, name).Id);
            var states = new List<string> { original };
            if (!canvas)
            {
                foreach (var name in owners.Keys)
                {
                    ConfigurePair(Edit(name), name);
                    states.Add(Text4C(vm));
                }
            }
            var editor = Edit(leftGrid);
            var title = VisibleColumnId(editor, leftGrid, 1);
            var flag = VisibleColumnId(editor, leftGrid, 0);
            Field(editor, title, "Width", leftGrid).Text = "180";
            Field(editor, title, "Header", leftGrid).Text = "Редактор";
            Click(ColumnAction(editor, title, "MoveUp", leftGrid));
            ApplyBinding(editor);
            states.Add(Text4C(vm));

            editor = Edit(rightGrid);
            var check = VisibleColumnId(editor, rightGrid, 0);
            var view = VisibleColumnId(editor, rightGrid, 2);
            Field(editor, check, "Width", rightGrid).Text = "135";
            Field(editor, view, "Header", rightGrid).Text = "Просмотр";
            SetBinding(editor, view, "Title", "OneWay", rightGrid);
            Field(editor, view, "IsReadOnly", rightGrid).Text = "True";
            ApplyBinding(editor);
            states.Add(Text4C(vm));
            RequireCapability(Save(f.Window, file) && File.ReadAllText(file) == states[^1], vm.StatusText);
            var saved = File.ReadAllBytes(file);

            foreach (var expected in states.AsEnumerable().Reverse().Skip(1))
            {
                GridEditorUndo(vm);
                CheckBuffer(vm, states[^1], expected);
            }
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(initial), "Two-grid Undo changed bytes.");
            foreach (var expected in states.Skip(1))
            {
                GridEditorUndo(vm, redo: true);
                CheckBuffer(vm, original, expected);
            }
            RequireCapability(Save(f.Window, file) && saved.SequenceEqual(File.ReadAllBytes(file)) &&
                owners.All(pair => Named4C(vm, pair.Key).Id == pair.Value), "Two-grid Redo lost IDs or bytes.");
            editor = Edit(leftGrid);
            RequireCapability(VisibleColumnId(editor, leftGrid, 0) == title && VisibleColumnId(editor, leftGrid, 1) == flag,
                "Reordered column IDs migrated.");
            ClickAction(editor, "Отмена");
            editor = Edit(rightGrid);
            RequireCapability(VisibleColumnId(editor, rightGrid, 0) == check && VisibleColumnId(editor, rightGrid, 2) == view,
                "Unmoved column IDs migrated.");
            ClickAction(editor, "Отмена");

            Reopen();
            foreach (var name in owners.Keys)
            {
                editor = Edit(name);
                var left = name == leftGrid;
                RequireCapability(Suggestion(editor, "Caption")?.IsEnabled == left &&
                    Suggestion(editor, "Title") is { IsEnabled: false } && Suggestion(editor, "Approved") is { IsEnabled: false } &&
                    Field(editor, 0, "Width", name).Text == (left ? "180" : "135") &&
                    Field(editor, left ? 0 : 2, "Header", name).Text == (left ? "Редактор" : "Просмотр"),
                    "Reopen mixed up the schema or presentation of " + name);
                ApplyBinding(editor);
            }
            RequireCapability(!vm.HasUnsavedChanges && Text4C(vm) == states[^1] && states[^1].Contains("<!-- KEEP -->") &&
                states[^1].Contains("<ava:DataGrid ") && !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Phase8C14"),
                "No-op reopen changed the source, lost markup or loaded the application.");
            SaveGeneration(canvas ? "CANVAS" : "GRID", saved, "Phase8C14");
        });

        const string triOwner = "DataGrid1";
        var checkSource = rowSource.Replace("Phase8C10", "Phase8C13");
        void OpenTri(PointerFixture f, string text, string file = path) =>
            OpenRowGrid(f, text, file, nullableProject.Value.Catalog);

        static void GenerateTri(DataGridColumnEditorWindow editor)
        {
            ChooseCollection(editor);
            Pick(editor, "Optional", "ReadOnlyFlag", "Title", "Approved");
            ApplyBinding(editor);
        }

        static void ChooseFlag(DataGridColumnEditorWindow editor, object index, string field, string mode)
        {
            var dialog = OpenBinding(editor, index, triOwner);
            ChooseRowField(dialog, field);
            if (field == "ReadOnlyFlag")
            {
                RequireCapability(Equals(dialog.BindingModeEditor.SelectedItem, "OneWay"), "Read-only flag advertised writes.");
                dialog.BindingModeEditor.SelectedItem = "TwoWay";
                RequireCapability(!dialog.Apply(), "Accepted TwoWay on a getter-only nullable flag.");
            }
            dialog.BindingModeEditor.SelectedItem = mode;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            RequireCapability(RowNotice(dialog).Contains(field == "Approved" ? "двумя состояниями" : "IsThreeState=True"),
                "No state information in fx for " + field);
            Click(BindingAction(dialog, "Применить"));
        }

        void ReopenTri(PointerFixture f, string file, string layout)
        {
            var vm = f.Vm;
            var bytes = File.ReadAllBytes(file);
            var text = File.ReadAllText(file);
            OpenTri(f, text, file);
            var grid = vm.SelectedControl!;
            var native = (DataGrid)AxamlPhase4Projection.Create(vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[grid.Id],
                grid, isDesignMode: true)!;
            RequireCapability(!vm.HasUnsavedChanges && native.Columns.Count == 4 && native.ItemsSource == null &&
                native.Columns[0] is DataGridCheckBoxColumn { IsThreeState: false } &&
                native.Columns[1] is DataGridCheckBoxColumn { IsThreeState: true, IsReadOnly: false } &&
                native.Columns[2] is DataGridCheckBoxColumn { IsThreeState: true, IsReadOnly: true } &&
                native.Columns[3] is DataGridTextColumn &&
                !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Phase8C13"),
                "Incorrect native projection or fixture assembly loaded.");
            var editor = OpenColumns(f);
            RequireCapability(Suggestion(editor, "Optional") is { IsEnabled: false } &&
                Suggestion(editor, "ReadOnlyFlag") is { IsEnabled: false } &&
                Field(editor, 0, "IsThreeState", triOwner).Text == "" && Field(editor, 1, "IsThreeState", triOwner).Text == "True" &&
                Field(editor, 2, "IsThreeState", triOwner).Text == "True" &&
                !editor.GetVisualDescendants().OfType<TextBox>().Any(b => AutomationProperties.GetAutomationId(b) == "column/DataGrid1/3/IsThreeState"),
                "State setting leaked or was lost on reopen.");
            ChooseFlag(editor, 1, "Optional", "OneWay");
            ApplyBinding(editor);
            var oneWay = text.Replace("Path=Optional, Mode=TwoWay", "Path=Optional, Mode=OneWay");
            RequireCapability(oneWay != text && Text4C(vm) == oneWay && Save(f.Window, file), "Changing mode touched another attribute.");
            SaveGeneration(layout + "_ONEWAY", File.ReadAllBytes(file), "Phase8C13");
            GridEditorUndo(vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(bytes), "Mode undo changed original bytes.");
            GridEditorUndo(vm, redo: true);
            CheckBuffer(vm, text, oneWay);
        }

        Check("TriStateGrid", f =>
        {
            var text = blank.Replace("Phase8C10", "Phase8C13");
            var file = Path.Combine(RowFolder("universal-phase8c13"), "MainWindow.axaml");
            File.WriteAllText(file, text, new UTF8Encoding(true));
            var original = File.ReadAllBytes(file);
            var vm = f.Vm;
            vm.LoadAxamlImportedDocument(new AxamlImportService().Import(text, file, recognition: nullableProject.Value.Catalog), file);
            vm.ActiveAxamlSourceDocument!.SetTextEncoding(new UTF8Encoding(true));
            var grid = DropGrid(vm, Named4C(vm, "Host").Id);
            var empty = Text4C(vm);
            GenerateTri(OpenColumns(f));
            RequireCapability(Save(f.Window, file), vm.StatusText);
            var bytes = File.ReadAllBytes(file);
            SaveGeneration("GRID_WRITABLE", bytes, "Phase8C13");
            GridEditorUndo(vm);
            CheckBuffer(vm, File.ReadAllText(file), empty);
            GridEditorUndo(vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(original), "Grid undo changed BOM or CRLF.");
            GridEditorUndo(vm, redo: true);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(bytes) && Named4C(vm, triOwner).Id == grid.Id,
                "Nullable redo changed bytes or owner identity.");
            ReopenTri(f, file, "GRID");
        });

        string? triCanvas = null;
        try
        {
            AssertGridItemsSourceIpc(nullableProject.Value.Folder,
                (window, vm) => GenerateTri(OpenVsColumns(window, vm, triOwner)), text => triCanvas = text, "Phase8C13");
            SaveGeneration("CANVAS_WRITABLE", Encoding.UTF8.GetBytes(triCanvas!), "Phase8C13");
            Console.WriteLine("PASS Phase8C_TriStateVsHostIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_TriStateVsHostIpc: " + ex); failed++; }

        Check("TriStateCanvasReopen", f =>
        {
            var file = Path.Combine(RowFolder("universal-phase8c13"), "MainWindow.axaml");
            File.WriteAllText(file, triCanvas ?? throw new Exception("Missing Canvas ACK."), new UTF8Encoding(true));
            ReopenTri(f, file, "CANVAS");
        });

        Check("TriStateImported", f =>
        {
            var before = checkSource.Replace("<DataGrid.Columns>", """
                <DataGrid.Columns>
                    <DataGridCheckBoxColumn x:CompileBindings='False' Header="Approved" Binding="{Binding Path=Approved, Mode=TwoWay}" />
                    <!-- Keep this gap and the original quotes. -->
                    <DataGridCheckBoxColumn x:CompileBindings='False' Header="Optional" Binding = '{Binding Path=Approved, Mode=TwoWay}' />
                    <DataGridCheckBoxColumn x:CompileBindings='False' Header="ReadOnlyFlag" IsReadOnly='True' />
                """.ReplaceLineEndings("\r\n"))
                .Replace("Header='Row'", "Header='Title'")
                .Replace("<DataGridCheckBoxColumn x:CompileBindings='False' Header=\"Row\" Binding=\"{Binding Path=Approved, Mode=TwoWay}\" />", "");
            var file = Path.Combine(RowFolder("universal-phase8c13"), "MainWindow.axaml");
            File.WriteAllText(file, before, new UTF8Encoding(true));
            var original = File.ReadAllBytes(file);
            OpenTri(f, before, file);
            var editor = OpenColumns(f);
            ChooseFlag(editor, 1, "Optional", "TwoWay");
            ChooseFlag(editor, 2, "ReadOnlyFlag", "OneWay");
            RequireCapability(Field(editor, 1, "IsThreeState", triOwner).Text == "True" &&
                Field(editor, 2, "IsThreeState", triOwner).Text == "True" && !f.Vm.HasUnsavedChanges, "Missing paired draft.");
            ApplyBinding(editor);
            var after = before.Replace("Binding = '{Binding Path=Approved, Mode=TwoWay}'",
                "Binding = '{Binding Path=Optional, Mode=TwoWay}' IsThreeState='True'")
                .Replace("IsReadOnly='True'", "IsReadOnly='True' IsThreeState='True' Binding='{Binding Path=ReadOnlyFlag, Mode=OneWay}'");
            CheckBuffer(f.Vm, before, after);
            RequireCapability(Save(f.Window, file), f.Vm.StatusText);
            var bytes = File.ReadAllBytes(file);
            SaveGeneration("GRID_IMPORTED", bytes, "Phase8C13");
            GridEditorUndo(f.Vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(original), "Imported undo lost exact bytes.");
            GridEditorUndo(f.Vm, redo: true);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(bytes), "Imported redo changed bytes.");
        });

        Check("TriStateRestoreAfterDelete", f =>
        {
            OpenTri(f, checkSource);
            var editor = OpenColumns(f);
            ChooseFlag(editor, 1, "Optional", "TwoWay");
            ApplyBinding(editor);
            var enabled = Text4C(f.Vm);
            RequireCapability(enabled.Contains("Path=Optional, Mode=TwoWay") && enabled.Contains("IsThreeState=\"True\""),
                "State setting missing on existing flag.");
            f.Vm.MarkAxamlRoundTripSaved(path, enabled);
            editor = OpenColumns(f);
            Delete(editor, 1, triOwner);
            ApplyBinding(editor);
            var deleted = Text4C(f.Vm);
            RequireCapability(!deleted.Contains("IsThreeState") && deleted.Contains("<!-- KEEP -->"), "Wrong column deleted.");
            f.Vm.MarkAxamlRoundTripSaved(path, deleted);
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, deleted, enabled);
            f.Vm.MarkAxamlRoundTripSaved(path, enabled);
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, enabled, checkSource);
            GridEditorUndo(f.Vm, redo: true);
            CheckBuffer(f.Vm, enabled, enabled);
            GridEditorUndo(f.Vm, redo: true);
            CheckBuffer(f.Vm, enabled, deleted);
        });

        Check("TriStateAuthoredLexemes", f =>
        {
            var before = checkSource.Replace("Path=Approved,", "Path=Optional,")
                .Replace("Header=\"Row\"", "IsThreeState  = 'true' Header=\"Row\" local:Info='keep &amp; me'");
            OpenTri(f, before);
            var editor = OpenColumns(f);
            ChooseFlag(editor, 1, "Approved", "TwoWay");
            RequireCapability(Field(editor, 1, "IsThreeState", triOwner).Text == "False", "bool still permits null.");
            ChooseFlag(editor, 1, "Optional", "TwoWay");
            RequireCapability(Field(editor, 1, "IsThreeState", triOwner).Text == "true", "Did not restore authored spelling.");
            ApplyBinding(editor);
            RequireCapability(!f.Vm.HasUnsavedChanges, "Reselecting the original field changed the draft.");
            editor = OpenColumns(f);
            ChooseFlag(editor, 1, "Approved", "TwoWay");
            ApplyBinding(editor);
            var after = before.Replace("Path=Optional,", "Path=Approved,").Replace("'true'", "'False'");
            CheckBuffer(f.Vm, before, after);
            f.Vm.MarkAxamlRoundTripSaved(path, after);
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, after, before);
        });

        Check("TriStateManualDraftAndReorder", f =>
        {
            OpenTri(f, checkSource);
            var editor = OpenColumns(f);
            var flag = AddDraft(editor, "AddCheckBox", triOwner);
            ChooseFlag(editor, flag, "Optional", "TwoWay");
            Click(ColumnAction(editor, flag, "MoveUp", triOwner));
            ApplyBinding(editor);
            var after = Text4C(f.Vm);
            f.Vm.MarkAxamlRoundTripSaved(path, after);
            editor = OpenColumns(f);
            RequireCapability(VisibleColumnId(editor, triOwner, 1) == flag &&
                Field(editor, flag, "IsThreeState", triOwner).Text == "True", "Reorder changed checkbox identity.");
            Unbind(editor, flag, triOwner);
            ApplyBinding(editor);
            var unbound = Text4C(f.Vm);
            RequireCapability(!unbound.Contains("Path=Optional") && unbound.Contains("IsThreeState=\"True\""),
                "Removing Binding also removed the column setting.");
            f.Vm.MarkAxamlRoundTripSaved(path, unbound);
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, unbound, after);
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, unbound, checkSource);
        });

        Check("TriStateRejectInvalidPairs", f =>
        {
            var before = checkSource.Replace("Header=\"Row\"", "IsThreeState='False' Header=\"Row\"");
            OpenTri(f, before);
            var vm = f.Vm;
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            foreach (var (key, value) in new[] { ("Binding", "{Binding Optional, Mode=TwoWay}"), ("IsThreeState", "True") })
            {
                var field = vm.StyleFields.Single(x => x.Id == "column/DataGrid1/1/" + key);
                try
                {
                    vm.SaveSourceStyleValue(vm.ActiveDocumentId, field, value);
                    throw new Exception("Direct Inspector bypassed the state guard.");
                }
                catch (InvalidOperationException failure) when (failure.Message.Contains("IsThreeState")) { }
            }
            var editor = OpenColumns(f);
            Field(editor, 0, "Header", triOwner).Text = "Should not commit";
            Field(editor, 1, "Binding", triOwner).Text = "{Binding Optional, Mode=TwoWay}";
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && vm.ActiveSession.CurrentSnapshot == snapshot && Text4C(vm) == before,
                "Invalid manual pair committed part of a draft.");
            Field(editor, 1, "IsThreeState", triOwner).Text = "True";
            ApplyBinding(editor);
            GridEditorUndo(vm);
            CheckBuffer(vm, before, before);
        });

        Check("TriStateProtectedAndUnknown", f =>
        {
            foreach (var before in new[] {
                checkSource.Replace("Header=\"Row\"", "Header=\"Row\" IsThreeState='{DynamicResource isTri}'"),
                checkSource.Replace("Header=\"Row\"", "Header=\"Row\" local:IsThreeState='False'"),
                checkSource.Replace("Mode=TwoWay}\" />", "Mode=TwoWay}\"><DataGridCheckBoxColumn.IsThreeState>True</DataGridCheckBoxColumn.IsThreeState></DataGridCheckBoxColumn>") })
            {
                OpenTri(f, before);
                var editor = OpenColumns(f);
                RequireCapability(!editor.GetVisualDescendants().OfType<TextBox>().Any(b =>
                    AutomationProperties.GetAutomationId(b) == "column/DataGrid1/1/IsThreeState"), "Protected setting exposed.");
                Field(editor, 1, "Binding", triOwner).Text = "{Binding Optional, Mode=TwoWay}";
                ClickAction(editor, "Применить");
                RequireCapability(editor.IsVisible && Text4C(f.Vm) == before, "Opaque setting overwritten.");
                ClickAction(editor, "Отмена");
            }
            var unknown = checkSource.Replace("local:ScreenModel", "local:Missing");
            OpenTri(f, unknown);
            var manual = OpenColumns(f);
            SetBinding(manual, 1, "Optional", "OneWay", triOwner);
            ApplyBinding(manual);
            CheckBuffer(f.Vm, unknown, unknown.Replace("Path=Approved, Mode=TwoWay", "Path=Optional, Mode=OneWay"));
        });

        Check("TriStateOpaqueBinding", f =>
        {
            foreach (var before in new[] {
                checkSource.Replace("{Binding Path=Approved, Mode=TwoWay}", "{StaticResource custom}"),
                checkSource.Replace("x:CompileBindings='False' Header=\"Row\"", "x:CompileBindings='True' IsThreeState='False' Header=\"Row\""),
                checkSource.Replace("Binding=\"{Binding Path=Approved, Mode=TwoWay}\"", "local:Binding='kept'") })
            {
                OpenTri(f, before);
                var editor = OpenColumns(f);
                RequireCapability(!editor.GetVisualDescendants().OfType<TextBox>().Any(b =>
                    AutomationProperties.GetAutomationId(b) == "column/DataGrid1/1/IsThreeState"),
                    "A protected binding exposed IsThreeState.");
                Field(editor, 1, "Header", triOwner).Text = "Safe";
                ApplyBinding(editor);
                CheckBuffer(f.Vm, before, before.Replace("Header=\"Row\"", "Header=\"Safe\""));
                GridEditorUndo(f.Vm);
                CheckBuffer(f.Vm, before, before);
            }
        });

        Check("TriStateCollectionGuard", f =>
        {
            var before = checkSource.Replace(rowsAttribute, "").Replace("Path=Approved,", "Path=Optional,");
            OpenTri(f, before);
            var editor = OpenColumns(f);
            ChooseCollection(editor);
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && !f.Vm.HasUnsavedChanges && Text4C(f.Vm) == before,
                "Source selection accepted an incompatible two-state flag.");
            ChooseFlag(editor, 1, "Optional", "TwoWay");
            ApplyBinding(editor);
            RequireCapability(Text4C(f.Vm).Contains("Path=Rows") && Text4C(f.Vm).Contains("IsThreeState=\"True\""),
                "Source correction was not applied.");
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, before, before);
        });

        static void GenerateFour(DataGridColumnEditorWindow editor)
        {
            RequireCapability(Suggestion(editor, "Title") == null, "Advertised a row without an ItemsSource.");
            ChooseCollection(editor);
            RequireCapability(Suggestion(editor, "Unsupported") == null && Suggestion(editor, "NullableFlag") is { IsChecked: false, IsEnabled: true } &&
                Suggestion(editor, "Additional") is { IsChecked: false }, "Unselected or unsupported member.");
            Pick(editor, "Title", "Approved", "Caption", "Active");
            ApplyBinding(editor);
        }

        void ReopenGenerated(PointerFixture f, string file)
        {
            OpenRowGrid(f, File.ReadAllText(file), file, generationProject.Value.Catalog);
            var editor = OpenColumns(f);
            foreach (var field in new[] { "Title", "Approved", "Caption", "Active" })
                RequireCapability(Suggestion(editor, field) is { IsEnabled: false }, "Repeated generation of " + field);
            RequireCapability(Suggestion(editor, "Additional") is { IsEnabled: true, IsChecked: false } &&
                !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Phase8C12"),
                "Picker lost unbound members or loaded user code.");
            ApplyBinding(editor);
            RequireCapability(!f.Vm.HasUnsavedChanges, "Empty reapply dirtied the document.");
        }

        Check("GenerateToolboxGrid", f =>
        {
            var text = blank.Replace("Phase8C10", "Phase8C12");
            var file = Path.Combine(RowFolder("universal-phase8c12"), "MainWindow.axaml");
            File.WriteAllText(file, text, new UTF8Encoding(true));
            var original = File.ReadAllBytes(file);
            var vm = f.Vm;
            vm.LoadAxamlImportedDocument(new AxamlImportService().Import(text, file, recognition: generationProject.Value.Catalog), file);
            vm.ActiveAxamlSourceDocument!.SetTextEncoding(new UTF8Encoding(true));
            var grid = DropGrid(vm, Named4C(vm, "Host").Id);
            var bare = Text4C(vm);
            GenerateFour(OpenColumns(f));
            var complete = Text4C(vm);
            RequireCapability(complete.Contains("<!-- KEEP -->") && complete.Contains("Binding Path=Rows") &&
                !complete.Contains("Additional") && !complete.Contains("NullableFlag") && !complete.Contains("IsThreeState") &&
                vm.SelectedControl?.Id == grid.Id, "Incorrect generated grid.");
            GridEditorUndo(vm);
            CheckBuffer(vm, text, bare);
            GridEditorUndo(vm, redo: true);
            CheckBuffer(vm, text, complete);
            RequireCapability(Save(f.Window, file), vm.StatusText);
            var bytes = File.ReadAllBytes(file);
            SaveGeneration("GRID", bytes);
            GridEditorUndo(vm);
            GridEditorUndo(vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(original), "Owner undo changed BOM/CRLF.");
            GridEditorUndo(vm, redo: true);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(bytes) && Named4C(vm, "DataGrid1").Id == grid.Id,
                "Generation redo changed saved XML or owner identity.");
            ReopenGenerated(f, file);
        });

        string? generatedCanvas = null;
        try
        {
            AssertGridItemsSourceIpc(generationProject.Value.Folder,
                (window, vm) => GenerateFour(OpenVsColumns(window, vm, "DataGrid1")), text => generatedCanvas = text, projectName: "Phase8C12");
            SaveGeneration("CANVAS", Encoding.UTF8.GetBytes(generatedCanvas!));
            Console.WriteLine("PASS Phase8C_GenerateVsHostIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_GenerateVsHostIpc: " + ex); failed++; }

        Check("GenerateCanvasReopen", f =>
        {
            var file = Path.Combine(RowFolder("universal-phase8c12"), "MainWindow.axaml");
            File.WriteAllText(file, generatedCanvas ?? throw new Exception("Missing acknowledged Canvas."));
            ReopenGenerated(f, file);
        });

        Check("GeneratePreserveManualAndTemplate", f =>
        {
            var before = rowSource.Replace("Header='Row'", "Header='Caption' local:Info='A &amp; B'")
                .Replace("{Binding Title, Mode=TwoWay}", "{Binding Title, Converter={StaticResource map}}")
                .Replace("<!-- KEEP -->", """
                    <!-- KEEP -->
                    <DataGridTextColumn Header='Caption' x:CompileBindings='True' Binding='{Binding Title}' />
                    <local:ManualColumn Header='Caption' />
                    <DataGridTemplateColumn Header='Caption'><DataGridTemplateColumn.CellTemplate>
                      <DataTemplate><TextBlock Text="{Binding Caption}"/></DataTemplate>
                    </DataGridTemplateColumn.CellTemplate></DataGridTemplateColumn>
                    """.ReplaceLineEndings("\r\n"));
            OpenRowGrid(f, before);
            var editor = OpenColumns(f);
            RequireCapability(Suggestion(editor, "Title") is { IsEnabled: false } &&
                Suggestion(editor, "Approved") is { IsEnabled: false }, "Existing binding offered twice.");
            Pick(editor, "Caption", "Inherited");
            ApplyBinding(editor);
            var after = Text4C(f.Vm);
            var end = before.IndexOf("</DataGrid.Columns>", StringComparison.Ordinal);
            RequireCapability(after.StartsWith(before[..end].TrimEnd(), StringComparison.Ordinal) &&
                after.EndsWith(before[end..], StringComparison.Ordinal) &&
                after.Contains("Path=Caption, Mode=OneWay") && after.Contains("Path=Inherited, Mode=TwoWay") &&
                XElement.Parse(after).Descendants().Single(e => e.Name.LocalName == "DataGrid.Columns").Elements().Count() == 7,
                "Generation changed authored columns or inferred a binding from a header/template.");
            f.Vm.MarkAxamlRoundTripSaved(path, after);
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, after, before);
            GridEditorUndo(f.Vm, redo: true);
            CheckBuffer(f.Vm, after, after);
        });

        Check("GenerateDraftCollision", f =>
        {
            OpenRowGrid(f, noColumns);
            var snapshot = f.Vm.ActiveSession.CurrentSnapshot;
            var editor = OpenColumns(f);
            ChooseCollection(editor);
            Pick(editor, "Active", "Title");
            var manual = AddDraft(editor, "AddText", "DataGrid1");
            var input = Field(editor, manual, "Binding", "DataGrid1");
            input.Text = "{Binding Title}";
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && f.Vm.ActiveSession.CurrentSnapshot == snapshot && Text4C(f.Vm) == noColumns,
                "Draft duplicate committed part of the batch.");
            input.Text = "{Binding Inherited}";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            RequireCapability(Suggestion(editor, "Inherited") is { IsEnabled: false }, "Stale draft binding.");
            ApplyBinding(editor);
            var after = Text4C(f.Vm);
            RequireCapability(after.Contains("{Binding Inherited}") && after.Contains("Path=Title, Mode=TwoWay") &&
                after.Contains("Path=Active, Mode=OneWay") && XElement.Parse(after).Descendants().Count(e =>
                    e.Name.LocalName is "DataGridTextColumn" or "DataGridCheckBoxColumn") == 3, "Duplicate or missing column.");
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, noColumns, noColumns);
        });

        Check("GenerateUnbindAndReplace", f =>
        {
            OpenRowGrid(f, rowSource);
            var editor = OpenColumns(f);
            Unbind(editor, 0, "DataGrid1");
            Pick(editor, "Title");
            ApplyBinding(editor);
            var after = Text4C(f.Vm);
            var bindings = XElement.Parse(after).Descendants().Where(c => c.Name.LocalName == "DataGridTextColumn")
                .Select(c => (string?)c.Attribute("Binding")).ToArray();
            RequireCapability(bindings is [null, "{Binding Path=Title, Mode=TwoWay}"], "Unbound column still reserved its path.");
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, rowSource, rowSource);
        });

        Check("GenerateCancelOrChangeSchema", f =>
        {
            OpenRowGrid(f, noColumns);
            var editor = OpenColumns(f);
            ChooseCollection(editor);
            Pick(editor, "Title");
            ChooseCollection(editor, "Alternate");
            RequireCapability(Suggestion(editor, "Title") is { IsChecked: false }, "Selection leaked into a different source.");
            ChooseCollection(editor, "Values");
            RequireCapability(Suggestion(editor, "Title") == null, "Old row schema still active.");
            Pick(editor, "CopyFlag");
            ClickAction(editor, "Отмена");
            RequireCapability(Text4C(f.Vm) == noColumns && !f.Vm.HasUnsavedChanges, "Cancel changed the document.");
        });

        Check("GenerateExternalBindingAndStaleDraft", f =>
        {
            var before = rowSource.Replace("<Window ", "<Window x:Name='HostWindow' ")
                .Replace(titleBinding, "{Binding Path=Title, ElementName=HostWindow}")
                .Replace("<!-- KEEP -->", "<DataGridTextColumn Binding='{Binding Caption, RelativeSource={RelativeSource Self}}'/>");
            OpenRowGrid(f, before);
            var stale = OpenColumns(f);
            Pick(stale, "Title", "Active");
            var editor = OpenColumns(f);
            Pick(editor, "Title", "Caption");
            ApplyBinding(editor);
            var after = Text4C(f.Vm);
            RequireCapability(after.Contains("{Binding Path=Title, ElementName=HostWindow}") &&
                after.Contains("{Binding Caption, RelativeSource={RelativeSource Self}}") &&
                after.Contains("{Binding Path=Title, Mode=TwoWay}") && after.Contains("{Binding Path=Caption, Mode=OneWay}"),
                "External binding mistaken for a row property or changed.");
            f.Vm.MarkAxamlRoundTripSaved(path, after);
            ClickAction(stale, "Применить");
            RequireCapability(stale.IsVisible && !f.Vm.HasUnsavedChanges && Text4C(f.Vm) == after,
                "A stale picker wrote into the acknowledged grid.");
            ClickAction(stale, "Отмена");
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, after, before);
        });

        Check("GenerateNumericDisplay", f =>
        {
            var before = noColumns.Replace("Phase8C10", "Phase8C12")
                .Replace("AutoGenerateColumns=", "ItemsSource='{Binding Rows}' AutoGenerateColumns=");
            OpenRowGrid(f, before, catalog: generationProject.Value.Catalog);
            var editor = OpenColumns(f);
            Pick(editor, "Count");
            ApplyBinding(editor);
            var column = XElement.Parse(Text4C(f.Vm)).Descendants().Single(c => c.Name.LocalName == "DataGridTextColumn");
            RequireCapability((string?)column.Attribute("IsReadOnly") == "True" &&
                (string?)column.Attribute("Binding") == "{Binding Path=Count, Mode=OneWay}",
                "An integer setter should not enable writes from the generated text editor.");
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, before, before);
        });

        Check("GenerateReadOnly", f =>
        {
            var before = noColumns.Replace("Phase8C10", "Phase8C12").Replace("AutoGenerateColumns=", "IsReadOnly='True' AutoGenerateColumns=");
            OpenRowGrid(f, before, catalog: generationProject.Value.Catalog);
            var editor = OpenColumns(f);
            ChooseCollection(editor);
            Pick(editor, "Count", "Title", "Approved");
            ApplyBinding(editor);
            var generated = XElement.Parse(Text4C(f.Vm)).Descendants().Single(c => c.Name.LocalName == "DataGrid.Columns").Elements().ToArray();
            RequireCapability(generated.Length == 3 && generated.All(c => (string?)c.Attribute("IsReadOnly") == "True" &&
                (string?)c.Attribute("Binding") == $"{{Binding Path={c.Attribute("Header")!.Value}, Mode=OneWay}}"),
                "Offered writable binding in a read-only grid.");
        });

        Check("GenerateUnknownAndOpaque", f =>
        {
            foreach (var before in new[] { rowSource.Replace("local:ScreenModel", "local:Missing"),
                rowSource.Replace("{Binding Rows}", "{Binding Rows, Converter={StaticResource map}}"),
                rowSource.Replace("AutoGenerateColumns=\"False\"", "AutoGenerateColumns=\"True\""),
                rowSource.Replace(titleBinding, "{StaticResource custom}"),
                rowSource.Replace("<!-- KEEP -->", "<DataGridTextColumn><DataGridTextColumn.Binding><Binding Path='Caption'/></DataGridTextColumn.Binding></DataGridTextColumn>") })
            {
                OpenRowGrid(f, before);
                var editor = OpenColumns(f);
                RequireCapability(Suggestion(editor, "Caption")?.IsEnabled != true, "Offered unsafe generation in " + before);
                ClickAction(editor, "Отмена");
                CheckBuffer(f.Vm, before, before);
            }
        });

        Check("ItemsSourceChoicesAndCancel", f =>
        {
            OpenRowGrid(f, noCollection);
            var editor = OpenColumns(f);
            var picker = SourcePicker(editor) ?? throw new Exception("Missing collection selector.");
            var names = picker.Items.Cast<string>().ToArray();
            RequireCapability(picker.SelectedIndex == 0 && names.Select(n => n.Split(" · ")[0]).SequenceEqual(
                new[] { "Не задан", "Alternate", "Rows", "Values" }) && names[2].Contains("Phase8C10.Row"),
                "Unconfirmed collection in picker: " + string.Join(", ", names));
            ChooseCollection(editor, "Values");
            var dialog = OpenBinding(editor, 0, "DataGrid1");
            ChooseRowField(dialog, "CopyTitle");
            RequireCapability(Equals(dialog.BindingModeEditor.SelectedItem, "OneWay"), "Struct row advertised write access.");
            Click(BindingAction(dialog, "Отмена"));
            ChooseCollection(editor);
            dialog = OpenBinding(editor, 0, "DataGrid1");
            ChooseRowField(dialog, "Caption");
            Click(BindingAction(dialog, "Применить"));
            ClickAction(editor, "Отмена");
            RequireCapability(!f.Vm.HasUnsavedChanges && Text4C(f.Vm) == noCollection &&
                !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Phase8C10"),
                "Collection preview loaded user code or committed on cancel.");
        });

        Check("ItemsSourceProtected", f =>
        {
            foreach (var locked in new[] {
                rowSource.Replace("{Binding Rows}", "{Binding Rows, Converter={StaticResource map}}"),
                rowSource.Replace("{Binding Rows}", "{Binding Rows, ElementName=Other}"),
                rowSource.Replace("{Binding Rows}", "{CompiledBinding Rows}"),
                rowSource.Replace("{Binding Rows}", "{DynamicResource CustomerList}"),
                rowSource.Replace("{Binding Rows}", "{Binding Missing}"),
                rowSource.Replace("{Binding Rows}", "{Binding Rows, Mode=TwoWay}"),
                rowSource.Replace(" ItemsSource=", " SelectedItem='{Binding Current, Mode=TwoWay}' ItemsSource="),
                rowSource.Replace("<DataGrid.Columns>", "<DataGrid.RowDetailsTemplate><DataTemplate><TextBlock/></DataTemplate></DataGrid.RowDetailsTemplate><DataGrid.Columns>"),
                rowSource.Replace(" ItemsSource=", " local:ItemsSource="),
                noCollection.Replace("<DataGrid.Columns>", "<DataGrid.ItemsSource><Binding Path='Rows'/></DataGrid.ItemsSource><DataGrid.Columns>"),
                noCollection.Replace("<Grid>", "<Grid DataContext='{Binding Other}'>"),
                noCollection.Replace("local:ScreenModel", "local:Missing") })
            {
                OpenRowGrid(f, locked);
                var editor = OpenColumns(f);
                RequireCapability(SourcePicker(editor) == null, "Advertised replacement of protected source: " + locked);
                Field(editor, 0, "Header", "DataGrid1").Text = "Safe";
                ApplyBinding(editor);
                CheckBuffer(f.Vm, locked, locked.Replace("Header='Row'", "Header='Safe'"));
                GridEditorUndo(f.Vm);
                CheckBuffer(f.Vm, locked, locked);
            }
        });

        Check("ItemsSourceValidateEntireDraft", f =>
        {
            foreach (var incompatible in new[] { rowSource,
                rowSource.Replace("Binding Title,", "Binding Unknown,"),
                rowSource.Replace("Binding Title,", "Binding Title, FallbackValue=Original,"),
                rowSource.Replace("Binding Title,", "Binding Title, Converter={StaticResource map},"),
                rowSource.Replace("Header='Row'", "Header='Row' SortMemberPath='Unknown'"),
                rowSource.Replace("Header='Row'", "Header='Row' x:DataType='local:Row'"),
                rowSource.Replace("<!-- KEEP -->", "<DataGridTemplateColumn Header='Protected'/>") })
            {
                OpenRowGrid(f, incompatible);
                var snapshot = f.Vm.ActiveSession.CurrentSnapshot;
                var editor = OpenColumns(f);
                ChooseCollection(editor, incompatible == rowSource ? "Values" : "Alternate");
                Field(editor, 0, "Header", "DataGrid1").Text = "Should not commit";
                ClickAction(editor, "Применить");
                RequireCapability(editor.IsVisible && f.Vm.ActiveSession.CurrentSnapshot == snapshot &&
                    Text4C(f.Vm) == incompatible, "Partial or incompatible source change.");
                ClickAction(editor, "Отмена");
            }
        });

        Check("ItemsSourceExistingPathAndUndo", f =>
        {
            var original = rowSource.Replace(rowsAttribute, " ItemsSource = '{Binding  Mode=OneWay,  Path = Rows }' local:Info='keep'");
            OpenRowGrid(f, original);
            var vm = f.Vm;
            var grid = vm.SelectedControl!;
            var editor = OpenColumns(f);
            ChooseCollection(editor, "Alternate");
            ApplyBinding(editor);
            var updated = original.Replace("Path = Rows", "Path = Alternate");
            CheckBuffer(vm, original, updated);
            vm.MarkAxamlRoundTripSaved(path, updated);
            GridEditorUndo(vm);
            CheckBuffer(vm, updated, original);
            GridEditorUndo(vm, redo: true);
            CheckBuffer(vm, updated, updated);
            editor = OpenColumns(f);
            ChooseCollection(editor);
            ApplyBinding(editor);
            CheckBuffer(vm, updated, original);
            RequireCapability(vm.SelectedControl?.Id == grid.Id, "Selection changed when restoring authored source.");
        });

        Check("ItemsSourceStepByStep", f =>
        {
            OpenRowGrid(f, noColumns);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            ChooseCollection(editor);
            ApplyBinding(editor);
            var sourced = noColumns.Replace("AutoGenerateColumns=\"False\">", "AutoGenerateColumns=\"False\" ItemsSource=\"{Binding Path=Rows}\">");
            CheckBuffer(vm, noColumns, sourced);
            editor = OpenColumns(f);
            RequireCapability(SourcePicker(editor)?.SelectedItem?.ToString()?.StartsWith("Rows · ") == true,
                "Lost collection before the first ACK.");
            ConfigureNewGrid(editor);
            var full = Text4C(vm);
            RequireCapability(full.Contains("Binding Path=Title, Mode=TwoWay") && full.Contains("Binding Path=Approved, Mode=TwoWay"),
                "Fields were not bound.");
            vm.MarkAxamlRoundTripSaved(path, full);
            GridEditorUndo(vm);
            CheckBuffer(vm, full, sourced);
            GridEditorUndo(vm);
            CheckBuffer(vm, full, noColumns);
            GridEditorUndo(vm, redo: true);
            GridEditorUndo(vm, redo: true);
            CheckBuffer(vm, full, full);
        });

        Check("ItemsSourceToolboxWithColumns", f =>
        {
            var file = Path.Combine(SourceFolder(), "MainWindow.axaml");
            File.WriteAllText(file, blank, new UTF8Encoding(true));
            var original = File.ReadAllBytes(file);
            var vm = f.Vm;
            vm.LoadAxamlImportedDocument(new AxamlImportService().Import(blank, file, recognition: rowProject.Value.Catalog), file);
            vm.ActiveAxamlSourceDocument!.SetTextEncoding(new UTF8Encoding(true));
            var grid = DropGrid(vm, vm.Controls.Single(c => c.Name == "Host").Id);
            var empty = Text4C(vm);
            ConfigureNewGrid(OpenColumns(f));
            var complete = Text4C(vm);
            RequireCapability(complete.Contains(" ItemsSource=\"{Binding Path=Rows}\"") &&
                complete.Contains("Binding Path=Title, Mode=TwoWay") && complete.Contains("Binding Path=Approved, Mode=TwoWay") &&
                vm.SelectedControl?.Id == grid.Id, "Combined source/column changes were incomplete.");
            GridEditorUndo(vm);
            CheckBuffer(vm, blank, empty);
            GridEditorUndo(vm, redo: true);
            CheckBuffer(vm, blank, complete);
            RequireCapability(Save(f.Window, file), vm.StatusText);
            var bytes = File.ReadAllBytes(file);
            RuntimeSource("GRID_WRITABLE", bytes);
            GridEditorUndo(vm);
            GridEditorUndo(vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(original), "Owner Undo lost BOM or CRLF.");
            GridEditorUndo(vm, redo: true);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(bytes) && Named4C(vm, "DataGrid1").Id == grid.Id,
                "Redo after owner removal changed the XML or owner ID.");
            OpenRowGrid(f, File.ReadAllText(file), file);
            var editor = OpenColumns(f);
            RequireCapability(SourcePicker(editor)?.SelectedItem?.ToString()?.StartsWith("Rows · ") == true && !vm.HasUnsavedChanges,
                "Reopen did not recover ItemsSource.");
            BindRow(editor, true, 0, 1);
            RequireCapability(Save(f.Window, file), vm.StatusText);
            RuntimeSource("GRID_READONLY", File.ReadAllBytes(file));
        });

        string? savedCanvas = null;
        try
        {
            AssertGridItemsSourceIpc(rowProject.Value.Folder, (window, vm) =>
            {
                ConfigureNewGrid(OpenVsColumns(window, vm, "DataGrid1"));
            }, text => savedCanvas = text);
            RuntimeSource("CANVAS_WRITABLE", Encoding.UTF8.GetBytes(savedCanvas!));
            Console.WriteLine("PASS Phase8C_ItemsSourceVsHostIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_ItemsSourceVsHostIpc: " + ex); failed++; }

        Check("ItemsSourceCanvasReopen", f =>
        {
            var file = Path.Combine(SourceFolder(), "MainWindow.axaml");
            File.WriteAllText(file, savedCanvas ?? throw new Exception("No acknowledged Canvas"), new UTF8Encoding(true));
            OpenRowGrid(f, File.ReadAllText(file), file);
            var editor = OpenColumns(f);
            RequireCapability(SourcePicker(editor)?.SelectedItem?.ToString()?.StartsWith("Rows · ") == true, "No Canvas ItemsSource.");
            BindRow(editor, true, 0, 1);
            RequireCapability(Save(f.Window, file), f.Vm.StatusText);
            RuntimeSource("CANVAS_READONLY", File.ReadAllBytes(file));
        });

        foreach (var oneWay in new[] { false, true })
            Check(oneWay ? "PathOnlyOneWay" : "PathOnlyOmittedMode", f =>
            {
                var before = rowSource.Replace("Phase8C10", "Phase8C11Mode")
                    .Replace("Header='Row'", "Header='Name'").Replace("{Binding Title, Mode=TwoWay}",
                        oneWay ? "{Binding Name, Mode=OneWay}" : "{Binding Name}");
                before = before[..before.IndexOf("<DataGridCheckBoxColumn", StringComparison.Ordinal)] +
                    before[before.IndexOf("</DataGrid.Columns>", StringComparison.Ordinal)..];
                var file = Path.Combine(SourceFolder(), "MainWindow.axaml");
                File.WriteAllText(file, before, new UTF8Encoding(true));
                OpenRowGrid(f, before, file);
                var editor = OpenColumns(f);
                var dialog = OpenBinding(editor, 0, "DataGrid1");
                dialog.PathEditor.Text = "Alias";
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Click(BindingAction(dialog, "Применить"));
                ApplyBinding(editor);
                var expected = before.Replace("{Binding Name", "{Binding Alias");
                CheckBuffer(f.Vm, before, expected);
                RequireCapability(Save(f.Window, file) && File.ReadAllText(file) == expected, "Path-only edit modified Mode.");
                RuntimeSource(oneWay ? "MODE_ONEWAY" : "MODE_OMITTED", File.ReadAllBytes(file), "Phase8C11Mode");
                GridEditorUndo(f.Vm);
                CheckBuffer(f.Vm, expected, before);
            });

        Check("RowFieldsMetadata", f =>
        {
            OpenRowGrid(f, rowSource);
            var editor = OpenColumns(f);
            var dialog = OpenBinding(editor, 0, "DataGrid1");
            var names = RowFields(dialog)?.Items.Cast<string>().ToArray() ?? throw new Exception(RowNotice(dialog));
            RequireCapability(names.SequenceEqual(new[] { "Caption · System.String · только чтение",
                "Count · System.Int32 · только чтение", "Inherited · System.String · чтение и запись",
                "InitOnly · System.String · только чтение", "PrivateSetter · System.String · только чтение",
                "Title · System.String · чтение и запись" }) && RowNotice(dialog).Contains("Phase8C10.Row"),
                "Misleading property metadata: " + string.Join(", ", names));
            ChooseRowField(dialog, "InitOnly");
            dialog.BindingModeEditor.SelectedItem = "TwoWay";
            RequireCapability(!dialog.Apply() && !BindingAction(dialog, "Применить").IsEnabled, "init accessor accepted a write.");
            Click(BindingAction(dialog, "Отмена"));
            dialog = OpenBinding(editor, 1, "DataGrid1");
            RequireCapability(RowFields(dialog)!.Items.Cast<string>().SequenceEqual(new[] {
                "Active · System.Boolean · только чтение", "Approved · System.Boolean · чтение и запись" }),
                "CheckBox lists incompatible row fields.");
            ChooseRowField(dialog, "Active");
            foreach (var invalid in new[] { "Default", "TwoWay" })
            {
                dialog.BindingModeEditor.SelectedItem = invalid;
                RequireCapability(!dialog.Apply(), "Read-only property accepted " + invalid);
            }
            dialog.PathEditor.Text = "Title";
            RequireCapability(!dialog.Apply() && RowFields(dialog)!.SelectedIndex == -1, "Incompatible manual entry was accepted.");
            Click(BindingAction(dialog, "Отмена"));
            ClickAction(editor, "Отмена");
            RequireCapability(!f.Vm.HasUnsavedChanges && Text4C(f.Vm) == rowSource &&
                !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Phase8C10"),
                "Metadata inspection mutated the source or loaded the model assembly.");
        });

        Check("RowFieldsValueCopies", f =>
        {
            OpenRowGrid(f, rowSource.Replace("{Binding Rows}", "{Binding Values}"));
            var editor = OpenColumns(f);
            foreach (var (index, name) in new[] { (0, "CopyTitle"), (1, "CopyFlag") })
            {
                var dialog = OpenBinding(editor, index, "DataGrid1");
                ChooseRowField(dialog, name);
                RequireCapability(Equals(dialog.BindingModeEditor.SelectedItem, "OneWay") &&
                    RowNotice(dialog).Contains("Строка-структура"), "Offered writes to a boxed copy of " + name);
                dialog.BindingModeEditor.SelectedItem = "TwoWay";
                RequireCapability(!dialog.Apply(), "Advertised a setter that cannot update the collection.");
                Click(BindingAction(dialog, "Отмена"));
            }
            ClickAction(editor, "Отмена");
        });

        Check("RowFieldsNestedBaseIsolation", f =>
        {
            OpenRowGrid(f, rowSource.Replace("local:ScreenModel", "local:NestedModel"));
            var editor = OpenColumns(f);
            var dialog = OpenBinding(editor, 0, "DataGrid1");
            RequireCapability(RowFields(dialog)?.Items.Cast<string>().SequenceEqual(new[] {
                "Title · System.String · чтение и запись" }) == true, "Nested base resolved to an unrelated global type.");
            Click(BindingAction(dialog, "Отмена"));
            ClickAction(editor, "Отмена");
        });

        Check("RowFieldsFallbackAndIsolation", f =>
        {
            foreach (var unknown in new[] {
                rowSource.Replace("local:ScreenModel", "local:Missing"),
                rowSource.Replace("using:Phase8C10", "using:Unknown"),
                rowSource.Replace("{Binding Rows}", "{Binding Missing}"),
                rowSource.Replace("{Binding Rows}", "{Binding Rows, ElementName=Other}"),
                rowSource.Replace("<Grid>", "<Grid DataContext='{Binding Other}'>"),
                rowSource.Replace("<Grid>", "<Grid local:DataContext='{Binding Other}'>"),
                rowSource.Replace(" ItemsSource=\"{Binding Rows}\"", "") })
            {
                OpenRowGrid(f, unknown);
                var editor = OpenColumns(f);
                var dialog = OpenBinding(editor, 0, "DataGrid1");
                RequireCapability(RowFields(dialog) == null && !RowNotice(dialog).Contains("Phase8C10.Row") &&
                    RowNotice(dialog).Contains("синтаксис"), "Guessed row schema for " + unknown);
                Click(BindingAction(dialog, "Отмена"));
                SetBinding(editor, 0, "Custom.Name", "OneWay", "DataGrid1");
                ApplyBinding(editor);
                CheckBuffer(f.Vm, unknown, unknown.Replace("Binding Title, Mode=TwoWay", "Binding Custom.Name, Mode=OneWay"));
            }
            OpenRowGrid(f, rowSource.Replace("using:Phase8C10", "clr-namespace:Phase8C10;assembly=Phase8C10"));
            var known = OpenColumns(f);
            var active = OpenBinding(known, 0, "DataGrid1");
            ChooseRowField(active, "Inherited");
            Click(BindingAction(active, "Отмена"));
            ClickAction(known, "Отмена");
            // Same XML, different document context with no project assembly.
            f.Vm.LoadAxamlImportedDocument(new AxamlImportService().Import(rowSource, path), path);
            f.Vm.SelectSingleControl(Named4C(f.Vm, "DataGrid1"));
            var other = OpenColumns(f);
            var absent = OpenBinding(other, 0, "DataGrid1");
            RequireCapability(RowFields(absent) == null, "A new document inherited the previous assembly.");
            Click(BindingAction(absent, "Отмена"));
            ClickAction(other, "Отмена");
        });

        Check("RowFieldsManualGuardAndCancel", f =>
        {
            OpenRowGrid(f, rowSource);
            var vm = f.Vm;
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            var editor = OpenColumns(f);
            var dialog = OpenBinding(editor, 0, "DataGrid1");
            ChooseRowField(dialog, "Caption");
            Click(BindingAction(dialog, "Применить"));
            Field(editor, 1, "Binding", "DataGrid1").Text = "{Binding Title, Mode=TwoWay}";
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && vm.ActiveSession.CurrentSnapshot == snapshot && Text4C(vm) == rowSource,
                "A raw incompatible value allowed a partial commit.");
            ClickAction(editor, "Отмена");
            var field = vm.StyleFields.Single(x => x.Id == "column/DataGrid1/0/Binding");
            foreach (var binding in new[] { "{Binding PrivateSetter, Mode=TwoWay}",
                "{Binding PrivateSetter, Mode=TwoWay, FallbackValue=Unknown}", "{Binding Caption, Mode=OneWayToSource}" })
            {
                var denied = false;
                try { vm.SaveSourceStyleValue(vm.ActiveDocumentId, field, binding); }
                catch (InvalidOperationException ex) { denied = ex.Message.Contains("OneWay"); }
                RequireCapability(denied && vm.ActiveSession.CurrentSnapshot == snapshot && !vm.HasUnsavedChanges,
                    "PropertyGrid bypassed a missing public setter with " + binding);
            }
        });

        Check("RowFieldsNewColumns", f =>
        {
            var empty = rowSource[..rowSource.IndexOf("<DataGrid.Columns>", StringComparison.Ordinal)] +
                "<DataGrid.Columns/>" + rowSource[(rowSource.IndexOf("</DataGrid.Columns>", StringComparison.Ordinal) +
                "</DataGrid.Columns>".Length)..];
            OpenRowGrid(f, empty);
            var editor = OpenColumns(f);
            var text = AddDraft(editor, "AddText", "DataGrid1");
            var flag = AddDraft(editor, "AddCheckBox", "DataGrid1");
            BindRow(editor, true, text, flag);
            var vm = f.Vm;
            var bound = Text4C(vm);
            RequireCapability(bound.Contains("Path=Caption, Mode=OneWay") && bound.Contains("Path=Active, Mode=OneWay") &&
                bound.Split("xmlns:x=").Length == 2, "New row binding scope or mode incorrect.");
            vm.MarkAxamlRoundTripSaved(path, bound);
            editor = OpenColumns(f);
            RequireCapability(VisibleColumnId(editor, "DataGrid1", 0) == text && VisibleColumnId(editor, "DataGrid1", 1) == flag,
                "New column identities changed.");
            BindRow(editor, false, text, flag);
            var edited = Text4C(vm);
            RequireCapability(edited.Contains("Path=Title, Mode=TwoWay") && edited.Contains("Path=Approved, Mode=TwoWay"),
                "Picker lost writable properties after ACK.");
            vm.MarkAxamlRoundTripSaved(path, edited);
            GridEditorUndo(vm);
            CheckBuffer(vm, edited, bound);
            GridEditorUndo(vm);
            CheckBuffer(vm, edited, empty);
        });

        Check("RowFieldsInsertedOwnerNoGuess", f =>
        {
            var document = rowSource[..rowSource.IndexOf("<Grid>", StringComparison.Ordinal)] + "<Canvas /></Window>";
            f.Vm.LoadAxamlImportedDocument(new AxamlImportService().Import(document, path, recognition: rowProject.Value.Catalog), path);
            var grid = DropGrid(f.Vm);
            var editor = OpenColumns(f);
            var id = AddDraft(editor, "AddText", grid.Name);
            var dialog = OpenBinding(editor, id, grid.Name);
            RequireCapability(RowFields(dialog) == null && RowNotice(dialog).Contains("ItemsSource"),
                "Guessed a collection from the parent context.");
            Click(BindingAction(dialog, "Отмена"));
            SetBinding(editor, id, "Title", "OneWay", grid.Name);
            ApplyBinding(editor);
            RequireCapability(Text4C(f.Vm).Contains("{Binding Path=Title, Mode=OneWay}"), "Manual path was lost.");
            GridEditorUndo(f.Vm);
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, document, document);
        });

        Check("RowFieldsGridSaveReopen", f =>
        {
            var file = Path.Combine(RowFolder(), "MainWindow.axaml");
            var encoding = new UTF8Encoding(true);
            File.WriteAllText(file, rowSource, encoding);
            var original = File.ReadAllBytes(file);
            OpenRowGrid(f, rowSource, file);
            var vm = f.Vm;
            var gridId = vm.SelectedControl!.Id;
            BindRow(OpenColumns(f), true, 0, 1);
            CheckBuffer(vm, rowSource, readOnlySource);
            RequireCapability(vm.SelectedControl?.Id == gridId && Save(f.Window, file), vm.StatusText);
            var readOnly = File.ReadAllBytes(file);
            RequireCapability(readOnly.SequenceEqual(encoding.GetPreamble().Concat(encoding.GetBytes(readOnlySource))),
                "Changed source outside the two bindings.");
            SaveRowRuntime("GRID_READONLY", readOnly);
            GridEditorUndo(vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(original), "Undo did not restore original bytes.");
            SaveRowRuntime("GRID_WRITABLE", File.ReadAllBytes(file));
            GridEditorUndo(vm, redo: true);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(readOnly), "Redo changed source bytes.");
            OpenRowGrid(f, File.ReadAllText(file), file);
            var editor = OpenColumns(f);
            var dialog = OpenBinding(editor, 1, "DataGrid1");
            RequireCapability(RowFields(dialog)?.SelectedItem as string == "Active · System.Boolean · только чтение" &&
                Equals(dialog.BindingModeEditor.SelectedItem, "OneWay") && !vm.HasUnsavedChanges, "Reopen lost the chosen field.");
            Click(BindingAction(dialog, "Отмена"));
            ClickAction(editor, "Отмена");
        });

        try
        {
            AssertRowFieldsIpc(rowProject.Value.Folder,
                (window, vm, readOnly) => BindRow(OpenVsColumns(window, vm, "DataGrid1"), readOnly, 0, 1),
                (label, text) => SaveRowRuntime(label, Encoding.UTF8.GetBytes(text)));
            Console.WriteLine("PASS Phase8C_RowFieldsVsHostIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_RowFieldsVsHostIpc: " + ex); failed++; }

        Check("VisualBindingDraftAndCancel", f =>
        {
            var vm = f.Vm;
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            var count = PropertyExpressionEditorWindow.CreationCount;
            var editor = OpenColumns(f);
            RequireCapability(count == PropertyExpressionEditorWindow.CreationCount, "Eager Binding editor creation.");
            var dialog = OpenBinding(editor, 0);
            RequireCapability(dialog.PathEditor.Text == "Name" && Equals(dialog.BindingModeEditor.SelectedItem, "Default"),
                "Path or implicit mode was lost.");
            dialog.PathEditor.Text = "Customer.Name";
            Click(BindingAction(dialog, "Отмена"));
            RequireCapability(Field(editor, 0, "Binding").Text == "{Binding Name}", "Cancelling changed the draft.");
            SetBinding(editor, 0, "Rows[2].Title", "OneWay");
            RequireCapability(Field(editor, 0, "Binding").Text == "{Binding Rows[2].Title, Mode=OneWay}" &&
                vm.ActiveSession.CurrentSnapshot == snapshot && Text4C(vm) == source, "Nested Apply modified the document.");
            Unbind(editor, 0);
            RequireCapability(!ColumnAction(editor, 0, "EditBinding").IsEnabled, "fx enabled during removal.");
            Click(ColumnAction(editor, 0, "RemoveBinding"));
            RequireCapability(ColumnAction(editor, 0, "EditBinding").IsEnabled, "fx not restored.");
            ClickAction(editor, "Отмена");
            RequireCapability(vm.ActiveSession.CurrentSnapshot == snapshot && !vm.HasUnsavedChanges && Text4C(vm) == source,
                "Cancelling Columns left a dirty projection.");
        });

        Check("VisualBindingValidation", f =>
        {
            var editor = OpenColumns(f);
            var dialog = OpenBinding(editor, 0);
            foreach (var invalid in new[] { "", ".", " ", "Customer..Title", "Index[-1]", "A[١]", "Bad, Mode=TwoWay",
                "Bad{Binding}", " Bad", "Bad ", "A.B\n", new string('A', 513) })
            {
                dialog.PathEditor.Text = invalid;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                RequireCapability(!dialog.Apply() && !BindingAction(dialog, "Применить").IsEnabled &&
                    !string.IsNullOrEmpty(dialog.ErrorText.Text) && Text4C(f.Vm) == source, "Accepted invalid path " + invalid);
            }
            dialog.PathEditor.Text = "Valid";
            dialog.BindingModeEditor.SelectedIndex = -1;
            RequireCapability(!dialog.Apply() && !dialog.BindingModeEditor.Items.Cast<string>().Contains("OneWayToSource"),
                "Invalid mode silently defaulted.");
            var invalidModes = new[] { "3", "TwoWay ", "oneway", "OneWayToSource", "Unknown" };
            dialog.BindingModeEditor.ItemsSource = invalidModes;
            foreach (var mode in invalidModes)
            {
                dialog.BindingModeEditor.SelectedItem = mode;
                RequireCapability(Equals(dialog.BindingModeEditor.SelectedItem, mode) && !dialog.Apply(), "Accepted " + mode);
            }
            Click(BindingAction(dialog, "Отмена"));
            Field(editor, 0, "Binding").Text = "{Binding Title, FallbackValue=Keep}";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            RequireCapability(!ColumnAction(editor, 0, "EditBinding").IsEnabled, "fx erased a complex draft.");
            ClickAction(editor, "Отмена");
        });

        Check("VisualBindingExactTokens", f =>
        {
            const string first = "{Binding Mode = OneWay , Path = Mode }";
            const string second = "{Binding OneWay, Mode=OneWay}";
            var original = MoveDocument("<DataGridTextColumn Header='A' Binding = '" + first + "' custom:Keep='A &amp; B'/>",
                "<DataGridCheckBoxColumn Binding=\"" + second + "\" Header='A'/>",
                "<DataGridTemplateColumn><DataGridTemplateColumn.CellTemplate><DataTemplate>" +
                "<TextBlock Text='{Binding Mode}'/></DataTemplate></DataGridTemplateColumn.CellTemplate></DataGridTemplateColumn>");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            SetBinding(editor, 0, "Mode", "OneWay");
            ApplyBinding(editor);
            RequireCapability(!vm.HasUnsavedChanges && Text4C(vm) == original, "No-op normalized a binding.");
            editor = OpenColumns(f);
            SetBinding(editor, 0, "Profile.Title", "TwoWay");
            SetBinding(editor, 1, "OneWay", "Default");
            ApplyBinding(editor);
            var expected = original.Replace(first, "{Binding Mode = TwoWay , Path = Profile.Title }")
                .Replace(second, "{Binding OneWay, Mode=Default}");
            CheckBuffer(vm, original, expected);
            vm.MarkAxamlRoundTripSaved(path, expected);
            GridEditorUndo(vm);
            CheckBuffer(vm, expected, original);
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm, redo: true);
            CheckBuffer(vm, original, expected);
        });

        Check("VisualBindingProtectedSource", f =>
        {
            var protectedColumns = string.Concat(new[]
            {
                "<DataGridTextColumn Binding='{Binding Title, FallbackValue=Keep}'/>",
                "<DataGridTextColumn Binding='{Binding Title, TargetNullValue=None}'/>",
                "<DataGridTextColumn Binding='{Binding Title, StringFormat=abc}'/>",
                "<DataGridTextColumn Binding='{Binding Title, Converter={StaticResource Key}}'/>",
                "<DataGridTextColumn Binding='{Binding Title, ElementName=Other}'/>",
                "<DataGridTextColumn Binding='{Binding Title, Mode=3}'/>",
                "<DataGridTextColumn Binding='{CompiledBinding Path=Title}'/>",
                "<DataGridTextColumn Binding='{custom:Opaque Options}'/>",
                "<DataGridTextColumn custom:Binding='A' Binding='{Binding Title}'/>",
                "<DataGridTextColumn><DataGridBoundColumn.Binding><Binding Path='Title'/></DataGridBoundColumn.Binding></DataGridTextColumn>",
                "<custom:DataGridTextColumn Binding='{Binding Name}'/>",
                "<DataGridTemplateColumn Header='Protected'/>"
            });
            var original = MoveDocument(protectedColumns, "<DataGridTextColumn Binding='{Binding Title}'/>",
                "<DataGridCheckBoxColumn q:CompileBindings='False' Binding='{Binding Approved}'/>")
                .Replace("<Window ", "<Window xmlns:q='" + bindingNs + "' ");
            Load(f, original);
            var editor = OpenColumns(f);
            IEnumerable<Button> Actions() => editor.GetVisualDescendants().OfType<Button>().Where(b =>
                AutomationProperties.GetAutomationId(b)?.EndsWith("/EditBinding") == true);
            RequireCapability(Actions().Count() == 2, "Unsafe visual action offered for an opaque expression.");
            ClickAction(editor, "Отмена");
            var compiled = original.Replace("<Window ", "<Window q:CompileBindings='True' ");
            Load(f, compiled);
            editor = OpenColumns(f);
            var id = AutomationProperties.GetAutomationId(Actions().Single())!.Split('/')[2];
            SetBinding(editor, id, "Confirmed", "OneTime");
            ApplyBinding(editor);
            CheckBuffer(f.Vm, compiled, compiled.Replace("{Binding Approved}", "{Binding Confirmed, Mode=OneTime}"));
        });

        Check("VisualBindingAddedAndMoved", f =>
        {
            var original = MoveDocument("<DataGridTextColumn Header='Same'/>", "", "");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            var flag = AddDraft(editor, "AddCheckBox");
            Field(editor, flag, "Header").Text = "Same";
            SetBinding(editor, flag, "Approved", "OneWay");
            SetBinding(editor, 0, "Title", "Default");
            ApplyBinding(editor);
            var bound = Text4C(vm);
            RequireCapability(bound.Contains("Binding='{Binding Path=Title}'") &&
                bound.Contains("Binding=\"{Binding Path=Approved, Mode=OneWay}\"") &&
                bound.Split("xmlns:x=").Length == 2, "New binding or namespace is missing.");
            vm.MarkAxamlRoundTripSaved(path, bound);
            var stale = OpenColumns(f);
            SetBinding(stale, flag, "Other", "OneTime");
            editor = OpenColumns(f);
            SetBinding(editor, flag, "Confirmed", "TwoWay");
            Field(editor, flag, "Width").Text = "2*";
            Click(MoveButton(editor, flag, true));
            ApplyBinding(editor);
            var moved = Text4C(vm);
            RequireCapability(moved.IndexOf("Confirmed", StringComparison.Ordinal) < moved.IndexOf("Title", StringComparison.Ordinal)
                && moved.Contains("{Binding Path=Confirmed, Mode=TwoWay}") && moved.Contains("Width=\"2*\""),
                "Move and binding changes split or targeted the wrong column.");
            vm.MarkAxamlRoundTripSaved(path, moved);
            ClickAction(stale, "Применить");
            RequireCapability(stale.IsVisible && Text4C(vm) == moved, "Stale editor overwrote another column.");
            ClickAction(stale, "Отмена");
            editor = OpenColumns(f);
            RequireCapability(VisibleColumnId(editor, "Customers", 0) == flag, "Added column ID changed.");
            ClickAction(editor, "Отмена");
            GridEditorUndo(vm);
            CheckBuffer(vm, moved, bound);
            vm.MarkAxamlRoundTripSaved(path, bound);
            GridEditorUndo(vm);
            CheckBuffer(vm, bound, original);
            GridEditorUndo(vm, redo: true);
            GridEditorUndo(vm, redo: true);
            CheckBuffer(vm, bound, moved);
        });

        Check("VisualBindingBatchValidation", f =>
        {
            var editor = OpenColumns(f);
            SetBinding(editor, 0, "Title", "OneWay");
            Field(editor, 1, "Width").Text = "-2";
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && Text4C(f.Vm) == source && !f.Vm.HasUnsavedChanges, "Partial failed batch.");
            Field(editor, 1, "Width").Text = "";
            ApplyBinding(editor);
            CheckBuffer(f.Vm, source, source.Replace("{Binding Name}", "{Binding Title, Mode=OneWay}"));
            GridEditorUndo(f.Vm);
            CheckBuffer(f.Vm, source, source);
        });

        static string VisualFixtureFolder()
        {
            var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c9", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            return folder;
        }

        static void SaveVisualFixture(string label, string folder)
        {
            PrepareColumnBindingRuntime(folder, compiledByDefault: label.StartsWith("GRID_", StringComparison.Ordinal));
            Console.WriteLine("PHASE8C9_" + label + " " + Path.GetFileName(folder));
        }

        Check("VisualBindingGridSaveReopen", f =>
        {
            var original = """
                <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        x:Class="Phase8C7.MainWindow" Width="560" Height="300">
                  <Grid>
                    <DataGrid x:Name="DataGrid1" AutoGenerateColumns="False">
                      <DataGrid.Columns>
                        <DataGridTextColumn Header='Title' x:CompileBindings="False" Binding='{Binding Title, Mode=TwoWay}'   />
                        <!-- KEEP -->
                        <DataGridCheckBoxColumn x:CompileBindings='False' Binding = "{Binding Path=Approved, Mode=TwoWay}" Header="Approved" />
                      </DataGrid.Columns>
                    </DataGrid>
                  </Grid>
                </Window>
                """.ReplaceLineEndings("\r\n");
            var twoWay = original.Replace("Binding Title,", "Binding DisplayTitle,").Replace("Path=Approved,", "Path=Confirmed,");
            var oneWay = twoWay.Replace("Mode=TwoWay", "Mode=OneWay");
            var file = Path.Combine(VisualFixtureFolder(), "MainWindow.axaml");
            var encoding = new UTF8Encoding(true);
            File.WriteAllText(file, original, encoding);
            var vm = f.Vm;
            OpenGridProject(f, original, file);
            vm.SelectSingleControl(Named4C(vm, "DataGrid1"));
            var id = vm.SelectedControl!.Id;
            void Persist(string expected, string? state)
            {
                RequireCapability(vm.SelectedControl?.Id == id && Save(f.Window, file) &&
                    File.ReadAllBytes(file).SequenceEqual(encoding.GetPreamble().Concat(encoding.GetBytes(expected))),
                    "Columns, BOM or CRLF changed on Save: " + vm.StatusText);
                if (state == null) return;
                var folder = VisualFixtureFolder();
                File.Copy(file, Path.Combine(folder, "MainWindow.axaml"));
                SaveVisualFixture("GRID_" + state, folder);
            }
            SetBoth(OpenColumns(f), "OneWay");
            Persist(oneWay, "ONEWAY");
            SetBoth(OpenColumns(f), "TwoWay");
            Persist(twoWay, "TWOWAY");
            GridEditorUndo(vm);
            Persist(oneWay, null);
            GridEditorUndo(vm);
            Persist(original, "RESTORED");
            GridEditorUndo(vm, redo: true);
            Persist(oneWay, null);
            OpenGridProject(f, File.ReadAllText(file), file);
            vm.SelectSingleControl(Named4C(vm, "DataGrid1"));
            var editor = OpenColumns(f);
            foreach (var (index, expected) in new[] { (0, "DisplayTitle"), (1, "Confirmed") })
            {
                var dialog = OpenBinding(editor, index, "DataGrid1");
                RequireCapability(dialog.PathEditor.Text == expected && Equals(dialog.BindingModeEditor.SelectedItem, "OneWay") &&
                    !vm.HasUnsavedChanges, "Reopen did not recover the saved path and mode.");
                Click(BindingAction(dialog, "Отмена"));
            }
            ClickAction(editor, "Отмена");
        });

        try
        {
            AssertVisualBindingIpc((window, vm, mode) => SetBoth(OpenVsColumns(window, vm, "DataGrid1"), mode),
                (label, text) =>
                {
                    var folder = VisualFixtureFolder();
                    File.WriteAllText(Path.Combine(folder, "MainWindow.axaml"), text);
                    SaveVisualFixture(label, folder);
                });
            Console.WriteLine("PASS Phase8C_VsHostVisualBindingIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_VsHostVisualBindingIpc: " + ex); failed++; }

        Check("BindingSharedRootDeclaration", f =>
        {
            var original = MoveDocument("<DataGridTextColumn/>", "<DataGridCheckBoxColumn/>", "");
            var first = original.Replace("<Window ", "<Window xmlns:x=\"" + bindingNs + "\" ")
                .Replace("TextColumn/>", "TextColumn x:CompileBindings=\"False\" Binding=\"" + titleBinding + "\"/>");
            var both = first.Replace("CheckBoxColumn/>", "CheckBoxColumn x:CompileBindings=\"False\" Binding=\"" + flagBinding + "\"/>");

            var imported = new AxamlImportService().Import(original, path);
            imported.Document.StyleSourceValues = new()
            {
                ["column/Customers/0/Binding"] = titleBinding, ["column/Customers/1/Binding"] = flagBinding
            };
            var edits = AxamlStyleValues.Edits(imported.RoundTripDocument, imported.Document);
            RequireCapability(edits.Count == 3 && edits.All(e => e.Length == 0) &&
                AxamlPatchWriter.ApplyEdits(original, edits) == both, "Standalone scalar edits lost the shared root prefix.");

            Load(f, original);
            var vm = f.Vm;
            foreach (var (index, value, expected) in new[] { (0, titleBinding, first), (1, flagBinding, both) })
            {
                var editor = OpenColumns(f);
                Field(editor, index, "Binding").Text = value;
                ApplyBinding(editor);
                RequireCapability(Text4C(vm) == expected, "The second column must reuse the first declaration.");
                vm.MarkAxamlRoundTripSaved(path, expected);
            }
            foreach (var (redo, expected) in new[] { (false, first), (false, original), (true, first), (true, both) })
            {
                GridEditorUndo(vm, redo);
                RequireCapability(Text4C(vm) == expected, "Undo/Redo removed a shared prefix too early or left an unused declaration.");
                vm.MarkAxamlRoundTripSaved(path, expected);
            }
        });

        Check("BindingRootAliases", f =>
        {
            const string first = "<DataGridTextColumn Header='Title'   />";
            const string second = "<DataGridCheckBoxColumn Header='Active'></DataGridCheckBoxColumn>";
            var original = MoveDocument(first, second, "<!-- tail -->")
                .Replace("<Window ", "<Window xmlns:q='" + bindingNs + "' xmlns:x='urn:occupied' ");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Binding").Text = titleBinding;
            Field(editor, 1, "Binding").Text = flagBinding;
            ApplyBinding(editor);
            var expected = original.Replace("Header='Title'", "Header='Title' q:CompileBindings=\"False\" Binding='" + titleBinding + "'")
                .Replace("Header='Active'", "Header='Active' q:CompileBindings=\"False\" Binding='" + flagBinding + "'");
            var patch = vm.CreateActiveAxamlPatch(original);
            RequireCapability(patch.Edits.Count == 2 && patch.Edits.All(e => e.Length == 0) && Text4C(vm) == expected,
                "The root alias, quotes, paired tag or surrounding AXAML changed.");
            vm.MarkAxamlRoundTripSaved(path, expected);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == original, "Undo removed user namespaces or kept generated directives.");
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == expected, "Alias Redo changed source.");
        });

        Check("BindingCompiledContext", f =>
        {
            var original = MoveDocument("<DataGridTextColumn Header='Compiled'/>",
                "<DataGridCheckBoxColumn q:CompileBindings='False' Header='Explicit'/>",
                "<DataGridTextColumn Binding='{CompiledBinding Title}'/>")
                .Replace("<Window ", "<Window xmlns:q='" + bindingNs + "' q:CompileBindings='True' ");
            Load(f, original);
            var editor = OpenColumns(f);
            RequireCapability(!OffersBinding(editor, 0) && OffersBinding(editor, 1) && !OffersBinding(editor, 2),
                "A compiled scope was silently overridden or an explicit local False ignored.");
            Field(editor, 1, "Binding").Text = flagBinding;
            ApplyBinding(editor);
            var expected = original.Replace("Header='Explicit'", "Header='Explicit' Binding='" + flagBinding + "'");
            RequireCapability(Text4C(f.Vm) == expected, "User directive was duplicated.");
            f.Vm.MarkAxamlRoundTripSaved(path, expected);
            GridEditorUndo(f.Vm);
            RequireCapability(Text4C(f.Vm) == original, "Undo removed the original CompileBindings directive.");
            var escaped = original.Replace(bindingNs, bindingNs[..^1] + "&#108;");
            Load(f, escaped);
            editor = OpenColumns(f);
            RequireCapability(!OffersBinding(editor, 0) && !OffersBinding(editor, 1) && Text4C(f.Vm) == escaped,
                "Unresolved compile directives must never trigger implicit reflection binding.");
            ClickAction(editor, "Отмена");
        });

        Check("BindingOccupiedAndOpaque", f =>
        {
            var protectedTags = new[]
            {
                "<DataGridTextColumn Binding='{Binding Title, Converter={StaticResource C}}'/>",
                "<DataGridCheckBoxColumn Binding='{custom:Unknown Approved}'/>",
                "<DataGridTextColumn custom:Binding='Title'/>",
                "<DataGridTextColumn DataGridBoundColumn.Binding='{DynamicResource Display}'/>",
                "<DataGridCheckBoxColumn><DataGridBoundColumn.Binding><Binding Path='Approved'/></DataGridBoundColumn.Binding></DataGridCheckBoxColumn>",
                "<DataGridTextColumn Header='{Binding Title}'/>",
                "<DataGridTextColumn><DataGridColumn.Header><TextBlock Text='{Binding Title}'/></DataGridColumn.Header></DataGridTextColumn>",
                "<DataGridTextColumn custom:Note='KEEP'/>", "<DataGridTemplateColumn/>", "<custom:DataGridTextColumn/>",
                "<DataGridTextColumn xmlns:x='urn:local'/>",
                "<DataGridTextColumn Binding='{CompiledBinding Title}'/>",
                "<DataGridTextColumn Binding='{Binding ElementName=Source, Path=Title}'/>"
            };
            var original = MoveDocument(string.Concat(protectedTags), "<DataGridTextColumn Header='Safe'/>", "");
            Load(f, original);
            var editor = OpenColumns(f);
            RequireCapability(Enumerable.Range(0, protectedTags.Length).All(i => !OffersBinding(editor, i)),
                "An unsupported binding or affected sibling expression became writable.");
            Field(editor, protectedTags.Length, "Binding").Text = titleBinding;
            ApplyBinding(editor);
            RequireCapability(Text4C(f.Vm).Contains(string.Concat(protectedTags)), "Adding a binding changed opaque neighbours.");
            f.Vm.MarkAxamlRoundTripSaved(path, Text4C(f.Vm));
            GridEditorUndo(f.Vm);
            RequireCapability(Text4C(f.Vm) == original, "Undo changed protected source.");
        });

        Check("BindingAtomicValidationAndCancel", f =>
        {
            var original = MoveDocument("<DataGridTextColumn/>", "<DataGridCheckBoxColumn/>", "");
            Load(f, original);
            var vm = f.Vm;
            var before = vm.ActiveSession.CurrentSnapshot;
            var editor = OpenColumns(f);
            Field(editor, 0, "Header").Text = "Title";
            Field(editor, 0, "Binding").Text = titleBinding;
            foreach (var value in new[] { "{Binding}", "{CompiledBinding Active}", "{Binding Bad Path}", "{Binding Approved, Mode=3}",
                "{Binding Approved, Converter={StaticResource Flag}}", "{Binding Path=Active, ElementName=Source}",
                "{Binding Approved, FallbackValue=True}", "{Binding Approved, UpdateSourceTrigger = Default}",
                "{Binding Approved, ElementName=}", "{Binding ElementName = , Path=Approved}", "{DynamicResource Flag}" })
            {
                Field(editor, 1, "Binding").Text = value;
                ClickAction(editor, "Применить");
                RequireCapability(editor.IsVisible && Text4C(vm) == original && vm.ActiveSession.CurrentSnapshot == before,
                    "Invalid binding committed a partial column batch: " + value);
            }
            Field(editor, 1, "Binding").Text = flagBinding;
            ClickAction(editor, "Отмена");
            RequireCapability(Text4C(vm) == original && vm.ActiveSession.CurrentSnapshot == before, "Cancel changed the document.");
        });

        Check("BindingHistoryAcrossDeleteAndMove", f =>
        {
            const string a = "<DataGridTextColumn Header='Same' />";
            const string b = "<DataGridTextColumn Header='Same' />";
            var original = MoveDocument(a, b, "");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Width").Text = "2*";
            Field(editor, 0, "Binding").Text = titleBinding;
            ApplyBinding(editor);
            var bound = Text4C(vm);
            var edits = vm.CreateActiveAxamlPatch().Edits;
            RequireCapability(edits.Count == 2 && edits.All(e => e.Length == 0) &&
                bound == original.Replace("<Window ", "<Window xmlns:x=\"" + bindingNs + "\" ")
                    .Replace(a + "  <!--", "<DataGridTextColumn Header='Same' Width='2*' x:CompileBindings=\"False\" Binding='" + titleBinding + "' />  <!--"),
                "Expected one namespace on the root and a single column insertion.");
            var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c7", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "MainWindow.axaml"), bound);
            Console.WriteLine("PHASE8C7_NOX " + Path.GetFileName(folder));
            vm.MarkAxamlRoundTripSaved(path, bound);
            editor = OpenColumns(f);
            Click(MoveButton(editor, 0, false));
            ApplyBinding(editor);
            var moved = Text4C(vm);
            RequireCapability(moved.IndexOf(titleBinding, StringComparison.Ordinal) > moved.IndexOf("<!-- KEEP -->", StringComparison.Ordinal),
                "A binding did not move with its column.");
            vm.MarkAxamlRoundTripSaved(path, moved);
            editor = OpenColumns(f);
            RequireCapability(Field(editor, 0, "Binding").Text == titleBinding && Field(editor, 1, "Binding").Text == "",
                "Identical headers confused the column identities.");
            Delete(editor, 0);
            ApplyBinding(editor);
            var deleted = MoveDocument(a, "", "");
            RequireCapability(Text4C(vm) == deleted, "Wrong column deleted.");
            vm.MarkAxamlRoundTripSaved(path, deleted);
            foreach (var expected in new[] { moved, bound, original })
            {
                GridEditorUndo(vm);
                RequireCapability(Text4C(vm) == expected, "Undo after deletion lost order, binding or namespace.");
                vm.MarkAxamlRoundTripSaved(path, expected);
            }
            foreach (var expected in new[] { bound, moved, deleted })
            {
                GridEditorUndo(vm, redo: true);
                RequireCapability(Text4C(vm) == expected, "Redo after deletion changed source.");
                vm.MarkAxamlRoundTripSaved(path, expected);
            }
        });

        Check("BindingDelayedAckAndConflict", f =>
        {
            var original = MoveDocument("<DataGridTextColumn Header='Hello'/>", "", "");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Binding").Text = titleBinding;
            ApplyBinding(editor);
            var sent = Text4C(vm);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            var external = original.Replace("Hello", "Changed");
            RequireCapability(vm.CreateActiveAxamlPatch(external) is { CanApply: false, ExternalChangeDetected: true, Edits.Count: 0 },
                "External changes were not protected.");
            var stale = OpenColumns(f);
            Field(stale, 0, "Binding").Text = "{Binding Wrong}";
            GridEditorUndo(vm);
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            ClickAction(stale, "Применить");
            RequireCapability(stale.IsVisible && Text4C(vm) == original && vm.HasUnsavedChanges, "Stale edit resurrected a binding.");
            ClickAction(stale, "Отмена");
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == sent, "Late ACK corrupted Redo.");
        });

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

        const string missingColumns = "<Window xmlns='https://github.com/avaloniaui' xmlns:custom='urn:fixture'><!-- KEEP -->" +
            "<DataGrid Name='Customers' AutoGenerateColumns='False'  custom:Unknown=\"KEEP\"/></Window>";
        const string firstColumns = "<DataGrid.Columns><DataGridTextColumn /></DataGrid.Columns>";
        var createdGrid = missingColumns.Replace("/></Window>", ">" + firstColumns + "</DataGrid></Window>");
        Check("CreateColumnsOnSelfClosingGrid", f =>
        {
            Load(f, missingColumns);
            var vm = f.Vm;
            var owner = vm.SelectedControl!.Id;
            var editor = OpenColumns(f);
            var id = AddDraft(editor, "AddText");
            RequireCapability(!vm.HasUnsavedChanges && Text4C(vm) == missingColumns, "The draft expanded the source grid before Apply.");
            ClickAction(editor, "Применить");
            var patch = vm.CreateActiveAxamlPatch(missingColumns);
            RequireCapability(!editor.IsVisible && patch.CanApply && patch.PatchedText == createdGrid &&
                patch.Edits.Single().Start == missingColumns.IndexOf("/>", StringComparison.Ordinal),
                "Creating DataGrid.Columns rewrote the owner's opening attributes or added unrelated XML.");
            vm.MarkAxamlRoundTripSaved(path, createdGrid);
            var native = (DataGrid)AxamlPhase4Projection.Create(vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[owner],
                vm.SelectedControl!, isDesignMode: true)!;
            RequireCapability(vm.SelectedControl?.Id == owner && native.Columns.Single() is DataGridTextColumn,
                "The first native column or owner selection was lost after ACK.");
            editor = OpenColumns(f);
            Field(editor, id, "Width").Text = "120";
            ClickAction(editor, "Применить");
            var edited = createdGrid.Replace("TextColumn />", "TextColumn Width=\"120\" />");
            RequireCapability(Text4C(vm) == edited, "Editing the first column after ACK created a duplicate block or lost its ID.");
            vm.MarkAxamlRoundTripSaved(path, edited);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == createdGrid, "Undo of an attribute removed the block.");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == missingColumns, "Undo left an empty block or expanded the original self-closing grid.");
            vm.MarkAxamlRoundTripSaved(path, missingColumns);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == createdGrid, "Redo after the Undo ACK failed to recreate the first column.");
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == edited, "Redo lost the follow-up field on the recreated column.");
        });
        Check("CreateColumnsBesideResources", f =>
        {
            var original = """
                <UserControl xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                  <DataGrid x:Name='Customers' AutoGenerateColumns='False' ItemsSource='{Binding Rows}'>
                    <!-- Preserve resources and the trailing comment -->
                    <DataGrid.Resources>
                      <SolidColorBrush x:Key="Accent" Color="Red"/>
                    </DataGrid.Resources>

                    <!-- KEEP -->
                  </DataGrid>
                </UserControl>
                """.ReplaceLineEndings("\r\n");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            var text = AddDraft(editor, "AddText");
            Field(editor, text, "Binding").Text = "{Binding Title}";
            var flag = AddDraft(editor, "AddCheckBox");
            Field(editor, flag, "Binding").Text = "{Binding Active}";
            ClickAction(editor, "Применить");
            var patch = vm.CreateActiveAxamlPatch(original);
            var edit = patch.Edits.Single();
            RequireCapability(!editor.IsVisible && patch.CanApply && edit.Length == 0 &&
                patch.PatchedText.Remove(edit.Start, edit.NewText.Length) == original,
                "Creating the block changed existing Resources, Binding, comments or whitespace.");
            XNamespace avalonia = "https://github.com/avaloniaui";
            var grid = XElement.Parse(patch.PatchedText).Element(avalonia + "DataGrid")!;
            var columns = grid.Elements(avalonia + "DataGrid.Columns").Single().Elements().ToArray();
            RequireCapability(columns.Length == 2 && columns[0].Name == avalonia + "DataGridTextColumn" &&
                columns[1].Name == avalonia + "DataGridCheckBoxColumn" && columns[0].Attribute("Binding")?.Value == "{Binding Title}" &&
                columns[1].Attribute("Binding")?.Value == "{Binding Active}", "The created block lost its namespace, order or bindings.");
            vm.MarkAxamlRoundTripSaved(path, patch.PatchedText);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == original, "One Undo did not restore the paired grid and its resources exactly.");
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == patch.PatchedText, "Redo changed the new block alongside Resources.");
        });
        Check("CreateColumnsInvalidAndCancel", f =>
        {
            var paired = missingColumns.Replace("/></Window>", ">  <!-- kept -->  </DataGrid></Window>");
            Load(f, paired);
            var vm = f.Vm;
            var before = vm.ActiveSession.CurrentSnapshot;
            var editor = OpenColumns(f);
            var id = AddDraft(editor, "AddCheckBox");
            Field(editor, id, "Width").Text = "-2";
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && vm.ActiveSession.CurrentSnapshot == before && Text4C(vm) == paired &&
                !vm.HasUnsavedChanges, "An invalid first column created an empty block or modified history.");
            Field(editor, id, "Width").Text = "90";
            ClickAction(editor, "Отмена");
            RequireCapability(!editor.IsVisible && vm.ActiveSession.CurrentSnapshot == before && Text4C(vm) == paired &&
                !vm.HasUnsavedChanges, "Cancel created DataGrid.Columns.");
            editor = OpenColumns(f);
            AddDraft(editor, "AddText");
            ClickAction(editor, "Применить");
            var changed = paired.Replace("</DataGrid>", firstColumns + "</DataGrid>");
            RequireCapability(Text4C(vm) == changed, "The compact grid lost whitespace, comments or retained the cancelled draft.");
            vm.MarkAxamlRoundTripSaved(path, changed);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == paired, "Undo did not restore the compact grid.");
        });
        Check("CreateColumnsStaleEditor", f =>
        {
            Load(f, missingColumns);
            var vm = f.Vm;
            var stale = OpenColumns(f);
            AddDraft(stale, "AddCheckBox");
            var current = OpenColumns(f);
            AddDraft(current, "AddText");
            ClickAction(current, "Применить");
            RequireCapability(Text4C(vm) == createdGrid, "The current editor did not create its column.");
            vm.MarkAxamlRoundTripSaved(path, createdGrid);
            ClickAction(stale, "Применить");
            RequireCapability(stale.IsVisible && Text4C(vm) == createdGrid && !vm.HasUnsavedChanges,
                "A stale editor added a second block or altered the acknowledged column.");
            ClickAction(stale, "Отмена");
        });

        Check("CreateColumnsAutoGenerationGuard", f =>
        {
            foreach (var value in new[] { "True", "{Binding Generate}", "{DynamicResource Auto}" })
            {
                var original = missingColumns.Replace("'False'", $"'{value}'");
                Load(f, original);
                var editor = OpenColumns(f);
                RequireCapability(!AddButton(editor, "AddText").IsEnabled && !AddButton(editor, "AddCheckBox").IsEnabled &&
                    editor.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("AutoGenerateColumns") == true),
                    "Unexpected manual columns with AutoGenerateColumns=" + value);
                ClickAction(editor, "Отмена");
                RequireCapability(!f.Vm.HasUnsavedChanges && Text4C(f.Vm) == original, "AutoGenerateColumns was overwritten.");
            }
        });
        Check("CreateColumnsWithPendingOwnerSize", f =>
        {
            Load(f, missingColumns.Replace("Name=", "Width='200' Name="));
            f.Vm.SelectedControl!.Width = 333;
            var minimum = AxamlControlMetadata.Find("DataGrid")!.LiteralProperties.Single(p => p.Key == "MinWidth");
            RequireCapability(minimum.Write(f.Vm.SelectedControl!, "100"), "Cannot set minimum width.");
            var before = Text4C(f.Vm);
            RequireCapability(before.Contains("Width='333'") && before.Contains("MinWidth=\"100\""), "The owner edits were not staged.");
            var editor = OpenColumns(f);
            AddDraft(editor, "AddText");
            ClickAction(editor, "Применить");
            var changed = Text4C(f.Vm);
            RequireCapability(!editor.IsVisible && changed == before.Replace("/></Window>", ">" + firstColumns + "</DataGrid></Window>") &&
                f.Vm.CreateActiveAxamlPatch().Edits.Count == 2, "Overlapping owner attribute and /> edits. " + f.Vm.StatusText);
            f.Vm.MarkAxamlRoundTripSaved(path, changed);
            GridEditorUndo(f.Vm);
            RequireCapability(Text4C(f.Vm) == before, "Undo of Columns affected Width.");
        });
        Check("CreateColumnsWithUnrelatedNamespaceAliases", f =>
        {
            var original = missingColumns.Replace("Name=", "xmlns:Columns='urn:fixture' xmlns:AutoGenerateColumns='urn:fixture' Name=");
            Load(f, original);
            var editor = OpenColumns(f);
            AddDraft(editor, "AddText");
            ClickAction(editor, "Применить");
            RequireCapability(Text4C(f.Vm) == original.Replace("/></Window>", ">" + firstColumns + "</DataGrid></Window>"),
                "Unrelated namespace declarations confused the Columns property guard.");
        });
        Check("CreateColumnsAcrossOwnerReorder", f =>
        {
            const string original = "<Window xmlns='https://github.com/avaloniaui'><StackPanel><Button Name='First'/>" +
                "<DataGrid Name='Customers' AutoGenerateColumns='False'/></StackPanel></Window>";
            Load(f, original);
            var vm = f.Vm;
            var id = vm.SelectedControl!.Id;
            RequireCapability(vm.ReorderAxamlControl(id, 0), vm.StatusText);
            var swapped = Text4C(vm);
            RequireCapability(swapped.IndexOf("Customers") < swapped.IndexOf("First"), "Owner not moved.");
            vm.MarkAxamlRoundTripSaved(path, swapped);
            var editor = OpenColumns(f);
            AddDraft(editor, "AddText");
            ClickAction(editor, "Применить");
            var sent = Text4C(vm);
            RequireCapability(sent.Contains(firstColumns), "First column was not created after reorder.");
            vm.MarkAxamlRoundTripSaved(path, sent);
            GridEditorUndo(vm);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == original, "Undo before the previous ACK lost the owner position or Columns.");
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm, redo: true);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == sent, "Redo before the previous ACK lost the owner position or Columns.");
        });
        Check("CreateColumnsOnInsertedOwnerAfterReopen", f =>
        {
            const string original = "<Window xmlns='https://github.com/avaloniaui'><Canvas Name='Host'><!--keep--></Canvas></Window>";
            var recognition = ProjectAssemblyDiscovery.Discover(new ProjectAssemblyContext(
                Path.Combine(FindRepositoryRoot(), "FormDesigner.csproj"), typeof(MainWindow).Assembly.Location,
                "", "FormDesigner", "net8.0", "obj/project.assets.json"));
            var vm = f.Vm;
            vm.LoadAxamlImportedDocument(new AxamlImportService().Import(original, path, recognition: recognition), path);
            var grid = vm.InsertAxamlControl("DataGrid", null, 0, 0) ?? throw new Exception(vm.StatusText);
            var inserted = Text4C(vm);
            vm.SelectSingleControl(grid);
            CancelPendingDraft();
            vm.MarkAxamlRoundTripSaved(path, inserted);
            CancelPendingDraft();
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == original, "The guarded draft affected owner Undo.");
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == inserted, "The guarded draft affected owner Redo.");
            vm.LoadAxamlImportedDocument(new AxamlImportService().Import(inserted, path, recognition: recognition), path);
            vm.SelectSingleControl(vm.Controls.Single(c => c.Name == grid.Name));
            var editor = OpenColumns(f);
            Click(editor.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "+ Текст")));
            ClickAction(editor, "Применить");
            var sent = Text4C(vm);
            RequireCapability(sent.Contains(firstColumns), "First column was not created after reopening the owner.");
            vm.MarkAxamlRoundTripSaved(path, sent);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == inserted, "Undo did not restore the imported owner.");
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == sent, "Redo lost created DataGrid.Columns.");

            void CancelPendingDraft()
            {
                var dialog = OpenColumns(f);
                var before = vm.ActiveSession.CurrentSnapshot;
                AddDraft(dialog, "AddText", grid.Name);
                ClickAction(dialog, "Отмена");
                RequireCapability(Text4C(vm) == inserted && vm.ActiveSession.CurrentSnapshot == before,
                    "Cancelling changed the inserted owner or its history.");
            }
        });
        const string emptyCanvas = "<Window xmlns='https://github.com/avaloniaui'><Canvas Name='Host'><!--keep--></Canvas></Window>";
        void OpenGridProject(PointerFixture f, string text, string file = path)
        {
            var imported = new AxamlImportService().Import(text, file, recognition: gridProject.Value);
            imported.RoundTripDocument.SetTextEncoding(new UTF8Encoding(true));
            f.Vm.LoadAxamlImportedDocument(imported, file);
        }

        static FormDesigner.Models.DesignControlModel DropGrid(MainWindowViewModel vm, string? parent = null)
        {
            var grid = vm.TryCreateControlFromToolboxDrop("DataGrid", 8, 12, parent, false, vm.ActiveDocumentId)
                ?? throw new Exception(vm.StatusText);
            RequireCapability(vm.SelectedControl?.Id == grid.Id, "The dropped DataGrid is not selected.");
            return grid;
        }

        static string AddBoundColumns(DataGridColumnEditorWindow editor, string owner)
        {
            var text = AddDraft(editor, "AddText", owner);
            Field(editor, text, "Header", owner).Text = "Title";
            Field(editor, text, "Binding", owner).Text = "{Binding Title}";
            var flag = AddDraft(editor, "AddCheckBox", owner);
            Field(editor, flag, "Header", owner).Text = "Approved";
            Field(editor, flag, "Binding", owner).Text = "{Binding Approved}";
            ClickAction(editor, "Применить");
            if (editor.IsVisible) throw new InvalidOperationException(string.Join(" ", editor.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text)));
            return flag;
        }

        foreach (var ack in new[] { "Pending", "OwnerAck", "DelayedOwnerAck" })
        Check("ToolboxColumns_" + ack, f =>
        {
            OpenGridProject(f, emptyCanvas);
            var vm = f.Vm;
            var grid = DropGrid(vm);
            var empty = Text4C(vm);
            var ownerSnapshot = vm.ActiveSession.CurrentSnapshot;
            if (ack == "OwnerAck") vm.MarkAxamlRoundTripSaved(path, empty);
            var flag = AddBoundColumns(OpenColumns(f), grid.Name);
            var full = Text4C(vm);
            RequireCapability(full.Contains("Binding=\"{Binding Title}\"") && full.Contains("Binding=\"{Binding Approved}\"") &&
                full.Contains("<!--keep-->") && full.Contains("AutoGenerateColumns=\"False\"") && vm.SelectedControl?.Id == grid.Id,
                "The pending owner lost selection, bindings, attributes or source.");
            if (ack == "DelayedOwnerAck")
            {
                vm.MarkAxamlRoundTripSaved(path, empty, ownerSnapshot);
                RequireCapability(vm.HasUnsavedChanges && Text4C(vm) == full, "A delayed owner ACK discarded the pending columns.");
            }
            var buffer = ack == "Pending" ? emptyCanvas : empty;
            RequireCapability(vm.CreateActiveAxamlPatch(buffer.Replace("keep", "EDIT")) is
                { CanApply: false, ExternalChangeDetected: true, Edits.Count: 0 }, "A conflicting buffer was modified.");
            vm.MarkAxamlRoundTripSaved(path, full);
            RequireCapability(!vm.HasUnsavedChanges && !vm.CreateActiveAxamlPatch().HasChanges, "Phantom edits after ACK.");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == empty, "Column Undo changed the owner.");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == emptyCanvas, "Undo before the previous ACK failed to restore the complete original.");
            vm.MarkAxamlRoundTripSaved(path, emptyCanvas);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == empty, "Redo resurrected columns too early.");
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == full, "Redo with pending owner changed AXAML.");
            vm.MarkAxamlRoundTripSaved(path, full);
            vm.SelectSingleControl(vm.Controls.Single(c => c.Id == grid.Id));
            var editor = OpenColumns(f);
            Field(editor, flag, "Header", grid.Name).Text = "Revised";
            ClickAction(editor, "Применить");
            RequireCapability(Text4C(vm) == full.Replace("Approved\"", "Revised\""), "Column identity changed after owner Redo.");
        });

        static Button ColumnAction(DataGridColumnEditorWindow editor, object id, string action, string owner = "Customers") =>
            editor.GetVisualDescendants().OfType<Button>().Single(b =>
                AutomationProperties.GetAutomationId(b) == $"column/{owner}/{id}/{action}");

        static string VisibleColumnId(DataGridColumnEditorWindow editor, string owner, int index) =>
            editor.GetVisualDescendants().OfType<Button>().Select(AutomationProperties.GetAutomationId).OfType<string>()
                .Where(id => id.StartsWith($"column/{owner}/") && id.EndsWith("/Delete")).ElementAt(index).Split('/')[2];

        static void Delete(DataGridColumnEditorWindow editor, object id, string owner = "Customers")
        {
            Click(ColumnAction(editor, id, "Delete", owner));
            RequireCapability(!editor.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Применить")).IsEnabled &&
                editor.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("привязкой") == true),
                "Deletion did not require explicit confirmation.");
            Click(ColumnAction(editor, id, "ConfirmDelete", owner));
        }

        static void ApplyDelete(DataGridColumnEditorWindow editor)
        {
            ClickAction(editor, "Применить");
            if (editor.IsVisible) throw new Exception(string.Join(" ", editor.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text)));
        }

        Check("DeleteCancelAndStale", f =>
        {
            var vm = f.Vm;
            var before = vm.ActiveSession.CurrentSnapshot;
            var editor = OpenColumns(f);
            Field(editor, 1, "Width").Text = "bad";
            Click(ColumnAction(editor, 1, "Delete"));
            Click(ColumnAction(editor, 1, "CancelDelete"));
            RequireCapability(Field(editor, 1, "Width").Text == "bad", "Cancelling deletion lost the draft.");
            Delete(editor, 1);
            ClickAction(editor, "Отмена");
            RequireCapability(Text4C(vm) == source && vm.ActiveSession.CurrentSnapshot == before, "Cancel changed the document.");
            editor = OpenColumns(f);
            Delete(editor, 1);
            var revised = source.Replace("Enabled", "Selected");
            Load(f, revised);
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && Text4C(vm) == revised, "A stale deletion changed a reloaded column.");
            ClickAction(editor, "Отмена");
        });

        Check("DeleteKeepsOpaqueNeighbours", f =>
        {
            var vm = f.Vm;
            var editor = OpenColumns(f);
            RequireCapability(!ColumnAction(editor, 0, "Delete").IsEnabled && !ColumnAction(editor, 2, "Delete").IsEnabled,
                "Foreign attribute or template became removable.");
            Field(editor, 1, "Width").Text = "bad";
            Delete(editor, 1);
            ApplyDelete(editor);
            var expected = source.Replace("<DataGridCheckBoxColumn Binding=\"{Binding Enabled}\"></DataGridCheckBoxColumn>", "");
            var patch = vm.CreateActiveAxamlPatch(source);
            RequireCapability(Text4C(vm) == expected && patch.Edits.Single().NewText == "", "Deletion changed unrelated source.");
            var conflict = vm.CreateActiveAxamlPatch(source.Replace("Enabled", "External"));
            RequireCapability(!conflict.CanApply && conflict.ExternalChangeDetected && conflict.Edits.Count == 0,
                "A conflicting source was overwritten.");
            vm.MarkAxamlRoundTripSaved(path, expected);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == source, "Undo lost a binding, paired tag, template or unknown attribute.");
            vm.MarkAxamlRoundTripSaved(path, source);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == expected, "Redo touched the neighbouring template.");
        });

        Check("DeleteGuardedSyntax", f =>
        {
            var xml = MoveDocument("<DataGridTextColumn Name='Referenced'/>",
                "<DataGridCheckBoxColumn Header='{DynamicResource Header}'/>",
                "<DataGridTextColumn><!-- keep --></DataGridTextColumn><custom:DataGridTextColumn/>");
            Load(f, xml);
            var editor = OpenColumns(f);
            RequireCapability(Enumerable.Range(0, 4).All(i => !ColumnAction(editor, i, "Delete").IsEnabled),
                "Named, expression, nested or foreign column became deletable.");
            ClickAction(editor, "Отмена");
            foreach (var guard in new[] { "AutoGenerateColumns='True'", "FrozenColumnCount='1'" })
            {
                Load(f, MoveDocument("<DataGridTextColumn/>", "", "").Replace("AutoGenerateColumns=\"False\"", guard));
                editor = OpenColumns(f);
                RequireCapability(!ColumnAction(editor, 0, "Delete").IsEnabled, "Deletion allowed for " + guard);
                ClickAction(editor, "Отмена");
            }
        });

        Check("DeleteLastAfterScalarAck", f =>
        {
            const string tag = "<DataGridTextColumn  Header='A &amp; B'  />";
            var original = MoveDocument(tag, "", "<!-- tail -->");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Header").Text = "B & C";
            Field(editor, 0, "Width").Text = "2*";
            ApplyDelete(editor);
            var changed = Text4C(vm);
            vm.MarkAxamlRoundTripSaved(path, changed);
            editor = OpenColumns(f);
            Delete(editor, 0);
            ApplyDelete(editor);
            var empty = original.Replace(tag, "");
            RequireCapability(Text4C(vm) == empty, "Deleting the last column removed comments, indentation or the user block.");
            vm.MarkAxamlRoundTripSaved(path, empty);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == changed, "Undo lost earlier changes.");
            vm.MarkAxamlRoundTripSaved(path, changed);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == original, "Undo retained a generated Width or lost original XML.");
            GridEditorUndo(vm, redo: true);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == empty, "Redo failed to remove the last column.");
            vm.MarkAxamlRoundTripSaved(path, empty);
            GridEditorUndo(vm);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == original, "Two undos before ACK used a stale property snapshot.");
        });

        foreach (var firstDeleted in new[] { 0, 1 })
        Check("DeleteAdjacentAndBranch" + firstDeleted, f =>
        {
            const string tag = "<DataGridTextColumn Header='dup'/>";
            var original = MoveDocument(tag + tag, "<DataGridCheckBoxColumn/>", "");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Delete(editor, firstDeleted);
            ApplyDelete(editor);
            var sent = Text4C(vm);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            GridEditorUndo(vm);
            editor = OpenColumns(f);
            Delete(editor, 1 - firstDeleted);
            ApplyDelete(editor);
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            RequireCapability(!vm.HasUnsavedChanges && !vm.CreateActiveAxamlPatch().HasChanges, "An equivalent deletion ACK left phantom edits.");
            editor = OpenColumns(f);
            Field(editor, firstDeleted, "Header").Text = "survivor";
            ApplyDelete(editor);
            RequireCapability(Text4C(vm) == sent.Replace("dup", "survivor"), "Late ACK rebound the wrong twin.");
            GridEditorUndo(vm);
            GridEditorUndo(vm);
            vm.MarkAxamlRoundTripSaved(path, original);
            editor = OpenColumns(f);
            Delete(editor, 0);
            Delete(editor, 1);
            ApplyDelete(editor);
            var empty = original.Replace(tag, "");
            RequireCapability(Text4C(vm) == empty, "Adjacent deletions rewrote a sibling.");
            vm.MarkAxamlRoundTripSaved(path, empty);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == original && vm.CreateActiveAxamlPatch().Edits.Single().NewText == tag + tag,
                "Adjacent restores must use one VS edit at a shared offset.");
        });

        Check("DeleteReopenedScopedBinding", f =>
        {
            var original = MoveDocument("", "", "");
            Load(f, original);
            var editor = OpenColumns(f);
            var id = AddDraft(editor, "AddText");
            Field(editor, id, "Binding").Text = "{Binding Title}";
            ApplyDelete(editor);
            var vm = f.Vm;
            var saved = Text4C(vm);
            RequireCapability(saved.StartsWith("<Window xmlns:x=", StringComparison.Ordinal), "Missing root XAML namespace.");
            Load(f, saved);
            editor = OpenColumns(f);
            Delete(editor, 0);
            ApplyDelete(editor);
            var empty = Text4C(vm);
            RequireCapability(!empty.Contains("DataGridTextColumn") && empty.Contains("<!-- KEEP -->"), "Deletion lost surrounding XML.");
            vm.MarkAxamlRoundTripSaved(path, empty);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == saved, "A reopened column lost its local binding scope.");
        });

        Check("DeleteMovedDraftResetsOrder", f =>
        {
            var original = MoveDocument("<DataGridTextColumn Header='A'/>", "", "<!-- end -->");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            var id = AddDraft(editor, "AddCheckBox");
            Click(MoveButton(editor, id, true));
            ApplyDelete(editor);
            var moved = Text4C(vm);
            vm.MarkAxamlRoundTripSaved(path, moved);
            editor = OpenColumns(f);
            Delete(editor, id);
            ApplyDelete(editor);
            RequireCapability(Text4C(vm) == original, "Deleting a moved addition left an empty slot and shifted the original into the suffix.");
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == moved, "Undo lost a moved addition.");
        });

        Check("DeleteMoveAppendAcrossTemplate", f =>
        {
            const string a = "<DataGridTextColumn Header='A'/>";
            const string b = "<DataGridTextColumn Header='B'/>";
            const string c = "<DataGridCheckBoxColumn Header='C'/>";
            const string barrier = "<DataGridTemplateColumn Header='Template'/>";
            var original = MoveDocument(a, b + barrier, c);
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Delete(editor, 0);
            RequireCapability(!MoveButton(editor, 1, false).IsEnabled && !MoveButton(editor, 3, true).IsEnabled,
                "Deletion allowed movement through a template.");
            var added = AddDraft(editor, "AddText");
            Field(editor, added, "Header").Text = "D";
            Click(MoveButton(editor, added, true));
            Field(editor, 3, "Width").Text = "oops";
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && Text4C(vm) == original, "Invalid batch partially deleted a column.");
            Field(editor, 3, "Width").Text = "100";
            ApplyDelete(editor);
            var final = Text4C(vm);
            var headers = XElement.Parse(final).Descendants().Where(e => e.Attribute("Header") != null).Select(e => (string?)e.Attribute("Header"));
            RequireCapability(headers.SequenceEqual(new[] { "B", "Template", "D", "C" }) && final.Contains(b + barrier) &&
                final.Contains("<!-- KEEP -->") && final.Contains("Width='100'"), "A mixed operation changed the wrong slot.");
            vm.MarkAxamlRoundTripSaved(path, final);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == original, "Mixed operation was not one exact Undo.");
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == final, "Mixed operation Redo changed source.");
        });

        Check("DeleteToolboxColumnsAndSave", f =>
        {
            var original = """
                <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        x:Class="Phase8C6.MainWindow" Width="560" Height="300">
                  <!-- KEEP -->
                  <Grid x:Name="Host" />
                </Window>
                """.ReplaceLineEndings("\r\n");
            var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c6", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "MainWindow.axaml");
            File.WriteAllText(file, original, new UTF8Encoding(true));
            var bytes = File.ReadAllBytes(file);
            OpenGridProject(f, original, file);
            var vm = f.Vm;
            var grid = DropGrid(vm, vm.Controls.Single(c => c.Name == "Host").Id);
            var empty = Text4C(vm);
            var editor = OpenColumns(f);
            var extra = AddDraft(editor, "AddCheckBox", grid.Name);
            Field(editor, extra, "Header", grid.Name).Text = "Remove";
            var flag = AddBoundColumns(editor, grid.Name);
            var full = Text4C(vm);
            editor = OpenColumns(f);
            Delete(editor, extra, grid.Name);
            ApplyDelete(editor);
            var final = Text4C(vm);
            RequireCapability(!final.Contains("Remove") && final.Contains("{Binding Approved}") && Save(f.Window, file), vm.StatusText);
            var finalBytes = File.ReadAllBytes(file);
            editor = OpenColumns(f);
            var text = VisibleColumnId(editor, grid.Name, 0);
            Delete(editor, flag, grid.Name);
            Delete(editor, text, grid.Name);
            ApplyDelete(editor);
            RequireCapability(Text4C(vm) == empty && Save(f.Window, file), "The generated block should collapse to the exact original tag.");
            foreach (var expected in new[] { final, full, empty, original })
            {
                GridEditorUndo(vm);
                RequireCapability(Text4C(vm) == expected && Save(f.Window, file), "Toolbox Undo failed. " + vm.StatusText);
            }
            RequireCapability(File.ReadAllBytes(file).SequenceEqual(bytes), "Owner Undo lost BOM or CRLF.");
            foreach (var expected in new[] { empty, full, final })
            {
                GridEditorUndo(vm, redo: true);
                RequireCapability(Text4C(vm) == expected && Save(f.Window, file), "Toolbox Redo failed. " + vm.StatusText);
            }
            RequireCapability(File.ReadAllBytes(file).SequenceEqual(finalBytes), "Saved bytes differ on Redo.");
            OpenGridProject(f, File.ReadAllText(file), file);
            var reopened = vm.Controls.Single(c => c.Name == grid.Name);
            var live = (DataGrid)AxamlPhase4Projection.Create(vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[reopened.Id],
                reopened, isDesignMode: true)!;
            RequireCapability(!vm.HasUnsavedChanges && live.Columns.Count == 2 && live.Columns[0] is DataGridTextColumn &&
                live.Columns[1] is DataGridCheckBoxColumn, "Reopen did not recover the two surviving native columns.");
            Console.WriteLine("PHASE8C6_FIXTURE " + Path.GetFileName(folder));
        });

        Check("BindingGridSaveReopen", f =>
        {
            var original = """
                <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        x:Class="Phase8C7.MainWindow" Width="560" Height="300">
                  <Grid>
                    <DataGrid x:Name="DataGrid1" AutoGenerateColumns="False">
                      <DataGrid.Columns>
                        <DataGridTextColumn Header='Title'   />
                        <!-- KEEP -->
                        <DataGridCheckBoxColumn x:CompileBindings='False' Header="Approved" />
                      </DataGrid.Columns>
                    </DataGrid>
                  </Grid>
                </Window>
                """.ReplaceLineEndings("\r\n");
            var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c7", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "MainWindow.axaml");
            File.WriteAllText(file, original, new UTF8Encoding(true));
            var bytes = File.ReadAllBytes(file);
            OpenGridProject(f, original, file);
            var vm = f.Vm;
            vm.SelectSingleControl(Named4C(vm, "DataGrid1"));
            var ownerId = vm.SelectedControl!.Id;
            var editor = OpenColumns(f);
            Field(editor, 0, "Binding", "DataGrid1").Text = titleBinding;
            Field(editor, 1, "Binding", "DataGrid1").Text = flagBinding;
            ApplyBinding(editor);
            var expected = original.Replace("Header='Title'", "Header='Title' x:CompileBindings=\"False\" Binding='" + titleBinding + "'")
                .Replace("Header=\"Approved\"", "Header=\"Approved\" Binding=\"" + flagBinding + "\"");
            RequireCapability(vm.SelectedControl?.Id == ownerId && Save(f.Window, file) && File.ReadAllText(file) == expected, vm.StatusText);
            var saved = File.ReadAllBytes(file);
            GridEditorUndo(vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(bytes), "Binding Undo lost BOM, quotes or CRLF.");
            GridEditorUndo(vm, redo: true);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(saved), "Binding Redo lost source bytes.");
            OpenGridProject(f, File.ReadAllText(file), file);
            vm.SelectSingleControl(Named4C(vm, "DataGrid1"));
            editor = OpenColumns(f);
            RequireCapability(Field(editor, 0, "Binding", "DataGrid1").Text == titleBinding &&
                Field(editor, 1, "Binding", "DataGrid1").Text == flagBinding && !vm.HasUnsavedChanges, "Binding lost on reopen.");
            Field(editor, 0, "Binding", "DataGrid1").Text = "{Binding Path=Name, Mode=OneWay}";
            ApplyBinding(editor);
            RequireCapability(Text4C(vm) == expected.Replace(titleBinding, "{Binding Path=Name, Mode=OneWay}"),
                "Editing a reopened binding duplicated the directive.");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == expected, "Original binding scope disappeared.");
            PrepareColumnBindingRuntime(folder, compiledByDefault: true);
            Console.WriteLine("PHASE8C7_FIXTURE " + Path.GetFileName(folder));
        });

        Check("ToolboxColumnsGridSaveAndRuntime", f =>
        {
            var original = """
                <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        x:Class="Phase8C5.MainWindow" Width="560" Height="300">
                  <!-- KEEP -->
                  <Grid x:Name="Host" />
                </Window>
                """.ReplaceLineEndings("\r\n");
            var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c5", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "MainWindow.axaml");
            File.WriteAllText(file, original, new UTF8Encoding(true));
            var bytes = File.ReadAllBytes(file);
            OpenGridProject(f, original, file);
            var vm = f.Vm;
            var grid = DropGrid(vm, vm.Controls.Single(c => c.Name == "Host").Id);
            var empty = Text4C(vm);
            RequireCapability(Save(f.Window, file), vm.StatusText);
            AddBoundColumns(OpenColumns(f), grid.Name);
            var full = Text4C(vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllText(file) == full, vm.StatusText);
            var saved = File.ReadAllBytes(file);
            GridEditorUndo(vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllText(file) == empty, "First Undo did not restore the empty grid.");
            GridEditorUndo(vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(bytes), "Owner Undo lost BOM, CRLF or parent />.");
            GridEditorUndo(vm, redo: true);
            RequireCapability(Save(f.Window, file) && File.ReadAllText(file) == empty, "Grid Redo with Save failed.");
            GridEditorUndo(vm, redo: true);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(saved), "Redo changed saved bytes.");
            OpenGridProject(f, File.ReadAllText(file), file);
            var reopened = vm.Controls.Single(c => c.Name == grid.Name);
            var live = (DataGrid)AxamlPhase4Projection.Create(vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[reopened.Id],
                reopened, isDesignMode: true)!;
            RequireCapability(live.Columns.Count == 2 && live.Columns[0] is DataGridTextColumn && live.Columns[1] is DataGridCheckBoxColumn &&
                !vm.HasUnsavedChanges, "Reopen did not recover native columns.");
            Console.WriteLine("PHASE8C5_FIXTURE " + Path.GetFileName(folder));
        });

        Check("ToolboxColumnsLateCombinedAck", f =>
        {
            var vm = f.Vm;
            OpenGridProject(f, emptyCanvas);
            var grid = DropGrid(vm);
            var empty = Text4C(vm);
            var flag = AddBoundColumns(OpenColumns(f), grid.Name);
            var full = Text4C(vm);
            var sent = vm.ActiveSession.CurrentSnapshot;
            GridEditorUndo(vm);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == emptyCanvas, "Undo before a combined ACK left an insertion.");
            vm.MarkAxamlRoundTripSaved(path, full, sent);
            RequireCapability(vm.HasUnsavedChanges && Text4C(vm) == emptyCanvas, "Late combined ACK resurrected the grid.");
            var removed = vm.ActiveSession.CurrentSnapshot;
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == empty, "Partial Redo before removal ACK restored extra columns.");
            GridEditorUndo(vm, redo: true);
            vm.MarkAxamlRoundTripSaved(path, emptyCanvas, removed);
            RequireCapability(vm.HasUnsavedChanges && Text4C(vm) == full, "Removal ACK lost pending Redo.");
            vm.SelectSingleControl(vm.Controls.Single(c => c.Id == grid.Id));
            var dialog = OpenColumns(f);
            RequireCapability(Field(dialog, flag, "Binding", grid.Name).Text == "{Binding Approved}", "Rebased column lost identity.");
            ClickAction(dialog, "Отмена");
        });

        Check("ToolboxColumnsStaleOwnerWithSameName", f =>
        {
            var vm = f.Vm;
            OpenGridProject(f, emptyCanvas);
            var first = DropGrid(vm);
            var inFlight = Text4C(vm);
            var sentSnapshot = vm.ActiveSession.CurrentSnapshot;
            var stale = OpenColumns(f);
            AddDraft(stale, "AddText", first.Name);
            GridEditorUndo(vm);
            var second = DropGrid(vm);
            RequireCapability(first.Name == second.Name && first.Id != second.Id, "The fixture must reuse only the source name.");
            var original = Text4C(vm);
            ClickAction(stale, "Применить");
            RequireCapability(stale.IsVisible && Text4C(vm) == original, "A stale dialog modified a different owner.");
            ClickAction(stale, "Отмена");
            AddBoundColumns(OpenColumns(f), second.Name);
            var full = Text4C(vm);
            vm.MarkAxamlRoundTripSaved(path, inFlight, sentSnapshot);
            RequireCapability(vm.HasUnsavedChanges && vm.SelectedControl?.Id == second.Id && Text4C(vm) == full,
                "The old owner's delayed ACK was associated with its replacement by name.");
            vm.MarkAxamlRoundTripSaved(path, full);
            RequireCapability(vm.SelectedControl?.Id == second.Id && full.Contains("{Binding Approved}") &&
                !vm.CreateActiveAxamlPatch().HasChanges, "The new owner inherited stale state.");
        });

        Check("ToolboxColumnsAliasedOwnerAndMetadata", f =>
        {
            const string original = "<Window xmlns='https://github.com/avaloniaui' xmlns:x='urn:occupied' " +
                "xmlns:q='http://schemas.microsoft.com/winfx/2006/xaml'><Canvas Name='Host'><!-- KEEP --></Canvas></Window>";
            var vm = f.Vm;
            OpenGridProject(f, original);
            var grid = DropGrid(vm);
            var minimum = AxamlControlMetadata.Find("DataGrid")!.LiteralProperties.Single(p => p.Key == "MinWidth");
            RequireCapability(minimum.Write(grid, "120"), "Width edit failed.");
            var before = Text4C(vm);
            AddBoundColumns(OpenColumns(f), grid.Name);
            var full = Text4C(vm);
            RequireCapability(full.Contains("q:Name=") && full.Contains("q:CompileBindings=\"False\"") &&
                full.Contains("MinWidth=\"120\"") && full.Contains("xmlns:x='urn:occupied'"), "Lost a local owner edit or namespace alias.");
            vm.MarkAxamlRoundTripSaved(path, full);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == before, "Column Undo lost the owner's other attributes.");
        });

        Check("ToolboxColumnsEarlierOwner", f =>
        {
            const string original = "<Window xmlns='https://github.com/avaloniaui'><Grid Name='Host' /></Window>";
            OpenGridProject(f, original);
            var vm = f.Vm;
            var parent = vm.Controls.Single(c => c.Name == "Host").Id;
            var first = DropGrid(vm, parent);
            var one = Text4C(vm);
            vm.MarkAxamlRoundTripSaved(path, one);
            var second = DropGrid(vm, parent);
            var two = Text4C(vm);
            vm.MarkAxamlRoundTripSaved(path, two);
            vm.SelectSingleControl(first);
            AddBoundColumns(OpenColumns(f), first.Name);
            var full = Text4C(vm);
            var grids = XElement.Parse(full).Descendants().Where(g => g.Name.LocalName == "DataGrid").ToArray();
            RequireCapability(first.Id != second.Id && grids.Length == 2 && grids[0].HasElements && !grids[1].HasElements,
                "The column batch was applied to the wrong DataGrid.");
            vm.MarkAxamlRoundTripSaved(path, full);
            foreach (var expected in new[] { two, one, original })
            {
                GridEditorUndo(vm);
                RequireCapability(Text4C(vm) == expected, "Undo of sibling DataGrids lost original whitespace or parent />.");
                vm.MarkAxamlRoundTripSaved(path, expected);
            }
            foreach (var expected in new[] { one, two, full })
            {
                GridEditorUndo(vm, redo: true);
                RequireCapability(Text4C(vm) == expected, "Sibling DataGrid Redo changed its source.");
                vm.MarkAxamlRoundTripSaved(path, expected);
            }
        });
        Check("ToolboxColumnsPreserveImportedNeighbour", f =>
        {
            const string original = "<Window xmlns='https://github.com/avaloniaui' xmlns:app='urn:app'><Canvas>" +
                "<DataGrid Name='DataGrid1'><DataGrid.Columns><!--KEEP--><DataGridTemplateColumn app:Flag='opaque'/>" +
                "</DataGrid.Columns></DataGrid></Canvas></Window>";
            OpenGridProject(f, original);
            var vm = f.Vm;
            var importedId = vm.Controls.Single(c => c.Name == "DataGrid1").Id;
            var grid = DropGrid(vm);
            AddBoundColumns(OpenColumns(f), grid.Name);
            var full = Text4C(vm);
            vm.MarkAxamlRoundTripSaved(path, full);
            RequireCapability(!vm.RemoveAxamlControls(new[] { importedId }) && Text4C(vm) == full,
                "Undo permission leaked to an imported template subtree.");
            GridEditorUndo(vm);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == original, "The imported neighbour or its XML changed.");
        });

        Check("CreateColumnsUndoDuringAck", f =>
        {
            Load(f, missingColumns);
            var editor = OpenColumns(f);
            AddDraft(editor, "AddText");
            ClickAction(editor, "Применить");
            var vm = f.Vm;
            var sent = Text4C(vm);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            RequireCapability(sent == createdGrid && vm.CreateActiveAxamlPatch(missingColumns.Replace("False", "True")) is
                { CanApply: false, ExternalChangeDetected: true, Edits.Count: 0 }, "A conflicting source was overwritten.");
            GridEditorUndo(vm);
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            RequireCapability(Text4C(vm) == missingColumns && vm.HasUnsavedChanges, "An in-flight ACK overwrote block Undo.");
            vm.MarkAxamlRoundTripSaved(path, missingColumns);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == sent, "Redo after the delayed ACK changed the new block.");
        });
        Check("CreateColumnsSaveAndReopen", f =>
        {
            var original = """
                <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        xmlns:ava="https://github.com/avaloniaui" x:Class="Phase8C4.MainWindow" Width="560" Height="300">
                  <ava:DataGrid x:Name="Customers" />
                </Window>
                """.ReplaceLineEndings("\r\n");
            var file = OpenFixture(f, original);
            var editor = OpenColumns(f);
            var text = AddDraft(editor, "AddText");
            Field(editor, text, "Header").Text = "Title";
            Field(editor, text, "Binding").Text = "{Binding Title}";
            var flag = AddDraft(editor, "AddCheckBox");
            Field(editor, flag, "Header").Text = "Approved";
            Field(editor, flag, "Binding").Text = "{Binding Approved}";
            ClickAction(editor, "Применить");
            var sent = Text4C(f.Vm);
            RequireCapability(!editor.IsVisible && sent.Contains("<ava:DataGrid.Columns><ava:DataGridTextColumn ") &&
                sent.Contains("<ava:DataGridCheckBoxColumn ") && !sent.Contains("AutoGenerateColumns"), "Changed prefix or default.");
            VerifySavedBlock(f, file, sent);
            Console.WriteLine("PHASE8C4_FIXTURE " + Path.GetFileName(Path.GetDirectoryName(file)));
        });
        Check("ColumnsLocalNamespaceReset", f =>
        {
            var original = """
                <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        xmlns:ava="https://github.com/avaloniaui" x:Class="Phase8C4.MainWindow" Width="560" Height="300">
                  <DataGrid x:Name="Customers" AutoGenerateColumns="False">
                    <ava:DataGrid.Columns xmlns="">
                      <!-- Keep the existing column -->
                      <ava:DataGridTextColumn Header="Name" />
                    </ava:DataGrid.Columns>
                  </DataGrid>
                </Window>
                """.ReplaceLineEndings("\r\n");
            var file = OpenFixture(f, original);
            var before = File.ReadAllBytes(file);
            var editor = OpenColumns(f);
            RequireCapability(!AddButton(editor, "AddText").IsEnabled && !AddButton(editor, "AddCheckBox").IsEnabled &&
                editor.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("AXN0002") == true),
                "A property element with attributes must be guarded explicitly.");
            ClickAction(editor, "Отмена");
            RequireCapability(!f.Vm.HasUnsavedChanges && f.Vm.CreateActiveAxamlPatch(original) is { CanApply: true, Edits.Count: 0 } &&
                Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(before), "Read-only property element mutated.");

            var supported = original.Replace(" xmlns=\"\"", "");
            file = OpenFixture(f, supported);
            editor = OpenColumns(f);
            var flag = AddDraft(editor, "AddCheckBox");
            Field(editor, flag, "Header").Text = "Active";
            ClickAction(editor, "Применить");
            var edit = f.Vm.CreateActiveAxamlPatch(supported).Edits.Single();
            var sent = Text4C(f.Vm);
            RequireCapability(!editor.IsVisible && edit.Length == 0 && edit.NewText.Trim() == "<ava:DataGridCheckBoxColumn Header=\"Active\" />" &&
                sent.Remove(edit.Start, edit.NewText.Length) == supported, "An alias, existing column or comment changed.");
            VerifySavedBlock(f, file, sent);
            Console.WriteLine("PHASE8C4_EDGE " + Path.GetFileName(Path.GetDirectoryName(file)));
        });

        static string OpenFixture(PointerFixture f, string original)
        {
            var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c4", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "MainWindow.axaml");
            var encoding = new UTF8Encoding(true);
            File.WriteAllText(file, original, encoding);
            var imported = new AxamlImportService().Import(original, file);
            imported.RoundTripDocument.SetTextEncoding(encoding);
            f.Vm.LoadAxamlImportedDocument(imported, file);
            f.Vm.SelectSingleControl(f.Vm.Controls.Single(c => c.Name == "Customers"));
            return file;
        }

        static void VerifySavedBlock(PointerFixture f, string file, string expected)
        {
            var original = File.ReadAllBytes(file);
            var vm = f.Vm;
            RequireCapability(Save(f.Window, file) && !vm.HasUnsavedChanges && File.ReadAllText(file) == expected, "Failed to save Columns.");
            var changed = File.ReadAllBytes(file);
            GridEditorUndo(vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(original), "Undo changed BOM, whitespace or CRLF.");
            GridEditorUndo(vm, redo: true);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(changed), "Redo changed saved bytes.");
            Load(f, File.ReadAllText(file));
            var grid = (DataGrid)AxamlPhase4Projection.Create(vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[vm.SelectedControl!.Id],
                vm.SelectedControl!, isDesignMode: true)!;
            RequireCapability(grid.Columns.Count == 2 && grid.Columns[0] is DataGridTextColumn && grid.Columns[1] is DataGridCheckBoxColumn,
                "Reopening changed the type, namespace or order of native columns.");
        }

        Check("AppendTwoColumnsAndUndo", f =>
        {
            const string header = "А & Б \"итог\"";
            var vm = f.Vm;
            var before = vm.ActiveSession.CurrentSnapshot;
            RequireCapability(Text4C(vm) == source && !vm.HasUnsavedChanges && vm.ActiveSession.CurrentSnapshot == before,
                "Reading the initial AXAML patch changed the loaded snapshot.");
            var owner = vm.SelectedControl!.Id;
            var editor = OpenColumns(f);
            var first = AddDraft(editor, "AddText");
            Field(editor, first, "Header").Text = header;
            Field(editor, first, "Binding").Text = "{Binding Title}";
            Field(editor, first, "Width").Text = "2*";
            Field(editor, first, "IsReadOnly").Text = "True";
            var second = AddDraft(editor, "AddCheckBox");
            Field(editor, second, "Header").Text = header;
            Field(editor, second, "Binding").Text = "{Binding Approved}";
            Field(editor, second, "Width").Text = "125";
            Field(editor, second, "IsVisible").Text = "False";
            RequireCapability(Text4C(vm) == source && !vm.HasUnsavedChanges && vm.ActiveSession.CurrentSnapshot == before,
                "An append wrote through before Apply.");
            ClickAction(editor, "Применить");
            RequireCapability(!editor.IsVisible, "A valid pair of new columns was rejected.");
            var changed = Text4C(vm);
            var edits = vm.CreateActiveAxamlPatch(source).Edits;
            RequireCapability(edits.Count == 2 && edits.All(e => e.Length == 0) &&
                edits[0].NewText == " xmlns:x=\"" + bindingNs + "\"" &&
                changed.Remove(edits[0].Start, edits[0].NewText.Length).Remove(edits[1].Start, edits[1].NewText.Length) == source,
                "The append changed existing XML, opaque templates, comments or whitespace.");
            var columns = XElement.Parse(changed).Descendants().Single(e => e.Name.LocalName == "DataGrid.Columns").Elements().ToArray();
            RequireCapability(columns.Length == 5 && columns[2].Name.LocalName == "DataGridTemplateColumn" &&
                columns[3].Attribute("Binding")?.Value == "{Binding Title}" && columns[4].Attribute("Binding")?.Value == "{Binding Approved}",
                "The appended bindings were lost or their order changed.");
            vm.MarkAxamlRoundTripSaved(path, changed);
            var native = (DataGrid)AxamlPhase4Projection.Create(vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[owner],
                vm.SelectedControl!, isDesignMode: true)!;
            RequireCapability(vm.SelectedControl?.Id == owner && native.Columns.Count == 5 && native.Columns[2] is DataGridTemplateColumn &&
                native.Columns[3] is DataGridTextColumn { IsReadOnly: true, Width.IsStar: true, Width.Value: 2 } &&
                native.Columns[4] is DataGridCheckBoxColumn { IsVisible: false, Width.IsAbsolute: true, Width.Value: 125 } &&
                Equals(native.Columns[3].Header, header) && Equals(native.Columns[4].Header, header),
                "The projected native columns do not match the applied batch.");
            editor = OpenColumns(f);
            RequireCapability(Field(editor, first, "Binding").Text == "{Binding Title}" && Field(editor, second, "Binding").Text == "{Binding Approved}",
                "Reopening the Inspector after ACK confused the two same-header columns.");
            ClickAction(editor, "Отмена");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == source, "One Undo did not restore the original AXAML after appending two columns.");
            vm.MarkAxamlRoundTripSaved(path, source);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == changed, "Redo after the Undo ACK did not restore the exact appended XML.");
        });
        Check("AppendInvalidBatch", f =>
        {
            var editor = OpenColumns(f);
            Field(editor, 0, "Header").Text = "Имя";
            var first = AddDraft(editor, "AddCheckBox");
            Field(editor, first, "Width").Text = "-1";
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && Text4C(f.Vm) == source, "Invalid width partially applied the append.");
            Field(editor, first, "Width").Text = "90";
            Field(editor, first, "Binding").Text = "{StaticResource Unsupported}";
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && Text4C(f.Vm) == source, "An unsupported binding was written as source.");
            Field(editor, first, "Binding").Text = "{Binding Active}";
            ClickAction(editor, "Применить");
            var changed = Text4C(f.Vm);
            var columns = XElement.Parse(changed).Descendants().Single(e => e.Name.LocalName == "DataGrid.Columns").Elements().ToArray();
            RequireCapability(!editor.IsVisible && columns.Length == 4 && columns[0].Attribute("Header")?.Value == "Имя" &&
                columns[3].Attribute("Width")?.Value == "90" && columns[3].Attribute("Binding")?.Value == "{Binding Active}",
                "Correcting the invalid draft lost an edit or added a duplicate column.");
            f.Vm.MarkAxamlRoundTripSaved(path, changed);
            GridEditorUndo(f.Vm);
            RequireCapability(Text4C(f.Vm) == source, "Undo split the append and the existing column edit.");
        });
        Check("AppendCancel", f =>
        {
            var before = f.Vm.ActiveSession.CurrentSnapshot;
            var editor = OpenColumns(f);
            var first = AddDraft(editor, "AddText");
            Field(editor, first, "Header").Text = "Черновик";
            ClickAction(editor, "Отмена");
            RequireCapability(!editor.IsVisible && f.Vm.ActiveSession.CurrentSnapshot == before && Text4C(f.Vm) == source &&
                !f.Vm.HasUnsavedChanges, "Cancel committed the draft column.");
        });
        Check("AppendStaleEditor", f =>
        {
            var stale = OpenColumns(f);
            var staleId = AddDraft(stale, "AddText");
            Field(stale, staleId, "Header").Text = "Stale";
            var other = OpenColumns(f);
            var otherId = AddDraft(other, "AddCheckBox");
            Field(other, otherId, "Header").Text = "Accepted";
            ClickAction(other, "Применить");
            var accepted = Text4C(f.Vm);
            RequireCapability(!other.IsVisible && accepted.Contains("Accepted"), "The second editor did not append its column.");
            f.Vm.MarkAxamlRoundTripSaved(path, accepted);
            ClickAction(stale, "Применить");
            RequireCapability(stale.IsVisible && Text4C(f.Vm) == accepted && !f.Vm.HasUnsavedChanges,
                "An obsolete draft reused the new column ID or appended another column.");
            ClickAction(stale, "Отмена");
        });

        const string nameColumn = "<DataGridTextColumn Header='Item' Binding='{Binding Name}' Width='110'  custom:Unknown=\"KEEP\" />";
        const string flagColumn = "<DataGridCheckBoxColumn Header=\"Item\" Binding=\"{Binding Enabled}\"></DataGridCheckBoxColumn>";
        const string codeColumn = "<DataGridTextColumn Header='Item' Width='70' Binding='{Binding Code}'/>";
        var originalOrder = MoveDocument(nameColumn, flagColumn, codeColumn);
        var movedOrder = MoveDocument(flagColumn, codeColumn, nameColumn);

        Check("AppendBeforeAckBranch", f =>
        {
            var vm = f.Vm;
            var editor = OpenColumns(f);
            var first = AddDraft(editor, "AddText");
            Field(editor, first, "Binding").Text = "{Binding Title}";
            ClickAction(editor, "Применить");
            var sent = Text4C(vm);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == source, "Undo before ACK did not discard the new column.");
            editor = OpenColumns(f);
            var second = AddDraft(editor, "AddCheckBox");
            Field(editor, second, "Header").Text = "Active";
            ClickAction(editor, "Применить");
            var pending = Text4C(vm);
            RequireCapability(first != second && pending.Contains("<DataGridCheckBoxColumn Header=\"Active\" />") &&
                vm.CreateActiveAxamlPatch(source.Replace("Note", "Test")) is { ExternalChangeDetected: true, Edits.Count: 0 },
                "The draft reused an obsolete column ID or ignored a changed file.");
            var rejected = false;
            try { vm.MarkAxamlRoundTripSaved(path, pending, snapshot); }
            catch (InvalidOperationException) { rejected = true; }
            RequireCapability(rejected && Text4C(vm) == pending, "Accepted an ACK for a different insertion.");
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            RequireCapability(Text4C(vm) == pending && vm.HasUnsavedChanges, "An old ACK changed the new column type or binding.");
            vm.MarkAxamlRoundTripSaved(path, pending);
            editor = OpenColumns(f);
            RequireCapability(Field(editor, second, "Header").Text == "Active" && Field(editor, second, "Binding").Text == "",
                "Reopening an appended column after a branched ACK restored the wrong draft.");
            ClickAction(editor, "Отмена");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == source, "Undo after a branched ACK left an inserted tag.");
        });
        Check("AppendEquivalentAck", f =>
        {
            var vm = f.Vm;
            var editor = OpenColumns(f);
            var first = AddDraft(editor, "AddText");
            ClickAction(editor, "Применить");
            var sent = Text4C(vm);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            GridEditorUndo(vm);
            editor = OpenColumns(f);
            var second = AddDraft(editor, "AddText");
            ClickAction(editor, "Применить");
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            RequireCapability(first != second && Text4C(vm) == sent && !vm.CreateActiveAxamlPatch().HasChanges && !vm.HasUnsavedChanges,
                "A byte-identical ACK on a new branch left a phantom dirty document.");
            editor = OpenColumns(f);
            Field(editor, second, "Header").Text = "Live";
            ClickAction(editor, "Применить");
            RequireCapability(Text4C(vm).Contains("Header=\"Live\""), "The identical ACK orphaned the current editor ID.");
            GridEditorUndo(vm);
            RequireCapability(!vm.HasUnsavedChanges, "Undo failed to reach the acknowledged state.");
            GridEditorUndo(vm);
            editor = OpenColumns(f);
            var third = AddDraft(editor, "AddText");
            ClickAction(editor, "Применить");
            RequireCapability(third != second && Text4C(vm) == sent && !vm.HasUnsavedChanges,
                "Recreating the saved column after Undo left a phantom dirty document.");
        });
        Check("AppendReorderAndPendingFields", f =>
        {
            var vm = f.Vm;
            const string original = "<Window xmlns='https://github.com/avaloniaui'><DataGrid Name='Customers'>" +
                "<DataGrid.Columns><DataGridTextColumn Header='Left'/><!-- KEEP --></DataGrid.Columns></DataGrid></Window>";
            Load(f, original);
            var editor = OpenColumns(f);
            var id = AddDraft(editor, "AddCheckBox");
            Field(editor, id, "Width").Text = "80";
            Click(MoveButton(editor, id, up: true));
            ClickAction(editor, "Применить");
            var sent = Text4C(vm);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            RequireCapability(sent == original.Replace("<DataGridTextColumn Header='Left'/><!-- KEEP -->",
                "<DataGridCheckBoxColumn Width=\"80\" /><!-- KEEP --><DataGridTextColumn Header='Left'/>"),
                "Moving a draft lost the original tag or comment.");
            editor = OpenColumns(f);
            Field(editor, id, "Header").Text = "Ready";
            Field(editor, id, "Binding").Text = "{Binding Ready}";
            ClickAction(editor, "Применить");
            var pending = Text4C(vm);
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            RequireCapability(Text4C(vm) == pending && pending.StartsWith("<Window xmlns:x=", StringComparison.Ordinal) &&
                pending.Contains("Width=\"80\" Header=\"Ready\" x:CompileBindings=\"False\" Binding=\"{Binding Ready}\""),
                "Pending fields changed order after ACK.");
            vm.MarkAxamlRoundTripSaved(path, pending);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == sent, "Undo of late properties changed the inserted tag.");
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == original, "Undo swallowed a comment or removed the wrong column.");
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm, redo: true);
            GridEditorUndo(vm, redo: true);
            RequireCapability(Text4C(vm) == pending, "Redo after the ACK changed the pending column.");
        });
        Check("AppendEmptyAndNamespace", f =>
        {
            foreach (var slot in new[] { "<a:DataGrid.Columns  />", "<a:DataGrid.Columns>\r\n    <!-- Empty -->\r\n  </a:DataGrid.Columns>" })
            {
                var original = "<UserControl xmlns='https://github.com/avaloniaui' xmlns:a='https://github.com/avaloniaui'>" +
                    "<DataGrid Name='Customers'>\r\n  " + slot + "\r\n</DataGrid></UserControl>";
                Load(f, original);
                var editor = OpenColumns(f);
                var id = AddDraft(editor, "AddText");
                Field(editor, id, "Binding").Text = "{Binding Title}";
                ClickAction(editor, "Применить");
                var changed = Text4C(f.Vm);
                RequireCapability(!editor.IsVisible && changed.StartsWith("<UserControl xmlns:x=\"" + bindingNs + "\" ", StringComparison.Ordinal) &&
                    changed.Contains("<a:DataGridTextColumn x:CompileBindings=\"False\" Binding=\"{Binding Title}\" />"),
                    "The column did not inherit the collection prefix.");
                f.Vm.MarkAxamlRoundTripSaved(path, changed);
                GridEditorUndo(f.Vm);
                RequireCapability(Text4C(f.Vm) == original, "Undo changed the original empty collection syntax.");
                f.Vm.MarkAxamlRoundTripSaved(path, original);
                GridEditorUndo(f.Vm, redo: true);
                RequireCapability(Text4C(f.Vm) == changed, "Redo changed the prefixed collection.");
            }
        });
        Check("AppendGuardedScopes", f =>
        {
            Load(f, source.Replace("Binding='{Binding Name}'", "DisplayIndex='0'"));
            var editor = OpenColumns(f);
            RequireCapability(!AddButton(editor, "AddText").IsEnabled && !AddButton(editor, "AddCheckBox").IsEnabled,
                "Explicit DisplayIndex did not block insertion.");
            ClickAction(editor, "Отмена");
            var compiled = source.Replace("<Window ", "<Window xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' x:CompileBindings='True' ");
            Load(f, compiled);
            editor = OpenColumns(f);
            var id = AddDraft(editor, "AddCheckBox");
            RequireCapability(!editor.GetVisualDescendants().OfType<TextBox>().Any(b =>
                AutomationProperties.GetAutomationId(b) == $"column/Customers/{id}/Binding"),
                "A binding editor was offered in a compiled context.");
            Field(editor, id, "Header").Text = "Safe";
            ClickAction(editor, "Применить");
            var edit = f.Vm.CreateActiveAxamlPatch(compiled).Edits.Single();
            RequireCapability(edit.Length == 0 && edit.NewText.Trim() == "<DataGridCheckBoxColumn Header=\"Safe\" />",
                "The append altered the typed binding context.");
        });
        Check("AppendOwnerIsolationAndPrefixConflict", f =>
        {
            const string original = """
                <Window xmlns="https://github.com/avaloniaui" xmlns:x="urn:custom">
                  <StackPanel>
                    <DataGrid Name="Other"><DataGrid.Columns><DataGridTextColumn Header='Id'/></DataGrid.Columns></DataGrid>
                    <DataGrid Name="Customers"><DataGrid.Columns><DataGridTextColumn Header='Id'/></DataGrid.Columns></DataGrid>
                  </StackPanel>
                </Window>
                """;
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            var id = AddDraft(editor, "AddText");
            Field(editor, id, "Binding").Text = "{Binding Code}";
            ClickAction(editor, "Применить");
            var patch = vm.CreateActiveAxamlPatch(original);
            var insert = patch.Edits.Last();
            RequireCapability(patch.Edits.Count == 2 && patch.Edits.All(e => e.Length == 0) &&
                patch.Edits[0].Start == "<Window".Length && patch.Edits[0].NewText == " xmlns:x2=\"" + bindingNs + "\"" &&
                insert.Start == original.LastIndexOf("</DataGrid.Columns>", StringComparison.Ordinal) &&
                insert.NewText == "<DataGridTextColumn x2:CompileBindings=\"False\" Binding=\"{Binding Code}\" />",
                "The append changed the wrong grid or reused a foreign x prefix.");
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            vm.SelectedControl!.Name = "Clients";
            vm.MarkAxamlRoundTripSaved(path, patch.PatchedText, snapshot);
            var renamed = patch.PatchedText.Replace("Customers", "Clients");
            RequireCapability(Text4C(vm) == renamed, "The new column did not follow its renamed owner.");
            vm.MarkAxamlRoundTripSaved(path, renamed);
            editor = OpenColumns(f);
            Field(editor, id, "Width").Text = "100";
            ClickAction(editor, "Применить");
            RequireCapability(Text4C(vm) == renamed.Replace("Code}\"", "Code}\" Width=\"100\""),
                "The added column lost its identity across the owner rename.");
            GridEditorUndo(vm);
            GridEditorUndo(vm);
            GridEditorUndo(vm);
            RequireCapability(Text4C(vm) == original, "Undo affected the other grid or lost the original namespace.");
        });
        Check("AppendSaveAndCompileFixture", f =>
        {
            var original = """
                <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        x:Class="Phase8C3.MainWindow" Width="560" Height="300">
                  <DataGrid x:Name="Customers" AutoGenerateColumns="False">
                    <DataGrid.Columns>
                      <!-- Client fields -->
                    </DataGrid.Columns>
                  </DataGrid>
                </Window>
                """.ReplaceLineEndings("\r\n");
            var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c3", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "MainWindow.axaml");
            var encoding = new UTF8Encoding(true);
            File.WriteAllText(file, original, encoding);
            var bytes = File.ReadAllBytes(file);
            var imported = new AxamlImportService().Import(original, file);
            imported.RoundTripDocument.SetTextEncoding(encoding);
            f.Vm.LoadAxamlImportedDocument(imported, file);
            f.Vm.SelectSingleControl(f.Vm.Controls.Single(c => c.Name == "Customers"));
            var editor = OpenColumns(f);
            var text = AddDraft(editor, "AddText");
            Field(editor, text, "Header").Text = "Title";
            Field(editor, text, "Binding").Text = "{Binding Title}";
            var flag = AddDraft(editor, "AddCheckBox");
            Field(editor, flag, "Header").Text = "Approved";
            Field(editor, flag, "Binding").Text = "{Binding Approved}";
            ClickAction(editor, "Применить");
            RequireCapability(!editor.IsVisible && Save(f.Window, file), "Save failed. " + f.Vm.StatusText);
            var changed = File.ReadAllBytes(file);
            RequireCapability(!bytes.SequenceEqual(changed) && File.ReadAllText(file).Contains("<!-- Client fields -->"),
                "No appended tags on disk or a missing comment.");
            GridEditorUndo(f.Vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(bytes), "Append/Undo changed BOM or CRLF.");
            GridEditorUndo(f.Vm, redo: true);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(changed), "Append/Redo did not reproduce the saved file.");
            Console.WriteLine("PHASE8C3_FIXTURE " + Path.GetFileName(folder));
        });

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
            var editor = OpenColumns(f);
            Click(MoveButton(editor, 1, up: true));
            ClickAction(editor, "Применить");
            RequireCapability(Save(f.Window, file) && File.ReadAllText(file) == MoveDocument(flagColumn, nameColumn, codeColumn),
                "Standalone Save failed after reorder. " + f.Vm.StatusText);
            GridEditorUndo(f.Vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(originalBytes), "Undo/Save changed source bytes.");
            GridEditorUndo(f.Vm, redo: true);
            var external = MoveDocument(codeColumn, flagColumn, nameColumn);
            File.WriteAllText(file, external, encoding);
            RequireCapability(!Save(f.Window, file) && File.ReadAllText(file) == external, "Standalone overwrote an externally reordered document.");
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

        try
        {
            const string ipc = "<Window xmlns='https://github.com/avaloniaui' xmlns:custom='urn:fixture'>" +
                "<DataGrid Name='Customers'><DataGrid.Columns><!-- KEEP --><DataGridTextColumn custom:Unknown=\"KEEP\"/>" +
                "</DataGrid.Columns></DataGrid></Window>";
            var vm = GridFirstVm();
            try
            {
                AssertAxamlIpcEdits(vm, ipc, new[] { ("Customers", "AddText", "<DataGridTextColumn />"),
                    ("Customers", "AddCheckBox", "<DataGridCheckBoxColumn />") }, (window, name, action, tag) =>
                    {
                        var editor = OpenVsColumns(window, vm, name);
                        Click(AddButton(editor, action));
                        ClickAction(editor, "Применить");
                        RequireCapability(!editor.IsVisible && vm.CreateActiveAxamlPatch().Edits.Single() is { Length: 0 } edit &&
                            edit.NewText == tag, "VsHost did not submit one minimal insertion for " + action);
                    }, ipc.Replace("</DataGrid.Columns>", "<DataGridTextColumn /><DataGridCheckBoxColumn /></DataGrid.Columns>"));
            }
            finally { Dispose5AProfileVm(vm); }
            Console.WriteLine("PASS Phase8C_VsHostAppendIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_VsHostAppendIpc: " + ex); failed++; }

        try
        {
            var vm = GridFirstVm();
            try
            {
                AssertAxamlIpcEdits(vm, missingColumns, new[] { ("Customers", "AddText", "") },
                    (window, name, action, _) =>
                    {
                        var editor = OpenVsColumns(window, vm, name);
                        AddDraft(editor, action);
                        ClickAction(editor, "Применить");
                        RequireCapability(!editor.IsVisible, "VsHost rejected creation of DataGrid.Columns.");
                    }, createdGrid);
            }
            finally { Dispose5AProfileVm(vm); }
            Console.WriteLine("PASS Phase8C_VsHostCreateColumnsIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_VsHostCreateColumnsIpc: " + ex); failed++; }

        try
        {
            AssertInsertedGridColumnsIpc((window, vm) =>
            {
                var name = vm.SelectedControl!.Name;
                AddBoundColumns(OpenVsColumns(window, vm, name), name);
            });
            Console.WriteLine("PASS Phase8C_VsHostToolboxColumnsIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_VsHostToolboxColumnsIpc: " + ex); failed++; }

        try
        {
            AssertDeleteGridColumnsIpc((window, vm, index) =>
            {
                var name = vm.SelectedControl!.Name;
                var editor = OpenVsColumns(window, vm, name);
                Delete(editor, VisibleColumnId(editor, name, index), name);
                ApplyDelete(editor);
            });
            Console.WriteLine("PASS Phase8C_VsHostDeleteIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_VsHostDeleteIpc: " + ex); failed++; }

        try
        {
            AssertAddBindingIpc((window, vm, index) =>
            {
                var name = vm.SelectedControl!.Name;
                var editor = OpenVsColumns(window, vm, name);
                Field(editor, index, "Binding", name).Text = index == 0 ? titleBinding : flagBinding;
                ApplyBinding(editor);
            });
            Console.WriteLine("PASS Phase8C_VsHostAddBindingIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_VsHostAddBindingIpc: " + ex); failed++; }

        static void Unbind(DataGridColumnEditorWindow editor, object id, string owner = "Customers")
        {
            var toggle = ColumnAction(editor, id, "RemoveBinding", owner);
            RequireCapability(Equals(toggle.Content, "Убрать привязку"), "Expected the explicit unbind action.");
            Click(toggle);
            RequireCapability(!Field(editor, id, "Binding", owner).IsEnabled && Equals(toggle.Content, "Вернуть привязку"),
                "Unbinding must be reversible before Apply.");
        }

        static void CheckBuffer(MainWindowViewModel vm, string buffer, string expected)
        {
            var patch = vm.CreateActiveAxamlPatch(buffer);
            var changes = patch.Edits.Select(e => new AvaloniaDesigner.Host.Protocol.TextEditPayload
                { Start = e.Start, Length = e.Length, NewText = e.NewText }).ToArray();
            foreach (var edit in AvaloniaDesigner.VSIX.VsTextPatch.Validate(buffer, changes))
                buffer = buffer.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
            RequireCapability(patch.CanApply && patch.PatchedText == expected && buffer == expected,
                "Unexpected source after applying VS edits.\nExpected: " + expected + "\nActual: " + buffer);
        }

        Check("UnbindDraftAndAtomicValidation", f =>
        {
            var vm = f.Vm;
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            var editor = OpenColumns(f);
            Unbind(editor, 0);
            Click(ColumnAction(editor, 0, "RemoveBinding"));
            RequireCapability(Field(editor, 0, "Binding").Text == "{Binding Name}" && Field(editor, 0, "Binding").IsEnabled,
                "The draft lost the original value.");
            Field(editor, 0, "Binding").Text = "";
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && Text4C(vm) == source, "Typing an empty expression removed a user attribute.");
            Unbind(editor, 0);
            Field(editor, 1, "Width").Text = "-2";
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && vm.ActiveSession.CurrentSnapshot == snapshot && Text4C(vm) == source,
                "A failed batch partially removed a binding.");
            ClickAction(editor, "Отмена");
            RequireCapability(Text4C(vm) == source && !vm.HasUnsavedChanges, "Cancelling changed the source.");
        });

        Check("UnbindOpaqueAndCompiled", f =>
        {
            var guarded = new[]
            {
                "<DataGridTextColumn Binding='{Binding Title, Converter={StaticResource C}}'/>",
                "<DataGridCheckBoxColumn Binding='{Binding Approved, FallbackValue=True}'/>",
                "<DataGridTextColumn Binding='{Binding Title, StringFormat=abc}'/>",
                "<DataGridTextColumn Binding='{Binding Title, ElementName=Other}'/>",
                "<DataGridTextColumn Binding='{Binding Title, RelativeSource={RelativeSource Self}}'/>",
                "<DataGridTextColumn Binding='{Binding Title, Mode=3}'/>",
                "<DataGridTextColumn Binding='{CompiledBinding Title}'/>",
                "<DataGridTextColumn Binding='{custom:Opaque A}'/>",
                "<DataGridTextColumn custom:Binding='{Binding Title}'/>",
                "<DataGridTextColumn custom:Binding='A' Binding='{Binding Title}'/>",
                "<DataGridTextColumn><DataGridBoundColumn.Binding><Binding Path='Title'/></DataGridBoundColumn.Binding></DataGridTextColumn>",
                "<DataGridTemplateColumn/>", "<custom:DataGridTextColumn Binding='{Binding Title}'/>"
            };
            var original = MoveDocument(string.Concat(guarded), "<DataGridTextColumn Binding='{Binding Title}'/>", "");
            Load(f, original);
            var editor = OpenColumns(f);
            RequireCapability(editor.GetVisualDescendants().OfType<Button>().Count(b =>
                AutomationProperties.GetAutomationId(b)?.EndsWith("/RemoveBinding") == true) == 1, "Unsafe removal offered.");
            Unbind(editor, guarded.Length);
            ApplyBinding(editor);
            CheckBuffer(f.Vm, original, MoveDocument(string.Concat(guarded), "<DataGridTextColumn/>", ""));

            var compiled = MoveDocument("<DataGridTextColumn Binding='{Binding Title}'/>",
                "<DataGridCheckBoxColumn q:CompileBindings='False' Binding='{Binding Approved}'/>", "")
                .Replace("<Window ", "<Window xmlns:q='" + bindingNs + "' q:CompileBindings='True' ");
            Load(f, compiled);
            editor = OpenColumns(f);
            RequireCapability(!OffersBinding(editor, 0), "Compiled binding became editable.");
            Unbind(editor, 1);
            ApplyBinding(editor);
            CheckBuffer(f.Vm, compiled, compiled.Replace(" Binding='{Binding Approved}'", ""));
        });

        Check("UnbindLexemeAndOpaqueNeighbours", f =>
        {
            const string binding = "\r\n     Binding \t=  '{Binding Name}'";
            var original = source.Replace(" Binding='{Binding Name}'", binding);
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Unbind(editor, 0);
            Unbind(editor, 1);
            ApplyBinding(editor);
            var both = original.Replace(binding, "").Replace(" Binding=\"{Binding Enabled}\"", "");
            CheckBuffer(vm, original, both);
            vm.MarkAxamlRoundTripSaved(path, both);
            GridEditorUndo(vm);
            CheckBuffer(vm, both, original);
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm, redo: true);
            CheckBuffer(vm, original, both);
        });

        Check("UnbindLastAndWidth", f =>
        {
            const string binding = "   Binding = '{Binding Title}'";
            var original = MoveDocument("<DataGridTextColumn Header=\"A\"" + binding + " />", "", "");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Unbind(editor, 0);
            Field(editor, 0, "Width").Text = "120";
            ApplyBinding(editor);
            var changed = original.Replace(binding, " Width='120'");
            CheckBuffer(vm, original, changed);
            vm.MarkAxamlRoundTripSaved(path, changed);
            GridEditorUndo(vm);
            CheckBuffer(vm, changed, original);
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm, redo: true);
            CheckBuffer(vm, original, changed);
            vm.MarkAxamlRoundTripSaved(path, changed);
            editor = OpenColumns(f);
            Delete(editor, 0);
            ApplyDelete(editor);
            var deleted = MoveDocument("", "", "");
            CheckBuffer(vm, changed, deleted);
            vm.MarkAxamlRoundTripSaved(path, deleted);
            GridEditorUndo(vm);
            CheckBuffer(vm, deleted, changed);
            vm.MarkAxamlRoundTripSaved(path, changed);
            GridEditorUndo(vm);
            CheckBuffer(vm, changed, original);
        });

        Check("UnbindMoveRebindStale", f =>
        {
            const string first = "<DataGridTextColumn Header='Same' Binding = \"{Binding Title}\" Width='100'/>";
            const string second = "<DataGridTextColumn Header='Same' Binding = \"{Binding Code}\" Width='100'/>";
            var original = MoveDocument(first, second, "");
            Load(f, original);
            var vm = f.Vm;
            var stale = OpenColumns(f);
            Unbind(stale, 1);
            var editor = OpenColumns(f);
            Unbind(editor, 0);
            Click(MoveButton(editor, 0, false));
            Field(editor, 0, "Header").Text = "Longer header";
            ApplyBinding(editor);
            var changed = MoveDocument(second, first.Replace("Same", "Longer header").Replace(" Binding = \"{Binding Title}\"", ""), "");
            CheckBuffer(vm, original, changed);
            vm.MarkAxamlRoundTripSaved(path, changed);
            ClickAction(stale, "Применить");
            RequireCapability(stale.IsVisible && Text4C(vm) == changed && !vm.HasUnsavedChanges, "Stale editor removed another binding.");
            ClickAction(stale, "Отмена");
            editor = OpenColumns(f);
            RequireCapability(Field(editor, 0, "Binding").Text == "" && Field(editor, 1, "Binding").Text == "{Binding Code}",
                "Removal changed the other column.");
            Field(editor, 0, "Binding").Text = "{Binding Other}";
            ApplyBinding(editor);
            var rebound = changed.Replace("Longer header'", "Longer header' Binding = \"{Binding Other}\"");
            CheckBuffer(vm, changed, rebound);
            vm.MarkAxamlRoundTripSaved(path, rebound);
            GridEditorUndo(vm);
            CheckBuffer(vm, rebound, changed);
            vm.MarkAxamlRoundTripSaved(path, changed);
            GridEditorUndo(vm);
            CheckBuffer(vm, changed, original);
        });

        Check("UnbindUndoBeforeAck", f =>
        {
            var original = MoveDocument("<DataGridCheckBoxColumn Binding='{Binding Approved}'/>", "", "");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Unbind(editor, 0);
            ApplyBinding(editor);
            var sent = original.Replace(" Binding='{Binding Approved}'", "");
            CheckBuffer(vm, original, sent);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            GridEditorUndo(vm);
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            CheckBuffer(vm, sent, original);
            RequireCapability(vm.HasUnsavedChanges && vm.CreateActiveAxamlPatch(sent + " ") is
                { CanApply: false, ExternalChangeDetected: true, Edits.Count: 0 }, "Stale buffer was accepted.");
            vm.MarkAxamlRoundTripSaved(path, original);
            GridEditorUndo(vm, redo: true);
            CheckBuffer(vm, original, sent);
        });

        Check("UnbindGeneratedOrderAndNamespace", f =>
        {
            var original = MoveDocument("<DataGridTextColumn Header='index:'/>", "", "");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Binding").Text = titleBinding;
            ApplyBinding(editor);
            var bound = Text4C(vm);
            vm.MarkAxamlRoundTripSaved(path, bound);
            editor = OpenColumns(f);
            Field(editor, 0, "Width").Text = "2*";
            ApplyBinding(editor);
            var wide = Text4C(vm);
            RequireCapability(wide.Contains("xmlns:x2=") && wide.Contains(titleBinding + "' Width='2*'"), "Invalid binding order fixture.");
            vm.MarkAxamlRoundTripSaved(path, wide);
            editor = OpenColumns(f);
            Unbind(editor, 0);
            Field(editor, 0, "Header").Text = "A";
            ApplyBinding(editor);
            var changed = original.Replace("Header='index:'", "Header='A' Width='2*'");
            CheckBuffer(vm, wide, changed);
            vm.MarkAxamlRoundTripSaved(path, changed);
            GridEditorUndo(vm);
            CheckBuffer(vm, changed, wide);
            vm.MarkAxamlRoundTripSaved(path, wide);
            GridEditorUndo(vm);
            CheckBuffer(vm, wide, bound);
            vm.MarkAxamlRoundTripSaved(path, bound);
            GridEditorUndo(vm);
            CheckBuffer(vm, bound, original);
        });

        Check("UnbindGeneratedThenRemoveColumn", f =>
        {
            var original = MoveDocument("<DataGridTextColumn Header='T'/>", "", "");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Binding").Text = titleBinding;
            ApplyBinding(editor);
            vm.MarkAxamlRoundTripSaved(path, Text4C(vm));
            editor = OpenColumns(f);
            Field(editor, 0, "Width").Text = "120";
            ApplyBinding(editor);
            vm.MarkAxamlRoundTripSaved(path, Text4C(vm));
            editor = OpenColumns(f);
            Unbind(editor, 0);
            Field(editor, 0, "IsVisible").Text = "False";
            ApplyBinding(editor);
            var detached = original.Replace("Header='T'", "Header='T' Width='120' IsVisible='False'");
            RequireCapability(Text4C(vm) == detached, "Detaching and appending changed the property order.");
            vm.MarkAxamlRoundTripSaved(path, detached);
            editor = OpenColumns(f);
            Delete(editor, 0);
            ApplyDelete(editor);
            var deleted = MoveDocument("", "", "");
            CheckBuffer(vm, detached, deleted);
            vm.MarkAxamlRoundTripSaved(path, deleted);
            GridEditorUndo(vm);
            CheckBuffer(vm, deleted, detached);
        });

        Check("UnbindProtectedGeneratedAndRebindBeforeAck", f =>
        {
            var original = MoveDocument("<DataGridTextColumn x:Name='Named' Header='T'/>", "", "")
                .Replace("<Window ", "<Window xmlns:x='" + bindingNs + "' ");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Binding").Text = titleBinding;
            ApplyBinding(editor);
            vm.MarkAxamlRoundTripSaved(path, Text4C(vm));
            editor = OpenColumns(f);
            Field(editor, 0, "Width").Text = "120";
            ApplyBinding(editor);
            var bound = Text4C(vm);
            vm.MarkAxamlRoundTripSaved(path, bound);
            editor = OpenColumns(f);
            Unbind(editor, 0);
            ApplyBinding(editor);
            var sent = original.Replace("Header='T'", "Header='T' Width='120'");
            CheckBuffer(vm, bound, sent);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            editor = OpenColumns(f);
            Field(editor, 0, "Binding").Text = titleBinding;
            ApplyBinding(editor);
            RequireCapability(!vm.HasUnsavedChanges && Text4C(vm) == bound, "Rebinding a pending removal left a phantom edit.");
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            CheckBuffer(vm, sent, bound);
            GridEditorUndo(vm);
            CheckBuffer(vm, sent, sent);
            GridEditorUndo(vm);
            CheckBuffer(vm, sent, bound);
        });

        Check("UnbindUndoAcrossBindingOptions", f =>
        {
            var original = MoveDocument("<DataGridTextColumn Binding='{Binding Title}'/>", "", "");
            var fallback = original.Replace("{Binding Title}", "{Binding Title, FallbackValue=Unknown}");
            var unbound = original.Replace(" Binding='{Binding Title}'", "");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Field(editor, 0, "Binding").Text = "{Binding Title, FallbackValue=Unknown}";
            ApplyBinding(editor);
            CheckBuffer(vm, original, fallback);
            vm.MarkAxamlRoundTripSaved(path, fallback);
            editor = OpenColumns(f);
            RequireCapability(!editor.GetVisualDescendants().OfType<Button>().Any(b =>
                AutomationProperties.GetAutomationId(b)?.EndsWith("/RemoveBinding") == true),
                "A binding with fallback became removable.");
            Field(editor, 0, "Binding").Text = "{Binding Title}";
            ApplyBinding(editor);
            vm.MarkAxamlRoundTripSaved(path, original);
            editor = OpenColumns(f);
            Unbind(editor, 0);
            ApplyBinding(editor);
            vm.MarkAxamlRoundTripSaved(path, unbound);
            GridEditorUndo(vm);
            CheckBuffer(vm, unbound, original);
            GridEditorUndo(vm);
            CheckBuffer(vm, unbound, fallback);
            vm.MarkAxamlRoundTripSaved(path, fallback);
            GridEditorUndo(vm, redo: true);
            CheckBuffer(vm, fallback, original);
            GridEditorUndo(vm, redo: true);
            CheckBuffer(vm, fallback, unbound);
        });

        Check("UnbindRejectComplexRebindBeforeAck", f =>
        {
            var original = MoveDocument("<DataGridTextColumn Binding='{Binding Title}'/>", "", "");
            Load(f, original);
            var vm = f.Vm;
            var editor = OpenColumns(f);
            Unbind(editor, 0);
            ApplyBinding(editor);
            var sent = Text4C(vm);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            editor = OpenColumns(f);
            Field(editor, 0, "Binding").Text = "{Binding Title, FallbackValue=Unknown}";
            ClickAction(editor, "Применить");
            RequireCapability(editor.IsVisible && Text4C(vm) == sent && vm.ActiveSession.CurrentSnapshot == snapshot,
                "A pending rebind bypassed validation using the older ACK.");
            ClickAction(editor, "Отмена");
            vm.MarkAxamlRoundTripSaved(path, sent, snapshot);
            GridEditorUndo(vm);
            CheckBuffer(vm, sent, original);
        });

        Check("UnbindAddedToolboxColumns", f =>
        {
            OpenGridProject(f, emptyCanvas);
            var vm = f.Vm;
            var grid = DropGrid(vm);
            var empty = Text4C(vm);
            var editor = OpenColumns(f);
            var id = AddDraft(editor, "AddCheckBox", grid.Name);
            Field(editor, id, "Binding", grid.Name).Text = flagBinding;
            Field(editor, id, "IsVisible", grid.Name).Text = "True";
            ApplyBinding(editor);
            var bound = Text4C(vm);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            editor = OpenColumns(f);
            Unbind(editor, id, grid.Name);
            ApplyBinding(editor);
            var removed = bound.Replace(" x:CompileBindings=\"False\" Binding=\"" + flagBinding + "\"", "");
            RequireCapability(removed != bound && Text4C(vm) == removed, "The pending binding was not removed.");
            vm.MarkAxamlRoundTripSaved(path, bound, snapshot);
            CheckBuffer(vm, bound, removed);
            vm.MarkAxamlRoundTripSaved(path, removed);
            GridEditorUndo(vm);
            CheckBuffer(vm, removed, bound);
            vm.MarkAxamlRoundTripSaved(path, bound);
            GridEditorUndo(vm);
            CheckBuffer(vm, bound, empty);
            GridEditorUndo(vm);
            CheckBuffer(vm, bound, emptyCanvas);
        });

        Check("UnbindGridSaveAndRuntime", f =>
        {
            var original = """
                <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        x:Class="Phase8C7.MainWindow" Width="560" Height="300">
                  <Grid>
                    <DataGrid x:Name="DataGrid1" AutoGenerateColumns="False">
                      <DataGrid.Columns>
                        <DataGridTextColumn Header='Title' x:CompileBindings="False" Binding='{Binding Title, Mode=TwoWay}'   />
                        <!-- KEEP -->
                        <DataGridCheckBoxColumn x:CompileBindings='False' Binding = "{Binding Approved, Mode=TwoWay}" Header="Approved" />
                      </DataGrid.Columns>
                    </DataGrid>
                  </Grid>
                </Window>
                """.ReplaceLineEndings("\r\n");
            var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c8", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "MainWindow.axaml");
            File.WriteAllText(file, original, new UTF8Encoding(true));
            var bytes = File.ReadAllBytes(file);
            OpenGridProject(f, original, file);
            var vm = f.Vm;
            vm.SelectSingleControl(Named4C(vm, "DataGrid1"));
            var ownerId = vm.SelectedControl!.Id;
            var editor = OpenColumns(f);
            Unbind(editor, 0, "DataGrid1");
            Unbind(editor, 1, "DataGrid1");
            ApplyBinding(editor);
            var expected = original.Replace(" Binding='" + titleBinding + "'", "").Replace(" Binding = \"" + flagBinding + "\"", "");
            CheckBuffer(vm, original, expected);
            RequireCapability(vm.SelectedControl?.Id == ownerId && Save(f.Window, file) && File.ReadAllText(file) == expected, vm.StatusText);
            var unbound = File.ReadAllBytes(file);
            GridEditorUndo(vm);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(bytes), "Undo changed Grid BOM or CRLF.");
            var restored = Path.Combine(Path.GetDirectoryName(folder)!, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(restored);
            File.Copy(file, Path.Combine(restored, "MainWindow.axaml"));
            GridEditorUndo(vm, redo: true);
            RequireCapability(Save(f.Window, file) && File.ReadAllBytes(file).SequenceEqual(unbound), "Redo changed Grid bytes.");
            OpenGridProject(f, File.ReadAllText(file), file);
            vm.SelectSingleControl(Named4C(vm, "DataGrid1"));
            editor = OpenColumns(f);
            RequireCapability(Field(editor, 0, "Binding", "DataGrid1").Text == "" &&
                Field(editor, 1, "Binding", "DataGrid1").Text == "" && !vm.HasUnsavedChanges, "Binding resurrected on reopen.");
            ClickAction(editor, "Отмена");
            PrepareColumnBindingRuntime(folder, true);
            PrepareColumnBindingRuntime(restored, true);
            Console.WriteLine("PHASE8C8_GRID_UNBOUND " + Path.GetFileName(folder));
            Console.WriteLine("PHASE8C8_GRID_RESTORED " + Path.GetFileName(restored));
        });

        try
        {
            AssertRemoveBindingIpc((window, vm, index) =>
            {
                var editor = OpenVsColumns(window, vm, "DataGrid1");
                Unbind(editor, index, "DataGrid1");
                ApplyBinding(editor);
            });
            Console.WriteLine("PASS Phase8C_VsHostRemoveBindingIpc");
            passed++;
        }
        catch (Exception ex) { Console.WriteLine("FAIL Phase8C_VsHostRemoveBindingIpc: " + ex); failed++; }

        Console.WriteLine($"Phase 8C.14 checks: {passed}/{passed + failed}");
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

        static bool Save(MainWindow window, string file)
        {
            var save = (Task<bool>)typeof(MainWindow).GetMethod("SaveAxamlDocumentToPathAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, new object[] { file })!;
            Pump(save);
            return save.GetAwaiter().GetResult();
        }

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

        static string AddDraft(DataGridColumnEditorWindow editor, string action, string owner = "Customers")
        {
            IEnumerable<string> Keys(DataGridColumnEditorWindow window) =>
                window.GetVisualDescendants().OfType<TextBox>().Select(AutomationProperties.GetAutomationId)
                    .OfType<string>().Where(k => k.StartsWith($"column/{owner}/") && k.EndsWith("/Header"))
                    .Select(k => k.Split('/')[2]);
            var before = Keys(editor).ToArray();
            Click(AddButton(editor, action, owner));
            return Keys(editor).Except(before).Single();
        }

        static TextBox Field(DataGridColumnEditorWindow editor, object index, string property, string owner = "Customers") =>
            editor.GetVisualDescendants().OfType<TextBox>().Single(b =>
                AutomationProperties.GetAutomationId(b) == $"column/{owner}/{index}/{property}");

        static Button MoveButton(DataGridColumnEditorWindow editor, object index, bool up) =>
            editor.GetVisualDescendants().OfType<Button>().Single(b =>
                AutomationProperties.GetAutomationId(b) == $"column/Customers/{index}/" + (up ? "MoveUp" : "MoveDown"));

        static Button AddButton(DataGridColumnEditorWindow editor, string action, string owner = "Customers") =>
            editor.GetVisualDescendants().OfType<Button>().Single(b =>
                AutomationProperties.GetAutomationId(b) == $"column/{owner}/{action}");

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
