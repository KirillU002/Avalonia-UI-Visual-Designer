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
    private static void AssertGridItemsSourceIpc(string projectFolder, Action<VsHostWindow, MainWindowViewModel> configure,
        Action<string> save, string projectName = "Phase8C10")
    {
        const string document = "insert-grid-and-bind";
        const string sourceAttribute = " ItemsSource=\"{Binding Path=Rows}\"";
        (string Path, Type FieldType, bool ReadOnly)[] expectedColumns = projectName switch
        {
            "Phase8C10" => [("Title", typeof(string), false), ("Approved", typeof(bool), false)],
            "Phase8C12" => [
                ("Active", typeof(bool), true), ("Approved", typeof(bool), false),
                ("Caption", typeof(string), true), ("Title", typeof(string), false)
            ],
            "Phase8C13" => [
                ("Approved", typeof(bool), false), ("Optional", typeof(bool?), false),
                ("ReadOnlyFlag", typeof(bool?), true), ("Title", typeof(string), false)
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(projectName))
        };
        var original = $"""
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:{projectName}" x:Class="{projectName}.MainWindow" x:DataType="local:ScreenModel"
                    Width="640" Height="360">
              <Canvas Name="Host"><!-- KEEP --></Canvas>
            </Window>
            """.ReplaceLineEndings("\r\n");
        var project = Path.GetFullPath(projectFolder);
        var buffer = CreateVsHostOpenDocumentPayload(original, 1);
        buffer.FilePath = Path.Combine(project, "MainWindow.axaml");
        buffer.ProjectPath = Path.Combine(project, projectName + ".csproj");
        buffer.ProjectName = projectName;
        buffer.TargetFramework = "net8.0";
        buffer.ProjectContext = new ProjectContextPayload
        {
            AssemblyName = buffer.ProjectName, Configuration = "Release",
            TargetPath = Path.Combine(project, "bin", "Release", buffer.TargetFramework, projectName + ".dll"),
            AssetsFile = "obj/project.assets.json"
        };
        var vm = GridFirstVm();
        var window = new VsHostWindow(new TestDesignerHostServices()) { DataContext = vm, ShowActivated = false, ShowInTaskbar = false };
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var pipe = $"{DesignerHostProtocol.PipePrefix}.griditems.{Guid.NewGuid():N}";
        using var bridge = new VsHostBridge(vm, window, pipe);
        Task? applying = null;
        window.ApplyRequested += (_, _) => applying = bridge.ApplyAsync();
        var loaded = 0;
        void ObserveLoad(object? sender, AssemblyLoadEventArgs e)
        {
            if (e.LoadedAssembly.GetName().Name == buffer.ProjectName) Interlocked.Exchange(ref loaded, 1);
        }
        AppDomain.CurrentDomain.AssemblyLoad += ObserveLoad;
        try
        {
            RequireCapability(!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == buffer.ProjectName),
                "The collection picker test requires an unloaded project assembly.");
            window.Show();
            bridge.Start();
            Pump(Task.Run(Exercise));
            RequireCapability(Volatile.Read(ref loaded) == 0, "The collection picker loaded the ViewModel assembly.");
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyLoad -= ObserveLoad;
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
            var (ownerId, bindingIds, stateFields, complete, inserted) = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var (bare, droppedId) = DropVsGrid(window, vm);
                configure(window, vm);
                var id = Named4C(vm, "DataGrid1").Id;
                var text = Text4C(vm);
                var source = vm.ActiveAxamlSourceDocument!;
                var grid = source.SourceMap.ByControlId[id].Element;
                var fields = source.StyleCatalog.Fields.Where(f => f.DataGridOwner == "DataGrid1" && f.Property == "Binding").ToArray();
                var columns = grid.Children.Single(c => c.LocalName == "DataGrid.Columns" && c.NamespaceUri == grid.NamespaceUri).Children;
                RequireCapability(vm.SelectedControl?.Id == id && grid.GetAttributeValue("ItemsSource") == "{Binding Path=Rows}" &&
                    text.Contains(sourceAttribute) && columns.Count == expectedColumns.Length && fields.Length == columns.Count &&
                    fields.Select(f => f.Id).Distinct().Count() == columns.Count,
                    "The Toolbox grid did not get Rows and distinct column bindings in one edit.");
                var states = new List<(string Id, AxamlTextSpan Span)>();
                for (var i = 0; i < expectedColumns.Length; i++)
                {
                    var (path, fieldType, readOnly) = expectedColumns[i];
                    var column = columns[i];
                    var threeState = fieldType == typeof(bool?);
                    var checkBox = threeState || fieldType == typeof(bool);
                    RequireCapability(column.NamespaceUri == grid.NamespaceUri &&
                        column.LocalName == (checkBox ? "DataGridCheckBoxColumn" : "DataGridTextColumn") &&
                        column.GetAttributeValue("IsThreeState") == (threeState ? "True" : null) &&
                        fields[i].Id.StartsWith("column/DataGrid1/" + (checkBox ? "C" : "T"), StringComparison.Ordinal) &&
                        column.GetAttributeValue("Binding") == fields[i].Value &&
                        PropertyExpressions.TryParseBinding(fields[i].Value, out var binding) &&
                        binding.Path == path && binding.Mode == (readOnly ? "OneWay" : "TwoWay"),
                        $"Incorrect column type, IsThreeState, ID or binding at index {i} for {path}.");
                    if (threeState)
                        states.Add((fields[i].Id[..^"Binding".Length] + "IsThreeState", column.FindAttribute("IsThreeState")!.ValueSpan));
                    if (projectName != "Phase8C10")
                        RequireCapability(column.GetAttributeValue("Header") == path &&
                            column.GetAttributeValue("IsReadOnly") == (readOnly ? "True" : null) &&
                            PropertyExpressionProjection.XamlAttribute(column, "CompileBindings") == "False",
                            $"Incorrect generated header, write access or binding scope for {path}.");
                }
                RequireCapability(id == droppedId, "Adding the collection replaced the grid.");
                return (id, fields.Select(f => f.Id).ToArray(), states, text, bare);
            });

            var first = await Send(complete);
            // Undo collection and columns while VS is still acknowledging the
            // combined insertion. The live snapshot must keep only the grid.
            await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm));
            await Accept(first, inserted);
            var second = await Send(inserted);
            await Ack(first.Id, first.Text, buffer.Version + 1);
            await Accept(second, inserted);
            foreach (var (redo, expected) in new[] { (false, original), (true, inserted), (true, complete) })
            {
                await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm, redo));
                await Accept(await Send(expected), expected);
            }
            save(buffer.Text);

            await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm));
            var pending = await Send(inserted);
            var external = pending.Text.Replace("<!-- KEEP -->", "<!-- external -->");
            await Ack(pending.Id, external, buffer.Version + 1);
            await Ack(pending.Id, pending.Text, buffer.Version + 2);
            await Dispatcher.UIThread.InvokeAsync(bridge.ApplyAsync);
            Barrier();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                CheckProjection(inserted);
                RequireCapability(vm.HasUnsavedChanges && vm.CreateActiveAxamlPatch(external) is
                    { CanApply: false, ExternalChangeDetected: true, Edits.Count: 0 },
                    "A conflicting or late ACK overwrote the unsaved ItemsSource undo.");
            });

            void Barrier() => Request4F(connection, DesignerHostMessageTypes.Hello, document, new HelloPayload(), token,
                DesignerHostMessageTypes.HelloAck);

            void CheckProjection(string expected)
            {
                var patch = vm.CreateActiveAxamlPatch(buffer.Text);
                var source = vm.ActiveAxamlSourceDocument!;
                var fields = source.StyleCatalog.Fields.Where(f => f.DataGridOwner == "DataGrid1" && f.Property == "Binding").ToArray();
                // Both nullable columns contain the same literal. Check its
                // exact span against the corresponding column's Binding ID.
                var states = source.StyleCatalog.Fields.Where(f => f.DataGridOwner == "DataGrid1" && f.Property == "IsThreeState").ToArray();
                RequireCapability(expected == complete
                    ? states.Select(f => (f.Id, f.Span)).SequenceEqual(stateFields) && states.All(f => f.Value == "True")
                    : states.Length == 0, $"Incorrect IsThreeState projection at version {buffer.Version}.");
                RequireCapability(patch.CanApply && patch.PatchedText == expected && patch.HasChanges == (expected != buffer.Text) &&
                    source.OriginalText == expected && source.SourceMap.ByControlId.ContainsKey(ownerId) == (expected != original) &&
                    (expected == original || Named4C(vm, "DataGrid1").Id == ownerId) &&
                    fields.Select(f => f.Id).SequenceEqual(expected == complete ? bindingIds : Array.Empty<string>()) &&
                    fields.All(f => expected.Substring(f.Span.Start, f.Span.Length) == f.Value),
                    $"Incorrect grid/column IDs, source map or pending change at version {buffer.Version}. {vm.StatusText}");
            }

            async Task<(string Id, string Text)> Send(string expected)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    CheckProjection(expected);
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
                var patched = buffer.Text;
                foreach (var change in AvaloniaDesigner.VSIX.VsTextPatch.Validate(buffer.Text, payload.Edits))
                {
                    RequireCapability(change.Start >= original.IndexOf("</Canvas>", StringComparison.Ordinal) &&
                        change.Start + change.Length <= buffer.Text.IndexOf("</Canvas>", StringComparison.Ordinal),
                        "A grid patch extended outside the inserted fragment.");
                    patched = patched.Remove(change.Start, change.Length).Insert(change.Start, change.NewText);
                }
                RequireCapability(patched == expected, "The VS buffer lost a binding, comment or neighbouring source.");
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
                await Dispatcher.UIThread.InvokeAsync(() => CheckProjection(live));
            }
        }
    }
}
