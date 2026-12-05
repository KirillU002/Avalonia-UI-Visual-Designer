using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.DesignerSystem.Hosting;
using FormDesigner.DesignerSystem.NativePreview;
using FormDesigner.Services;
using FormDesigner.Views;
using SkiaSharp;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static int RunFunctionalParityChecks(string fixture, string results)
    {
        Directory.CreateDirectory(results);
        var fixtureContext = new ProjectAssemblyContext(
            Path.GetFullPath("smoke-tests/UniversalMetadata/FunctionalParityFixture/Fixture.FunctionalParity.csproj"),
            Path.Combine(Path.GetFullPath(fixture), "Fixture.FunctionalParity.dll"), "", "Fixture.FunctionalParity", "net8.0", "obj/project.assets.json");
        var catalog = ProjectAssemblyDiscovery.Discover(fixtureContext);
        var importer = new AxamlImportService();
        var vm = GridFirstVm();
        var passed = 0;
        var failed = 0;
        void Check(string name, Action test)
        {
            try { test(); passed++; Console.WriteLine("PASS " + name); }
            catch (Exception error) { failed++; Console.WriteLine("FAIL " + name + ": " + error); }
        }
        const string source = """
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:project="urn:occupied" x:Class="Phase7DVerification.MainWindow">
                <Canvas x:Name="Host"><!--keep--><TextBlock x:Name="Original" Text="original"/></Canvas>
            </Window>
            """;
        const string path = "Phase7D.axaml";
        void Open(string text) => vm.LoadAxamlImportedDocument(importer.Import(text, path, recognition: catalog), path);
        string Card(string name) => catalog.ProjectControls.Single(component => component.Identity.Name == name).Id;
        AxamlPatchResult Patch(string? buffer = null)
        {
            var patch = vm.CreateActiveAxamlPatch(buffer);
            RequireCapability(patch.CanApply, string.Join(" ", patch.Diagnostics.Select(item => item.Details)));
            return patch;
        }
        try
        {
            Check("atomic root declaration, conflict and exact Undo after ACK", () =>
            {
                Open(source);
                var card = vm.InsertAxamlControl(Card("CustomerCard"), null, 0, 0);
                RequireCapability(card != null, vm.StatusText);
                var inserted = Patch(source);
                var root = AxamlSyntaxDocument.Parse(inserted.PatchedText).Root;
                RequireCapability(root.GetAttributeValue("xmlns:project2") == "clr-namespace:Fixture.NativePreview;assembly=Fixture.NativePreview"
                    && inserted.Edits.Count == 2 && inserted.PatchedText.Contains("<project2:CustomerCard")
                    && !root.Children.SelectMany(SourceDescendants).Any(element => element.FindAttribute("xmlns:project2") != null), inserted.PatchedText);
                RequireCapability(vm.CreateActiveAxamlPatch(source + "\n").ExternalChangeDetected, "Stale buffer accepted");
                vm.MarkAxamlRoundTripSaved(path, inserted.PatchedText);
                vm.UndoCommand.Execute(null);
                var undo = Patch(inserted.PatchedText);
                RequireCapability(undo.PatchedText == source, undo.PatchedText);
                vm.MarkAxamlRoundTripSaved(path, undo.PatchedText);
                vm.RedoCommand.Execute(null);
                var redo = Patch(source);
                RequireCapability(redo.PatchedText == inserted.PatchedText, redo.PatchedText);
                File.WriteAllText(Path.Combine(results, "Original.axaml"), source);
                File.WriteAllText(Path.Combine(results, "MainWindow.axaml"), inserted.PatchedText);
            });
            Check("shared declaration survives until the last insertion is undone", () =>
            {
                Open(source);
                RequireCapability(vm.InsertAxamlControl(Card("CustomerCard"), null, 0, 0) != null, vm.StatusText);
                var first = Patch().PatchedText;
                vm.MarkAxamlRoundTripSaved(path, first);
                RequireCapability(vm.InsertAxamlControl(Card("AccountBadge"), null, 0, 0) != null, vm.StatusText);
                var second = Patch().PatchedText;
                RequireCapability(second.Contains("<project2:AccountBadge") && !second.Contains("xmlns:project3"), second);
                vm.MarkAxamlRoundTripSaved(path, second);
                vm.UndoCommand.Execute(null);
                var one = Patch().PatchedText;
                RequireCapability(one == first, one);
                vm.MarkAxamlRoundTripSaved(path, one);
                vm.UndoCommand.Execute(null);
                RequireCapability(Patch().PatchedText == source, Patch().PatchedText);
            });
            Check("standard names retain x:Name with a root directive prefix", () =>
            {
                const string noDirective = "<Window xmlns='https://github.com/avaloniaui'><Canvas/></Window>";
                Open(noDirective);
                RequireCapability(vm.InsertAxamlControl("TextBlock", null, 0, 0) != null, vm.StatusText);
                var patch = Patch();
                var root = AxamlSyntaxDocument.Parse(patch.PatchedText).Root;
                RequireCapability(root.GetAttributeValue("xmlns:x") == "http://schemas.microsoft.com/winfx/2006/xaml"
                    && patch.PatchedText.Contains("x:Name=\"TextBlock1\""), patch.PatchedText);
                vm.MarkAxamlRoundTripSaved(path, patch.PatchedText);
                vm.UndoCommand.Execute(null);
                RequireCapability(Patch().PatchedText == noDirective, Patch().PatchedText);
            });
            Check("existing using alias and local shadowing", () =>
            {
                var existing = source.Replace("xmlns:project=\"urn:occupied\"", "xmlns:project=\"using:Fixture.NativePreview\"");
                Open(existing);
                RequireCapability(vm.InsertAxamlControl(Card("CustomerCard"), null, 0, 0) != null, vm.StatusText);
                var patch = Patch();
                RequireCapability(patch.Edits.Count == 1 && patch.PatchedText.Contains("<project:CustomerCard"), patch.PatchedText);
                vm.MarkAxamlRoundTripSaved(path, patch.PatchedText);
                vm.UndoCommand.Execute(null);
                RequireCapability(Patch().PatchedText == existing, "Undo removed or changed a pre-existing namespace");

                var shadowed = existing.Replace("<Canvas x:Name=\"Host\">", "<Canvas x:Name=\"Host\" xmlns:project=\"urn:another\" >");
                Open(shadowed);
                RequireCapability(vm.InsertAxamlControl(Card("CustomerCard"), null, 0, 0) != null, vm.StatusText);
                RequireCapability(Patch().PatchedText.Contains("<project2:CustomerCard") &&
                    Patch().PatchedText.Contains("xmlns:project=\"urn:another\""), Patch().PatchedText);
            });
            Check("namespace insertion remains safe when ACK arrives after Undo", () =>
            {
                Open(source);
                RequireCapability(vm.InsertAxamlControl(Card("CustomerCard"), null, 0, 0) != null, vm.StatusText);
                var inserted = Patch();
                var snapshot = vm.ActiveSession.CurrentSnapshot;
                vm.UndoCommand.Execute(null);
                RequireCapability(Patch().PatchedText == source, "Working undo differs from original");
                vm.MarkAxamlRoundTripSaved(path, inserted.PatchedText, snapshot);
                RequireCapability(Patch(inserted.PatchedText).PatchedText == source, "Delayed ACK resurrected the inserted control");
            });
            Check("optional DataGrid package and column literals", () =>
            {
                vm.LoadAxamlImportedDocument(importer.Import(source, path), path);
                RequireCapability(vm.InsertAxamlControl("DataGrid", null, 0, 0) == null, "DataGrid allowed without dependency");
                Open(source);
                var grid = vm.InsertAxamlControl("DataGrid", null, 0, 0);
                RequireCapability(grid != null && Patch().PatchedText.Contains("<DataGrid "), vm.StatusText);

                var withColumns = source.Replace("<!--keep-->", """
                    <!--keep--><DataGrid x:Name="Table"><DataGrid.Columns>
                    <DataGridTextColumn Header='Old' Binding="{CompiledBinding Title}" Width="2*" CanUserSort="False"/>
                    <DataGridCheckBoxColumn Header="Flag"/>
                    <DataGridTemplateColumn Header="Template"><DataGridTemplateColumn.CellTemplate><DataTemplate><TextBlock Text="Keep"/></DataTemplate></DataGridTemplateColumn.CellTemplate></DataGridTemplateColumn>
                    </DataGrid.Columns></DataGrid>
                    """);
                Open(withColumns);
                var header = vm.StyleFields.Single(field => field.Id == "column/Table/0/Header");
                RequireCapability(vm.StyleFields.All(field => !field.Id.EndsWith("/Binding") && !field.Id.Contains("CellTemplate")), "An opaque binding or template became writable");
                vm.SaveSourceStyleValue(vm.ActiveDocumentId, header, "A & B");
                var touched = Patch();
                RequireCapability(touched.Edits.Count == 1 && touched.PatchedText == withColumns.Replace("Header='Old'", "Header='A &amp; B'"),
                    touched.PatchedText);
                vm.MarkAxamlRoundTripSaved(path, touched.PatchedText);
                var imported = importer.Import(touched.PatchedText, path, recognition: catalog);
                var gridRef = imported.RoundTripDocument.SourceMap.Controls.Single(control => control.Element.LocalName == "DataGrid");
                var live = (Avalonia.Controls.DataGrid)AxamlPhase4Projection.Create(gridRef, vm.Controls.Single(control => control.Name == "Table"))!;
                RequireCapability(live.Columns.Count == 3 && live.Columns[2] is Avalonia.Controls.DataGridTemplateColumn { CellTemplate: null }
                    && Equals(live.Columns[0].Header, "A & B") &&
                    live.Columns[0].Width.IsStar && !live.Columns[0].CanUserSort, "Incorrect native column projection");
                vm.UndoCommand.Execute(null);
                RequireCapability(Patch().PatchedText == withColumns, "Column undo changed the original file.");
            });
            foreach (var ownerType in new[] { "ComboBox", "ListBox", "TabControl", "TabStrip", "Menu", "TreeView" })
            {
                Check("literal Items adapter " + ownerType, () =>
                {
                    Open(source);
                    var owner = vm.InsertAxamlControl(ownerType, null, 0, 0);
                    RequireCapability(owner != null, vm.StatusText);
                    vm.SelectSingleControl(owner!);
                    var editor = vm.OpenCollectionEditor("Items");
                    RequireCapability(editor != null && editor.Add() && editor.Add() && editor.Move(-1), editor?.ValidationMessage ?? vm.StatusText);
                    var xml = Patch().PatchedText;
                    RequireCapability(xml.Contains("<!--keep-->") && xml.Split("<" + editor!.ItemKind).Length == 3, xml);
                    RequireCapability(editor!.Remove(), editor.ValidationMessage);
                    vm.CloseCollectionEditor(editor);
                    var binding = source.Replace("<!--keep-->", $"<{ownerType} Name='Bound' ItemsSource='{{Binding Items}}'/><!--keep-->");
                    Open(binding);
                    vm.SelectSingleControl(vm.Controls.Single(control => control.Name == "Bound"));
                    RequireCapability(vm.OpenCollectionEditor("Items") == null && !Patch().HasChanges, "Bound ItemsSource replaced");
                });
            }
            Check("native preview actions are visible for project controls and ask for consent", () =>
            {
                Open(source.Replace("<!--keep-->", """
                    <custom:ResourceCard xmlns:custom="clr-namespace:Fixture.FunctionalParity;assembly=Fixture.FunctionalParity" Name="Card" Width="196"/>
                    """));
                var host = new TestDesignerHostServices(true);
                var window = new MainWindow(host)
                {
                    DataContext = vm, ShowActivated = false, ShowInTaskbar = false, Position = new PixelPoint(-16000, -16000)
                };
                try
                {
                    window.Show();
                    var render = window.FindControl<Button>("RenderNativePreviewButton")!;
                    var reset = window.FindControl<Button>("ResetNativePreviewButton")!;
                    vm.SelectSingleControl(vm.Controls.Single(control => control.Name == "Original"));
                    Dispatcher.UIThread.RunJobs();
                    RequireCapability(!render.IsEffectivelyVisible && !reset.IsEffectivelyVisible, "Preview offered for a built-in control");
                    vm.SelectSingleControl(vm.Controls.Single(control => control.Name == "Card"));
                    Dispatcher.UIThread.RunJobs();
                    RequireCapability(render.IsEffectivelyVisible && !reset.IsEffectivelyVisible, "Native Preview controls are not in the visible Inspector");
                    host.Dialogs.NextResult = DesignerDialogResult.Cancelled;
                    render.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    RequireCapability(host.Dialogs.Requests.SingleOrDefault()?.Kind == DesignerDialogKind.Confirmation && !reset.IsEffectivelyVisible,
                        "Native Preview ran or granted access without consent");
                }
                finally { window.CloseForExternalHost(); }
            });
            Check("shared confirmation accepts only the consent action", () =>
            {
                var owner = new Window { ShowActivated = false, ShowInTaskbar = false, Position = new PixelPoint(-16000, -16000) };
                owner.Show();
                try
                {
                    var service = new StandaloneDesignerDialogService(() => owner);
                    var request = new DesignerDialogRequest(DesignerDialogKind.Confirmation, "Native Preview", "Run fixture code?",
                        fixtureContext.ProjectPath, "Allow fixture", "Cancel fixture");
                    void Verify(DesignerDialogResult expected, Action<Window, CancellationTokenSource> choose)
                    {
                        using var cancellation = new CancellationTokenSource();
                        var pending = service.ShowAsync(request, cancellation.Token);
                        var dialog = owner.OwnedWindows.Single();
                        dialog.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.A });
                        RequireCapability(!pending.IsCompleted, "A random key accepted the confirmation");
                        choose(dialog, cancellation);
                        Pump(pending);
                        RequireCapability(pending.Result == expected, "Unexpected confirmation result: " + pending.Result);
                    }
                    void Click(Window dialog, string label) => dialog.GetVisualDescendants().OfType<Button>()
                        .Single(button => Equals(button.Content, label) && button.IsEffectivelyVisible)
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                    Verify(DesignerDialogResult.Cancelled, (dialog, _) => dialog.Close());
                    Verify(DesignerDialogResult.Cancelled, (dialog, _) => dialog.RaiseEvent(
                        new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape }));
                    Verify(DesignerDialogResult.Cancelled, (_, cancellation) => cancellation.Cancel());
                    Verify(DesignerDialogResult.Cancelled, (dialog, _) => Click(dialog, "Cancel fixture"));
                    Verify(DesignerDialogResult.Accepted, (dialog, _) => Click(dialog, "Allow fixture"));
                }
                finally { owner.Close(); }
            });
            Check("universal preview of controls and application resources", () =>
            {
                void Frame(string name, bool dark, string? visual, SKColor? pixel = null, string? literals = null)
                {
                    var descriptor = catalog.ProjectControls.Single(component => component.Identity.Name == name);
                    var request = new NativePreviewRequest(NativePreviewClient.ProtocolVersion, Guid.NewGuid(), "phase7d", name,
                        fixtureContext, descriptor.Identity.AssemblyName, descriptor.Identity.FullName,
                        new NativePreviewValues(196, 88, CustomLiterals: literals), dark, ReadApplicationResources: true);
                    var output = NativePreviewClient.RenderAsync(request, CancellationToken.None).GetAwaiter().GetResult();
                    RequireCapability(output.Png is not null && output.TypeName == descriptor.Identity.FullName, output.Diagnostic);
                    using var bitmap = SKBitmap.Decode(output.Png);
                    RequireCapability(bitmap.Width == 196 && bitmap.Height == 88 && bitmap.Pixels.Any(point => point.Alpha != 0)
                        && (visual == null || output.VisualTypes.Contains(visual))
                        && (!pixel.HasValue || pixel.Value == bitmap.GetPixel(2, 2)), "Unexpected native frame: " + name + " " + bitmap.GetPixel(2, 2));
                    File.WriteAllBytes(Path.Combine(results, name + (dark ? "-dark" : "-light") + ".png"), output.Png!);
                }
                Frame("ResourceCard", false, "Avalonia.Controls.Image", SKColor.Parse("#F9C301"));
                Frame("ResourceCard", true, "Avalonia.Controls.TextBlock", SKColor.Parse("#7020B0"));
                Frame("StyledCard", false, "Avalonia.Controls.TextBlock", SKColors.Orange, """{"Fill":"Orange"}""");
                Frame("NativeTextBox", false, null);
                Frame("NativeContent", false, "Avalonia.Controls.TextBlock");
                Frame("NativePanel", false, "Avalonia.Controls.TextBlock", SKColors.CadetBlue);
                RequireCapability(!AppDomain.CurrentDomain.GetAssemblies().Any(assembly =>
                    assembly.GetName().Name?.StartsWith("Fixture.", StringComparison.Ordinal) == true), "Fixture loaded in Designer");
            });
            var compiledFragments = new List<string>();
            foreach (var type in new[] { "DataGrid", "Carousel", "ComboBox", "ItemsControl", "Menu", "TabControl", "TabStrip",
                         "TreeView", "Image", "AccessText", "DropDownButton", "ListBox", "SplitButton", "ScrollBar" })
            {
                Check("expanded structural operations " + type, () =>
                {
                    Open(source.Replace("<!--keep-->", "<Grid x:Name=\"Bucket\" /><!--keep-->"));
                    var target = vm.Controls.Single(control => control.Name == "Bucket");
                    var added = vm.InsertAxamlControl(type, null, 0, 0, index: 2);
                    RequireCapability(added != null, vm.StatusText);
                    var patch = Patch();
                    var syntax = AxamlSyntaxDocument.Parse(patch.PatchedText);
                    var element = SourceDescendants(syntax.Root).Single(node => node.GetAttributeValue("x:Name") == added!.Name);
                    RequireCapability(element.LocalName == type, "Wrong native tag " + element.LocalName);
                    compiledFragments.Add(patch.PatchedText.Substring(element.ElementSpan.Start, element.ElementSpan.Length));
                    RequireCapability(vm.ReorderAxamlControl(added!.Id, 0) && vm.ReparentAxamlControl(added.Id, target.Id, 0, 0)
                        && vm.RemoveAxamlControls(new[] { added.Id }), vm.StatusText);
                    vm.UndoCommand.Execute(null);
                    RequireCapability(vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[added.Id].ParentId == target.Id,
                        "Undo lost the destination");
                    vm.RedoCommand.Execute(null);
                    RequireCapability(!vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId.ContainsKey(added.Id)
                        && Patch().PatchedText.Contains("<!--keep-->"), "Redo changed unrelated XML");
                });
            }
            if (compiledFragments.Count == 14 && File.Exists(Path.Combine(results, "MainWindow.axaml")))
            {
                var testWindow = File.ReadAllText(Path.Combine(results, "MainWindow.axaml"));
                File.WriteAllText(Path.Combine(results, "AllInsertions.axaml"),
                    testWindow.Replace("</Canvas>", string.Join(Environment.NewLine, compiledFragments) + "</Canvas>"));
            }
        }
        finally { Dispose5AProfileVm(vm); }
        Console.WriteLine($"Phase 7D: {passed}/{passed + failed} passed.");
        return failed == 0 ? 0 : 1;
    }
}
