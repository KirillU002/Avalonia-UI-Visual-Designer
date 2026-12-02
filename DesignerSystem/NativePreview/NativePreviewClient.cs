using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FormDesigner.DesignerSystem.NativePreview;

public static class NativePreviewClient
{
    public const int ProtocolVersion = NativePreviewProtocol.Version;

    public static async Task<NativePreviewResult> RenderAsync(NativePreviewRequest request, CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(15));
        var appHost = Path.ChangeExtension(typeof(NativePreviewClient).Assembly.Location, OperatingSystem.IsWindows() ? ".exe" : null);
        var start = new ProcessStartInfo(appHost)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(appHost)!
        };
        start.ArgumentList.Add(NativePreviewWorker.Argument);
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) return Error("Процесс Preview не запущен.");
            // Until the request is written there is no project path or type available to the worker.
            using var job = NativePreviewJob.Own(process);
            _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
            await NativePreviewProtocol.WriteAsync(process.StandardInput.BaseStream, request, NativePreviewProtocol.MaximumRequest, limit.Token)
                .ConfigureAwait(false);
            process.StandardInput.Close();
            var result = await NativePreviewProtocol.ReadAsync<NativePreviewResult>(
                process.StandardOutput.BaseStream, NativePreviewProtocol.MaximumReply, limit.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            if (process.ExitCode != 0 || result.RequestId != request.RequestId || result.Version != ProtocolVersion
                || !string.Equals(result.TypeName, request.TypeName, StringComparison.Ordinal)
                || result.Png is { } png && !NativePreviewProtocol.IsBoundedPng(png))
                return Error("Ответ процесса Preview не соответствует запросу.");
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return Error("Истекло время ожидания нативного Preview."); }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or Win32Exception or JsonException)
        { return Error("Процесс Preview не завершил запрос. " + error.Message); }
        finally
        {
            // This Process instance is exclusively owned by this request.
            try { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().ConfigureAwait(false); } }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        }

        NativePreviewResult Error(string diagnostic) => new(ProtocolVersion, request.RequestId, request.TypeName, null,
            diagnostic, Array.Empty<string>(), 0);
    }
}
