using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaDesigner.Host.Protocol;
using AvaloniaDesigner.VsHost;
using FormDesigner.ViewModels;
using FormDesigner.Views;
using System.Reflection;
using System.Xml.Linq;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static void AssertInsertedGridColumnsIpc(Action<VsHostWindow, MainWindowViewModel> edit)
    {
        const string original = "<Window xmlns='https://github.com/avaloniaui' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' " +
            "x:Class='Phase8C5.MainWindow' Width='620' Height='360'>" +
            "<Canvas Name='Host'><!-- KEEP --></Canvas></Window>";
        foreach (var timing in new[] { "after-ack", "before-ack", "before-apply" })
        {
            var vm = GridFirstVm();
            var window = new VsHostWindow(new TestDesignerHostServices()) { DataContext = vm, ShowActivated = false, ShowInTaskbar = false };
            var pipe = $"{DesignerHostProtocol.PipePrefix}.columns.{Guid.NewGuid():N}";
            using var bridge = new VsHostBridge(vm, window, pipe);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            Task? applying = null;
            window.ApplyRequested += (_, _) => applying = bridge.ApplyAsync();
            try
            {
                window.Show();
                bridge.Start();
                Pump(Task.Run(Exercise));
                Console.WriteLine("OBSERVED VsHost DataGrid.Columns " + timing + " ACK + Undo/Redo");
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
                Request4F(connection, DesignerHostMessageTypes.Hello, timing, new HelloPayload(), token, DesignerHostMessageTypes.HelloAck);
                var buffer = CreateVsHostOpenDocumentPayload(original, 1);
                buffer.ProjectPath = Path.Combine(FindRepositoryRoot(), "FormDesigner.csproj");
                buffer.ProjectName = "FormDesigner";
                buffer.TargetFramework = "net8.0";
                buffer.ProjectContext = new ProjectContextPayload { TargetPath = typeof(MainWindow).Assembly.Location,
                    AssemblyName = "FormDesigner", AssetsFile = "obj/project.assets.json" };
                Request4F(connection, DesignerHostMessageTypes.OpenDocument, timing, buffer, token, DesignerHostMessageTypes.DocumentOpened);

                var (inserted, ownerId) = await Dispatcher.UIThread.InvokeAsync(() => DropGrid(window, vm));
                var complete = "";
                void AddColumns()
                {
                    RequireCapability(vm.SelectedControl?.Id == ownerId, "VsHost lost the inserted grid selection.");
                    edit(window, vm);
                    complete = Text4C(vm);
                    var grid = XElement.Parse(complete).Descendants().Single(e => e.Name.LocalName == "DataGrid");
                    var columns = grid.Elements(grid.Name.Namespace + "DataGrid.Columns").Single().Elements().ToArray();
                    RequireCapability(columns.Length == 2 && columns[0].Name == grid.Name.Namespace + "DataGridTextColumn" &&
                        columns[0].Attribute("Binding")?.Value == "{Binding Title}" &&
                        columns[1].Name == grid.Name.Namespace + "DataGridCheckBoxColumn" &&
                        columns[1].Attribute("Binding")?.Value == "{Binding Approved}", "The inserted grid lost a column or binding.");
                }

                if (timing == "before-ack") await Apply(inserted, AddColumns);
                else
                {
                    if (timing == "after-ack") await Apply(inserted);
                    await Dispatcher.UIThread.InvokeAsync(AddColumns);
                }
                await Apply(complete);
                foreach (var (redo, expected) in new[] { (false, inserted), (false, original), (true, inserted), (true, complete) })
                {
                    await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm, redo));
                    await Apply(expected);
                }
                if (timing == "before-apply")
                {
                    var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c5", Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, "MainWindow.axaml"), buffer.Text);
                    Console.WriteLine("PHASE8C5_CANVAS " + Path.GetFileName(folder));
                }

                async Task Apply(string expected, Action? beforeAck = null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var patch = vm.CreateActiveAxamlPatch(buffer.Text);
                        RequireCapability(patch.CanApply && patch.HasChanges && patch.PatchedText == expected,
                            "Wrong pending source for " + timing + " at version " + buffer.Version + ". " + vm.StatusText);
                        var button = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Применить изменения"));
                        RequireCapability(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, "VsHost Apply is unavailable.");
                        applying = null;
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    });
                    // The server can be waiting for the client to drain the pipe.
                    // Receive the frame before joining the button's send task.
                    var send = applying ?? throw new InvalidOperationException("The VsHost Apply button was not connected.");
                    var message = (await connection.ReceiveAsync(token))!;
                    await send;
                    RequireCapability(message.MessageType == DesignerHostMessageTypes.ApplyDesignerPatch && message.DocumentId == timing &&
                        message.RequestId.Length > 0, "Missing or misdirected VsHost patch.");
                    var payload = connection.GetPayload<ApplyDesignerPatchPayload>(message)!;
                    RequireCapability(DesignerHostPatchGuard.Matches(buffer, payload) && payload.Edits.Count > 0,
                        "VsHost patch did not use the acknowledged version and checksum.");
                    foreach (var change in AvaloniaDesigner.VSIX.VsTextPatch.Validate(buffer.Text, payload.Edits))
                        buffer.Text = buffer.Text.Remove(change.Start, change.Length).Insert(change.Start, change.NewText);
                    RequireCapability(buffer.Text == expected && buffer.Text.Contains("<!-- KEEP -->"), "IPC changed the expected AXAML.");
                    if (beforeAck != null) await Dispatcher.UIThread.InvokeAsync(beforeAck);
                    buffer.Version++;
                    buffer.Checksum = DesignerHostProtocol.ComputeChecksum(buffer.Text);
                    await connection.SendAsync(DesignerHostMessageTypes.PatchApplied, message.RequestId, timing,
                        new PatchAppliedPayload { Text = buffer.Text, Version = buffer.Version, Checksum = buffer.Checksum }, token);
                    // The bridge processes requests in order. Wait for ACK handling before the next UI action.
                    await connection.SendAsync(DesignerHostMessageTypes.Hello, "barrier", timing, new HelloPayload(), token);
                    RequireCapability((await connection.ReceiveAsync(token))?.MessageType == DesignerHostMessageTypes.HelloAck,
                        "VsHost did not acknowledge the IPC barrier.");
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var live = vm.CreateActiveAxamlPatch(buffer.Text);
                        RequireCapability(live.CanApply && live.PatchedText == (beforeAck == null ? expected : complete) &&
                            live.HasChanges == (beforeAck != null), "ACK lost pending edits or left a phantom patch for " + timing);
                    });
                }
            }
        }

        static (string Text, string Id) DropGrid(VsHostWindow window, MainWindowViewModel vm)
        {
            WaitLayout7Frame(window);
            var card = vm.ToolboxGroups.SelectMany(g => g.Items).Single(i => i.Type == "DataGrid");
            RequireCapability(vm.CanInsertAxamlToolboxItem(card.Type), "VsHost did not resolve DataGrid from project dependencies.");
            var canvas = window.GetVisualDescendants().OfType<DesignerSurface>().Single().Canvas;
            var data = new DataObject();
            data.Set("formdesigner-control-type", card.Type);
            data.Set("formdesigner-source-document", vm.ActiveDocumentId);
            data.Set("formdesigner-toolbox-gesture", Guid.NewGuid().ToString("N"));
            foreach (var routed in new[] { DragDrop.DragOverEvent, DragDrop.DropEvent })
            {
                var args = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs),
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                    new object[] { routed, data, canvas, new Point(32, 48), KeyModifiers.None }, null)!;
                canvas.RaiseEvent(args);
                RequireCapability(routed == DragDrop.DropEvent ? args.Handled : args.DragEffects == DragDropEffects.Copy,
                    "VsHost rejected DataGrid drop. " + vm.StatusText);
            }
            var inserted = Text4C(vm);
            var grid = XElement.Parse(inserted).Descendants().Single(e => e.Name.LocalName == "DataGrid");
            var selected = vm.SelectedControl ?? throw new InvalidOperationException("Drop did not select the new grid.");
            RequireCapability(grid.Attributes().Single(a => a.Name.LocalName == "Name").Value == selected.Name &&
                grid.Attribute("AutoGenerateColumns")?.Value == "False" && !grid.HasElements,
                "Drop did not select a new grid without columns.");
            return (inserted, selected.Id);
        }
    }
}
