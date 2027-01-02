using Avalonia.Threading;
using AvaloniaDesigner.Host.Protocol;
using FormDesigner.DesignerSystem;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.Models;
using FormDesigner.ViewModels;
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaDesigner.VsHost;

/// <summary>
/// Only Visual Studio persists the original document. After disconnect or a
/// rejected patch the editor can export its changes as a separate text copy.
/// </summary>
public sealed partial class VsHostBridge : IDisposable
{
    private readonly MainWindowViewModel _viewModel;
    private readonly VsHostWindow _window;
    private readonly string _pipeName;
    private readonly AxamlImportService _importService = new();
    private readonly CancellationTokenSource _cancellation = new();
    private NamedPipeProtocolConnection? _connection;
    private OpenDocumentPayload? _document;
    private string _sessionId = string.Empty;
    private PendingPatch? _pendingPatch;
    private sealed record PendingPatch(string RequestId, string DocumentId, long BaseVersion, string Text, string DesignerSnapshot);
    private PendingRefresh? _pendingRefresh;
    private sealed record PendingRefresh(string RequestId, string DocumentId, long Version, string Checksum,
        DesignerDocumentSession Session, long Revision, string? Primary, string[] Selection,
        bool ExplicitReload, string? PatchId, string? ConfirmedSnapshot);
    private bool _started;
    private bool _disposed;
    private bool _requiresReload;

