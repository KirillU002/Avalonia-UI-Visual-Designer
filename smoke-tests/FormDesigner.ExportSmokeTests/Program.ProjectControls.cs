using Avalonia.Controls;
using AvaloniaDesigner.Host.Protocol;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using System.Diagnostics;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static int RunProjectControlChecks(string fixture, string results)
    {
        Directory.CreateDirectory(results);
        fixture = Path.GetFullPath(fixture);
        var target = Path.Combine(fixture, "Fixture.Application.dll");
        var dependency = Path.Combine(fixture, "Fixture.Library.dll");
        var context = new ProjectAssemblyContext(
            Path.GetFullPath("smoke-tests/UniversalMetadata/ProjectContextFixture/Application/Fixture.Application.csproj"),
            target, "", "Fixture.Application", "net8.0", "obj/project.assets.json");
        const string source = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:controls="clr-namespace:Fixture.Shared"
                    xmlns:project="urn:occupied">
                <Grid Name="Root" RowDefinitions="*,*">
                    <!-- keep this comment exactly -->
                    <controls:CustomerCard Name="Original" Width="140" CustomerName="{Binding Name}">
                        <TextBlock Text="Preserved child"/>
                    </controls:CustomerCard>
                </Grid>
            </Window>
            """;
        var catalog = ProjectAssemblyDiscovery.Discover(context);
        var importer = new AxamlImportService();
        var vm = GridFirstVm();
        var passed = 0;
        var failed = 0;
        void Check(string name, Action action)
        {
            try { action(); passed++; Console.WriteLine("PASS " + name); }
            catch (Exception error) { failed++; Console.WriteLine($"FAIL {name}: {error}"); }
        }

        try
        {
            var cards = catalog.ProjectControls;
            ProjectControlDescriptor Card(string name) => cards.Single(c => c.Identity.Name == name);
            Check("evaluated target and project reference", () =>
            {
                RequireCapability(Card("CustomerCard").Source == ComponentAssemblySource.Project &&
                    Card("LibraryButton").Source == ComponentAssemblySource.ProjectReference,
                    string.Join(Environment.NewLine, catalog.Diagnostics));
                RequireCapability(ProjectAssemblyDiscovery.Discover(context with { TargetPath = "", OutputPath = fixture })
                    .ProjectControls.Count == cards.Count, "Evaluated OutputPath fallback");
            });
            Check("missing and mismatched build", () =>
            {
                var missing = ProjectAssemblyDiscovery.Discover(context with { TargetPath = "", OutputPath = "" });
                var mismatched = ProjectAssemblyDiscovery.Discover(context with { AssemblyName = "Wrong" });
                var staleFramework = ProjectAssemblyDiscovery.Discover(context with { TargetFramework = "net9.0" });
                RequireCapability(missing.ProjectControls.Count == 0 && missing.Diagnostics.Any() &&
                    mismatched.ProjectControls.Count == 0 && mismatched.Diagnostics.Any() &&
                    staleFramework.ProjectControls.Count == 0 && staleFramework.Diagnostics.Any(), "Missing diagnostic or stale controls");
            });
            Check("classify UserControl and framework ancestors", () =>
            {
                RequireCapability(Card("CustomerCard") is { Kind: "UserControl", CanInsert: true } &&
                    Card("CustomButton") is { Kind: "ContentControl", CanInsert: true } &&
                    Card("CustomPanel") is { Kind: "Panel", CanInsert: true } &&
                    Card("CustomTemplatedControl").Kind == "TemplatedControl" &&
                    Card("CustomWindow") is { Kind: "Window", CanInsert: false }, "Incorrect inheritance classification");
            });
            Check("filter abstract, generic, internal and non-controls", () =>
            {
                RequireCapability(cards.All(card => card.Identity.Name is not ("ViewModel" or "InternalControl" or "AbstractControl" or "GenericControl`1"))
                    && !Card("NeedsArguments").CanInsert, "Invalid Toolbox candidate or constructor capability");
            });
            Check("namespace resolution and ambiguous short name", () =>
            {
                RequireCapability(catalog.Resolve("using:Fixture.Shared", "Twin") == null &&
                    catalog.Resolve("clr-namespace:Fixture.Shared", "Twin")?.AssemblyName == "Fixture.Application" &&
                    catalog.Resolve("clr-namespace:Fixture.Shared;assembly=Fixture.Library", "Twin")?.AssemblyName == "Fixture.Library" &&
                    catalog.Resolve("urn:phase7b:library", "LibraryButton")?.AssemblyName == "Fixture.Library", "Namespace resolved incorrectly");
            });
            Check("resolve root x:Class with an arbitrary prefix", () =>
            {
                var input = importer.Import("<UserControl xmlns='https://github.com/avaloniaui' xmlns:code='http://schemas.microsoft.com/winfx/2006/xaml' code:Class='Fixture.Shared.CustomerCard'><Grid/></UserControl>",
                    recognition: catalog);
                RequireCapability(catalog.ResolveRootClass(input.RoundTripDocument.Syntax.Root)?.Id == Card("CustomerCard").Id
                    && input.Document.Controls.Count == 1, "x:Class changed the native projection or was ignored");
            });
            Check("read inherited CLR and StyledProperty without loading DLLs", () =>
            {
                var properties = catalog.GetProperties(Card("CustomButton").Identity).ToArray();
                RequireCapability(properties.Any(p => p.StartsWith("DisplayText · ", StringComparison.Ordinal)) &&
                    properties.Any(p => p.StartsWith("DisplayTextProperty · Avalonia.StyledProperty", StringComparison.Ordinal)) &&
                    properties.Any(p => p.StartsWith("Width · ", StringComparison.Ordinal)), "Missing inherited property metadata");
                RequireCapability(!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name?.StartsWith("Fixture.") == true),
                    "A fixture assembly was loaded for execution");
            });
            var imported = importer.Import(source, recognition: catalog);
            vm.LoadAxamlImportedDocument(imported);
            var root = vm.Controls.Single(c => c.Name == "Root");
            var original = vm.Controls.Single(c => c.Name == "Original");
            Check("dynamic Toolbox and search retain built-in registry", () =>
            {
                var items = vm.ToolboxGroups.SelectMany(group => group.Items).ToArray();
                RequireCapability(items.Any(item => item.Type == Card("CustomerCard").Id) &&
                    items.Any(item => item.Type == "Button") && items.All(item => item.Type != Card("CustomWindow").Id), "Incorrect cards");
                vm.ToolboxSearchText = "Fixture.Library";
                RequireCapability(vm.ToolboxGroups.SelectMany(group => group.Items).Any(item => item.Type == Card("LibraryButton").Id), "Search by assembly");
                vm.ToolboxSearchText = "";
            });
            Check("Inspector, source identity and safe placeholder", () =>
            {
                vm.SelectSingleControl(original);
                var doc = vm.ActiveAxamlSourceDocument!;
                var reference = doc.SourceMap.ByControlId[original.Id];
                var view = AxamlLayoutProjection.CreateNativeTree(doc, vm.Controls).Controls[original.Id];
                RequireCapability(reference.ProjectComponent?.Id == Card("CustomerCard").Id &&
                    view is Border { Child: TextBlock { Text: "Метаданные · CustomerCard" } } &&
                    vm.PropertyGridCategories.SelectMany(g => g.Rows).Any(r => r.Label == "CustomerName" && r.IsReadOnly) &&
                    vm.CanEditAxamlProperty(original, "Width") && !vm.CanEditAxamlProperty(original, "Text") &&
                    !doc.Recognition.Inspect(doc, reference.Element, vm.Registry).Previewable, "Project inspection boundary");
            });
            Check("layout literal patch and binding preservation", () =>
            {
                original.Width = 155;
                var patch = vm.CreateActiveAxamlPatch();
                RequireCapability(patch.CanApply && patch.PatchedText == source.Replace("Width=\"140\"", "Width=\"155\"", StringComparison.Ordinal),
                    string.Join(", ", patch.Diagnostics.Select(d => d.Details)));
                original.Width = 140;
            });
            Check("export rejects unsupported project dependency before publication", () =>
            {
                var zip = Path.Combine(results, "must-not-be-published.zip");
                try
                {
                    vm.ExportCurrentResultAsZipAsync(zip).GetAwaiter().GetResult();
                    throw new Exception("Export unexpectedly accepted the project component");
                }
                catch (InvalidOperationException error)
                {
                    RequireCapability(error.Message.Contains("Fixture.Application", StringComparison.Ordinal) && !File.Exists(zip), error.Message);
                }
            });
            Check("custom insertion, prefix reuse and Undo/Redo", () =>
            {
                var inserted = vm.InsertAxamlControl(Card("CustomerCard").Id, root.Id, 0, 0);
                RequireCapability(inserted != null, vm.StatusText);
                var patch = vm.CreateActiveAxamlPatch();
                RequireCapability(patch.CanApply && patch.PatchedText.Contains("<controls:CustomerCard Grid.", StringComparison.Ordinal) &&
                    patch.PatchedText.Contains("CustomerName=\"{Binding Name}\"", StringComparison.Ordinal) &&
                    patch.PatchedText.Contains("<!-- keep this comment exactly -->", StringComparison.Ordinal), patch.PatchedText);
                vm.UndoCommand.Execute(null);
                RequireCapability(vm.CreateActiveAxamlPatch().PatchedText == source, "Undo differs from source");
                vm.RedoCommand.Execute(null);
                RequireCapability(vm.CreateActiveAxamlPatch().PatchedText == patch.PatchedText, "Redo differs from structural patch");
            });
            Check("qualified new prefix does not replace existing declaration", () =>
            {
                var inserted = vm.InsertAxamlControl(Card("LibraryButton").Id, root.Id, 0, 0);
                RequireCapability(inserted != null, vm.StatusText);
                var patch = vm.CreateActiveAxamlPatch();
                RequireCapability(patch.CanApply && patch.PatchedText.Contains("<project2:LibraryButton", StringComparison.Ordinal)
                    && AxamlSyntaxDocument.Parse(patch.PatchedText).Root.GetAttributeValue("xmlns:project2") == "clr-namespace:Fixture.Shared;assembly=Fixture.Library"
                    && patch.PatchedText.Contains("xmlns:project=\"urn:occupied\"", StringComparison.Ordinal), patch.PatchedText);
            });
            Check("standard expansion and project isolation", () =>
            {
                foreach (var type in new[] { "WrapPanel", "UniformGrid", "Label", "ToggleButton", "Separator" })
                    RequireCapability(vm.InsertAxamlControl(type, root.Id, 0, 0) != null, type + ": " + vm.StatusText);
                RequireCapability(vm.CreateActiveAxamlPatch().CanApply, "Standard controls patch");
                vm.LoadAxamlImportedDocument(importer.Import("<Window xmlns='https://github.com/avaloniaui'><Grid/></Window>"));
                RequireCapability(vm.ToolboxGroups.SelectMany(g => g.Items).All(i => !i.Type.StartsWith("project-ui:", StringComparison.Ordinal))
                    && !vm.CanInsertAxamlToolboxItem(Card("CustomerCard").Id), "Scope leaked to another document");
            });
            Check("manual DLL metadata and file lock", () =>
            {
                var manual = new AxamlTypeRecognition();
                manual.InspectAssembly(dependency);
                RequireCapability(manual.ProjectControls.Any(c => c.Identity.Name == "LibraryButton" && !c.CanInsert), "Manual discovery");
                using (File.Open(dependency, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                RequireCapability(manual.RemoveImportedAssembly(dependency) && manual.ProjectControls.Count == 0, "Manual removal did not invalidate cache");
            });
            Check("NuGet control from exact resolved package asset", () =>
            {
                var repo = FindRepositoryRoot();
                var output = Path.Combine(repo, "bin", "Release", "net8.0");
                var staged = Path.Combine(results, "package-context");
                Directory.CreateDirectory(staged);
                foreach (var name in new[] { "FormDesigner.dll", "FormDesigner.deps.json" })
                    File.Copy(Path.Combine(output, name), Path.Combine(staged, name));
                var package = ProjectAssemblyDiscovery.Discover(new ProjectAssemblyContext(
                    Path.Combine(repo, "FormDesigner.csproj"), Path.Combine(staged, "FormDesigner.dll"),
                    "", "FormDesigner", "net8.0", "obj/project.assets.json"));
                RequireCapability(package.ProjectControls.Any(c => c.Identity.AssemblyName == "Avalonia.Svg.Skia"
                    && c.Source == ComponentAssemblySource.Package && !c.CanInsert), string.Join(Environment.NewLine, package.Diagnostics));
            });
            Check("v1 project context, document switch and stale snapshot", () =>
            {
                using var bridge = new Bridge4FFixture();
                var open = CreateVsHostOpenDocumentPayload(source, 1);
                open.ProjectPath = context.ProjectPath;
                open.TargetFramework = context.TargetFramework;
                open.ProjectContext = new ProjectContextPayload { TargetPath = context.TargetPath,
                    AssemblyName = context.AssemblyName, AssetsFile = context.AssetsFile };
                var response = bridge.Send(DesignerHostMessageTypes.OpenDocument, "project-phase7b", open);
                RequireCapability(response?.MessageType == DesignerHostMessageTypes.DocumentOpened &&
                    bridge.Vm.ActiveAxamlSourceDocument!.Recognition.ProjectControls.Count == cards.Count,
                    $"Context lost from IPC: {response?.MessageType}; {response?.Payload}");
                var selectedRoot = bridge.Vm.Controls.Single(c => c.Name == "Root");
                RequireCapability(bridge.Vm.InsertAxamlControl(Card("CustomerCard").Id, selectedRoot.Id, 0, 0) != null, bridge.Vm.StatusText);
                var patch = bridge.Vm.CreateActiveAxamlPatch(open.Text);
                RequireCapability(patch.CanApply && patch.HasChanges, "Host did not generate custom patch");
                var apply = bridge.Apply();
                var payload = bridge.Payload<ApplyDesignerPatchPayload>(apply);
                RequireCapability(apply.MessageType == DesignerHostMessageTypes.ApplyDesignerPatch &&
                    payload != null && DesignerHostPatchGuard.Matches(open, payload), "Host did not send guarded edits");
                bridge.Send(DesignerHostMessageTypes.PatchApplied, apply.DocumentId,
                    new PatchAppliedPayload { Version = 2, Checksum = DesignerHostProtocol.ComputeChecksum(patch.PatchedText), Text = patch.PatchedText },
                    responseExpected: false, requestId: apply.RequestId);
                RequireCapability(!bridge.Vm.CreateActiveAxamlPatch(patch.PatchedText).HasChanges, "Project type lost during ACK rebase");
                var stale = bridge.Send(DesignerHostMessageTypes.OpenDocument, "project-phase7b", open);
                RequireCapability(stale?.MessageType == DesignerHostMessageTypes.Error, "Stale source replaced active context");
                var loose = bridge.Open("loose-phase7b", "<Window xmlns='https://github.com/avaloniaui'><Grid/></Window>", 3);
                RequireCapability(loose.MessageType == DesignerHostMessageTypes.DocumentOpened &&
                    bridge.Vm.ActiveAxamlSourceDocument!.Recognition.ProjectControls.Count == 0, "Old project context leaked through IPC");
            });

            var samples = new List<(double Milliseconds, long Bytes)>();
            for (var index = 0; index < 35; index++)
            {
                var start = Stopwatch.GetTimestamp();
                var bytes = GC.GetAllocatedBytesForCurrentThread();
                var snapshot = ProjectAssemblyDiscovery.Discover(context);
                _ = snapshot.ProjectControls.Count;
                if (index >= 5) samples.Add((Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - bytes));
            }
            var timings = samples.Select(s => s.Milliseconds).Order().ToArray();
            var report = $"Project fixture: {cards.Count} types; {samples.Count} scans; median {timings[15]:F2} ms; p95 {timings[28]:F2} ms; mean allocations {samples.Average(s => s.Bytes):F0} B";
            File.WriteAllText(Path.Combine(results, "discovery-performance.txt"), report);
            Console.WriteLine(report);
        }
        finally { Dispose5AProfileVm(vm); }
        Console.WriteLine($"Phase 7B: {passed}/{passed + failed} passed.");
        return failed == 0 ? 0 : 1;
    }
}
