using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.DesignerSystem.Hosting;
using FormDesigner.DesignerSystem.NativePreview;
using FormDesigner.DesignerSystem.Metadata;
using FormDesigner.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;

namespace FormDesigner.Views;

public partial class MainWindow
{
    private AxamlTypeRecognition? _nativePreviewPermission;
    private CancellationTokenSource? _nativePreviewCancellation;
    private NativePreviewRequest? _pendingNativePreview;
    private NativePreviewRequest? _nativePreviewSnapshot;
    private Bitmap? _nativePreviewBitmap;

    private NativePreviewRequest? GetNativePreviewRequest(DesignControlModel? model)
    {
        var source = _attachedViewModel?.ActiveAxamlSourceDocument;
        if (model == null || source?.Recognition.RuntimeContext is not { } project ||
            !source.SourceMap.TryGet(model.Id, out var reference) ||
            reference.ProjectComponent is not { Identity.HasPublicDefaultConstructor: true } component)
            return null;

        string? Literal(string name)
        {
            var value = reference.Element.GetAttributeValue(name);
            if (value is not { Length: <= 2048 } || value.TrimStart().StartsWith('{')) return null;
            var property = reference.Capability.CanEditProperty(name)
                ? AxamlRoundTripPropertyMap.PropertiesFor(reference.PropertyType).FirstOrDefault(p => p.Key == name)
                : null;
            return property?.Read(model) ?? WebUtility.HtmlDecode(value);
        }
        double Dimension(string name, double value) => reference.Capability.CanEditProperty(name) && Literal(name) != null ? value : 0;
        var opacity = double.TryParse(Literal("Opacity"), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedOpacity)
            ? (double?)parsedOpacity : null;
        var custom = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var attribute in reference.Element.Attributes)
            if (custom.Count < 16 && attribute.Value.Length <= 1024 && !attribute.Value.TrimStart().StartsWith('{') &&
                source.Recognition.SupportsNativeCustomLiteral(component.Identity, attribute.Name))
                custom.Add(attribute.Name, WebUtility.HtmlDecode(attribute.Value));
        var values = new NativePreviewValues(Dimension("Width", model.Width), Dimension("Height", model.Height),
            Literal("Margin"), Literal("HorizontalAlignment"), Literal("VerticalAlignment"), opacity,
            Literal("Background"), Literal("Foreground"), Literal("Text"), Literal("Content"),
            Literal("Padding"), Literal("BorderBrush"), Literal("BorderThickness"), Literal("CornerRadius"), Literal("FontSize"),
            custom.Count == 0 ? null : JsonSerializer.Serialize(custom));
        return new(NativePreviewClient.ProtocolVersion, Guid.Empty, VM.DocumentSessionId, model.Id,
            project, component.Identity.AssemblyName, component.Identity.FullName, values, ActualThemeVariant == ThemeVariant.Dark,
            ReadApplicationResources: true);
    }

    private async void RenderNativePreview_Click(object? sender, RoutedEventArgs e)
    {
        if (_nativePreviewCancellation != null || _attachedViewModel?.ActiveAxamlSourceDocument?.Recognition is not { } recognition
            || GetNativePreviewRequest(VM.SelectedControl) is not { } request)
            return;
        using var cancellation = new CancellationTokenSource();
        _nativePreviewCancellation = cancellation;
        _pendingNativePreview = request;
        try
        {
            if (!ReferenceEquals(_nativePreviewPermission, recognition))
            {
                var accepted = await _hostServices.Dialogs.ShowAsync(new DesignerDialogRequest(
                    DesignerDialogKind.Confirmation, "Нативный снимок компонента",
                    "Preview выполнит код из собранного проекта и его зависимостей. Отдельный процесс имеет те же права доступа к файлам и сети. Разрешайте запуск только для доверенного проекта.",
                    request.Project.ProjectPath, "Разрешить для открытого документа", "Отмена"), cancellation.Token);
                if (accepted != DesignerDialogResult.Accepted || cancellation.IsCancellationRequested ||
                    !ReferenceEquals(_attachedViewModel?.ActiveAxamlSourceDocument?.Recognition, recognition)) return;
                _nativePreviewPermission = recognition;
                ResetNativePreviewButton.IsVisible = true;
            }

            VM.StatusText = "Формируем нативный снимок компонента…";
            var result = await NativePreviewClient.RenderAsync(request with { RequestId = Guid.NewGuid() }, cancellation.Token);
            if (cancellation.IsCancellationRequested || !ReferenceEquals(_nativePreviewPermission, recognition)
                || !ReferenceEquals(_attachedViewModel?.ActiveAxamlSourceDocument?.Recognition, recognition)
                || request != GetNativePreviewRequest(VM.SelectedControl)) return;
            DropNativePreviewBitmap();
            if (result.Png != null)
            {
                using var buffer = new MemoryStream(result.Png, writable: false);
                _nativePreviewBitmap = new Bitmap(buffer);
                _nativePreviewSnapshot = request;
            }
            VM.StatusText = result.Diagnostic;
            ScheduleDesignerRender();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (cancellation.IsCancellationRequested || _attachedViewModel is null) return;
            DropNativePreviewBitmap();
            VM.StatusText = "Нативный снимок недоступен. " + error.Message;
            ScheduleDesignerRender();
        }
        finally { _nativePreviewCancellation = null; _pendingNativePreview = null; }
    }

    private void ResetNativePreview_Click(object? sender, RoutedEventArgs e)
    {
        ResetNativePreview();
        VM.StatusText = "Разрешение нативного Preview сброшено.";
        ScheduleDesignerRender();
    }

    private void RefreshNativePreviewContext()
    {
        var current = GetNativePreviewRequest(_attachedViewModel?.SelectedControl);
        NativePreviewActions.IsVisible = current != null;
        if (_pendingNativePreview != null && _pendingNativePreview != current) _nativePreviewCancellation?.Cancel();
        if (!ReferenceEquals(_nativePreviewPermission, _attachedViewModel?.ActiveAxamlSourceDocument?.Recognition))
            ResetNativePreview();
        if (_nativePreviewSnapshot != null && _nativePreviewSnapshot != current)
            DropNativePreviewBitmap();
    }

    private void ResetNativePreview()
    {
        _nativePreviewPermission = null;
        _nativePreviewCancellation?.Cancel();
        ResetNativePreviewButton.IsVisible = false;
        DropNativePreviewBitmap();
    }

    private void DropNativePreviewBitmap()
    {
        _nativePreviewSnapshot = null;
        _nativePreviewBitmap?.Dispose();
        _nativePreviewBitmap = null;
    }

    private Image? NativePreviewImage(DesignControlModel control)
    {
        if (_nativePreviewBitmap == null || _nativePreviewSnapshot != GetNativePreviewRequest(control)) return null;
        var image = new Image { Source = _nativePreviewBitmap, Stretch = Stretch.Uniform };
        ToolTip.SetTip(image, "Нативный снимок · 96 DPI");
        return image;
    }
}
