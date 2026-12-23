using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaDesigner.Host.Protocol;
using AvaloniaDesigner.VsHost;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.DesignerSystem.Metadata;
using FormDesigner.ViewModels;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static void AssertSharedGridIpc(string projectFolder, string original,
        Action<VsHostWindow, MainWindowViewModel, string> configure, Action<string> save)
    {
        const string document = "shared-grid-rows", left = "LeftGrid", right = "RightGrid";
        var project = Path.GetFullPath(projectFolder);
        var buffer = CreateVsHostOpenDocumentPayload(original, 1);
        buffer.FilePath = Path.Combine(project, "MainWindow.axaml");
        buffer.ProjectPath = Path.Combine(project, "Phase8C14.csproj");
        buffer.ProjectName = "Phase8C14";
        buffer.TargetFramework = "net8.0";
        buffer.ProjectContext = new ProjectContextPayload
        {
            AssemblyName = buffer.ProjectName, Configuration = "Release",
            TargetPath = Path.Combine(project, "bin", "Release", buffer.TargetFramework, "Phase8C14.dll"),
            AssetsFile = "obj/project.assets.json"
        };

        var vm = GridFirstVm();
        var window = new VsHostWindow(new TestDesignerHostServices()) { DataContext = vm, ShowActivated = false, ShowInTaskbar = false };
        var pipe = $"{DesignerHostProtocol.PipePrefix}.sharedrows.{Guid.NewGuid():N}";
        using var bridge = new VsHostBridge(vm, window, pipe);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        Task? applying = null;
        window.ApplyRequested += (_, _) => applying = bridge.ApplyAsync();
        try
        {
            window.Show();
            bridge.Start();
            Pump(Task.Run(Exercise));
        }
        finally
        {
            window.CloseForBridgeShutdown();
            Dispose5AProfileVm(vm);
        }

        async Task Exercise()
        {
            var token = cancel.Token;
            using var client = NamedPipeProtocolConnection.CreateClient(pipe);
            await client.ConnectAsync(token);
            using var connection = new NamedPipeProtocolConnection(client);
            Barrier();
            Request4F(connection, DesignerHostMessageTypes.OpenDocument, document, buffer, token, DesignerHostMessageTypes.DocumentOpened);
            var owners = await Dispatcher.UIThread.InvokeAsync(() => new[] { left, right }.ToDictionary(name => name, name => Named4C(vm, name).Id));
            var bindingIds = new Dictionary<string, string[]>();

            // The first reply belongs to a snapshot in which RightGrid was still empty.
            var leftOnly = await Configure(left);
            var first = await Send(left, leftOnly);
            var both = await Configure(right);
            await Accept(first, both);
            var second = await Send(right, both);
            await Ack(first.Id, first.Text, buffer.Version + 1);
            await Dispatcher.UIThread.InvokeAsync(() => CheckProjection(both, right));
            await Accept(second, both);

            foreach (var (redo, expected) in new[] { (false, leftOnly), (true, both) })
            {
                await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm, redo));
                await Accept(await Send(right, expected), expected);
            }
            save(buffer.Text);

            // A concurrent edit of the other grid invalidates even a correctly
            // checksummed reply. Neither a late success nor Apply may replay it.
            await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm));
            var pending = await Send(right, leftOnly);
            var header = Grid(pending.Text, left).Children.Single(c => c.LocalName == "DataGrid.Columns")
                .Children.First().FindAttribute("Header")!.ValueSpan;
            var external = pending.Text.Remove(header.Start, header.Length).Insert(header.Start, "External");
            await Ack(pending.Id, external, buffer.Version + 1);
            await Ack(pending.Id, pending.Text, buffer.Version + 2);
            await Dispatcher.UIThread.InvokeAsync(bridge.ApplyAsync);
            Barrier();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                CheckProjection(leftOnly, right);
                RequireCapability(vm.CreateActiveAxamlPatch(external) is
                    { CanApply: false, ExternalChangeDetected: true, Edits.Count: 0 },
                    "A conflicting ACK allowed the right grid to overwrite an external left grid edit.");
            });

            void Barrier() => Request4F(connection, DesignerHostMessageTypes.Hello, document, new HelloPayload(), token,
                DesignerHostMessageTypes.HelloAck);

            static AxamlElementSyntax Grid(string text, string name) =>
                AxamlImportStructureReport.Descendants(AxamlSyntaxDocument.Parse(text).Root)
                    .Single(e => e.LocalName == "DataGrid" && e.GetAttributeValue("x:Name") == name);

            async Task<string> Configure(string name) => await Dispatcher.UIThread.InvokeAsync(() =>
            {
                configure(window, vm, name);
                bindingIds.Add(name, vm.ActiveAxamlSourceDocument!.StyleCatalog.Fields
                    .Where(f => f.DataGridOwner == name && f.Property == "Binding").Select(f => f.Id).ToArray());
                return Text4C(vm);
            });

            void CheckProjection(string expected, string selected)
            {
                var patch = vm.CreateActiveAxamlPatch(buffer.Text);
                var source = vm.ActiveAxamlSourceDocument!;
                var dirty = expected != buffer.Text;
                RequireCapability(patch.CanApply && patch.PatchedText == expected && patch.HasChanges == dirty &&
                    vm.HasUnsavedChanges == dirty && source.OriginalText == expected && expected.Contains("<!-- KEEP -->") &&
                    vm.SelectedControl?.Id == owners[selected] && vm.SelectedControlIds.SequenceEqual([owners[selected]]),
                    $"Incorrect shared grid selection, document or pending state at version {buffer.Version}. {vm.StatusText}");
                foreach (var (name, id) in owners)
                {
                    var grid = source.SourceMap.ByControlId[id].Element;
                    var fields = source.StyleCatalog.Fields.Where(f => f.DataGridOwner == name && f.Property == "Binding").ToArray();
                    var slot = grid.Children.SingleOrDefault(c => c.LocalName == "DataGrid.Columns");
                    RequireCapability(Named4C(vm, name).Id == id && grid.ElementSpan == Grid(expected, name).ElementSpan,
                        $"Source map or ID migrated from {name}.");
                    if (name == right && expected == leftOnly)
                    {
                        RequireCapability(grid.FindAttribute("ItemsSource") == null && slot == null && fields.Length == 0,
                            "The second grid retained the first grid's source or columns.");
                        continue;
                    }
                    string[] paths = name == left ? ["Approved", "Title"] : ["Approved", "Caption", "Title"];
                    RequireCapability(grid.GetAttributeValue("ItemsSource") == "{Binding Path=Rows}" &&
                        slot?.Children.Count == paths.Length && fields.Length == paths.Length &&
                        fields.Select(f => f.Id).SequenceEqual(bindingIds[name]) && bindingIds[name].Distinct().Count() == paths.Length,
                        $"Incorrect source, count or column identities for {name}.");
                    for (var i = 0; i < paths.Length; i++)
                    {
                        var column = slot!.Children[i];
                        var field = fields[i];
                        var path = paths[i];
                        RequireCapability(field.Id.StartsWith($"column/{name}/", StringComparison.Ordinal) &&
                            field.Span == column.FindAttribute("Binding")?.ValueSpan &&
                            expected.Substring(field.Span.Start, field.Span.Length) == field.Value &&
                            column.LocalName == (path == "Approved" ? "DataGridCheckBoxColumn" : "DataGridTextColumn") &&
                            column.GetAttributeValue("Header") == path && column.GetAttributeValue("IsReadOnly") == (path == "Caption" ? "True" : null) &&
                            PropertyExpressions.TryParseBinding(field.Value, out var expression) && expression.Path == path &&
                            expression.Mode == (path == "Caption" ? "OneWay" : "TwoWay"),
                            $"Incorrect column projection for {name}.{path} at version {buffer.Version}.");
                    }
                }
            }

            async Task<(string Id, string Text)> Send(string target, string expected)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    CheckProjection(expected, target);
                    var button = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Применить изменения"));
                    RequireCapability(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, "VsHost Apply is unavailable.");
                    applying = null;
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
                var send = applying ?? throw new InvalidOperationException("The VsHost Apply button was not connected.");
                var message = (await connection.ReceiveAsync(token))!;
                await send;
                RequireCapability(message.MessageType == DesignerHostMessageTypes.ApplyDesignerPatch &&
                    message.DocumentId == document && message.RequestId.Length > 0, "Missing or misdirected grid patch.");
                var payload = connection.GetPayload<ApplyDesignerPatchPayload>(message)!;
                RequireCapability(DesignerHostPatchGuard.Matches(buffer, payload) && payload.Edits.Count > 0,
                    "The grid patch did not use the acknowledged version and checksum.");
                var scope = Grid(buffer.Text, target).ElementSpan;
                var patched = buffer.Text;
                foreach (var change in AvaloniaDesigner.VSIX.VsTextPatch.Validate(buffer.Text, payload.Edits))
                {
                    RequireCapability(change.Start >= scope.Start && change.Start + change.Length <= scope.End,
                        $"A patch for {target} touched unrelated AXAML.");
                    patched = patched.Remove(change.Start, change.Length).Insert(change.Start, change.NewText);
                }
                RequireCapability(patched == expected, $"Unexpected AXAML after editing {target}.");
                return (message.RequestId, patched);
            }

            async Task Ack(string id, string text, long version)
            {
                await connection.SendAsync(DesignerHostMessageTypes.PatchApplied, id, document,
                    new PatchAppliedPayload { Version = version, Text = text, Checksum = DesignerHostProtocol.ComputeChecksum(text) }, token);
                Barrier();
            }

            async Task Accept((string Id, string Text) request, string live)
            {
                buffer.Text = request.Text;
                buffer.Checksum = DesignerHostProtocol.ComputeChecksum(buffer.Text);
                await Ack(request.Id, request.Text, ++buffer.Version);
                await Dispatcher.UIThread.InvokeAsync(() => CheckProjection(live, right));
            }
        }
    }
}
