using Avalonia;
using System;

namespace FormDesigner;

sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        Services.NativeCrashDiagnostics.InitializeFromEnvironment();
        if (args is [DesignerSystem.NativePreview.NativePreviewWorker.Argument])
        {
            DesignerSystem.NativePreview.NativePreviewWorker.Run();
            return;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
