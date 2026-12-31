using System.Reflection;
using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AvaloniaDesigner.Host.Protocol;
using AvaloniaDesigner.VsHost;
using AvaloniaDesigner.VSIX;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static int RunProjectRefreshChecks(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var scenario in new[]
            {
                "Edited", "Undone", "Selection", "Clean", "CleanWithProject", "Superseded", "WrongSource",
                "ExplicitReload", "Save", "CancelDiscard", "PendingApply", "AfterAck", "CaptureFailed", "Switch"
            })
                VerifyProjectRefresh(folder, scenario);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static int RunExplicitReloadChecks(string folder)
    {
        Directory.CreateDirectory(folder);
        var failures = 0;
        foreach (var scenario in new[]
        {
            "Edited", "Undone", "Selection", "Clean", "CleanWithProject", "Superseded", "NewestFirst",
            "WrongSource", "Switch", "DirtySwitch", "Save", "CancelDiscard", "PendingApply", "AfterAck",
            "CaptureFailed", "ReloadCancel", "ReloadSave", "Discard", "EditAfterDiscard", "EditDuringDialog",
            "AckDuringReload", "MissingAck", "PendingNewEdit", "WrongIntent", "ChangedBeforeSnapshot",
            "LateError", "RecoveryBeforeSnapshot"
        })
        {
            try { VerifyProjectRefresh(folder, scenario, reload: true); }
            catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL EXPLICIT_RELOAD_{scenario} {ex}"); }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void VerifyProjectRefresh(string folder, string scenario, bool reload = false)
    {
        const string source = "<Window xmlns='https://github.com/avaloniaui'><Grid Name='Host'><!--keep--><TextBlock Name='Label' Text='Before'/></Grid></Window>";
        var path = Path.GetFullPath(Path.Combine(folder, scenario + ".axaml"));
        File.WriteAllText(path, source);
        VsDocumentSnapshot Buffer(long version, string text = source) => new()
        {
            DocumentId = path, FilePath = path, Text = text,
            Version = version, Checksum = DesignerHostProtocol.ComputeChecksum(text),
            Project = scenario == "CleanWithProject" && version > 1 ? new OpenDocumentPayload
            {
                ProjectPath = Path.ChangeExtension(path, ".csproj"), TargetFramework = "net8.0",
                ProjectContext = new ProjectContextPayload
                {
                    AssemblyName = typeof(RecognitionProbeControl).Assembly.GetName().Name!,
                    TargetPath = typeof(RecognitionProbeControl).Assembly.Location
                }
            } : null
        };
        var vm = GridFirstVm();
        VsHostWindow window = null!;
        window = new VsHostWindow(CreateClosingHost(() => window)) { DataContext = vm, ShowInTaskbar = false };
        var pipe = $"{DesignerHostProtocol.PipePrefix}.refresh.{Guid.NewGuid():N}";
        using var bridge = new VsHostBridge(vm, window, pipe);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var client = new VsHostBridgeClient(new Microsoft.VisualStudio.Shell.AsyncPackage());
        var requests = Channel.CreateUnbounded<DesignerHostEnvelope>();
        var patches = Channel.CreateUnbounded<(DesignerHostEnvelope Request, ApplyDesignerPatchPayload Patch)>();
        client.ReloadRequested += request => requests.Writer.WriteAsync(request).AsTask();
        client.PatchReceived += (request, patch) => patches.Writer.WriteAsync((request, patch)).AsTask();
        window.ProjectRefreshRequested += async (_, _) => await bridge.RequestProjectRefreshAsync();
        window.ReloadRequested += async (_, _) => await bridge.RequestReloadAsync();
        window.ApplyRequested += async (_, _) => await bridge.ApplyAsync();
        try
        {
            window.Show();
            bridge.Start();
            using var stream = NamedPipeProtocolConnection.CreateClient(pipe);
            Pump(stream.ConnectAsync(cancel.Token));
            using var connection = new NamedPipeProtocolConnection(stream);
            // Real VSIX receive loop and transport. Only the VS buffer and process launcher are replaced.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = client.GetType();
            type.GetField("_connection", flags)!.SetValue(client, connection);
            var receive = (Task)type.GetMethod("ReceiveLoopAsync", flags)!.Invoke(client, new object[] { connection })!;
            Pump(client.OpenDocumentAsync(Buffer(1)));
            void Click(string caption)
            {
                window.UpdateLayout();
                ClickWindowControl(window, window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, caption)),
                    leaveWindow: true);
            }
            DesignerHostEnvelope Request(bool explicitReload = false, bool discard = false)
            {
                Click(explicitReload ? "Перезагрузить из Visual Studio" : "Обновить компоненты");
                if (discard) ClickCloseDecision(window, "Не сохранять");
                var read = requests.Reader.ReadAsync(cancel.Token).AsTask();
                Pump(read);
                var expected = explicitReload ? DesignerHostMessageTypes.ReloadRequested : DesignerHostMessageTypes.ProjectRefreshRequested;
                RequireCapability(read.Result.DocumentId == path && read.Result.MessageType == expected, "Wrong request intent or document");
                return read.Result;
            }
            void Edit(string value = "Local")
            {
                vm.SelectSingleControl(Named4C(vm, "Label"));
                vm.CommitPropertyGridTextEdit(GetPropertyGridRow(vm, "Text"), value);
                vm.EndPropertyGridTextEdit();
                RequireCapability(vm.HasUnsavedChanges && vm.ActiveSession.CanUndo, "Expected undoable edit");
            }
            void Ack(long baseVersion, string expected = "Local", string baselineText = source)
            {
                var read = patches.Reader.ReadAsync(cancel.Token).AsTask();
                Pump(read);
                var (request, patch) = read.Result;
                var baseline = Buffer(baseVersion, baselineText);
                RequireCapability(request.DocumentId == path && patch.ExpectedVersion == baseVersion &&
                    patch.ExpectedChecksum == baseline.Checksum && vm.HasUnsavedChanges && window.IsVisible, "Wrong patch baseline");
                var text = baselineText;
                foreach (var edit in VsTextPatch.Validate(baselineText, patch.Edits))
                    text = text.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
                RequireCapability(text == source.Replace("Before", expected), "Unexpected patch or lost comment");
                Pump(client.SendPatchAppliedAsync(request.RequestId, path, Buffer(baseVersion + 2, text)));
                WaitForClosingState(() => !vm.HasUnsavedChanges, "Patch not acknowledged");
                RequireCapability(!vm.CreateActiveAxamlPatch(text).HasChanges, "Wrong source after ACK");
            }
            void Reject(DesignerHostEnvelope request, VsDocumentSnapshot response)
            {
                var session = vm.ActiveSession;
                var selected = vm.SelectedControl?.Id;
                var revision = session.Revision;
                var dirty = vm.HasUnsavedChanges;
                var undo = session.UndoSnapshots.ToArray();
                var redo = session.RedoSnapshots.ToArray();
                var text = Named4C(vm, "Label").Text;
                void Trace(string phase) => Console.WriteLine($"{scenario} {phase}: {Named4C(vm, "Label").Text} " +
                    $"rev={vm.ActiveSession.Revision} dirty={vm.HasUnsavedChanges} undo={vm.ActiveSession.UndoSnapshots.Count} " +
                    $"redo={vm.ActiveSession.RedoSnapshots.Count} selected={vm.SelectedControl?.Id}");
                Trace("before");
                try
                {
                    Pump(client.ReloadDocumentAsync(response, request));
                    throw new Exception("Stale " + request.MessageType + " accepted");
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains(
                    request.MessageType == DesignerHostMessageTypes.ReloadRequested ? "Перезагрузка отменена" : "Обновление компонентов отменено")) { }
                finally { Trace("after"); }
                RequireCapability(ReferenceEquals(vm.ActiveSession, session) && vm.HasUnsavedChanges == dirty &&
                    session.Revision == revision && selected == vm.SelectedControl?.Id &&
                    undo.SequenceEqual(session.UndoSnapshots) && redo.SequenceEqual(session.RedoSnapshots) &&
                    Named4C(vm, "Label").Text == text, "Rejected refresh changed the session");
            }

            // Hold the VS response until after the UI operation, without depending on delays.
            if (scenario != "Selection") vm.SelectSingleControl(Named4C(vm, "Label"));
            const string reloadCaption = "Перезагрузить из Visual Studio";
            var prompt = scenario is "ReloadCancel" or "ReloadSave" or "EditDuringDialog";
            var recovering = scenario is "AckDuringReload" or "MissingAck" or "PendingNewEdit" or "LateError";
            var discard = recovering || scenario is "Discard" or "EditAfterDiscard";
            if (prompt || discard) Edit();
            if (recovering)
            {
                Click("Применить изменения");
                WaitForClosingState(() => patches.Reader.TryPeek(out _), "Missing initial Apply");
            }
            // Unsolicited response also acts as a pipe barrier for cases which must send no reload.
            var pending = prompt
                ? new DesignerHostEnvelope { MessageType = DesignerHostMessageTypes.ReloadRequested, DocumentId = path }
                : Request(reload, discard);
            var initial = vm.ActiveSession;
            var startRevision = initial.Revision;
            if (prompt)
            {
                Click(reloadCaption);
                if (scenario == "EditDuringDialog")
                {
                    WaitForClosingState(() => window.OwnedWindows.Any(), "Missing reload confirmation");
                    Edit("Later");
                }
                ClickCloseDecision(window, scenario switch
                {
                    "ReloadCancel" => "Отмена", "ReloadSave" => "Сохранить", _ => "Не сохранять"
                });
                if (scenario == "ReloadSave") Ack(1);
                Reject(pending, Buffer(4));
                RequireCapability(!requests.Reader.TryPeek(out _) && !patches.Reader.TryPeek(out _), "Unintended reload or patch");
                if (scenario != "ReloadSave")
                {
                    RequireCapability(vm.HasUnsavedChanges && initial.CanUndo, "Unconfirmed edits discarded");
                    Click("Применить изменения");
                    Ack(1, scenario == "EditDuringDialog" ? "Later" : "Local");
                }
            }
            else if (scenario == "RecoveryBeforeSnapshot")
            {
                Edit();
                Click("Применить изменения");
                var sent = patches.Reader.ReadAsync(cancel.Token).AsTask();
                Pump(sent);
                Pump(connection.SendAsync(DesignerHostMessageTypes.Error, sent.Result.Request.RequestId, path,
                    new ErrorPayload { Code = "SOURCE_VERSION_CONFLICT", Message = "External edit" }, cancel.Token));
                Reject(pending, Buffer(2));
                vm.UndoCommand.Execute(null);
                vm.BeginUndoBatch();
                try
                {
                    Named4C(vm, "Label").Text = "Before commit";
                    RequireCapability(!vm.HasUnsavedWorkspaceChanges, "Expected uncommitted scalar edit");
                    Click(reloadCaption);
                    WaitForClosingState(() => requests.Reader.TryPeek(out _) || window.OwnedWindows.Any(), "Reload did not react");
                    RequireCapability(!requests.Reader.TryPeek(out _), "Recovery skipped confirmation for a live edit");
                    ClickCloseDecision(window, "Отмена");
                }
                finally { vm.CommitUndoBatch(); }
                RequireCapability(vm.HasUnsavedChanges && Named4C(vm, "Label").Text == "Before commit", "Recovery lost scalar edit");
                window.Close();
                ClickCloseDecision(window, "Не сохранять");
            }
            else if (recovering)
            {
                if (scenario == "AckDuringReload")
                {
                    Ack(1);
                    Reject(pending, Buffer(4));
                }
                else
                {
                    RequireCapability(patches.Reader.TryRead(out var sent), "Apply lost");
                    var actual = Buffer(3, source.Replace("Before", "Local"));
                    if (scenario == "PendingNewEdit")
                    {
                        Edit("After submit");
                        Reject(pending, actual);
                        Click("Применить изменения");
                        pending = Request(explicitReload: true, discard: true);
                        RequireCapability(!patches.Reader.TryPeek(out _), "Uncertain patch replayed");
                    }
                    Pump(client.ReloadDocumentAsync(actual, pending));
                    RequireCapability(!vm.HasUnsavedChanges && !vm.CreateActiveAxamlPatch(actual.Text).HasChanges &&
                        Named4C(vm, "Label").Text == "Local", "Reload failed to recover the VS buffer");
                    Edit("After recovery");
                    if (scenario == "LateError")
                        Pump(connection.SendAsync(DesignerHostMessageTypes.Error, sent.Request.RequestId, path,
                            new ErrorPayload { Code = "PATCH_APPLY_FAILED", Message = "Late failure" }, cancel.Token));
                    else
                        Pump(client.SendPatchAppliedAsync(sent.Request.RequestId, path, actual));
                    Reject(pending, Buffer(4));
                    RequireCapability(vm.HasUnsavedChanges && Named4C(vm, "Label").Text == "After recovery", "Late ACK lost edit");
                    Click("Применить изменения");
                    RequireCapability(!window.GetVisualDescendants().OfType<TextBlock>().Any(x =>
                        x.Text?.Contains("Состояние буфера не подтверждено") == true), "Late reply blocked the next Apply");
                    Ack(3, "After recovery", actual.Text);
                }
            }
            else if (scenario == "EditAfterDiscard")
            {
                Edit("New");
                Reject(pending, Buffer(2));
                vm.UndoCommand.Execute(null);
                RequireCapability(Named4C(vm, "Label").Text == "Local", "Confirmed edit lost before response");
                vm.RedoCommand.Execute(null);
                Click("Применить изменения");
                Ack(1, "New");
            }
            else if (scenario == "WrongIntent")
            {
                var fake = new DesignerHostEnvelope { RequestId = pending.RequestId, DocumentId = path,
                    MessageType = DesignerHostMessageTypes.ProjectRefreshRequested };
                Reject(fake, Buffer(3));
            }
            else if (scenario == "NewestFirst")
            {
                var second = Request(explicitReload: true);
                Pump(client.ReloadDocumentAsync(Buffer(3, source.Replace("Before", "Newest")), second));
                Reject(pending, Buffer(4));
                RequireCapability(Named4C(vm, "Label").Text == "Newest", "Out-of-order reload replaced the accepted buffer");
            }
            else if (scenario is "Clean" or "CleanWithProject" or "Superseded" or "Discard")
            {
                if (scenario == "Superseded")
                {
                    var newer = Request(reload);
                    Reject(pending, Buffer(2));
                    pending = newer;
                }
                RequireCapability(vm.ActiveAxamlSourceDocument!.Recognition.ProjectControls.Count == 0, "Unexpected initial catalog");
                Pump(client.ReloadDocumentAsync(Buffer(3), pending));
                RequireCapability(!ReferenceEquals(initial, vm.ActiveSession) && !vm.HasUnsavedChanges &&
                    !vm.ActiveSession.CanUndo && Named4C(vm, "Label").Text == "Before", "Clean baseline lost");
                if (scenario == "CleanWithProject")
                {
                    var card = vm.ActiveAxamlSourceDocument!.Recognition.ProjectControls.Single(
                        c => c.Identity.FullName == typeof(RecognitionProbeControl).FullName);
                    RequireCapability(vm.ToolboxGroups.SelectMany(g => g.Items).Any(item => item.Type == card.Id),
                        "Refresh did not update the project Toolbox");
                }
                Reject(pending, Buffer(4));
                Edit();
                Click("Применить изменения");
                Ack(3);
            }
            else if (scenario == "Selection")
            {
                vm.SelectSingleControl(Named4C(vm, "Label"));
                RequireCapability(vm.SelectedControl != null && initial.Revision == startRevision, "Need selection-only change");
                Reject(pending, Buffer(2));
            }
            else if (scenario == "WrongSource")
            {
                var wrong = Buffer(2);
                wrong.FilePath += ".other";
                Reject(pending, wrong);
            }
            else if (scenario == "Switch")
            {
                var other = Buffer(1, source.Replace("Before", "Second"));
                other.DocumentId = other.FilePath = path + ".second.axaml";
                Pump(client.OpenDocumentAsync(other));
                Reject(pending, Buffer(2));
                RequireCapability(Named4C(vm, "Label").Text == "Second", "Second document was lost");
            }
            else
            {
                if (scenario == "ChangedBeforeSnapshot")
                {
                    vm.BeginUndoBatch();
                    try
                    {
                        Named4C(vm, "Label").Text = "Local";
                        RequireCapability(!vm.HasUnsavedChanges && initial.Revision == startRevision,
                            "Expected an edit ahead of both revision and dirty");
                        Reject(pending, Buffer(2));
                    }
                    finally { vm.CommitUndoBatch(); }
                }
                else
                    Edit();
                if (scenario == "DirtySwitch")
                {
                    var other = Buffer(2, source.Replace("Before", "Second"));
                    other.DocumentId = other.FilePath = path + ".second.axaml";
                    try { Pump(client.OpenDocumentAsync(other)); throw new Exception("Dirty switch accepted"); }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("неприменённые изменения")) { }
                }
                if (scenario == "Undone")
                {
                    vm.UndoCommand.Execute(null);
                    vm.SelectSingleControl(Named4C(vm, "Label"));
                    RequireCapability(!vm.HasUnsavedChanges && initial.Revision != startRevision && initial.CanRedo,
                        "Need clean state with a redo branch");
                }
                if (scenario == "ExplicitReload")
                {
                    // A dirty refresh must not send anything. The next request must be the explicit reload.
                    Click("Обновить компоненты");
                    var explicitRequest = Request(explicitReload: true, discard: true);
                    Pump(client.ReloadDocumentAsync(Buffer(3), explicitRequest));
                    RequireCapability(!vm.HasUnsavedChanges && Named4C(vm, "Label").Text == "Before", "Explicit reload failed");
                }
                if (scenario is "PendingApply" or "AfterAck")
                {
                    Click("Применить изменения");
                    // Applying a patch persists the view model and advances its revision asynchronously.
                    WaitForClosingState(() => patches.Reader.TryPeek(out _), "Patch did not reach the VS client");
                    if (scenario == "AfterAck") Ack(1);
                }
                if (scenario == "CaptureFailed") Pump(client.SendSnapshotFailureAsync(pending));
                Reject(pending, Buffer(4));
                if (scenario == "Undone")
                {
                    vm.RedoCommand.Execute(null);
                    RequireCapability(vm.HasUnsavedChanges && Named4C(vm, "Label").Text == "Local", "Redo lost after refresh");
                }
                if (scenario == "CancelDiscard")
                {
                    window.Close();
                    ClickCloseDecision(window, "Отмена");
                    RequireCapability(window.IsVisible && vm.HasUnsavedChanges && Named4C(vm, "Label").Text == "Local", "Cancel lost edit");
                    window.Close();
                    ClickCloseDecision(window, "Не сохранять");
                }
                else if (scenario is not ("ExplicitReload" or "AfterAck"))
                {
                    if (scenario == "Save")
                    {
                        window.Close();
                        ClickCloseDecision(window, "Сохранить");
                    }
                    else if (scenario != "PendingApply") Click("Применить изменения");
                    Ack(1);
                }
            }
            if (window.IsVisible) window.Close();
            WaitForClosingState(() => !window.IsVisible, "Unexpected close prompt");
            RequireCapability(File.ReadAllText(path) == source && !patches.Reader.TryPeek(out _) &&
                !requests.Reader.TryPeek(out _), "Unexpected write, duplicate patch or extra request");
            client.Dispose();
            Pump(receive);
            Console.WriteLine((reload ? "PASS EXPLICIT_RELOAD_" : "PASS PROJECT_REFRESH_") + scenario);
        }
        finally
        {
            if (window.IsVisible) window.CloseForBridgeShutdown();
            Dispose5AProfileVm(vm);
        }
    }
}
