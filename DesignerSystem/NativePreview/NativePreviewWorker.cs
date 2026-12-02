using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading;

namespace FormDesigner.DesignerSystem.NativePreview;

internal static class NativePreviewWorker
{
    internal const string Argument = "--native-preview-worker";

    internal static void Run()
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        Console.SetOut(TextWriter.Null);
        NativePreviewRequest? request = null;
        try
        {
            request = NativePreviewProtocol.ReadAsync<NativePreviewRequest>(input, NativePreviewProtocol.MaximumRequest, CancellationToken.None)
                .GetAwaiter().GetResult();
            var result = Render(request);
            NativePreviewProtocol.WriteAsync(output, result, NativePreviewProtocol.MaximumReply, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            if (request == null) { Environment.ExitCode = 2; return; }
            if (error is TargetInvocationException { InnerException: { } inner }) error = inner;
            var message = error.GetType().Name + " · " + error.Message;
            var result = new NativePreviewResult(NativePreviewProtocol.Version, request.RequestId, request.TypeName, null,
                message[..Math.Min(message.Length, 800)], Array.Empty<string>(), 0);
            NativePreviewProtocol.WriteAsync(output, result, NativePreviewProtocol.MaximumReply, CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    private static NativePreviewResult Render(NativePreviewRequest request)
    {
        var start = Stopwatch.GetTimestamp();
        if (request.Version != NativePreviewProtocol.Version || request.RequestId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.DocumentId) || string.IsNullOrWhiteSpace(request.ComponentId))
            throw new InvalidDataException("Версия или идентификатор запроса Preview не поддерживаются.");
        if (!string.Equals(request.Project.TargetFramework.Split('-')[0], "net8.0", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Нативный Preview рассчитан на сборки net8.0.");
        var catalog = ProjectAssemblyDiscovery.Discover(request.Project);
        var project = catalog.RuntimeContext ?? throw new InvalidDataException(string.Join(" ", catalog.Diagnostics));
        CheckAvaloniaPackage(project.TargetPath);
        var candidate = catalog.ProjectControls.SingleOrDefault(component =>
            component.Identity.AssemblyName == request.AssemblyName && component.Identity.FullName == request.TypeName);
        if (candidate == null || candidate.Kind == "Window" || !candidate.Identity.HasPublicDefaultConstructor)
            throw new InvalidDataException("Тип отсутствует в контексте проекта или не поддерживает создание без параметров.");

        var assemblies = new ProjectLoadContext(catalog);
        var assembly = assemblies.LoadFromAssemblyName(new AssemblyName(request.AssemblyName));
        var type = assembly.GetType(request.TypeName, throwOnError: true)!;
        if (!type.IsPublic || type.IsAbstract || type.ContainsGenericParameters || !typeof(Control).IsAssignableFrom(type) || typeof(TopLevel).IsAssignableFrom(type))
            throw new InvalidDataException("Тип не является размещаемым Avalonia Control.");
        AppBuilder.Configure<WorkerApplication>().UsePlatformDetect().SetupWithoutStarting();
        Application.Current!.RequestedThemeVariant = request.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var control = (Control)Activator.CreateInstance(type)!;
        ApplyValues(control, request.Values);
        var root = new Decorator { Child = control };
        var width = Dimension(request.Values.Width, 320, NativePreviewProtocol.MaximumWidth);
        var height = Dimension(request.Values.Height, 180, NativePreviewProtocol.MaximumHeight);
        var size = new Size(width, height);
        var window = new Window
        {
            Content = root, ShowActivated = false, ShowInTaskbar = false, SystemDecorations = SystemDecorations.None,
            Position = new PixelPoint(-16000, -16000), Width = width, Height = height, Background = Brushes.Transparent
        };
        byte[] image;
        string[] visualTypes;
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            root.Measure(size);
            root.Arrange(new Rect(size));
            if (control is TemplatedControl && !control.GetVisualChildren().Any())
                throw new InvalidDataException("Шаблон не построен. Проверьте ControlTheme и ресурсы, доступные компоненту.");
            visualTypes = control.GetVisualDescendants().Take(100).Select(v => v.GetType().FullName ?? v.GetType().Name).ToArray();
            using var bitmap = new RenderTargetBitmap(new PixelSize(width, height));
            bitmap.Render(root);
            using var png = new MemoryStream();
            bitmap.Save(png);
            image = png.ToArray();
            using var frame = SkiaSharp.SKBitmap.Decode(image);
            if (frame == null || !frame.Pixels.Any(pixel => pixel.Alpha != 0))
                throw new InvalidDataException("Компонент не сформировал видимый снимок.");
        }
        finally { window.Close(); }
        var diagnostic = "Статический снимок 96 DPI. Ресурсы приложения и DataContext документа не загружены.";
        return new(NativePreviewProtocol.Version, request.RequestId, type.FullName!, image, diagnostic,
            visualTypes, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    private static void CheckAvaloniaPackage(string target)
    {
        var deps = Path.ChangeExtension(target, ".deps.json");
        using var stream = File.Open(deps, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var selected = root.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
        var targetEntries = root.GetProperty("targets").GetProperty(selected);
        var expected = typeof(Control).Assembly.GetName().Version!.ToString(3);
        if (!targetEntries.TryGetProperty("Avalonia/" + expected, out _))
            throw new InvalidDataException("Требуется совместимая Avalonia " + expected + " в выбранной runtime-цели проекта.");
    }

    private static int Dimension(double value, int fallback, int maximum) =>
        double.IsFinite(value) && value > 0 ? (int)Math.Ceiling(Math.Clamp(value, 1, maximum)) : fallback;

    private static void ApplyValues(Control control, NativePreviewValues values)
    {
        if (double.IsFinite(values.Width) && values.Width > 0) control.Width = Math.Min(values.Width, NativePreviewProtocol.MaximumWidth);
        if (double.IsFinite(values.Height) && values.Height > 0) control.Height = Math.Min(values.Height, NativePreviewProtocol.MaximumHeight);
        if (values.Margin is { } margin) control.Margin = Thickness.Parse(margin);
        if (Enum.TryParse<HorizontalAlignment>(values.HorizontalAlignment, out var horizontal)) control.HorizontalAlignment = horizontal;
        if (Enum.TryParse<VerticalAlignment>(values.VerticalAlignment, out var vertical)) control.VerticalAlignment = vertical;
        if (values.Opacity is double opacity && double.IsFinite(opacity)) control.Opacity = Math.Clamp(opacity, 0, 1);
        if (control is TemplatedControl templated)
        {
            if (values.Background is { } background) templated.Background = new SolidColorBrush(Color.Parse(background));
            if (values.Foreground is { } foreground) templated.Foreground = new SolidColorBrush(Color.Parse(foreground));
        }
        if (control is TextBlock block && values.Text is { } blockText) block.Text = blockText;
        if (control is TextBox box && values.Text is { } boxText) box.Text = boxText;
        if (control is ContentControl content && control is not UserControl && values.Content is { } literal) content.Content = literal;
    }

    private sealed class WorkerApplication : Application
    {
        public override void Initialize() => Styles.Add(new FluentTheme());
    }

    private sealed class ProjectLoadContext(AxamlTypeRecognition catalog) : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var name = assemblyName.Name!;
            if (name.StartsWith("Avalonia", StringComparison.Ordinal) && AxamlTypeRecognition.IsFrameworkAssembly(name))
            {
                var framework = Default.LoadFromAssemblyName(new AssemblyName(name));
                if (framework.GetName().Version != assemblyName.Version)
                    throw new FileLoadException("Несовместимая версия " + name + " " + assemblyName.Version);
                return framework;
            }
            if (name is "System" or "netstandard" or "mscorlib" or "Microsoft.CSharp" || name.StartsWith("System.", StringComparison.Ordinal))
                return null;
            var path = catalog.FindRuntimeAssembly(name) ?? throw new FileNotFoundException("Отсутствует runtime-зависимость " + name);
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using (var pe = new PEReader(stream, PEStreamOptions.LeaveOpen))
            {
                var metadata = pe.GetMetadataReader();
                var definition = metadata.GetAssemblyDefinition();
                if (!string.Equals(metadata.GetString(definition.Name), name, StringComparison.OrdinalIgnoreCase)
                    || assemblyName.Version != null && assemblyName.Version != definition.Version)
                    throw new FileLoadException("Идентичность сборки изменилась: " + name);
                foreach (var handle in metadata.AssemblyReferences)
                {
                    var reference = metadata.GetAssemblyReference(handle);
                    var dependency = metadata.GetString(reference.Name);
                    if (dependency.StartsWith("Avalonia", StringComparison.Ordinal) && AxamlTypeRecognition.IsFrameworkAssembly(dependency)
                        && Default.LoadFromAssemblyName(new AssemblyName(dependency)).GetName().Version != reference.Version)
                        throw new FileLoadException("Несовместимая версия " + dependency + " " + reference.Version);
                }
            }
            stream.Position = 0;
            return LoadFromStream(stream);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName) =>
            throw new DllNotFoundException("Нативная библиотека проекта недоступна для Preview: " + unmanagedDllName);
    }
}
