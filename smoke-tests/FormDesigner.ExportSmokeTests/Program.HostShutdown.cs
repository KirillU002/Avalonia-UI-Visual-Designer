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
            "LateAck", "PendingReload", "ReloadAfterDiscard", "DiscardDuringEdit", "AfterDiscard"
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
            using var connection = new NamedPipeProtocolConnection(stream);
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

            if (scenario is "Clean" or "Snap")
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
                var patch = connection.GetPayload<ApplyDesignerPatchPayload>(request)!;
                RequireCapability(DesignerHostPatchGuard.Matches(buffer, patch), "Patch baseline mismatch");
                var text = source;
                foreach (var edit in VsTextPatch.Validate(source, patch.Edits))
                    text = text.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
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
        }
        finally
        {
            if (!closed) window.CloseForBridgeShutdown();
            Dispose5AProfileVm(vm);
        }
    }
}
