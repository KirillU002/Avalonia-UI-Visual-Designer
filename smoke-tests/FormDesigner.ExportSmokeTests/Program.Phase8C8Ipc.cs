using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaDesigner.Host.Protocol;
using AvaloniaDesigner.VsHost;
using FormDesigner.ViewModels;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static void AssertRemoveBindingIpc(Action<VsHostWindow, MainWindowViewModel, int> remove)
    {
        const string document = "remove-column-binding";
        const string title = " Binding=\"{Binding Title, Mode=TwoWay}\"";
        const string approved = " Binding=\"{Binding Approved, Mode=TwoWay}\"";
        var original = """
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="Phase8C7.MainWindow" Width="620" Height="360">
              <Canvas Name="Host">
                <DataGrid x:Name="DataGrid1" Width="540" Height="260" AutoGenerateColumns="False" Canvas.Left="32" Canvas.Top="48">
                  <DataGrid.Columns>
                    <DataGridTextColumn x:CompileBindings='False' Header="Title" Binding="{Binding Title, Mode=TwoWay}" />
                    <!-- KEEP -->
                    <DataGridCheckBoxColumn x:CompileBindings='False' Header="Approved" Binding="{Binding Approved, Mode=TwoWay}" />
                  </DataGrid.Columns>
                </DataGrid>
              </Canvas>
            </Window>
            """.ReplaceLineEndings("\r\n");
        var titleOffset = original.IndexOf(title, StringComparison.Ordinal);
        var firstRemoved = original.Remove(titleOffset, title.Length);
        var flagOffset = firstRemoved.IndexOf(approved, StringComparison.Ordinal);
        var unbound = firstRemoved.Remove(flagOffset, approved.Length);

        var vm = GridFirstVm();
        var window = new VsHostWindow(new TestDesignerHostServices()) { DataContext = vm, ShowActivated = false, ShowInTaskbar = false };
        var pipe = $"{DesignerHostProtocol.PipePrefix}.unbind.{Guid.NewGuid():N}";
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
            var buffer = CreateVsHostOpenDocumentPayload(original, 1);
            Request4F(connection, DesignerHostMessageTypes.OpenDocument, document, buffer, token, DesignerHostMessageTypes.DocumentOpened);
            var ownerId = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var grid = Named4C(vm, "DataGrid1");
                vm.SelectSingleControl(grid);
                remove(window, vm, 0);
                return grid.Id;
            });

            await Apply(firstRemoved, titleOffset, title, removeBeforeAck: true);
            await Apply(unbound, flagOffset, approved);
            Save("UNBOUND");
            foreach (var (redo, expected, offset, attribute) in new[] {
                (false, firstRemoved, flagOffset, approved), (false, original, titleOffset, title),
                (true, firstRemoved, titleOffset, title), (true, unbound, flagOffset, approved) })
            {
                await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm, redo));
                await Apply(expected, offset, attribute, restore: !redo);
                if (expected == original) Save("RESTORED");
            }

            // A correctly checksummed ACK for another text cannot settle a
            // deletion. A late matching ACK must not replay or mark it saved.
            await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm));
            await Apply(firstRemoved, flagOffset, approved, restore: true);
            await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm, redo: true));
            var pending = await Send(unbound, flagOffset, approved, restore: false);
            var external = firstRemoved.Replace("<!-- KEEP -->", "<!-- external -->");
            await Ack(pending.Id, external, buffer.Version + 1);
            await Ack(pending.Id, pending.Text, buffer.Version + 2);
            await Dispatcher.UIThread.InvokeAsync(bridge.ApplyAsync);
            Barrier();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var local = vm.CreateActiveAxamlPatch(buffer.Text);
                RequireCapability(vm.HasUnsavedChanges && local.CanApply && local.HasChanges && local.PatchedText == unbound &&
                    vm.CreateActiveAxamlPatch(external) is { CanApply: false, ExternalChangeDetected: true, Edits.Count: 0 },
                    "Conflicting or late ACK saved the deletion, lost the draft or allowed an external overwrite.");
            });

            void Save(string state)
            {
                var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c8", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "MainWindow.axaml"), buffer.Text);
                PrepareColumnBindingRuntime(folder, compiledByDefault: false);
                Console.WriteLine("PHASE8C8_CANVAS_" + state + " " + Path.GetFileName(folder));
            }

            void Barrier() => Request4F(connection, DesignerHostMessageTypes.Hello, document, new HelloPayload(), token,
                DesignerHostMessageTypes.HelloAck);

            async Task Ack(string id, string text, long version)
            {
                await connection.SendAsync(DesignerHostMessageTypes.PatchApplied, id, document,
                    new PatchAppliedPayload { Version = version, Text = text, Checksum = DesignerHostProtocol.ComputeChecksum(text) }, token);
                Barrier();
            }

            async Task<(string Id, string Text)> Send(string expected, int offset, string attribute, bool restore)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    RequireCapability(Text4C(vm) == expected, "Unexpected binding state before Apply at version " + buffer.Version);
                    var button = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Применить изменения"));
                    RequireCapability(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, "VsHost Apply is unavailable.");
                    applying = null;
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
                var send = applying ?? throw new InvalidOperationException("The VsHost Apply button was not connected.");
                var message = (await connection.ReceiveAsync(token))!;
                await send;
                RequireCapability(message.MessageType == DesignerHostMessageTypes.ApplyDesignerPatch &&
                    message.DocumentId == document && message.RequestId.Length > 0, "Missing or misdirected removal patch.");
                var payload = connection.GetPayload<ApplyDesignerPatchPayload>(message)!;
                RequireCapability(DesignerHostPatchGuard.Matches(buffer, payload), "Removal used a stale version or checksum.");
                var edit = AvaloniaDesigner.VSIX.VsTextPatch.Validate(buffer.Text, payload.Edits).Single();
                var patched = buffer.Text.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
                RequireCapability(edit.Start == offset && edit.Length == (restore ? 0 : attribute.Length) &&
                    edit.NewText == (restore ? attribute : "") && patched == expected,
                    "The patch did not isolate Binding from the user's compile directive and surrounding AXAML.");
                return (message.RequestId, patched);
            }

            async Task Apply(string expected, int offset, string attribute, bool restore = false, bool removeBeforeAck = false)
            {
                var request = await Send(expected, offset, attribute, restore);
                if (removeBeforeAck) await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    remove(window, vm, 1);
                    RequireCapability(Text4C(vm) == unbound, "The second removal did not precede the first ACK.");
                });
                buffer.Text = request.Text;
                buffer.Checksum = DesignerHostProtocol.ComputeChecksum(buffer.Text);
                await Ack(request.Id, buffer.Text, ++buffer.Version);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var live = vm.CreateActiveAxamlPatch(buffer.Text);
                    RequireCapability(Named4C(vm, "DataGrid1").Id == ownerId && live.CanApply &&
                        live.PatchedText == (removeBeforeAck ? unbound : expected) && live.HasChanges == removeBeforeAck,
                        "ACK changed the DataGrid identity, lost a pending removal or produced an extra patch.");
                });
            }
        }
    }
}
