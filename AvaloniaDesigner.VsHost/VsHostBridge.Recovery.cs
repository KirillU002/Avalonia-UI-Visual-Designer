using FormDesigner.DesignerSystem.Hosting;
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace AvaloniaDesigner.VsHost;

public sealed partial class VsHostBridge
{
    private const string RecoveryHint = "Нет связи с VS. Ctrl+Shift+S — копия AXAML для сравнения.";
    private long _connectionGeneration;
    private bool _savingCopy;

    private async Task SaveRecoveryCopyAsync(IDesignerFilePickerService picker)
    {
        if (_disposed || _savingCopy) return;
        _savingCopy = true;
        try
        {
            var document = _document;
            if (document is null || _connection != null || _viewModel.DocumentSessionId != _sessionId ||
                !_viewModel.IsAxamlRoundTripDocument)
            {
                SetStatus("Копия недоступна. Активная форма не соответствует отключённому документу.");
                return;
            }
            if (_window.InspectorHint(_viewModel.IsPropertyEditorFocused) is { } hint)
            {
                SetStatus(hint);
                return;
            }
            if (_viewModel.IsUndoBatchActive || _viewModel.IsAxamlStructureBusy)
            {
                SetStatus("Завершите редактирование перед созданием копии AXAML.");
                return;
            }

            var generation = _connectionGeneration;
            var session = _viewModel.ActiveSession;
            var revision = session.Revision;
            var snapshot = _viewModel.CaptureLiveDocumentSnapshot();
            bool IsCurrent() => !_disposed && _window.IsVisible && _connection == null &&
                generation == _connectionGeneration && ReferenceEquals(document, _document) &&
                ReferenceEquals(session, _viewModel.ActiveSession) && !session.IsDisposed &&
                _viewModel.DocumentSessionId == _sessionId && session.Revision == revision &&
                !_viewModel.IsUndoBatchActive && !_viewModel.IsAxamlStructureBusy && !_window.HasInspectorDraft &&
                _viewModel.CaptureLiveDocumentSnapshot() == snapshot;

            // Never consult the file on disk or replay a patch to another host.
            var patch = _viewModel.CreateLiveAxamlPatch(document.Text);
            if (!patch.CanApply || !patch.HasChanges)
            {
                SetStatus(!patch.CanApply
                    ? "Не удалось безопасно собрать копию AXAML. Правки остались в редакторе."
                    : session.CanRedo
                        ? "Нет правок AXAML для копии. Отменённую правку можно вернуть через Redo."
                        : "В активном AXAML нет изменений для копии. Данные проекта в неё не входят.");
                return;
            }

            _window.PrepareRecoveryPickerFocus();
            var folder = await picker.SelectFolderAsync("Выберите папку для отдельной копии активного AXAML в формате .txt");
            if (!IsCurrent())
            {
                if (!_disposed) SetStatus("Копия отменена. Документ или соединение изменились.");
                return;
            }
            if (string.IsNullOrWhiteSpace(folder))
            {
                SetStatus("Создание копии AXAML отменено.");
                return;
            }

            // A second .axaml could be picked up by the project's XAML compiler.
            // IPC carries text, not the original disk encoding.
            var name = Path.GetFileNameWithoutExtension(document.FilePath);
            var id = Guid.NewGuid().ToString("N");
            var target = Path.Combine(folder, $"Local-{name}-{id[..8]}.axaml.txt");
            var temp = Path.Combine(folder, $".{id}.tmp");
            var bytes = new UTF8Encoding(false, true).GetBytes(patch.PatchedText);
            var staged = false;
            try
            {
                await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 4096, useAsync: true))
                {
                    staged = true;
                    await stream.WriteAsync(bytes);
                }
                if (!IsCurrent())
                {
                    if (!_disposed) SetStatus("Копия отменена. Документ или соединение изменились.");
                    return;
                }
                File.Move(temp, target, overwrite: false);
                staged = false;
                SetStatus($"Копия AXAML сохранена отдельно. Состояние буфера VS не подтверждено. Файл — {target}");
            }
            finally
            {
                if (staged) File.Delete(temp);
            }
        }
        catch (Exception ex)
        {
            if (!_disposed) SetStatus($"Не удалось сохранить копию AXAML. {ex.Message}");
        }
        finally { _savingCopy = false; }
    }
}
