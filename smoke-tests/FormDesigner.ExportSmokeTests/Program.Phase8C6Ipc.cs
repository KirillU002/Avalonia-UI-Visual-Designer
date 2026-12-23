using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaDesigner.Host.Protocol;
using AvaloniaDesigner.VsHost;
using FormDesigner.ViewModels;
using FormDesigner.Views;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static void AssertDeleteGridColumnsIpc(Action<VsHostWindow, MainWindowViewModel, int> delete)
    {
        const string title = "<DataGridTextColumn Header=\"Title\" x:CompileBindings=\"False\" Binding=\"{Binding Title}\" />";
        const string original = "<Window xmlns='https://github.com/avaloniaui' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' " +
            "x:Class='Phase8C6.MainWindow' Width='620' Height='360'>\r\n  <Canvas Name='Host'><!-- KEEP -->\r\n" +
            "    <DataGrid x:Name=\"DataGrid1\" Width=\"540\" Height=\"260\" AutoGenerateColumns=\"False\" Canvas.Left=\"32\" Canvas.Top=\"48\">" +
            "<DataGrid.Columns>" + title + "<!-- between twins -->" + title +
            "<DataGridCheckBoxColumn Header=\"Approved\" x:CompileBindings=\"False\" Binding=\"{Binding Approved}\" />" +
            "</DataGrid.Columns></DataGrid>\r\n  </Canvas>\r\n</Window>";

        foreach (var delayed in new[] { false, true })
        {
            var document = delayed ? "delete-before-ack" : "delete-after-ack";
            var firstIndex = delayed ? 1 : 0;
            var firstOffset = delayed ? original.LastIndexOf(title, StringComparison.Ordinal) : original.IndexOf(title, StringComparison.Ordinal);
            var oneLeft = original.Remove(firstOffset, title.Length);
            var secondOffset = oneLeft.IndexOf(title, StringComparison.Ordinal);
            var bothRemoved = oneLeft.Remove(secondOffset, title.Length);
            var vm = GridFirstVm();
            var window = new VsHostWindow(new TestDesignerHostServices()) { DataContext = vm, ShowActivated = false, ShowInTaskbar = false };
            var pipe = $"{DesignerHostProtocol.PipePrefix}.delete.{Guid.NewGuid():N}";
            using var bridge = new VsHostBridge(vm, window, pipe);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            Task? applying = null;
            window.ApplyRequested += (_, _) => applying = bridge.ApplyAsync();
            try
            {
                window.Show();
                bridge.Start();
                Pump(Task.Run(Exercise));
                Console.WriteLine("OBSERVED VsHost DataGrid.Columns " + document + " ACK + Undo/Redo");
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
                Request4F(connection, DesignerHostMessageTypes.Hello, document, new HelloPayload(), token, DesignerHostMessageTypes.HelloAck);
                var buffer = CreateVsHostOpenDocumentPayload(original, 1);
                buffer.ProjectPath = Path.Combine(FindRepositoryRoot(), "FormDesigner.csproj");
                buffer.ProjectName = "FormDesigner";
                buffer.TargetFramework = "net8.0";
                buffer.ProjectContext = new ProjectContextPayload { TargetPath = typeof(MainWindow).Assembly.Location,
                    AssemblyName = "FormDesigner", AssetsFile = "obj/project.assets.json" };
                Request4F(connection, DesignerHostMessageTypes.OpenDocument, document, buffer, token, DesignerHostMessageTypes.DocumentOpened);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    vm.SelectSingleControl(vm.Controls.Single(c => c.Name == "DataGrid1"));
                    delete(window, vm, firstIndex);
                });
                await Apply(oneLeft, firstOffset, deleteNextBeforeAck: delayed);
                if (!delayed)
                {
                    var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c6", Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, "MainWindow.axaml"), buffer.Text);
                    Console.WriteLine("PHASE8C6_CANVAS " + Path.GetFileName(folder));
                    await Dispatcher.UIThread.InvokeAsync(() => delete(window, vm, 0));
                }
                await Apply(bothRemoved, secondOffset);
                foreach (var (redo, expected, offset) in new[] { (false, oneLeft, secondOffset), (false, original, firstOffset),
                    (true, oneLeft, firstOffset), (true, bothRemoved, secondOffset) })
                {
                    await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm, redo));
                    await Apply(expected, offset, restore: !redo);
                }

                async Task Apply(string expected, int offset, bool restore = false, bool deleteNextBeforeAck = false)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var patch = vm.CreateActiveAxamlPatch(buffer.Text);
                        RequireCapability(patch.CanApply && patch.PatchedText == expected,
                            "Wrong duplicate column targeted for " + document + " at version " + buffer.Version + ". " + vm.StatusText);
                        var button = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Применить изменения"));
                        RequireCapability(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, "VsHost Apply is unavailable.");
                        applying = null;
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    });
                    var send = applying ?? throw new InvalidOperationException("The VsHost Apply button was not connected.");
                    var message = (await connection.ReceiveAsync(token))!;
                    await send;
                    RequireCapability(message.MessageType == DesignerHostMessageTypes.ApplyDesignerPatch &&
                        message.DocumentId == document && message.RequestId.Length > 0, "Missing or misdirected column patch.");
                    var payload = connection.GetPayload<ApplyDesignerPatchPayload>(message)!;
                    RequireCapability(DesignerHostPatchGuard.Matches(buffer, payload), "The column patch used a stale version or checksum.");
                    var change = AvaloniaDesigner.VSIX.VsTextPatch.Validate(buffer.Text, payload.Edits).Single();
                    RequireCapability(change.Start == offset && change.Length == (restore ? 0 : title.Length) &&
                        change.NewText == (restore ? title : ""), "The column patch rewrote unrelated source or targeted the other twin.");
                    buffer.Text = buffer.Text.Remove(change.Start, change.Length).Insert(change.Start, change.NewText);
                    RequireCapability(buffer.Text == expected, "The VS buffer lost a binding, comment or neighbouring column.");
                    if (deleteNextBeforeAck) await Dispatcher.UIThread.InvokeAsync(() => delete(window, vm, 0));
                    buffer.Version++;
                    buffer.Checksum = DesignerHostProtocol.ComputeChecksum(buffer.Text);
                    await connection.SendAsync(DesignerHostMessageTypes.PatchApplied, message.RequestId, document,
                        new PatchAppliedPayload { Text = buffer.Text, Version = buffer.Version, Checksum = buffer.Checksum }, token);
                    await connection.SendAsync(DesignerHostMessageTypes.Hello, "barrier", document, new HelloPayload(), token);
                    RequireCapability((await connection.ReceiveAsync(token))?.MessageType == DesignerHostMessageTypes.HelloAck,
                        "VsHost did not acknowledge the IPC barrier.");
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var live = vm.CreateActiveAxamlPatch(buffer.Text);
                        RequireCapability(live.CanApply && live.PatchedText == (deleteNextBeforeAck ? bothRemoved : expected) &&
                            live.HasChanges == deleteNextBeforeAck, "ACK lost a pending deletion or produced an extra patch for " + document);
                    });
                }
            }
        }
    }
}
