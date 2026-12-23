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
    // Keep compiler/runtime verification reproducible outside the Designer.
    // Both paths use the untouched buffer saved by the corresponding UI test.
    private static void PrepareColumnBindingRuntime(string folder, bool compiledByDefault, string phase = "Phase8C7")
    {
        var source = Path.Combine(FindRepositoryRoot(), "smoke-tests", "UniversalMetadata", phase + "RuntimeProbe.cs.txt");
        File.Copy(source, Path.Combine(folder, "Program.cs"));
        File.WriteAllText(Path.Combine(folder, phase + ".csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <OutputType>Exe</OutputType>
                <AvaloniaUseCompiledBindingsByDefault>{compiledByDefault.ToString().ToLowerInvariant()}</AvaloniaUseCompiledBindingsByDefault>
                <AvaloniaNameGeneratorIsEnabled>true</AvaloniaNameGeneratorIsEnabled>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Avalonia" Version="{AvaloniaVersion}" />
                <PackageReference Include="Avalonia.Desktop" Version="{AvaloniaDesktopVersion}" />
                <PackageReference Include="Avalonia.Themes.Fluent" Version="{AvaloniaVersion}" />
                <PackageReference Include="Avalonia.Controls.DataGrid" Version="{AvaloniaVersion}" />
              </ItemGroup>
            </Project>
            """);
    }

    private static void AssertAddBindingIpc(Action<VsHostWindow, MainWindowViewModel, int> bind)
    {
        const string document = "add-column-binding";
        const string original = """
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="Phase8C7.MainWindow" Width="620" Height="360">
              <Canvas Name="Host">
                <DataGrid x:Name="DataGrid1" Width="540" Height="260" AutoGenerateColumns="False" Canvas.Left="32" Canvas.Top="48">
                  <DataGrid.Columns>
                    <DataGridTextColumn Header="Title" />
                    <!-- KEEP -->
                    <DataGridCheckBoxColumn Header="Approved" />
                  </DataGrid.Columns>
                </DataGrid>
              </Canvas>
            </Window>
            """;
        const string title = " x:CompileBindings=\"False\" Binding=\"{Binding Title, Mode=TwoWay}\"";
        const string approved = " x:CompileBindings=\"False\" Binding=\"{Binding Approved, Mode=TwoWay}\"";
        var firstOffset = original.IndexOf(" />", StringComparison.Ordinal);
        var first = original.Insert(firstOffset, title);
        var secondOffset = first.LastIndexOf(" />", StringComparison.Ordinal);
        var both = first.Insert(secondOffset, approved);

        var vm = GridFirstVm();
        var window = new VsHostWindow(new TestDesignerHostServices()) { DataContext = vm, ShowActivated = false, ShowInTaskbar = false };
        var pipe = $"{DesignerHostProtocol.PipePrefix}.binding.{Guid.NewGuid():N}";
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
            Request4F(connection, DesignerHostMessageTypes.Hello, document, new HelloPayload(), token, DesignerHostMessageTypes.HelloAck);
            var buffer = CreateVsHostOpenDocumentPayload(original, 1);
            Request4F(connection, DesignerHostMessageTypes.OpenDocument, document, buffer, token, DesignerHostMessageTypes.DocumentOpened);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.SelectSingleControl(Named4C(vm, "DataGrid1"));
                bind(window, vm, 0);
            });
            await Apply(first, firstOffset, title, bindBeforeAck: true);
            await Apply(both, secondOffset, approved);
            foreach (var (redo, expected, offset, attribute) in new[] {
                (false, first, secondOffset, approved), (false, original, firstOffset, title),
                (true, first, firstOffset, title), (true, both, secondOffset, approved) })
            {
                await Dispatcher.UIThread.InvokeAsync(() => GridEditorUndo(vm, redo));
                await Apply(expected, offset, attribute, remove: !redo);
            }

            var folder = Path.Combine(FindRepositoryRoot(), "artifacts", "universal-phase8c7", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "MainWindow.axaml"), buffer.Text);
            PrepareColumnBindingRuntime(folder, compiledByDefault: false);
            Console.WriteLine("PHASE8C7_CANVAS " + Path.GetFileName(folder));

            async Task Apply(string expected, int offset, string attribute, bool remove = false, bool bindBeforeAck = false)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    RequireCapability(Text4C(vm) == expected, "Unexpected column binding before Apply at version " + buffer.Version);
                    var button = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Применить изменения"));
                    RequireCapability(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, "VsHost Apply is unavailable.");
                    applying = null;
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
                var send = applying ?? throw new InvalidOperationException("The VsHost Apply button was not connected.");
                var message = (await connection.ReceiveAsync(token))!;
                await send;
                RequireCapability(message.MessageType == DesignerHostMessageTypes.ApplyDesignerPatch &&
                    message.DocumentId == document && message.RequestId.Length > 0, "Missing or misdirected binding patch.");
                var payload = connection.GetPayload<ApplyDesignerPatchPayload>(message)!;
                RequireCapability(DesignerHostPatchGuard.Matches(buffer, payload), "The binding patch used a stale version or checksum.");
                var change = AvaloniaDesigner.VSIX.VsTextPatch.Validate(buffer.Text, payload.Edits).Single();
                RequireCapability(change.Start == offset && change.Length == (remove ? attribute.Length : 0) &&
                    change.NewText == (remove ? "" : attribute), "Binding and its local directive must be one exact edit.");
                buffer.Text = buffer.Text.Remove(change.Start, change.Length).Insert(change.Start, change.NewText);
                RequireCapability(buffer.Text == expected, "The binding patch changed neighbouring AXAML.");

                if (bindBeforeAck) await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    bind(window, vm, 1);
                    RequireCapability(Text4C(vm) == both, "The second binding was not pending before the first ACK.");
                });
                buffer.Checksum = DesignerHostProtocol.ComputeChecksum(buffer.Text);
                await connection.SendAsync(DesignerHostMessageTypes.PatchApplied, message.RequestId, document,
                    new PatchAppliedPayload { Version = ++buffer.Version, Text = buffer.Text, Checksum = buffer.Checksum }, token);
                await connection.SendAsync(DesignerHostMessageTypes.Hello, "barrier", document, new HelloPayload(), token);
                RequireCapability((await connection.ReceiveAsync(token))?.MessageType == DesignerHostMessageTypes.HelloAck,
                    "VsHost did not acknowledge the IPC barrier.");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var live = vm.CreateActiveAxamlPatch(buffer.Text);
                    RequireCapability(live.CanApply && live.PatchedText == (bindBeforeAck ? both : expected) &&
                        live.HasChanges == bindBeforeAck, "ACK lost a pending binding or produced a phantom change.");
                });
            }
        }
    }
}