    public VsHostBridge(MainWindowViewModel viewModel, VsHostWindow window, string pipeName)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _pipeName = string.IsNullOrWhiteSpace(pipeName)
            ? throw new ArgumentException("Pipe name is required.", nameof(pipeName))
            : pipeName;
        _window.HasPendingDocumentChanges = HasPendingDocumentChanges;
    }

    public void Start()
    {
        if (_started)
            return;

        _started = true;
        Log("VSHOST_START", $"pipe={_pipeName}");
        _ = AcceptAndRunAsync();
    }

    public async Task ApplyAsync()
    {
        if (_window.SaveRecoveryCopy != null) { SetStatus(_window.InspectorHint() ?? RecoveryHint); return; }
        if(_requiresReload){SetStatus("Состояние буфера не подтверждено. Перезагрузите AXAML из Visual Studio перед Apply.");return;}
        if (_pendingPatch is not null)
        {
            SetStatus("Ожидается подтверждение предыдущего patch от Visual Studio.");
            return;
        }
        if (_document is null)
        {
            SetStatus("Нет открытого AXAML-документа.");
            return;
        }

        if (_connection is null)
        {
            SetStatus("Visual Studio отключена. Изменения не отправлены.");
            return;
        }

        try
        {
            if (!_viewModel.IsAxamlRoundTripDocument || _viewModel.DocumentSessionId != _sessionId)
                throw new InvalidOperationException("AXAML session has changed. Reload the Visual Studio document before applying.");
            Log("VSHOST_PATCH_CREATE_START", $"document={_document.FilePath}; baseVersion={_document.Version}; baseChecksum={_document.Checksum}");
            var patch = await Dispatcher.UIThread.InvokeAsync(() => _viewModel.CreateActiveAxamlPatch(_document.Text));
            if (!patch.CanApply)
            {
                SetStatus(patch.ExternalChangeDetected
                    ? "AXAML был изменён в Visual Studio. Перезагрузите документ."
                    : "Изменение не поддерживается в этом AXAML. Исходный текст сохранён без изменений.");
                Log("VSHOST_PATCH_CREATE_FAILED", $"externalChange={patch.ExternalChangeDetected}; diagnostics={string.Join(",", patch.Diagnostics.Select(d => d.Code))}");
                return;
            }

            if (!patch.HasChanges)
            {
                SetStatus("Изменений для применения нет.");
                return;
            }

            var requestId = Guid.NewGuid().ToString("N");
            var payload = new ApplyDesignerPatchPayload
            {
                ExpectedVersion = _document.Version,
                ExpectedChecksum = _document.Checksum,
                Edits = patch.Edits.Select(edit => new TextEditPayload
                {
                    Start = edit.Start,
                    Length = edit.Length,
                    NewText = edit.NewText
                }).ToList()
            };

            _pendingRefresh = null;
            _pendingPatch = new PendingPatch(requestId, _documentId, _document.Version, patch.PatchedText,
                _viewModel.ActiveSession.CurrentSnapshot);
            // The submitted state must remain reachable by Undo even if the
            // next gesture finishes inside the grouping interval, before ACK.
            _viewModel.ActiveSession.LastHistoryMutationUtc = DateTime.MinValue;
            Log("VSHOST_PATCH_CREATED", $"document={_document.FilePath}; edits={payload.Edits.Count}; baseVersion={payload.ExpectedVersion}; baseChecksum={payload.ExpectedChecksum}");
            await _connection.SendAsync(DesignerHostMessageTypes.ApplyDesignerPatch, requestId, _documentId, payload, _cancellation.Token);
            if (_pendingPatch?.RequestId == requestId)
                SetStatus("Изменения отправлены в Visual Studio...");
            Log("VSHOST_PATCH_SENT", $"document={_document.FilePath}; edits={payload.Edits.Count}; version={payload.ExpectedVersion}");
        }
        catch (Exception ex)
        {
            _pendingPatch = null;
            _requiresReload=true;
            SetStatus($"Не удалось подготовить изменения: {ex.Message}");
            Log("VSHOST_PATCH_CREATE_FAILED", ex.ToString());
        }
    }

    public Task RequestReloadAsync() => RequestSnapshotAsync(explicitReload: true);
    public Task RequestProjectRefreshAsync() => RequestSnapshotAsync(explicitReload: false);

    private async Task RequestSnapshotAsync(bool explicitReload)
    {
        if (_document is null || _connection is null || (!explicitReload && _requiresReload) ||
            _viewModel.DocumentSessionId != _sessionId)
        {
            SetStatus(explicitReload ? "Visual Studio недоступна для перезагрузки."
                : "Перед обновлением компонентов перезагрузите AXAML из Visual Studio.");
            return;
        }
        if (!explicitReload && HasPendingDocumentChanges())
        {
            SetStatus("Перед обновлением компонентов примените изменения AXAML и дождитесь подтверждения Visual Studio.");
            return;
        }

        // Discard covers only the confirmed state. Keep an in-flight Apply until its ACK
        // or a successful explicit reconciliation, even when the read itself fails.
        var id = Guid.NewGuid().ToString("N");
        _pendingRefresh = null;
        try
        {
            var session = _viewModel.ActiveSession;
            _pendingRefresh = new PendingRefresh(id, _documentId, _document.Version, _document.Checksum,
                session, session.Revision, session.SelectedControl?.Id, session.SelectedControlIds.ToArray(),
                explicitReload, _pendingPatch?.RequestId, explicitReload ? _viewModel.CaptureLiveDocumentSnapshot() : null);
            SetStatus(explicitReload ? "Запрошен актуальный AXAML из Visual Studio..." : "Запрошено обновление компонентов проекта...");
            var type = explicitReload ? DesignerHostMessageTypes.ReloadRequested : DesignerHostMessageTypes.ProjectRefreshRequested;
            await _connection.SendAsync(type, id, _documentId, new EmptyPayload(), _cancellation.Token);
        }
        catch (Exception ex)
        {
            if (_pendingRefresh is null || _pendingRefresh.RequestId == id)
            {
                _pendingRefresh = null;
                SetStatus($"Не удалось запросить данные из Visual Studio: {ex.Message}");
            }
        }
    }

    private bool IsCurrentRefresh(DesignerHostEnvelope request) =>
        !_disposed && _document is not null &&
        _pendingRefresh is { } refresh && request.RequestId == refresh.RequestId &&
        refresh.ExplicitReload == (request.MessageType == DesignerHostMessageTypes.ReloadDocument) &&
        (refresh.ExplicitReload || !_requiresReload) && _pendingPatch?.RequestId == refresh.PatchId &&
        request.DocumentId == refresh.DocumentId && refresh.DocumentId == _documentId &&
        _document.Version == refresh.Version && _document.Checksum == refresh.Checksum &&
        ReferenceEquals(refresh.Session, _viewModel.ActiveSession) && refresh.Session.Revision == refresh.Revision &&
        refresh.Primary == refresh.Session.SelectedControl?.Id && refresh.Selection.SequenceEqual(refresh.Session.SelectedControlIds);

    private Task RejectRefreshAsync(DesignerHostEnvelope request)
    {
        var reload = request.MessageType == DesignerHostMessageTypes.ReloadDocument;
        var message = (reload ? "Перезагрузка отменена." : "Обновление компонентов отменено.") +
            " Документ или выделение изменились. Локальные правки сохранены в редакторе.";
        if (_pendingRefresh?.RequestId == request.RequestId)
            SetStatus(message);
        return SendErrorAsync(request, reload ? "RELOAD_STALE" : "PROJECT_CONTEXT_STALE", message);
    }

    private string _documentId = string.Empty;

    private async Task AcceptAndRunAsync()
    {
        while(!_disposed&&!_cancellation.IsCancellationRequested)
            if(!await RunConnectionAsync())break;
    }

    private async Task<bool> RunConnectionAsync()
    {
        var connected=false;
        try
        {
            using var server = NamedPipeProtocolConnection.CreateServer(_pipeName);
            await server.WaitForConnectionAsync(_cancellation.Token);
            _connection = new NamedPipeProtocolConnection(server);
            connected=true;
            _window.SaveRecoveryCopy = null;
            _connectionGeneration++;
            SetStatus("Visual Studio подключена.");
            Log("VSHOST_PROTOCOL_HANDSHAKE", "pipe connected");

            while (!_cancellation.IsCancellationRequested)
            {
                var message = await _connection.ReceiveAsync(_cancellation.Token);
                if (message is null)
                    break;
                await Dispatcher.UIThread.InvokeAsync(() => HandleMessageAsync(message));
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SetStatus($"Visual Studio bridge error: {ex.Message}");
            Log("VSHOST_DISCONNECTED", ex.ToString());
        }
        finally
        {
            _connection?.Dispose();
            _connection = null;
            _pendingRefresh = null;
            if(connected){_pendingPatch=null;_requiresReload=_document is not null;}
            if (!_disposed)
            {
                if (connected && _document != null)
                    _window.SaveRecoveryCopy = SaveRecoveryCopyAsync;
                SetStatus(_window.SaveRecoveryCopy != null ? _window.InspectorHint() ?? RecoveryHint : "Avalonia Designer отключён от Visual Studio.");
            }
            Log("VSHOST_DISCONNECTED", "pipe closed");
        }
        return connected;
    }

    private async Task HandleMessageAsync(DesignerHostEnvelope message)
    {
        if (message.ProtocolVersion != DesignerHostProtocol.CurrentVersion)
        {
            await SendErrorAsync(message, "PROTOCOL_VERSION_MISMATCH", $"Expected {DesignerHostProtocol.CurrentVersion}, got {message.ProtocolVersion}.");
            return;
        }

        switch (message.MessageType)
        {
            case DesignerHostMessageTypes.Hello:
                await SendAsync(DesignerHostMessageTypes.HelloAck, message, new HelloAckPayload
                {
                    HostVersion = typeof(VsHostBridge).Assembly.GetName().Version?.ToString() ?? "1.0",
                    ProtocolVersion = DesignerHostProtocol.CurrentVersion
                });
                break;

            case DesignerHostMessageTypes.OpenDocument:
            case DesignerHostMessageTypes.ReloadDocument:
            case DesignerHostMessageTypes.ProjectRefreshDocument:
                var document = _connection?.GetPayload<OpenDocumentPayload>(message);
                if (document is null)
                {
                    await SendErrorAsync(message, "DOCUMENT_PAYLOAD_MISSING", "OpenDocument payload is missing.");
                    return;
                }
                if (message.MessageType == DesignerHostMessageTypes.ReloadDocument)
                    Log("VSHOST_DOCUMENT_RELOAD", $"document={message.DocumentId}");
                try
                {
                    await OpenDocumentAsync(message.DocumentId, document, message);
                }
                finally
                {
                    if ((message.MessageType is DesignerHostMessageTypes.ProjectRefreshDocument or DesignerHostMessageTypes.ReloadDocument) &&
                        message.RequestId == _pendingRefresh?.RequestId)
                        _pendingRefresh = null;
                }
                break;

            case DesignerHostMessageTypes.DocumentChanged:
                await HandleDocumentChangedAsync(message);
                break;

            case DesignerHostMessageTypes.PatchApplied:
                var applied = _connection?.GetPayload<PatchAppliedPayload>(message);
                if (applied is not null)
                    await PatchAppliedAsync(message, applied);
                break;

            case DesignerHostMessageTypes.Error:
                var error = _connection?.GetPayload<ErrorPayload>(message);
                if (error?.Code is "PROJECT_REFRESH_FAILED" or "RELOAD_FAILED")
                {
                    if (message.DocumentId == _documentId && message.RequestId == _pendingRefresh?.RequestId)
                    {
                        _pendingRefresh = null;
                        SetStatus(error.Message);
                    }
                    return;
                }
                // A failed Apply has the same lifetime as its positive ACK. An old failure
                // must not put a successfully reloaded document back into recovery.
                if (error is not null && message.DocumentId == _documentId
                    && _pendingPatch is { } failed && message.RequestId == failed.RequestId)
                {
                    _pendingRefresh = null;
                    _pendingPatch = null;
                    _requiresReload=true;
                    HandleBridgeError(error);
                }
                break;

            case DesignerHostMessageTypes.CloseDocument:
                if (message.DocumentId != _documentId)
                    return;
                _window.SaveRecoveryCopy = null;
                _document = null;
                _pendingRefresh = null;
                _documentId = string.Empty;
                _pendingPatch = null;
                _requiresReload=true;
                SetStatus("Документ закрыт в Visual Studio.");
                break;

            case DesignerHostMessageTypes.HostShutdown:
                if (MustKeepHostOpen())
                {
                    ReportShutdownCancelled();
                    return;
                }
                // Building the source patch updates the session. Capture its revision
                // afterwards, and keep the bridge alive until the queued UI turn ends.
                var session = _viewModel.ActiveSession;
                var revision = session.Revision;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_disposed) return;
                    if (!ReferenceEquals(session, _viewModel.ActiveSession) || session.Revision != revision ||
                        MustKeepHostOpen())
                    {
                        ReportShutdownCancelled();
                        return;
                    }
                    Dispose();
                    _window.CloseForBridgeShutdown();
                });
                break;

            default:
                await SendErrorAsync(message, "UNSUPPORTED_MESSAGE", $"Message '{message.MessageType}' is not supported by VsHost.");
                break;
        }
    }

    private async Task OpenDocumentAsync(string documentId, OpenDocumentPayload document, DesignerHostEnvelope request)
    {
        var reload = request.MessageType == DesignerHostMessageTypes.ReloadDocument;
        var requested = reload || request.MessageType == DesignerHostMessageTypes.ProjectRefreshDocument;
        if (requested && (!IsCurrentRefresh(request) || document.FilePath != _document!.FilePath))
        {
            await RejectRefreshAsync(request);
            return;
        }
        var calculatedChecksum = DesignerHostProtocol.ComputeChecksum(document.Text);
        Log("VSHOST_OPEN_DOCUMENT_RECEIVED", $"documentId={documentId}; version={document.Version}; textLength={document.Text.Length}; checksum={document.Checksum}; calculatedChecksum={calculatedChecksum}");
        if (!reload && _pendingPatch is not null)
        {
            await SendErrorAsync(request, "PATCH_PENDING", "Wait for the pending patch acknowledgement before reloading.");
            return;
        }
        if (!string.Equals(document.Checksum, calculatedChecksum, StringComparison.Ordinal))
        {
            await SendErrorAsync(request, "DOCUMENT_CHECKSUM_MISMATCH", "The AXAML snapshot checksum does not match its text.");
            return;
        }
        if (_document is not null && documentId == _documentId
            && (document.Version < _document.Version
                || (document.Version == _document.Version && document.Checksum != _document.Checksum)))
        {
            await SendErrorAsync(request, "SOURCE_VERSION_CONFLICT", "The received snapshot is older than the active AXAML session.");
            return;
        }

        try
        {
            // Both OpenDocument and DocumentChanged replace the entire workspace.
            if (!requested && MustKeepWorkspaceOnOpen())
            {
                await RejectOpenAsync(request);
                return;
            }
            Log("VSHOST_DOCUMENT_RECEIVED", $"path={document.FilePath}; version={document.Version}; targetFramework={document.TargetFramework}");
            Log("VSHOST_AXAML_IMPORT_START", $"path={document.FilePath}; length={document.Text.Length}");
            AxamlTypeRecognition? recognition = null;
            if (document.ProjectContext is { } context && !string.IsNullOrWhiteSpace(document.ProjectPath))
            {
                var activeSession = _viewModel.ActiveSession;
                var revision = activeSession.Revision;
                var activeDocument = _document;
                var inputs = new ProjectAssemblyContext(document.ProjectPath, context.TargetPath, context.OutputPath,
                    context.AssemblyName, document.TargetFramework, context.AssetsFile);
                recognition = await Task.Run(() =>
                {
                    var catalog = ProjectAssemblyDiscovery.Discover(inputs);
                    _ = catalog.ProjectControls.Count;
                    return catalog;
                }, _cancellation.Token);
                if (_disposed || (!reload && _pendingPatch != null) || !ReferenceEquals(activeDocument, _document)
                    || !ReferenceEquals(activeSession, _viewModel.ActiveSession) || revision != activeSession.Revision)
                {
                    if (!_disposed && requested)
                        await RejectRefreshAsync(request);
                    else if (!_disposed)
                        await SendErrorAsync(request, "PROJECT_CONTEXT_STALE", "Документ изменился при обнаружении компонентов. Откройте его заново после применения правок.");
                    return;
                }
                Log("VSHOST_PROJECT_COMPONENTS", $"count={recognition.ProjectControls.Count}; diagnostics={recognition.Diagnostics.Count}");
            }
            var result = _importService.Import(document.Text, document.FilePath, recognition: recognition);
            if (!result.CapabilityReport.CanOpen)
            {
                var details = string.Join(Environment.NewLine, result.CapabilityReport.Entries.Select(entry => entry.Message));
                SetStatus($"Не удалось разобрать AXAML: {details}");
                await SendErrorAsync(request, "AXAML_IMPORT_FAILED", details);
                return;
            }

            var loaded = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // No yield between the final check and replacing the session. A clean Undo
                // can still leave a new Redo branch, so dirty alone is insufficient.
                if (!requested && MustKeepWorkspaceOnOpen()) return false;
                if (requested && (!IsCurrentRefresh(request) || (reload
                    ? _window.HasInspectorDraft || _pendingRefresh!.ConfirmedSnapshot != _viewModel.CaptureLiveDocumentSnapshot()
                    : HasPendingDocumentChanges())))
                    return false;
                _pendingRefresh = null;
                _viewModel.LoadAxamlImportedDocument(result, document.FilePath);
                if (reload) _pendingPatch = null;
                _window.Title = $"Avalonia UI Visual Designer - {System.IO.Path.GetFileName(document.FilePath)} - Visual Studio bridge";
                return true;
            });
            if (!loaded)
            {
                if (requested) await RejectRefreshAsync(request);
                else await RejectOpenAsync(request);
                return;
            }

            Log("AXAML_SESSION_REOPEN", $"oldVersion={_document?.Version}; newVersion={document.Version}; oldChecksum={_document?.Checksum}; receivedChecksum={document.Checksum}; calculatedChecksum={calculatedChecksum}");
            _document = document;
            _window.SaveRecoveryCopy = null;
            _requiresReload=false;
            _documentId = documentId;
            _sessionId = _viewModel.DocumentSessionId;
            Log("AXAML_SESSION_CREATED", $"documentId={documentId}; session={_sessionId}; kind={_viewModel.DocumentKind}; version={document.Version}; checksum={document.Checksum}");
            SetStatus(recognition is { Diagnostics.Count: > 0 }
                ? result.CapabilityReport.StatusMessage + " " + recognition.Diagnostics[0] : result.CapabilityReport.StatusMessage);
            Log("AXAML_IMPORT_CAPABILITY", $"level={result.CapabilityReport.Level}; supported={result.Document.Controls.Count}; opaque={result.Diagnostics.Count(d => d.Code == "AXAML_IMPORT_UNKNOWN_NODE_PRESERVED")}; warnings={result.CapabilityReport.Entries.Count(e => e.Level != AxamlCapabilityLevel.FullyEditable)}; errors=0");
            Log("VSHOST_AXAML_IMPORT_SUCCESS", $"controls={result.Document.Controls.Count}; capability={result.CapabilityReport.Level}");
            Log("VSHOST_SURFACE_ATTACHED", $"document={documentId}; surface=FormDesigner.Views.DesignerSurface");
            await SendAsync(DesignerHostMessageTypes.DocumentOpened, request, ToOpenedPayload(result, result.CapabilityReport.CanSafelyPatch));
        }
        catch (Exception ex)
        {
            SetStatus($"AXAML Preview не удалось открыть: {ex.Message}");
            Log("VSHOST_AXAML_IMPORT_FAILED", ex.ToString());
            await SendErrorAsync(request, "AXAML_IMPORT_FAILED", ex.Message, ex.ToString());
        }
    }

    private bool MustKeepHostOpen() =>
        _pendingRefresh is { ExplicitReload: true } || HasUnappliedWorkspaceChanges();

    // The first VS snapshot replaces the host's JSON seed. Once a document was
    // opened, switching forms or receiving CloseDocument must not restore that exemption.
    private bool MustKeepWorkspaceOnOpen() =>
        (_sessionId.Length != 0 || _viewModel.IsAxamlRoundTripDocument) && HasUnappliedWorkspaceChanges();

    private Task RejectOpenAsync(DesignerHostEnvelope request)
    {
        var message = _requiresReload
            ? "Состояние буфера Visual Studio не подтверждено. Проверьте правки и историю изменений перед перезагрузкой AXAML."
            : "В Designer есть неприменённые изменения. Проверьте правки во всех открытых формах перед открытием AXAML.";
        SetStatus(message);
        return SendErrorAsync(request, _requiresReload ? "RECOVERY_RELOAD_REQUIRED" : "UNSAVED_DESIGNER_CHANGES", message);
    }

    private bool HasUnappliedWorkspaceChanges() =>
        HasPendingDocumentChanges() ||
        // With no matching VS baseline a live edit can precede the workspace dirty flag.
        (_viewModel.IsAxamlRoundTripDocument && (_document is null || _viewModel.DocumentSessionId != _sessionId)
            && HasUnappliedSourceChanges());

    private void ReportShutdownCancelled() =>
        SetStatus("Visual Studio завершает соединение. Документ остаётся в Designer. Автоматическое закрытие отменено.");

    private bool HasLiveChanges()
    {
        try { return _viewModel.CaptureLiveDocumentSnapshot() != _viewModel.ActiveSession.CurrentSnapshot; }
        catch (Exception error)
        {
            Log("VSHOST_SOURCE_CHANGE_CHECK_FAILED", error.ToString());
            return true;
        }
    }

    private bool HasPendingDocumentChanges()
    {
        // Designer preferences (e.g. snapping) change the workspace snapshot but have
        // no representation in the VS buffer. Only trust a matching, acknowledged session.
        if (_pendingPatch is not null || _window.HasInspectorDraft) return true;
        // Reading a patch persists the active snapshot. Never advance the baseline
        // of a gesture that has not yet registered its Undo entry.
        if (_viewModel.IsUndoBatchActive && HasLiveChanges()) return true;
        if (_document is null || _viewModel.DocumentSessionId != _sessionId
            || !_viewModel.IsAxamlRoundTripDocument)
            return _viewModel.HasUnsavedWorkspaceChanges;
        // A lost ACK can leave a clean Undo against an outdated baseline. Keep its
        // Redo until reconciliation, but never block switching after CloseDocument.
        if (_requiresReload)
            return _viewModel.HasUnsavedWorkspaceChanges || _viewModel.ActiveSession.CanRedo || HasLiveChanges();
        if (HasUnappliedSourceChanges()) return true;
        if (!_viewModel.HasUnsavedWorkspaceChanges) return false;
        if (_viewModel.CurrentProject.Forms.Any(f => f != _viewModel.ActiveFormDocument && f.IsDirty)) return true;

        // An empty patch alone cannot rule out unsaved project data (e.g. BindingSources).
        var session = _viewModel.ActiveSession;
        if (string.IsNullOrEmpty(session.SavedSnapshot)) return true;
        try
        {
            if (JsonNode.Parse(session.SavedSnapshot) is not JsonObject saved ||
                JsonNode.Parse(session.CurrentSnapshot) is not JsonObject current) return true;
            foreach (var key in new[] {
                nameof(DesignerDocumentFileModel.IsGridSnapEnabled), nameof(DesignerDocumentFileModel.IsControlSnapEnabled),
                nameof(DesignerDocumentFileModel.SnapStep), nameof(DesignerDocumentFileModel.SnapThreshold),
                nameof(DesignerDocumentFileModel.IsCanvasSnappingEnabled), nameof(DesignerDocumentFileModel.IsDesignerGridVisible),
                nameof(DesignerDocumentFileModel.IsSmartGuidesEnabled), nameof(DesignerDocumentFileModel.IsDistanceHintsEnabled)
            })
            {
                saved.Remove(key);
                current.Remove(key);
            }
            return !JsonNode.DeepEquals(saved, current);
        }
        catch (System.Text.Json.JsonException) { return true; }
    }

    private bool HasUnappliedSourceChanges()
    {
        if (!_viewModel.IsAxamlRoundTripDocument)
            return _viewModel.HasUnsavedChanges;
        try
        {
            var patch = _viewModel.CreateActiveAxamlPatch(_document?.Text);
            return patch.HasChanges || (!patch.CanApply && _viewModel.HasUnsavedChanges);
        }
        catch (Exception error)
        {
            Log("VSHOST_SOURCE_CHANGE_CHECK_FAILED", error.ToString());
            return true; // Never discard state when it cannot be validated.
        }
    }

    private async Task PatchAppliedAsync(DesignerHostEnvelope message, PatchAppliedPayload applied)
    {
        var pending = _pendingPatch;
        if (_document is null || pending is null || message.DocumentId != pending.DocumentId
            || message.RequestId != pending.RequestId || applied.Version <= pending.BaseVersion
            || _viewModel.DocumentSessionId != _sessionId)
        {
            Log("VSHOST_PATCH_APPLY_FAILED", "reason=stale-or-unexpected-acknowledgement");
            return;
        }

        _pendingRefresh = null;
        if (!string.Equals(applied.Checksum, DesignerHostProtocol.ComputeChecksum(applied.Text), StringComparison.Ordinal)
            || applied.Text != pending.Text)
        {
            SetStatus("Visual Studio вернула некорректное подтверждение patch.");
            Log("VSHOST_PATCH_APPLY_FAILED", "reason=checksum-mismatch");
            _pendingPatch = null;
            _requiresReload=true;
            return;
        }

        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => _viewModel.MarkAxamlRoundTripSaved(_document.FilePath, applied.Text, pending.DesignerSnapshot));
        }
        catch(Exception error)
        {
            _pendingPatch=null;_requiresReload=true;
            SetStatus("ACK не удалось синхронизировать. Перезагрузите фактический буфер Visual Studio.");
            Log("VSHOST_PATCH_APPLY_FAILED",error.ToString());return;
        }
        _document.Text = applied.Text;
        _document.Version = applied.Version;
        _document.Checksum = applied.Checksum;
        _pendingPatch = null;
        SetStatus("Изменения применены к буферу Visual Studio. Нажмите Ctrl+S для сохранения.");
        Log("VSHOST_PATCH_APPLIED", $"acknowledgedVersion={applied.Version}");
    }

    private void HandleBridgeError(ErrorPayload error)
    {
        if (string.Equals(error.Code, "SOURCE_VERSION_CONFLICT", StringComparison.Ordinal))
        {
            // Only a rejection correlated with the outstanding Apply reaches here.
            // Keep the original snapshot as the base for a local copy until reload.
            _window.SaveRecoveryCopy = SaveRecoveryCopyAsync;
            SetStatus(RecoveryHint);
            Log("VSHOST_DOCUMENT_RELOAD", "reason=source-version-conflict");
            return;
        }

        SetStatus(error.Message);
        Log("VSHOST_BRIDGE_ERROR", $"code={error.Code}; details={error.Details}");
    }

    private static DocumentOpenedPayload ToOpenedPayload(AxamlImportResult result, bool canEdit) => new()
    {
        CanEdit = canEdit,
        CapabilityLevel = result.CapabilityReport.Level.ToString(),
        Status = result.CapabilityReport.StatusMessage,
        Capabilities = result.CapabilityReport.Entries.Select(entry => new CapabilityEntryPayload
        {
            Subject = entry.Subject,
            Level = entry.Level.ToString(),
            Message = entry.Message
        }).ToList()
    };

    private Task SendAsync<TPayload>(string messageType, DesignerHostEnvelope request, TPayload payload)
    {
        return _connection?.SendAsync(messageType, request.RequestId, request.DocumentId, payload, _cancellation.Token)
            ?? Task.CompletedTask;
    }

    private Task SendErrorAsync(DesignerHostEnvelope request, string code, string message, string details = "") =>
        SendAsync(DesignerHostMessageTypes.Error, request, new ErrorPayload { Code = code, Message = message, Details = details });

    private void SetStatus(string value)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            _window.SetBridgeStatus(value);
            return;
        }

        Dispatcher.UIThread.Post(() => _window.SetBridgeStatus(value));
    }

    private void Log(string eventName, string details)
    {
        System.Diagnostics.Trace.WriteLine($"{eventName}: {details}");
        void Write() => _viewModel.LogWorkspace(FormDesigner.Models.WorkspaceLogLevel.Info,
            MainWindowViewModel.OutputCategoryDiagnostics, eventName, details);
        if (Dispatcher.UIThread.CheckAccess()) Write();
        else Dispatcher.UIThread.Post(Write);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _pendingRefresh = null;
        _window.HasPendingDocumentChanges = null;
        _window.SaveRecoveryCopy = null;
        _cancellation.Cancel();
        _connection?.Dispose();
        _cancellation.Dispose();
    }
}
