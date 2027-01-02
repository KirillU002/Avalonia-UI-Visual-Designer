using FormDesigner.Models;
using System;
using System.Buffers;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FormDesigner.Services;

public sealed class AutosaveRecoveryService
{
    private const string RecoveryFileName = "active-session.recovery.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string RecoveryDirectoryPath { get; }

    public string RecoveryFilePath => Path.Combine(RecoveryDirectoryPath, RecoveryFileName);

    public AutosaveRecoveryService(string? recoveryDirectoryPath = null)
    {
        RecoveryDirectoryPath = string.IsNullOrWhiteSpace(recoveryDirectoryPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FormDesigner",
                "Recovery")
            : recoveryDirectoryPath;
    }

    private readonly object _gate = new();
    private long _generation;
    private readonly record struct FileStamp(long Length, DateTime Written, string Header);
    private FileStamp? _observed;

    private FileStamp? ReadStamp()
    {
        var file = new FileInfo(RecoveryFilePath);
        if (!file.Exists) return null;
        // Different instances can write the same number of bytes within one
        // filesystem clock tick. Include the session and timestamp in the envelope.
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Span<byte> header = stackalloc byte[1024];
        var count = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        return new FileStamp(file.Length, file.LastWriteTimeUtc, Convert.ToBase64String(header[..count]));
    }

    // Keep the compare-and-replace section short and exclusive across Designer windows.
    private FileStream LockPublication() => new(RecoveryFilePath + ".lock", FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    public Task SaveDraftAsync(RecoveryDraftFileModel draft) =>
        SaveAsync(JsonSerializer.SerializeToUtf8Bytes(draft, JsonOptions), null, null, CancellationToken.None);

    internal Task SaveWorkspaceAsync(RecoveryDraftFileModel header, RecoveryWorkspaceSnapshot snapshot,
        Func<Task<bool>> isCurrent, CancellationToken cancellation) =>
        SaveAsync(JsonSerializer.SerializeToUtf8Bytes(header, JsonOptions), snapshot, isCurrent, cancellation);

    private async Task SaveAsync(byte[] header, RecoveryWorkspaceSnapshot? snapshot,
        Func<Task<bool>>? isCurrent, CancellationToken cancellation)
    {
        long generation;
        FileStamp? expected;
        lock (_gate)
        {
            generation = ++_generation;
            expected = _observed;
        }
        var temp = RecoveryFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await Task.Run(() => WriteTemporary(temp, header, snapshot, cancellation), cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (isCurrent != null && !await isCurrent().ConfigureAwait(false))
                throw new OperationCanceledException();

            // Replace itself can block for hundreds of milliseconds. Even if the
            // dispatcher completes the check inline, keep the file work off it.
            await Task.Run(() =>
            {
                lock (_gate)
                {
                    if (_generation != generation) throw new OperationCanceledException();
                    using var guard = LockPublication();
                    if (ReadStamp() != expected)
                        throw new IOException("Файл восстановления уже изменён. Проверьте черновик в меню восстановления.");
                    cancellation.ThrowIfCancellationRequested();
                    if (expected.HasValue)
                        File.Replace(temp, RecoveryFilePath, destinationBackupFileName: null);
                    else
                        File.Move(temp, RecoveryFilePath);
                    _observed = ReadStamp();
                }
            }, cancellation).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static void WriteTemporary(string path, byte[] header, RecoveryWorkspaceSnapshot? snapshot,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if (snapshot == null)
        {
            output.Write(header);
            return;
        }

        // Keep the v1 envelope byte compatible. Encoding the whole workspace as
        // one JSON string would rent buffers many times larger than the file.
        var reader = new Utf8JsonReader(header);
        while (reader.Read() && !(reader.TokenType == JsonTokenType.PropertyName &&
            reader.CurrentDepth == 1 && reader.ValueTextEquals(nameof(RecoveryDraftFileModel.DocumentJson)))) { }
        if (!reader.Read() || reader.TokenType != JsonTokenType.String || !reader.ValueSpan.IsEmpty)
            throw new JsonException("Ожидалось пустое поле DocumentJson.");
        int split = checked((int)reader.TokenStartIndex + 1);
        output.Write(header.AsSpan(0, split));
        cancellation.ThrowIfCancellationRequested();
        snapshot.WriteTo(new DocumentJsonWriter(output, cancellation), JsonOptions);
        output.Write(header.AsSpan(split));
    }

    // Utf8JsonWriter commits complete spans to Advance. Escape them straight into
    // the outer JSON string, without pooling a buffer for the entire Undo history.
    private sealed class DocumentJsonWriter : IBufferWriter<byte>
    {
        private readonly Stream _output;
        private readonly CancellationToken _cancellation;
        private readonly byte[] _encoded = new byte[64 * 1024];
        private byte[] _input = new byte[64 * 1024];

        public DocumentJsonWriter(Stream output, CancellationToken cancellation)
        {
            _output = output;
            _cancellation = cancellation;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            _cancellation.ThrowIfCancellationRequested();
            if (_input.Length < sizeHint)
            {
                // Consecutive history entries often grow by just a few characters.
                var capacity = Math.Min(Array.MaxLength, _input.Length + _input.Length / 4L);
                _input = new byte[Math.Max(sizeHint, capacity)];
            }
            return _input;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public void Advance(int count)
        {
            ReadOnlySpan<byte> json = _input.AsSpan(0, count);
            while (!json.IsEmpty)
            {
                _cancellation.ThrowIfCancellationRequested();
                var status = JavaScriptEncoder.Default.EncodeUtf8(json, _encoded, out int consumed, out int written);
                if (consumed == 0 || status is not (OperationStatus.Done or OperationStatus.DestinationTooSmall))
                    throw new JsonException("Ошибка кодирования черновика.");
                _output.Write(_encoded, 0, written);
                json = json[consumed..];
            }
        }
    }

    public async Task<RecoveryDraftFileModel?> TryLoadDraftAsync()
    {
        try
        {
            lock (_gate)
            {
                _observed = ReadStamp();
                if (!_observed.HasValue) return null;
            }
            var json = await File.ReadAllTextAsync(RecoveryFilePath).ConfigureAwait(false);
            var draft = JsonSerializer.Deserialize<RecoveryDraftFileModel>(json, JsonOptions);
            return draft is null || string.IsNullOrWhiteSpace(draft.DocumentJson)
                ? null
                : draft;
        }
        catch
        {
            // Inspection must not destroy the last recovery copy. A sharing/IO
            // failure can be transient; damaged JSON may still be recoverable.
            // Deletion belongs to an explicit lifecycle decision by the caller.
            return null;
        }
    }

    public bool TryDeleteDraft()
    {
        try
        {
            lock (_gate)
            {
                ++_generation;
                if (!Directory.Exists(RecoveryDirectoryPath)) { _observed = null; return true; }
                using var guard = LockPublication();
                if (ReadStamp() != _observed) return false;
                if (_observed.HasValue) File.Delete(RecoveryFilePath);
                _observed = null;
                return true;
            }
        }
        catch
        {
            return false;
        }
    }
}
