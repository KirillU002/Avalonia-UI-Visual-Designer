using FormDesigner.DesignerSystem.AxamlRoundTrip;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FormDesigner.DesignerSystem.NativePreview;

public sealed record NativePreviewValues(double Width, double Height, string? Margin = null,
    string? HorizontalAlignment = null, string? VerticalAlignment = null, double? Opacity = null,
    string? Background = null, string? Foreground = null, string? Text = null, string? Content = null,
    string? Padding = null, string? BorderBrush = null, string? BorderThickness = null,
    string? CornerRadius = null, string? FontSize = null, string? CustomLiterals = null);

public sealed record NativePreviewRequest(int Version, Guid RequestId, string DocumentId, string ComponentId,
    ProjectAssemblyContext Project, string AssemblyName, string TypeName, NativePreviewValues Values, bool Dark,
    bool ReadApplicationResources = false);

public sealed record NativePreviewResult(int Version, Guid RequestId, string TypeName, byte[]? Png,
    string Diagnostic, string[] VisualTypes, double RenderMilliseconds);

internal static class NativePreviewProtocol
{
    internal const int Version = 1;
    internal const int MaximumWidth = 768;
    internal const int MaximumHeight = 576;
    internal const int MaximumRequest = 32 * 1024;
    internal const int MaximumReply = 3 * 1024 * 1024;

    internal static async Task<T> ReadAsync<T>(Stream stream, int maximum, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maximum) throw new InvalidDataException("Недопустимый размер сообщения Preview.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException("Пустое сообщение Preview.");
    }

    internal static async Task WriteAsync<T>(Stream stream, T value, int maximum, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        if (payload.Length > maximum) throw new InvalidDataException("Превышен размер сообщения Preview.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static bool IsBoundedPng(byte[] bytes) => bytes.Length is >= 33 and <= MaximumReply
        && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
        && BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8, 4)) == 13 && bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)
        && BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4)) is > 0 and <= MaximumWidth
        && BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4)) is > 0 and <= MaximumHeight;
}
