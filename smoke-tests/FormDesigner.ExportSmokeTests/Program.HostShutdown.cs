using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaDesigner.Host.Protocol;
using AvaloniaDesigner.VsHost;
using AvaloniaDesigner.VSIX;
using FormDesigner.Views;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static int RunHostShutdownChecks(string folder)
    {
        Directory.CreateDirectory(folder);
        var failures = 0;
        foreach (var scenario in new[]
        {
            "Clean", "Snap", "QueuedEdit", "QueuedUndo", "QueuedScalar", "QueuedApply", "QueuedReload",
            "OpenBatch", "CancelOpenBatch", "InactiveForm", "ProjectData", "CancelDiscard", "Save",
            "StaleAck", "PendingApply", "PendingUndo", "PendingReloadApply",
            "LateAck", "PendingReload", "ReloadAfterDiscard", "DiscardDuringEdit", "AfterDiscard",
            "ReconnectInactiveSame", "ReconnectInactiveOther", "ReconnectInactiveChanged",
            "ReconnectInactiveCancel", "ReconnectInactiveReuse", "ReconnectProject", "ReconnectBatch",
            "ReconnectEdited", "ReconnectPendingUndo", "ReconnectAck", "ReconnectClean", "CloseAfterCleanUndo"
        })
        {
            try
            {
                VerifyHostShutdown(Path.GetFullPath(Path.Combine(folder, scenario + ".axaml")), scenario);
                Console.WriteLine("PASS HOST_SHUTDOWN_" + scenario);
            }
            catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL HOST_SHUTDOWN_{scenario} {ex}"); }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void VerifyHostShutdown(string path, string scenario)
    {
        const string source = "<Window xmlns='https://github.com/avaloniaui'><Grid><!--keep--><TextBlock Name='Label' Text='Before'/></Grid></Window>";
        File.WriteAllText(path, source);
        var buffer = CreateVsHostOpenDocumentPayload(source, 1);
        buffer.FilePath = path;
        var vm = GridFirstVm();
        VsHostWindow window = null!;
        window = new VsHostWindow(CreateClosingHost(() => window)) { DataContext = vm, ShowInTaskbar = false, ShowActivated = false };
        var pipe = $"{DesignerHostProtocol.PipePrefix}.shutdown.{Guid.NewGuid():N}";
        using var bridge = new VsHostBridge(vm, window, pipe);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        window.ApplyRequested += async (_, _) => await bridge.ApplyAsync();
        window.ReloadRequested += async (_, _) => await bridge.RequestReloadAsync();
        var closed = false;
        window.Closed += (_, _) => { closed = true; bridge.Dispose(); };
        try
        {
            window.Show();
            bridge.Start();
            using var stream = NamedPipeProtocolConnection.CreateClient(pipe);
            Pump(stream.ConnectAsync(token));
            using var initial = new NamedPipeProtocolConnection(stream);
            var connection = initial;
            void Barrier() => Pump(Task.Run(() => Request4F(connection, DesignerHostMessageTypes.Hello, path,
                new HelloPayload(), token, DesignerHostMessageTypes.HelloAck)));
            Barrier();
            Pump(Task.Run(() => Request4F(connection, DesignerHostMessageTypes.OpenDocument, path, buffer, token,
                DesignerHostMessageTypes.DocumentOpened)));
            var session = vm.ActiveSession;
            vm.SelectSingleControl(Named4C(vm, "Label"));
            void Edit(string text)
            {
                vm.CommitPropertyGridTextEdit(GetPropertyGridRow(vm, "Text"), text);
                vm.EndPropertyGridTextEdit();
                RequireCapability(vm.HasUnsavedChanges && session.CanUndo, "Expected undoable edit");
            }
            void Click(string caption) => ClickWindowControl(window,
                window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, caption)), leaveWindow: true);
            void CheckOpen(string expected)
            {
                RequireCapability(!closed && window.IsVisible && ReferenceEquals(vm.ActiveSession, session) &&
                    Named4C(vm, "Label").Text == expected, "Lost window, session or edit: " + expected);
            }
            void CheckHistory()
            {
                CheckOpen("Local");
                RequireCapability(vm.HasUnsavedChanges && session.CanUndo, "Lost dirty history");
                vm.UndoCommand.Execute(null);
                CheckOpen("Before");
                RequireCapability(!vm.HasUnsavedChanges && session.CanRedo, "Lost saved baseline");
                vm.RedoCommand.Execute(null);
                CheckOpen("Local");
                RequireCapability(vm.HasUnsavedChanges, "Redo did not restore dirty");
            }
            void ShutdownAndDisconnect()
            {
                // Use the VSIX shutdown path, including immediate disposal without an ACK.
                using var client = new VsHostBridgeClient(new Microsoft.VisualStudio.Shell.AsyncPackage());
                typeof(VsHostBridgeClient).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(client, connection);
                Pump(client.ShutdownAsync());
                var server = typeof(VsHostBridge).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!;
                WaitForClosingState(() => closed || server.GetValue(bridge) is null,
                    "Neither shutdown nor disconnect was observed");
                Dispatcher.UIThread.RunJobs();
            }
            void ShutdownWhileConnected()
            {
                Pump(connection.SendAsync(DesignerHostMessageTypes.HostShutdown, "stop", "", new EmptyPayload(), token));
                Barrier();
                RequireCapability(!closed && window.IsVisible, "Shutdown discarded changes");
            }
            DesignerHostEnvelope Receive(string kind)
            {
                var response = connection.ReceiveAsync(token);
                Pump(response);
                RequireCapability(response.Result?.MessageType == kind && response.Result.DocumentId == path, "Unexpected IPC response");
                return response.Result!;
            }
            string ApplyToBuffer(OpenDocumentPayload baseline, DesignerHostEnvelope request)
            {
                var patch = connection.GetPayload<ApplyDesignerPatchPayload>(request)!;
                RequireCapability(DesignerHostPatchGuard.Matches(baseline, patch), "Patch baseline mismatch");
                var text = baseline.Text;
                foreach (var edit in VsTextPatch.Validate(baseline.Text, patch.Edits))
                    text = text.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
                return text;
            }

            if (scenario.StartsWith("Reconnect", StringComparison.Ordinal) || scenario == "CloseAfterCleanUndo") VerifyReconnect();
            else if (scenario is "Clean" or "Snap")
            {
                if (scenario == "Snap") vm.IsGridSnapEnabled = !vm.IsGridSnapEnabled;
                ShutdownAndDisconnect();
                RequireCapability(closed, "Clean host stayed alive");
            }
            else if (scenario.StartsWith("Queued", StringComparison.Ordinal))
            {
                // Reading the source patch publishes DocumentChanged. Enqueue real UI work
                // behind that check, ahead of the deferred shutdown, without a timing race.
                var ran = false;
                void DuringCheck(object? sender, EventArgs args)
                {
                    session.DocumentChanged -= DuringCheck;
                    Console.WriteLine($"{scenario} check rev={session.Revision} dirty={vm.HasUnsavedChanges}");
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (closed) return;
                        ran = true;
                        if (scenario == "QueuedScalar")
                        {
                            vm.BeginUndoBatch();
                            Named4C(vm, "Label").Text = "Local";
                        }
                        else if (scenario == "QueuedReload") Click("Перезагрузить из Visual Studio");
                        else
                        {
                            Edit("Local");
                            if (scenario == "QueuedUndo") vm.UndoCommand.Execute(null);
                            if (scenario == "QueuedApply") Click("Применить изменения");
                        }
                        Console.WriteLine($"{scenario} queued rev={session.Revision} dirty={vm.HasUnsavedChanges} redo={session.CanRedo}");
                    });
                }
                session.DocumentChanged += DuringCheck;
                try
                {
                    if (scenario is "QueuedApply" or "QueuedReload")
                    {
                        // Keep the receiver connected so we can verify the exact outbound request.
                        Pump(connection.SendAsync(DesignerHostMessageTypes.HostShutdown, "stop", "", new EmptyPayload(), token));
                        WaitForClosingState(() => closed || ran, "Queued operation not observed");
                        if (!closed)
                        {
                            Receive(scenario == "QueuedApply" ? DesignerHostMessageTypes.ApplyDesignerPatch :
                                DesignerHostMessageTypes.ReloadRequested);
                            Barrier();
                        }
                    }
                    else ShutdownAndDisconnect();
                }
                finally
                {
                    session.DocumentChanged -= DuringCheck;
                    if (ran && scenario == "QueuedScalar" && !closed) vm.CommitUndoBatch();
                }
                Console.WriteLine($"{scenario} ran={ran} closed={closed}");
                RequireCapability(ran, "Queued operation did not run between check and close");
                CheckOpen(scenario is "QueuedUndo" or "QueuedReload" ? "Before" : "Local");
                if (scenario == "QueuedUndo")
                {
                    RequireCapability(!vm.HasUnsavedChanges && session.CanRedo, "Clean Undo lost Redo");
                    vm.RedoCommand.Execute(null);
                    CheckOpen("Local");
                }
                if (scenario != "QueuedReload") CheckHistory();
            }
            else if (scenario is "OpenBatch" or "CancelOpenBatch")
            {
                vm.BeginUndoBatch();
                try
                {
                    Named4C(vm, "Label").Text = "Local";
                    RequireCapability(!vm.HasUnsavedChanges, "Expected an edit before history notification");
                    if (scenario == "OpenBatch") ShutdownAndDisconnect();
                    else
                    {
                        ShutdownWhileConnected();
                        window.Close();
                        ClickCloseDecision(window, "Отмена");
                        CheckOpen("Local");
                    }
                }
                finally { if (!closed) vm.CommitUndoBatch(); }
                CheckHistory();
            }
            else if (scenario is "InactiveForm" or "ProjectData")
            {
                if (scenario == "InactiveForm")
                {
                    var first = vm.ActiveFormDocument!;
                    var other = vm.CreateNewForm("Grid");
                    vm.SetActiveForm(first.Id, "shutdown-check");
                    RequireCapability(other.IsDirty && !vm.HasUnsavedChanges && vm.HasUnsavedWorkspaceChanges,
                        "Expected only the inactive form to be dirty");
                }
                else vm.AddBindingSource();
                ShutdownAndDisconnect();
                RequireCapability(!closed && vm.HasUnsavedWorkspaceChanges &&
                    (scenario == "InactiveForm" ? vm.CurrentProject.Forms.Any(f => f != vm.ActiveFormDocument && f.IsDirty) :
                        vm.BindingSources.Count == 1), "Shutdown discarded workspace data");
            }
            else if (scenario is "PendingReload" or "ReloadAfterDiscard")
            {
                if (scenario == "ReloadAfterDiscard") Edit("Local");
                Click("Перезагрузить из Visual Studio");
                if (scenario == "ReloadAfterDiscard") ClickCloseDecision(window, "Не сохранять");
                Receive(DesignerHostMessageTypes.ReloadRequested);
                if (scenario == "ReloadAfterDiscard") Edit("Later");
                ShutdownAndDisconnect();
                CheckOpen(scenario == "ReloadAfterDiscard" ? "Later" : "Before");
                window.Close();
                if (scenario == "ReloadAfterDiscard")
                {
                    ClickCloseDecision(window, "Отмена");
                    CheckOpen("Later");
                    RequireCapability(vm.HasUnsavedChanges && session.CanUndo, "Lost local history during Reload");
                }
                else WaitForClosingState(() => closed, "Clean disconnected window cannot be closed manually");
            }
            else if (scenario is "CancelDiscard" or "DiscardDuringEdit" or "AfterDiscard")
            {
                Edit("Local");
                ShutdownWhileConnected();
                window.Close();
                if (scenario == "CancelDiscard")
                {
                    ClickCloseDecision(window, "Отмена");
                    CheckOpen("Local");
                    RequireCapability(vm.HasUnsavedChanges && session.CanUndo, "Cancel lost dirty history");
                    window.Close();
                    ClickCloseDecision(window, "Не сохранять");
                    WaitForClosingState(() => closed, "Confirmed discard did not close");
                }
                else
                {
                    WaitForClosingState(() => window.OwnedWindows.OfType<UnsavedChangesWindow>().Any(), "Missing prompt");
                    var dialog = window.OwnedWindows.OfType<UnsavedChangesWindow>().Single();
                    if (scenario == "DiscardDuringEdit") Edit("Later");
                    else dialog.Closed += (_, _) => Dispatcher.UIThread.Post(() =>
                    {
                        if (!closed)
                        {
                            Edit("Later");
                            Console.WriteLine($"AfterDiscard edited rev={session.Revision} dirty={vm.HasUnsavedChanges}");
                        }
                    }, DispatcherPriority.Send);
                    ClickDialogAction(dialog, "Не сохранять");
                    WaitForClosingState(() => closed || Named4C(vm, "Label").Text == "Later", "New revision missing");
                    var inProgress = typeof(MainWindow).GetField("_hostClosePending", BindingFlags.Instance | BindingFlags.NonPublic);
                    WaitForClosingState(() => closed || inProgress?.GetValue(window) is not true, "Close did not settle");
                    CheckOpen("Later");
                    window.Close();
                    ClickCloseDecision(window, "Отмена");
                    CheckOpen("Later");
                }
            }
            else
            {
                Edit("Local");
                if (scenario == "Save")
                {
                    ShutdownWhileConnected();
                    window.Close();
                    ClickCloseDecision(window, "Сохранить");
                }
                else Click("Применить изменения");
                var request = Receive(DesignerHostMessageTypes.ApplyDesignerPatch);
                var text = ApplyToBuffer(buffer, request);
                RequireCapability(text == source.Replace("Before", "Local"), "Wrong VS buffer");
                CheckOpen("Local");
                RequireCapability(vm.HasUnsavedChanges, "Saved before ACK");
                if (scenario is "PendingApply" or "PendingUndo" or "PendingReloadApply")
                {
                    if (scenario == "PendingUndo")
                    {
                        vm.UndoCommand.Execute(null);
                        RequireCapability(!vm.HasUnsavedChanges && session.CanRedo, "Expected clean Undo before ACK");
                    }
                    if (scenario == "PendingReloadApply")
                    {
                        Click("Перезагрузить из Visual Studio");
                        ClickCloseDecision(window, "Не сохранять");
                        Receive(DesignerHostMessageTypes.ReloadRequested);
                        Edit("Later");
                    }
                    ShutdownAndDisconnect();
                    CheckOpen(scenario switch { "PendingUndo" => "Before", "PendingReloadApply" => "Later", _ => "Local" });
                    if (scenario == "PendingUndo")
                    {
                        RequireCapability(session.CanRedo, "Lost Redo while waiting for ACK");
                        vm.RedoCommand.Execute(null);
                        CheckOpen("Local");
                    }
                    RequireCapability(vm.HasUnsavedChanges, "Unacknowledged Apply marked saved");
                }
                else
                {
                    if (scenario == "LateAck") Edit("Later");
                    var ack = new PatchAppliedPayload { Version = 2, Text = text, Checksum = DesignerHostProtocol.ComputeChecksum(text) };
                    if (scenario == "StaleAck")
                    {
                        Pump(connection.SendAsync(DesignerHostMessageTypes.PatchApplied, "stale", path, ack, token));
                        ShutdownWhileConnected();
                        RequireCapability(vm.HasUnsavedChanges, "Stale ACK accepted");
                    }
                    Pump(connection.SendAsync(DesignerHostMessageTypes.PatchApplied, request.RequestId, path, ack, token));
                    Barrier();
                    CheckOpen(scenario == "LateAck" ? "Later" : "Local");
                    RequireCapability(vm.HasUnsavedChanges == (scenario == "LateAck"), "ACK applied to wrong revision");
                    ShutdownAndDisconnect();
                    if (scenario == "LateAck") CheckOpen("Later");
                    else RequireCapability(closed, "Acknowledged host was not closed");
                }
            }
            RequireCapability(File.ReadAllText(path) == source, "Host wrote to disk");

            void VerifyReconnect()
            {
                var otherPath = Path.ChangeExtension(path, "other.axaml");
                var otherSource = source.Replace("Before", "Other");
                File.WriteAllText(otherPath, otherSource);
                var other = CreateVsHostOpenDocumentPayload(otherSource, 1);
                other.FilePath = otherPath;
                void SwitchCleanDocument()
                {
                    Pump(Task.Run(() => Request4F(connection, DesignerHostMessageTypes.OpenDocument, otherPath,
                        other, token, DesignerHostMessageTypes.DocumentOpened)));
                    RequireCapability(!vm.HasUnsavedWorkspaceChanges && Named4C(vm, "Label").Text == "Other" &&
                        File.ReadAllText(otherPath) == otherSource, "Clean switch failed");
                }
                if (scenario == "CloseAfterCleanUndo")
                {
                    Edit("Local");
                    vm.UndoCommand.Execute(null);
                    RequireCapability(!vm.HasUnsavedChanges && session.CanRedo, "Expected clean Undo");
                    Pump(connection.SendAsync(DesignerHostMessageTypes.CloseDocument, "close", path, new EmptyPayload(), token));
                    Barrier();
                    SwitchCleanDocument();
                    return;
                }
                var inactive = scenario.StartsWith("ReconnectInactive", StringComparison.Ordinal);
                var reuse = scenario == "ReconnectInactiveReuse";
                var workspace = vm.Workspace;
                var first = vm.ActiveFormDocument!;
                string? oldRequest = null;
                var applied = source.Replace("Before", "Local");
                if (inactive)
                {
                    vm.CreateNewForm("Grid");
                    vm.AddBindingSource();
                    vm.SetActiveForm(first.Id, "before-reconnect");
                    vm.SelectSingleControl(Named4C(vm, "Label"));
                    RequireCapability(!vm.HasUnsavedChanges && vm.HasUnsavedWorkspaceChanges &&
                        vm.CurrentProject.Forms.Any(f => f != first && f.IsDirty && f.UndoSnapshots.Count != 0),
                        "Expected an edited inactive form only");
                }
                else if (scenario == "ReconnectProject") vm.AddBindingSource();
                else if (scenario == "ReconnectClean")
                {
                    Click("Перезагрузить из Visual Studio");
                    Receive(DesignerHostMessageTypes.ReloadRequested);
                }
                else if (scenario == "ReconnectBatch")
                {
                    vm.BeginUndoBatch();
                    Named4C(vm, "Label").Text = "Local";
                }
                else
                {
                    Edit("Local");
                    if (scenario is "ReconnectAck" or "ReconnectPendingUndo")
                    {
                        Click("Применить изменения");
                        var sent = Receive(DesignerHostMessageTypes.ApplyDesignerPatch);
                        RequireCapability(ApplyToBuffer(buffer, sent) == applied, "Wrong first patch");
                        oldRequest = sent.RequestId;
                        if (scenario == "ReconnectPendingUndo") vm.UndoCommand.Execute(null);
                    }
                }
                if (reuse) ShutdownWhileConnected();
                else ShutdownAndDisconnect();
                RequireCapability(!closed && ReferenceEquals(session, vm.ActiveSession), "Lost session at disconnect");
                // The server can accept a new peer on the original pipe. A fresh VSIX
                // launcher normally creates a different process and pipe instead.
                using var second = reuse ? null : NamedPipeProtocolConnection.CreateClient(pipe);
                if (second != null) Pump(second.ConnectAsync(token));
                using var peer = second == null ? null : new NamedPipeProtocolConnection(second);
                connection = peer ?? initial;
                Barrier();
                var selection = session.SelectedControlIds.ToArray();
                var selected = session.SelectedControl;
                var undo = session.UndoSnapshots.ToArray();
                var redo = session.RedoSnapshots.ToArray();
                var dirty = vm.HasUnsavedWorkspaceChanges;
                var forms = vm.CurrentProject.Forms.Select(f => (f.Id, f.IsDirty, f.CurrentSnapshot,
                    f.SavedSnapshot, f.UndoSnapshots.Count, f.RedoSnapshots.Count)).ToArray();
                void Unchanged()
                {
                    RequireCapability(!closed && ReferenceEquals(workspace, vm.Workspace) &&
                        ReferenceEquals(vm.ActiveSession, session) && !session.IsDisposed &&
                        dirty == vm.HasUnsavedWorkspaceChanges && selected == session.SelectedControl &&
                        selection.SequenceEqual(session.SelectedControlIds) && undo.SequenceEqual(session.UndoSnapshots) &&
                        redo.SequenceEqual(session.RedoSnapshots) && forms.SequenceEqual(vm.CurrentProject.Forms.Select(f =>
                            (f.Id, f.IsDirty, f.CurrentSnapshot, f.SavedSnapshot, f.UndoSnapshots.Count, f.RedoSnapshots.Count))),
                        "Lost workspace, selection, dirty state or history");
                }
                void Ack(string id, long version, string text)
                {
                    Pump(connection.SendAsync(DesignerHostMessageTypes.PatchApplied, id, path,
                        new PatchAppliedPayload { Version = version, Text = text, Checksum = DesignerHostProtocol.ComputeChecksum(text) }, token));
                    Barrier();
                }
                if (oldRequest != null)
                {
                    Ack(oldRequest, 2, applied);
                    Unchanged();
                }
                if (scenario == "ReconnectClean")
                {
                    SwitchCleanDocument();
                }
                else
                {
                    if (scenario == "ReconnectInactiveCancel")
                    {
                        Click("Перезагрузить из Visual Studio");
                        ClickCloseDecision(window, "Отмена");
                        Barrier();
                        Unchanged();
                        window.Close();
                        ClickCloseDecision(window, "Сохранить");
                        Barrier();
                        Unchanged();
                    }
                    var same = scenario == "ReconnectInactiveSame";
                    var id = same || scenario == "ReconnectInactiveChanged" ? path : otherPath;
                    if (scenario == "ReconnectInactiveChanged")
                        Pump(connection.SendAsync(DesignerHostMessageTypes.DocumentChanged, "incoming", id,
                            new DocumentChangedPayload { Text = otherSource, Version = 2, Checksum = other.Checksum }, token));
                    else
                        Pump(connection.SendAsync(DesignerHostMessageTypes.OpenDocument, "incoming", id, same ? buffer : other, token));
                    var read = connection.ReceiveAsync(token);
                    Pump(read);
                    var response = read.Result!;
                    var code = response.MessageType == DesignerHostMessageTypes.Error ? connection.GetPayload<ErrorPayload>(response)?.Code : null;
                    Console.WriteLine($"{scenario} {response.MessageType} {code} forms={forms.Length}->{vm.CurrentProject.Forms.Count} dirty={dirty}->{vm.HasUnsavedWorkspaceChanges} disposed={session.IsDisposed}");
                    Unchanged();
                    RequireCapability(response.RequestId == "incoming" && response.DocumentId == id &&
                        code == (reuse ? "UNSAVED_DESIGNER_CHANGES" : "RECOVERY_RELOAD_REQUIRED"), "Wrong rejection");
                    if (scenario == "ReconnectBatch") vm.CommitUndoBatch();
                    if (scenario is "ReconnectBatch" or "ReconnectEdited") CheckHistory();
                    if (scenario == "ReconnectPendingUndo")
                    {
                        RequireCapability(!vm.HasUnsavedChanges && session.CanRedo, "Clean Undo lost Redo");
                        ShutdownWhileConnected();
                        Click("Перезагрузить из Visual Studio");
                        ClickCloseDecision(window, "Отмена");
                        Barrier();
                        Unchanged();
                        vm.RedoCommand.Execute(null);
                        CheckHistory();
                    }
                    if (scenario == "ReconnectAck")
                    {
                        window.Close();
                        ClickCloseDecision(window, "Сохранить");
                        Barrier(); // A Save must not replay a patch with an uncertain result.
                        Unchanged();
                        Click("Перезагрузить из Visual Studio");
                        ClickCloseDecision(window, "Не сохранять");
                        var reload = Receive(DesignerHostMessageTypes.ReloadRequested);
                        var current = CreateVsHostOpenDocumentPayload(applied, 2);
                        current.FilePath = path;
                        Pump(connection.SendAsync(DesignerHostMessageTypes.ReloadDocument, reload.RequestId, path, current, token));
                        Receive(DesignerHostMessageTypes.DocumentOpened);
                        RequireCapability(!vm.HasUnsavedWorkspaceChanges && Named4C(vm, "Label").Text == "Local", "Reload missed the real buffer");
                        vm.SelectSingleControl(Named4C(vm, "Label"));
                        vm.CommitPropertyGridTextEdit(GetPropertyGridRow(vm, "Text"), "Next");
                        vm.EndPropertyGridTextEdit();
                        window.Close();
                        ClickCloseDecision(window, "Сохранить");
                        var save = Receive(DesignerHostMessageTypes.ApplyDesignerPatch);
                        var next = ApplyToBuffer(current, save);
                        RequireCapability(next == source.Replace("Before", "Next"), "Unrelated buffer change");
                        Ack(oldRequest!, 3, next);
                        RequireCapability(vm.HasUnsavedChanges, "Old request acknowledged the new patch");
                        Ack(save.RequestId, 3, next);
                        RequireCapability(!vm.HasUnsavedWorkspaceChanges, "New Save not acknowledged");
                        ShutdownAndDisconnect();
                        RequireCapability(closed, "Recovered clean host did not close");
                    }
                }
                RequireCapability(File.ReadAllText(otherPath) == otherSource, "Host changed the second file");
            }
        }
        finally
        {
            if (!closed) window.CloseForBridgeShutdown();
            Dispose5AProfileVm(vm);
        }
    }
}
