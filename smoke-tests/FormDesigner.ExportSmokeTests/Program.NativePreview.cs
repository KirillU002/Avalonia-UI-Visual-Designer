using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.DesignerSystem.NativePreview;
using SkiaSharp;
using System.Diagnostics;
using System.Text.Json;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static ProjectAssemblyContext NativePreviewFixtureContext(string fixture) => new(
        Path.GetFullPath("smoke-tests/UniversalMetadata/NativePreviewFixture/Fixture.NativePreview.csproj"),
        Path.Combine(Path.GetFullPath(fixture), "Fixture.NativePreview.dll"), "", "Fixture.NativePreview", "net8.0", "obj/project.assets.json");

    private static int ProfileNativePreview(string fixture, string output)
    {
        var fixtureContext = NativePreviewFixtureContext(fixture);
        var samples = new List<object>();
        using var host = Process.GetCurrentProcess();
        foreach (var count in new[] { 1, 10, 50 })
        {
            for (var index = 0; index < count; index++)
            {
                var request = new NativePreviewRequest(NativePreviewClient.ProtocolVersion, Guid.NewGuid(), "profile-document",
                    "card-" + index, fixtureContext, "Fixture.NativePreview", "Fixture.NativePreview.CustomerCard",
                    new NativePreviewValues(196, 88), false);
                var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                var gen0 = GC.CollectionCount(0);
                var gen1 = GC.CollectionCount(1);
                var gen2 = GC.CollectionCount(2);
                var start = Stopwatch.GetTimestamp();
                var pending = NativePreviewClient.RenderAsync(request, CancellationToken.None);
                var dispatchMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var result = pending.GetAwaiter().GetResult();
                var completionMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
                RequireCapability(result.Png != null, result.Diagnostic);
                host.Refresh();
                samples.Add(new { count, index, dispatchMs, completionMs, workerMs = result.RenderMilliseconds,
                    allocated, gen0 = GC.CollectionCount(0) - gen0, gen1 = GC.CollectionCount(1) - gen1,
                    gen2 = GC.CollectionCount(2) - gen2, pngBytes = result.Png!.Length,
                    hostPeakWorkingSet = host.PeakWorkingSet64, managedBytes = GC.GetTotalMemory(forceFullCollection: false) });
            }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(samples, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static int RunNativePreviewChecks(string fixture, string results)
    {
        Directory.CreateDirectory(results);
        fixture = Path.GetFullPath(fixture);
        var project = NativePreviewFixtureContext(fixture);
        var failed = 0;
        var passed = 0;
        var timings = new List<string> { "Type,Width,Height,Dark,ClientMs,WorkerMs,PngBytes" };
        void Check(string name, Action test)
        {
            try { test(); passed++; Console.WriteLine("PASS " + name); }
            catch (Exception error) { failed++; Console.WriteLine($"FAIL {name}: {error}"); }
        }
        NativePreviewResult Render(string type, bool dark = false, double width = 196, double height = 88,
            string assembly = "Fixture.NativePreview", ProjectAssemblyContext? context = null, TimeSpan? timeout = null,
            CancellationToken cancellation = default)
        {
            var request = new NativePreviewRequest(NativePreviewClient.ProtocolVersion, Guid.NewGuid(), "fixture-document",
                "fixture-control", context ?? project, assembly, type, new NativePreviewValues(width, height), dark);
            var start = Stopwatch.GetTimestamp();
            var result = NativePreviewClient.RenderAsync(request, cancellation, timeout).GetAwaiter().GetResult();
            timings.Add(FormattableString.Invariant($"{type},{width},{height},{dark},{Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2},{result.RenderMilliseconds:F2},{result.Png?.Length ?? 0}"));
            return result;
        }
        void InspectPng(NativePreviewResult result, string filename, int width, int height, SKColor? color = null)
        {
            RequireCapability(result.Png != null, result.Diagnostic);
            File.WriteAllBytes(Path.Combine(results, filename), result.Png!);
            using var png = SKBitmap.Decode(result.Png);
            RequireCapability(png != null && png.Width == width && png.Height == height, "Wrong native image dimensions");
            if (color.HasValue) RequireCapability(png!.GetPixel(2, 2) == color.Value, "Unexpected pixel: " + png!.GetPixel(2, 2));
            RequireCapability(png!.Pixels.Any(value => value.Alpha != 0), "Native image is fully transparent.");
        }

        Check("metadata-only discovery and unchanged source", () =>
        {
            var catalog = ProjectAssemblyDiscovery.Discover(project);
            var source = "<Window xmlns='https://github.com/avaloniaui' xmlns:c='using:Fixture.NativePreview'><Grid><c:CustomerCard Width='140'/></Grid></Window>";
            var imported = new AxamlImportService().Import(source, recognition: catalog);
            RequireCapability(catalog.ProjectControls.Count == 8 && imported.RoundTripDocument.SourceMap.Controls.Count == 2 &&
                imported.RoundTripDocument.OriginalText == source &&
                !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name?.StartsWith("Fixture.") == true),
                "Discovery loaded executable code or changed source.");
        });
        Check("compiled UserControl and light resources", () =>
        {
            var card = Render("Fixture.NativePreview.CustomerCard");
            RequireCapability(card.VisualTypes.Any(t => t == "Avalonia.Controls.TextBlock"), card.Diagnostic);
            InspectPng(card, "card-light.png", 196, 88, SKColor.Parse("#32A050"));
        });
        Check("dark resources and updated width", () =>
            InspectPng(Render("Fixture.NativePreview.CustomerCard", dark: true, width: 246), "card-dark.png", 246, 88, SKColor.Parse("#5738A0")));
        Check("native template, ControlTheme and TemplateBinding", () =>
        {
            var badge = Render("Fixture.NativePreview.AccountBadge");
            RequireCapability(badge.VisualTypes.Contains("Avalonia.Controls.TextBlock"), badge.Diagnostic);
            InspectPng(badge, "account-badge.png", 196, 88, SKColors.Coral);
        });
        Check("real LibraryButton from ProjectReference", () =>
        {
            var button = Render("Fixture.Shared.LibraryButton", assembly: "Fixture.Library");
            RequireCapability(button.TypeName == "Fixture.Shared.LibraryButton" && button.VisualTypes.Length > 0, button.Diagnostic);
            InspectPng(button, "library-button.png", 196, 88);
        });
        Check("constructor exception stays in worker", () =>
        {
            var error = Render("Fixture.NativePreview.ThrowingCard");
            RequireCapability(error.Png == null && error.Diagnostic.Contains("Fixture constructor failed"), error.Diagnostic);
        });
        Check("early worker exit and restart", () =>
        {
            RequireCapability(Render("Fixture.NativePreview.ExitingCard").Png == null, "Worker exit hid the error");
            InspectPng(Render("Fixture.NativePreview.CustomerCard"), "card-restart.png", 196, 88);
        });
        Check("worker timeout", () =>
        {
            var start = Stopwatch.GetTimestamp();
            var result = Render("Fixture.NativePreview.HangingCard", timeout: TimeSpan.FromSeconds(4));
            RequireCapability(result.Png == null && result.Diagnostic.Contains("Истекло")
                && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10), result.Diagnostic);
        });
        Check("cancel owned request and read project DLL exclusively", () =>
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                Render("Fixture.NativePreview.HangingCard", cancellation: cancel.Token);
                throw new InvalidOperationException("Request was expected to cancel.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            using var file = File.Open(project.TargetPath, FileMode.Open, FileAccess.Read, FileShare.None);
            RequireCapability(file.Length > 0, "Project DLL remained locked.");
        });
        Check("incompatible framework and missing DLL", () =>
        {
            var incompatible = Render("Fixture.NativePreview.CustomerCard", context: project with { TargetFramework = "net9.0" });
            var missing = Render("Fixture.NativePreview.CustomerCard", context: project with { TargetPath = Path.Combine(fixture, "missing.dll") });
            RequireCapability(incompatible.Png == null && incompatible.Diagnostic.Contains("net8.0")
                && missing.Png == null && missing.Diagnostic.Contains("не найдена"), missing.Diagnostic);
        });
        Check("missing ProjectReference stays in worker", () =>
        {
            var isolated = Path.Combine(results, "missing-reference");
            Directory.CreateDirectory(isolated);
            var dll = Path.Combine(isolated, "Fixture.NativePreview.dll");
            File.Copy(project.TargetPath, dll);
            File.Copy(Path.ChangeExtension(project.TargetPath, ".deps.json"), Path.ChangeExtension(dll, ".deps.json"));
            var result = Render("Fixture.NativePreview.NeedsLibraryCard", context: project with { TargetPath = dll });
            RequireCapability(result.Png == null && result.Diagnostic.Contains("Fixture.Library"), result.Diagnostic);
        });
        Check("fresh request renders rebuilt assembly at the same path", () =>
        {
            var output = Path.Combine(results, "rebuild");
            Directory.CreateDirectory(output);
            foreach (var name in new[] { "Fixture.NativePreview.dll", "Fixture.NativePreview.deps.json", "Fixture.Library.dll" })
                File.Copy(Path.Combine(fixture, name), Path.Combine(output, name));
            var dll = Path.Combine(output, "Fixture.NativePreview.dll");
            var selected = project with { TargetPath = dll };
            InspectPng(Render("Fixture.NativePreview.CustomerCard", context: selected), "card-before-rebuild.png", 196, 88, SKColor.Parse("#32A050"));
            var rebuilt = Path.Combine(Path.GetDirectoryName(fixture)!, "fixture-rebuilt", "Fixture.NativePreview.dll");
            File.Copy(rebuilt, dll, overwrite: true);
            InspectPng(Render("Fixture.NativePreview.CustomerCard", context: selected), "card-after-rebuild.png", 196, 88, SKColors.RoyalBlue);
        });
        Check("loaded ProjectReferences remain outside Designer process", () =>
            RequireCapability(!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name?.StartsWith("Fixture.") == true),
                "A fixture assembly was loaded in Designer."));
        File.WriteAllLines(Path.Combine(results, "worker-timings.csv"), timings);

        var vm = GridFirstVm();
        const string layout = """
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"><Grid Name="Root">
              <!--preserve--><StackPanel Name="Source"><TextBlock Name="Sibling" Text="{Binding Value}"/></StackPanel>
              <Canvas Name="Destination"/><Border Name="Empty"/><ContentControl Name="Occupied" Content="Reserved"/>
            </Grid></Window>
            """;
        try
        {
            var audit = new List<string> { "Id,Allowed,Result" };
            var insertedFragments = new List<string>();
            foreach (var descriptor in vm.Registry.GetControls())
            {
                var name = descriptor.TypeKey;
                var allowed = AxamlStructuralPolicy.CanInsertToolboxItem(name);
                audit.Add($"{name},{allowed},{(allowed ? "Candidate" : "Adapter review required")}");
                if (!allowed) continue;
                Check("structural insert " + name, () =>
                {
                    vm.LoadAxamlImportedDocument(new AxamlImportService().Import(layout));
                    var target = vm.Controls.Single(control => control.Name == "Source");
                    var added = vm.InsertAxamlControl(name, target.Id, 0, 0);
                    RequireCapability(added != null, vm.StatusText);
                    var patch = vm.CreateActiveAxamlPatch();
                    var reference = vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[added!.Id];
                    RequireCapability(patch.CanApply && patch.HasChanges && reference.ParentId == target.Id
                        && reference.Element.LocalName == (name == "Group" ? "Canvas" : name)
                        && patch.PatchedText.Contains("<!--preserve-->") && patch.PatchedText.Contains("{Binding Value}"),
                        string.Join(", ", patch.Diagnostics.Select(d => d.Details)));
                    var written = AxamlSyntaxDocument.Parse(patch.PatchedText);
                    var span = SourceDescendants(written.Root).Single(element =>
                        (element.GetAttributeValue("x:Name") ?? element.GetAttributeValue("Name")) == added.Name).ElementSpan;
                    insertedFragments.Add(patch.PatchedText.Substring(span.Start, span.Length));
                    audit[^1] = $"{name},True,Inserted";
                });
            }
            File.WriteAllLines(Path.Combine(results, "structural-audit.csv"), audit);
            File.WriteAllText(Path.Combine(results, "compiled-insertions.axaml"),
                "<Window xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" " +
                "x:Class=\"Phase7CVerification.MainWindow\"><ScrollViewer><StackPanel x:Name=\"Inserted\">\n" +
                string.Join("\n", insertedFragments) + "\n</StackPanel></ScrollViewer></Window>\n");
            Check("patch writer rejects two children for one slot", () =>
            {
                var source = layout.Replace("<Canvas Name=\"Destination\"/>",
                    "<Canvas Name=\"Destination\"><TextBlock Name=\"Another\"/></Canvas>");
                var imported = new AxamlImportService().Import(source);
                var border = imported.Document.Controls.Single(control => control.Name == "Empty");
                foreach (var control in imported.Document.Controls.Where(control => control.Name is "Sibling" or "Another"))
                    control.ParentId = border.Id;
                var patch = new AxamlPatchWriter().CreatePatch(imported.RoundTripDocument, imported.Document);
                RequireCapability(!patch.CanApply && patch.PatchedText == source, "A Border patch accepted two children.");
            });
            Check("single-child wrapper with a different namespace scope stays unchanged", () =>
            {
                var source = layout.Replace("<Border Name=\"Empty\"/>",
                    "<Border Name=\"Empty\"><a:Border.Child xmlns:a=\"https://github.com/avaloniaui\" xmlns=\"using:Unknown.Controls\"/></Border>");
                vm.LoadAxamlImportedDocument(new AxamlImportService().Import(source));
                var border = vm.Controls.Single(control => control.Name == "Empty");
                RequireCapability(vm.InsertAxamlControl("Ellipse", border.Id, 0, 0) == null &&
                    vm.ActiveAxamlSourceDocument!.OriginalText == source, "Insertion changed the XML under a different namespace scope.");
            });
            Check("single-child occupancy, reorder, reparent, remove and undo", () =>
            {
                vm.LoadAxamlImportedDocument(new AxamlImportService().Import(layout));
                var stack = vm.Controls.Single(control => control.Name == "Source");
                var canvas = vm.Controls.Single(control => control.Name == "Destination");
                var empty = vm.Controls.Single(control => control.Name == "Empty");
                var occupied = vm.Controls.Single(control => control.Name == "Occupied");
                RequireCapability(vm.InsertAxamlControl("Ellipse", occupied.Id, 0, 0) == null, "Replaced literal Content");
                var ellipse = vm.InsertAxamlControl("Ellipse", stack.Id, 0, 0, index: 1);
                RequireCapability(ellipse != null && vm.ReorderAxamlControl(ellipse.Id, 0), vm.StatusText);
                RequireCapability(vm.ReparentAxamlControl(ellipse!.Id, canvas.Id, 24, 35), vm.StatusText);
                RequireCapability(vm.CreateActiveAxamlPatch().PatchedText.Contains("Canvas.Left="), "Missing Canvas placement.");
                RequireCapability(vm.ReparentAxamlControl(ellipse.Id, empty.Id, 0, 0)
                    && vm.InsertAxamlControl("TextBlock", empty.Id, 0, 0) == null, vm.StatusText);
                RequireCapability(vm.RemoveAxamlControls(new[] { ellipse.Id }), vm.StatusText);
                vm.UndoCommand.Execute(null);
                RequireCapability(vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[ellipse.Id].ParentId == empty.Id, "Undo lost ParentId");
            });
        }
        finally { Dispose5AProfileVm(vm); }
        Console.WriteLine($"Phase 7C: {passed}/{passed + failed} passed.");
        return failed == 0 ? 0 : 1;
    }
}
