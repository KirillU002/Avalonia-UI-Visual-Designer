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
    private static void AssertVisualBindingIpc(Action<VsHostWindow, MainWindowViewModel, string> edit,
        Action<string, string> save)
    {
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
        var twoWay = original.Replace("{Binding Title,", "{Binding DisplayTitle,")
            .Replace("{Binding Approved,", "{Binding Confirmed,");
        var oneWay = twoWay.Replace("Mode=TwoWay", "Mode=OneWay");
        AssertColumnBindingIpc(CreateVsHostOpenDocumentPayload(original, 1), oneWay, twoWay, edit,
            text => save("CANVAS_ONEWAY", text), text => save("CANVAS_TWOWAY", text),
            text => save("CANVAS_RESTORED", text));
    }

    private static void AssertColumnBindingIpc(OpenDocumentPayload buffer, string oneWay, string twoWay,
        Action<VsHostWindow, MainWindowViewModel, string> edit, Action<string> saveOneWay,
        Action<string> saveTwoWay, Action<string>? saveRestored = null)
    {
        const string document = "edit-column-binding";
        var original = buffer.Text;
        var vm = GridFirstVm();
        var window = new VsHostWindow(new TestDesignerHostServices()) { DataContext = vm, ShowActivated = false, ShowInTaskbar = false };
        var pipe = $"{DesignerHostProtocol.PipePrefix}.visualbinding.{Guid.NewGuid():N}";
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
            var ownerId = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var grid = Named4C(vm, "DataGrid1");
                vm.SelectSingleControl(grid);
                edit(window, vm, "OneWay");
                return grid.Id;
            });

            // Both columns change in one transaction. Delay its ACK until a
            // second transaction has changed both modes on the same IDs.
            var first = await Send(oneWay);
            await Dispatcher.UIThread.InvokeAsync(() => edit(window, vm, "TwoWay"));
            await Accept(first, twoWay);
            saveOneWay(buffer.Text);
            var second = await Send(twoWay);
            await Ack(first.Id, first.Text, buffer.Version + 1);
            await Accept(second, twoWay);
            saveTwoWay(buffer.Text);

            foreach (var (redo, expected) in new[] {
                (false, oneWay), (false, original), (true, oneWay), (true, twoWay) })
            {
                await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm, redo));
                await Accept(await Send(expected), expected);
                if (!redo && expected == original) saveRestored?.Invoke(buffer.Text);
            }

            // An ACK that contains a concurrent external edit has a valid
            // checksum but must neither settle the draft nor cause a replay.
            await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm));
            var pending = await Send(oneWay);
            var external = pending.Text.Replace("<!-- KEEP -->", "<!-- external -->");
            await Ack(pending.Id, external, buffer.Version + 1);
            await Ack(pending.Id, pending.Text, buffer.Version + 2);
            await Dispatcher.UIThread.InvokeAsync(bridge.ApplyAsync);
            Barrier();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                CheckProjection(oneWay);
                RequireCapability(vm.HasUnsavedChanges && vm.CreateActiveAxamlPatch(external) is
                    { CanApply: false, ExternalChangeDetected: true, Edits.Count: 0 },
                    "A conflicting or late ACK cleared the visual edit or allowed an overwrite.");
            });

            void Barrier() => Request4F(connection, DesignerHostMessageTypes.Hello, document, new HelloPayload(), token,
                DesignerHostMessageTypes.HelloAck);

            void CheckProjection(string expected)
            {
                var live = vm.CreateActiveAxamlPatch(buffer.Text);
                var fields = vm.ActiveAxamlSourceDocument!.StyleCatalog.Fields
                    .Where(f => f.DataGridOwner == "DataGrid1" && f.Property == "Binding").ToArray();
                RequireCapability(Named4C(vm, "DataGrid1").Id == ownerId && fields.Length == 2 &&
                    fields[0].Id == "column/DataGrid1/0/Binding" && fields[1].Id == "column/DataGrid1/1/Binding" &&
                    fields.All(f => expected.Substring(f.Span.Start, f.Span.Length) == f.Value) &&
                    live.CanApply && live.PatchedText == expected && live.HasChanges == (expected != buffer.Text),
                    "Binding projection, column identities or source map changed at version " + buffer.Version);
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
                    message.DocumentId == document && message.RequestId.Length > 0, "Missing or misdirected visual binding patch.");
                var payload = connection.GetPayload<ApplyDesignerPatchPayload>(message)!;
                RequireCapability(DesignerHostPatchGuard.Matches(buffer, payload) && payload.Edits.Count == 2,
                    "Both expressions must be sent together against the acknowledged text.");
                var patched = buffer.Text;
                foreach (var change in AvaloniaDesigner.VSIX.VsTextPatch.Validate(buffer.Text, payload.Edits))
                {
                    var old = buffer.Text.Substring(change.Start, change.Length);
                    RequireCapability(old.StartsWith("{Binding ", StringComparison.Ordinal) && old.IndexOf('}') == old.Length - 1 &&
                        change.NewText.StartsWith("{Binding ", StringComparison.Ordinal) && change.NewText.IndexOf('}') == change.NewText.Length - 1,
                        "A patch extended outside a Binding attribute value.");
                    patched = patched.Remove(change.Start, change.Length).Insert(change.Start, change.NewText);
                }
                RequireCapability(patched == expected, "The patch changed neighbouring AXAML or targeted a different column.");
                return (message.RequestId, patched);
            }

            async Task Ack(string id, string text, long version)
            {
                await connection.SendAsync(DesignerHostMessageTypes.PatchApplied, id, document,
                    new PatchAppliedPayload { Version = version, Text = text, Checksum = DesignerHostProtocol.ComputeChecksum(text) }, token);
                Barrier();
            }

            async Task Accept((string Id, string Text) request, string expectedLive)
            {
                buffer.Text = request.Text;
                buffer.Checksum = DesignerHostProtocol.ComputeChecksum(buffer.Text);
                await Ack(request.Id, buffer.Text, ++buffer.Version);
                await Dispatcher.UIThread.InvokeAsync(() => CheckProjection(expectedLive));
            }
        }
    }
}
