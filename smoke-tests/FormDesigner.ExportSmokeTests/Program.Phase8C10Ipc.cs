using AvaloniaDesigner.Host.Protocol;
using AvaloniaDesigner.VsHost;
using FormDesigner.ViewModels;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static void AssertRowFieldsIpc(string projectFolder, Action<VsHostWindow, MainWindowViewModel, bool> edit,
        Action<string, string> save)
    {
        var original = """
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:Phase8C10" x:Class="Phase8C10.MainWindow" x:DataType="local:ScreenModel"
                    Width="620" Height="360">
              <Canvas Name="Host">
                <DataGrid x:Name="DataGrid1" ItemsSource="{Binding Rows}" Width="540" Height="260" AutoGenerateColumns="False" Canvas.Left="32" Canvas.Top="48">
                  <DataGrid.Columns>
                    <DataGridTextColumn x:CompileBindings='False' Header="Title" Binding="{Binding Title, Mode=TwoWay}" />
                    <!-- KEEP -->
                    <DataGridCheckBoxColumn x:CompileBindings='False' Header="Approved" Binding="{Binding Approved, Mode=TwoWay}" />
                  </DataGrid.Columns>
                </DataGrid>
              </Canvas>
            </Window>
            """.ReplaceLineEndings("\r\n");
        var readOnly = original.Replace("{Binding Title, Mode=TwoWay}", "{Binding Caption, Mode=OneWay}")
            .Replace("{Binding Approved, Mode=TwoWay}", "{Binding Active, Mode=OneWay}");
        var project = Path.GetFullPath(projectFolder);
        var buffer = CreateVsHostOpenDocumentPayload(original, 1);
        buffer.FilePath = Path.Combine(project, "MainWindow.axaml");
        buffer.ProjectPath = Path.Combine(project, "Phase8C10.csproj");
        buffer.ProjectName = "Phase8C10";
        buffer.TargetFramework = "net8.0";
        buffer.ProjectContext = new ProjectContextPayload
        {
            AssemblyName = buffer.ProjectName,
            Configuration = "Release",
            TargetPath = Path.Combine(project, "bin", "Release", buffer.TargetFramework, "Phase8C10.dll"),
            AssetsFile = "obj/project.assets.json"
        };

        // Loading project code even briefly (e.g. into a collectible context)
        // would violate metadata-only inspection in the process hosting VsHost.
        var loaded = 0;
        void ObserveLoad(object? sender, AssemblyLoadEventArgs args)
        {
            if (args.LoadedAssembly.GetName().Name == buffer.ProjectName) Interlocked.Exchange(ref loaded, 1);
        }
        AppDomain.CurrentDomain.AssemblyLoad += ObserveLoad;
        try
        {
            RequireCapability(!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == buffer.ProjectName),
                "The row metadata test requires an unloaded project assembly.");
            // Return to the original text BEFORE the first ACK. Its arrival must
            // make the second transaction pending even though it initially looked clean.
            AssertColumnBindingIpc(buffer, readOnly, original, (window, vm, mode) =>
            {
                var screen = vm.ActiveAxamlSourceDocument!.Recognition.Resolve("using:Phase8C10", "ScreenModel");
                RequireCapability(screen?.AssemblyName == buffer.ProjectName, "VsHost lost the row schema project context.");
                edit(window, vm, mode == "OneWay");
            }, text => save("CANVAS_READONLY", text), text => save("CANVAS_WRITABLE", text));
            RequireCapability(Volatile.Read(ref loaded) == 0, "Opening the row field picker loaded the project assembly.");
        }
        finally { AppDomain.CurrentDomain.AssemblyLoad -= ObserveLoad; }
    }
}
