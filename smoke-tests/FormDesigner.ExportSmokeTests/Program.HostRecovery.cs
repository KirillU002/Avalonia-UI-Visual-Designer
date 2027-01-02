using System.Diagnostics;
using System.Reflection;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaDesigner.Host.Protocol;
using AvaloniaDesigner.VSIX;
using AvaloniaDesigner.VsHost;
using FormDesigner.Controls;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.Views;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    // Stage the VSIX's VsHost/ directory next to the runner for the client restart.
    private static int RunHostRecoveryChecks(string folder, bool connectedConflict = false)
    {
        RequireCapability(!Directory.Exists(folder), "Use a fresh recovery test directory");
        var failures = 0;
        var prefix = connectedConflict ? "VS_CONFLICT_" : "RECOVERY_";
        var scenarios = connectedConflict
            ? new[] { "Copy", "Cancel", "Conflict", "Structure", "Redo", "LateAck", "CancelReload",
                "Reload", "ReloadDuringPicker", "Disconnect", "WrongError", "NoFolder", "Repeat", "NewerEdit", "OtherFailure",
                "AckBeforeResize", "AckDuringResize", "AckAfterResize", "CanvasInspector" }
            : new[] { "Restart", "LostAck", "Redo", "Cancel", "Conflict", "Batch", "Workspace", "Structure",
                "Clean", "Repeat", "Reconnect", "ReconnectGone", "WrongForm", "NoFolder" };
        foreach (var scenario in scenarios)
        {
            try
            {
                VerifyHostRecovery(Directory.CreateDirectory(Path.Combine(folder, scenario)).FullName, scenario, connectedConflict);
                Console.WriteLine("PASS " + prefix + scenario);
            }
            catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL {prefix}{scenario} {ex}"); }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void VerifyHostRecovery(string folder, string scenario, bool connectedConflict)
    {
        var resize = scenario is "AckBeforeResize" or "AckDuringResize" or "AckAfterResize";
        var inspector = scenario == "CanvasInspector";
        var source = resize
            ? "<Window xmlns='https://github.com/avaloniaui' Width='600' Height='400'><Canvas><!--keep-->" +
              "<TextBlock Name='Label' Canvas.Left='60' Canvas.Top='40' Width='120' Height='40' Text='Before'/></Canvas></Window>"
            : "<Window xmlns='https://github.com/avaloniaui'>\r\n  <Grid Name='Host'><!--keep-->" +
              "<TextBlock Name='Label' Text='Before'/><TextBlock Text='{Binding Value}'/></Grid>\r\n</Window>";
        if (inspector)
            source = "<Window xmlns='https://github.com/avaloniaui' xmlns:u='using:Unknown'>\r\n  <Canvas><!--keep-->\r\n" +
                "    <Button Name='First' Width='120' Content='Before' u:Extra.Flag='opaque'/>\r\n" +
                "    <Button Name='Second' Width='160' Canvas.Top='60'/>\r\n  </Canvas>\r\n</Window>";
        var path = Path.Combine(folder, "MainWindow.axaml");
        var disk = new UTF8Encoding(true, true);
        File.WriteAllText(path, source.Replace("Before", "Disk"), disk);
        var original = File.ReadAllBytes(path);
        var sibling = path + ".txt";
        File.WriteAllText(sibling, "unrelated");
        string[] Copies() => Directory.GetFiles(folder).Except(new[] { path, sibling }).ToArray();
        VsDocumentSnapshot Buffer(string text, int version) => new()
        {
            DocumentId = path, FilePath = path, Text = text, Version = version, Checksum = DesignerHostProtocol.ComputeChecksum(text)
        };
        var vm = GridFirstVm();
        VsHostWindow window = null!;
        var host = (TestDesignerHostServices)CreateClosingHost(() => window);
        window = new VsHostWindow(host) { DataContext = vm, ShowInTaskbar = false, ShowActivated = inspector };
        var pipe = $"{DesignerHostProtocol.PipePrefix}.recovery.{Guid.NewGuid():N}";
        using var bridge = new VsHostBridge(vm, window, pipe);
        using var client = new VsHostBridgeClient(new Microsoft.VisualStudio.Shell.AsyncPackage());
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = cancel.Token;
        window.ApplyRequested += async (_, _) => await bridge.ApplyAsync();
        window.ReloadRequested += async (_, _) => await bridge.RequestReloadAsync();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var server = typeof(VsHostBridge).GetField("_connection", flags)!;
        var status = (TextBlock)typeof(VsHostWindow).GetField("_statusText", flags)!.GetValue(window)!;
        var calls = 0;
        var pick = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.FilePicker.PickFolder = () => { calls++; return pick.Task; };
        var patches = new List<ApplyDesignerPatchPayload>();
        client.PatchReceived += (_, patch) => { lock (patches) patches.Add(patch); return Task.CompletedTask; };
        int PatchCount() { lock (patches) return patches.Count; }
        void Shortcut(bool saveAs) => window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.S, KeyModifiers = saveAs ? KeyModifiers.Control | KeyModifiers.Shift : KeyModifiers.Control });
        void Edit(string text)
        {
            vm.SelectSingleControl(Named4C(vm, "Label"));
            vm.CommitPropertyGridTextEdit(GetPropertyGridRow(vm, "Text"), text);
            vm.EndPropertyGridTextEdit();
        }
        Process? other = null;
        try
        {
            window.Show();
            bridge.Start();
            using var stream = NamedPipeProtocolConnection.CreateClient(pipe);
            Pump(stream.ConnectAsync(token));
            using var connection = new NamedPipeProtocolConnection(stream);
            // Attach the original editor to the VSIX transport. Restart uses the real launcher.
            var type = client.GetType();
            type.GetField("_connection", flags)!.SetValue(client, connection);
            var receive = (Task)type.GetMethod("ReceiveLoopAsync", flags)!.Invoke(client, new object[] { connection })!;
            Pump(client.OpenDocumentAsync(Buffer(source, 1)));
            var expected = source.Replace("Before", "Local");
            if (inspector) expected = source.Replace("Width='120'", "Width='145'");
            else if (scenario == "Structure")
            {
                vm.InsertAxamlControl("Button", Named4C(vm, "Host").Id, 0, 0);
                expected = Text4C(vm);
                RequireCapability(expected.Contains("Button") && expected.Contains("<!--keep-->"), "No structural change");
            }
            else if (scenario == "Workspace") vm.AddBindingSource();
            else if (scenario == "WrongForm") vm.CreateNewForm("Grid");
            else if (scenario != "Clean") Edit("Local");
            // In these cases only the VS text buffer is substituted. The real client
            // returns SOURCE_VERSION_CONFLICT through its patch exception handler.
            var manual = Buffer(source.Replace("Before", "VS only"), 2);
            var rejected = new TaskCompletionSource<DesignerHostEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reload = new TaskCompletionSource<DesignerHostEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Barrier()
            {
                var ping = (Task<DesignerHostEnvelope>)type.GetMethod("SendRequestAsync", flags)!
                    .MakeGenericMethod(typeof(HelloPayload)).Invoke(client, new object?[]
                        { DesignerHostMessageTypes.Hello, path, new HelloPayload(), null })!;
                Pump(ping.WaitAsync(token));
                RequireCapability(ping.Result.MessageType == DesignerHostMessageTypes.HelloAck, "No pipe barrier");
            }
            void Reload(bool discard = true)
            {
                window.UpdateLayout();
                ClickWindowControl(window, window.GetVisualDescendants().OfType<Button>().Single(b =>
                    Equals(b.Content, "Перезагрузить из Visual Studio")), leaveWindow: true);
                ClickCloseDecision(window, discard ? "Не сохранять" : "Отмена");
                if (!discard) return;
                Pump(reload.Task.WaitAsync(token));
                Pump(client.ReloadDocumentAsync(manual, reload.Task.Result).WaitAsync(token));
                RequireCapability(!vm.HasUnsavedChanges && Named4C(vm, "Label").Text == "VS only", "Reload missed the live VS buffer");
            }
            if (resize || inspector)
            {
                var submitted = new TaskCompletionSource<DesignerHostEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
                var buffer = source;
                client.PatchReceived += (request, patch) =>
                {
                    if (patch.ExpectedChecksum != DesignerHostProtocol.ComputeChecksum(buffer))
                        throw new VsSourceVersionConflictException("VS Undo changed the buffer");
                    foreach (var edit in VsTextPatch.Validate(buffer, patch.Edits))
                        buffer = buffer.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
                    submitted.SetResult(request);
                    return Task.CompletedTask;
                };
                if (inspector)
                {
                    vm.ShowAxamlSourceTree = true;
                    void Layout() { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
                    Layout();
                    var tabs = window.GetVisualDescendants().OfType<TabControl>().Single(t =>
                        t.Items.OfType<TabItem>().Any(item => item.Header as string == "Структура"));
                    tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(item => item.Header as string == "Структура");
                    Layout();
                    var tree = window.GetVisualDescendants().OfType<TreeView>().Single(t =>
                        t.IsEffectivelyVisible && t.ItemsSource is IEnumerable<AxamlElementSyntax>);
                    var first = Named4C(vm, "First").Id;
                    var second = Named4C(vm, "Second").Id;
                    PropertyGridTextEditor SelectWidth(string id)
                    {
                        tree.SetCurrentValue(TreeView.SelectedItemProperty, vm.ActiveAxamlSourceDocument!.SourceMap.ByControlId[id].Element);
                        Layout();
                        RequireCapability(vm.SelectedControl?.Id == id, "Source tree selected the wrong button");
                        return window.GetVisualDescendants().OfType<PropertyGridTextEditor>().Single(f =>
                            f.IsEffectivelyVisible && f.Row?.Key == "Width" && f.Row.ContextControlId == id);
                    }
                    var initial = vm.CaptureLiveDocumentSnapshot();
                    var depth = vm.ActiveSession.UndoSnapshots.Count;
                    EnterText(SelectWidth(first), "145");
                    RequireCapability(vm.IsUndoBatchActive, "Width editor did not open a draft");
                    RequireCapability(SelectWidth(second).Text == "160", "Draft leaked to the second button");
                    RequireCapability(SelectWidth(first).Text == "145" && !vm.IsUndoBatchActive &&
                        vm.ActiveSession.UndoSnapshots.Count == depth + 1, "Selection did not commit the draft once");
                    var edited = vm.CaptureLiveDocumentSnapshot();
                    vm.UndoCommand.Execute(null);
                    Layout();
                    RequireCapability(!vm.HasUnsavedChanges && vm.CaptureLiveDocumentSnapshot() == initial &&
                        Text4C(vm) == source, "Undo changed the imported Canvas");
                    vm.RedoCommand.Execute(null);
                    Layout();
                    Barrier();
                    RequireCapability(vm.HasUnsavedChanges && vm.CaptureLiveDocumentSnapshot() == edited &&
                        vm.GetControl(first)?.Width == 145 && vm.GetControl(second)?.Width == 160 &&
                        PatchCount() == 0 && buffer == source, "Redo lost button identity or applied edits prematurely");
                    Shortcut(false);
                    Pump(submitted.Task.WaitAsync(token));
                    var sent = patches.Single();
                    var change = sent.Edits.Single();
                    RequireCapability(sent.ExpectedVersion == 1 && change.Start == source.IndexOf("120", StringComparison.Ordinal) &&
                        change.Length == 3 && change.NewText == "145" && buffer == expected && vm.HasUnsavedChanges,
                        "Expected one Width literal patch awaiting ACK");
                    Pump(client.SendPatchAppliedAsync(submitted.Task.Result.RequestId, path, Buffer(buffer, 2)));
                    Barrier();
                    RequireCapability(!vm.HasUnsavedChanges && vm.ActiveSession.SavedSnapshot == edited &&
                        Text4C(vm) == expected, "ACK lost the submitted Canvas state");
                    buffer = expected.Replace("Before", "VS only");
                    vm.UndoCommand.Execute(null);
                    Shortcut(false);
                    WaitForClosingState(() => status.Text?.Contains("Ctrl+Shift+S") == true, "Missing conflict on Undo");
                    Barrier();
                    RequireCapability(PatchCount() == 2 && patches.Last().ExpectedVersion == 2 &&
                        patches.Last().ExpectedChecksum == DesignerHostProtocol.ComputeChecksum(expected) &&
                        vm.HasUnsavedChanges && Text4C(vm) == source && buffer == expected.Replace("Before", "VS only") &&
                        File.ReadAllBytes(path).SequenceEqual(original), "Conflict overwrote local, VS or on-disk AXAML");
                    return;
                }
                var label = Named4C(vm, "Label");
                using var pointer = new PointerFixture(window);
                var start = pointer.ResizePoint(label);
                var end = start + new Avalonia.Vector(60, 0);
                // Model a recent edit even when the initial layout was slow.
                vm.ActiveSession.LastHistoryMutationUtc = DateTime.UtcNow;
                Shortcut(false);
                Pump(submitted.Task.WaitAsync(token));
                var accepted = vm.ActiveSession.CurrentSnapshot;
                RequireCapability(buffer == expected, "Wrong initial AXAML");
                void Ack()
                {
                    Pump(client.SendPatchAppliedAsync(submitted.Task.Result.RequestId, path, Buffer(expected, 2)));
                    Barrier();
                    RequireCapability(vm.ActiveSession.SavedSnapshot == accepted, "Wrong saved snapshot");
                    buffer = source; // VS Undo restores the buffer without notifying the Designer.
                }

                if (scenario == "AckBeforeResize") Ack();
                pointer.Down(start);
                pointer.Move(end);
                RequireCapability(vm.IsUndoBatchActive && label.Width > 120, "Missing live resize");
                if (scenario == "AckDuringResize") Ack();
                pointer.Up(end);
                pointer.AssertIdle();
                if (scenario == "AckAfterResize") Ack();

                var resized = vm.CaptureLiveDocumentSnapshot();
                var width = label.Width;
                Shortcut(false);
                WaitForClosingState(() => status.Text?.Contains("Ctrl+Shift+S") == true, "No VS Undo conflict");
                Barrier();
                RequireCapability(PatchCount() == 2 && patches.Last().ExpectedVersion == 2 &&
                    patches.Last().ExpectedChecksum == DesignerHostProtocol.ComputeChecksum(expected) &&
                    buffer == source && vm.HasUnsavedChanges && width > 120, "Conflict changed buffer or lost resize");
                vm.UndoCommand.Execute(null);
                var restored = Named4C(vm, "Label");
                Console.WriteLine($"{scenario} Undo: text={restored.Text} width={restored.Width} dirty={vm.HasUnsavedChanges}");
                RequireCapability(vm.CaptureLiveDocumentSnapshot() == accepted && !vm.HasUnsavedChanges &&
                    restored.Id == label.Id && restored.Text == "Local" && restored.Width == 120,
                    "Resize Undo skipped the acknowledged text edit");
                vm.RedoCommand.Execute(null);
                RequireCapability(vm.CaptureLiveDocumentSnapshot() == resized && vm.HasUnsavedChanges &&
                    Named4C(vm, "Label").Width == width && File.ReadAllBytes(path).SequenceEqual(original) &&
                    buffer == source && PatchCount() == 2, "Redo lost resize or replayed Apply");
                return;
            }
            var applied = connectedConflict || scenario is "LostAck" or "Redo";
            string? conflictHint = null;
            if (connectedConflict)
            {
                client.ReloadRequested += request => { reload.TrySetResult(request); return Task.CompletedTask; };
                client.PatchReceived += (request, patch) =>
                {
                    if (!rejected.TrySetResult(request) || scenario is "WrongError" or "NewerEdit") return Task.CompletedTask;
                    if (scenario == "OtherFailure") throw new InvalidOperationException("Unrelated failure");
                    if (patch.ExpectedChecksum != manual.Checksum) throw new VsSourceVersionConflictException("Manual VS edit");
                    manual.Text = "Unexpected overwrite";
                    return Task.CompletedTask;
                };
                Shortcut(false);
                Pump(rejected.Task.WaitAsync(token));
                var request = rejected.Task.Result;
                void Conflict(string id, string document) => Pump(connection.SendAsync(DesignerHostMessageTypes.Error,
                    id, document, new ErrorPayload { Code = "SOURCE_VERSION_CONFLICT", Message = "Manual VS edit" }, token));
                if (scenario is "WrongError" or "NewerEdit")
                {
                    Conflict("stale", path);
                    Conflict(request.RequestId, path + ".other");
                    Barrier();
                    Shortcut(true);
                    RequireCapability(calls == 0 && PatchCount() == 1, "Unrelated conflict enabled recovery");
                    if (scenario == "NewerEdit")
                    {
                        Edit("Later");
                        expected = source.Replace("Before", "Later");
                    }
                    Conflict(request.RequestId, path);
                }
                WaitForClosingState(() => typeof(VsHostBridge).GetField("_pendingPatch", flags)!.GetValue(bridge) == null,
                    "No reply to the current Apply");
                Barrier();
                Console.WriteLine($"{scenario} rejected: {status.Text}; dirty={vm.HasUnsavedChanges}; patches={PatchCount()}");
                RequireCapability(PatchCount() == 1 && patches.Single().ExpectedChecksum == DesignerHostProtocol.ComputeChecksum(source)
                    && vm.HasUnsavedChanges && vm.ActiveSession.CanUndo && server.GetValue(bridge) != null, "Conflict setup failed");
                if (scenario == "OtherFailure")
                {
                    Shortcut(true);
                    Barrier();
                    RequireCapability(calls == 0 && Copies().Length == 0 && vm.HasUnsavedChanges &&
                        PatchCount() == 1 && File.ReadAllBytes(path).SequenceEqual(original), "Wrong error enabled recovery");
                    return;
                }
                conflictHint = status.Text;
                if (scenario == "CancelReload")
                {
                    Reload(discard: false);
                    Barrier();
                    RequireCapability(!reload.Task.IsCompleted && vm.HasUnsavedChanges, "Cancel sent a reload");
                }
                if (scenario == "Redo") vm.UndoCommand.Execute(null);
            }
            else if (applied)
            {
                Shortcut(true); // Connected Save As retains its existing Apply behavior.
                WaitForClosingState(() => PatchCount() == 1, "Missing Apply");
                var patch = patches.Single();
                RequireCapability(calls == 0 && patch.ExpectedVersion == 1 && patch.ExpectedChecksum ==
                    DesignerHostProtocol.ComputeChecksum(source), "Wrong Apply baseline");
                var text = source;
                foreach (var e in VsTextPatch.Validate(source, patch.Edits))
                    text = text.Remove(e.Start, e.Length).Insert(e.Start, e.NewText);
                RequireCapability(text == expected, "Unexpected patch");
                if (scenario == "Redo") vm.UndoCommand.Execute(null);
                else
                {
                    Edit("Later");
                    expected = source.Replace("Before", "Later");
                }
            }
            void Disconnect()
            {
                connection.Dispose();
                Pump(receive);
                WaitForClosingState(() => server.GetValue(bridge) == null, "Old server did not disconnect");
            }
            if (!connectedConflict) Disconnect();
            if (scenario == "Redo")
            {
                Shortcut(true);
                RequireCapability(!vm.HasUnsavedChanges && vm.ActiveSession.CanRedo && calls == 0 &&
                    Copies().Length == 0 && status.Text!.Contains("Redo"), "Exported a cancelled edit");
                vm.RedoCommand.Execute(null);
                RequireCapability(vm.HasUnsavedChanges && Named4C(vm, "Label").Text == "Local", "Redo lost edit");
            }
            if (scenario is "Restart" or "LostAck")
            {
                var newer = Buffer(source.Replace("Before", "Newer buffer"), 3);
                var opened = client.OpenDocumentAsync(newer);
                Pump(opened.WaitAsync(token));
                other = Process.GetProcessById(((Process)type.GetField("_process", flags)!.GetValue(client)!).Id);
                // Keep our own handle open before the client disposes its Process on shutdown.
                _ = other.SafeHandle;
                RequireCapability(opened.Result.CanEdit && other.Id != Environment.ProcessId && !other.HasExited,
                    "Expected the second process to open the newer buffer");
                Console.WriteLine($"{scenario} old={Environment.ProcessId} new={other.Id} dirty={vm.HasUnsavedChanges}");
            }
            var session = vm.ActiveSession;
            if (scenario == "Batch") vm.BeginUndoBatch();
            var revision = session.Revision;
            var live = vm.CaptureLiveDocumentSnapshot();
            var saved = session.SavedSnapshot;
            var undo = session.UndoSnapshots.ToArray();
            var redo = session.RedoSnapshots.ToArray();
            var selection = session.SelectedControlIds.ToArray();
            var selected = session.SelectedControl;
            var originalPath = vm.CurrentDocumentPath;
            var dirty = vm.HasUnsavedWorkspaceChanges;
            void CheckState()
            {
                RequireCapability(window.IsVisible && ReferenceEquals(session, vm.ActiveSession) &&
                    revision == session.Revision && saved == session.SavedSnapshot && live == vm.CaptureLiveDocumentSnapshot() &&
                    undo.SequenceEqual(session.UndoSnapshots) && redo.SequenceEqual(session.RedoSnapshots) &&
                    selected == session.SelectedControl && selection.SequenceEqual(session.SelectedControlIds) &&
                    dirty == vm.HasUnsavedWorkspaceChanges && originalPath == vm.CurrentDocumentPath,
                    "Recovery changed local state");
            }
            Shortcut(false);
            RequireCapability(calls == 0, "Ctrl+S chose a destination");
            Shortcut(true);
            Console.WriteLine($"{scenario} picker={calls} status={status.Text}");
            if (connectedConflict)
                RequireCapability(calls == 1 && conflictHint!.Contains("Ctrl+Shift+S") &&
                    status.Text!.Contains("Ctrl+Shift+S") && !status.Text.Contains("Нет связи"),
                    "Connected conflict did not offer a local copy");
            if (scenario is "Clean" or "Workspace" or "WrongForm" or "Batch")
            {
                RequireCapability(calls == 0 && Copies().Length == 0, "Unsafe recovery");
                CheckState();
                if (scenario == "Batch") vm.CommitUndoBatch();
            }
            else
            {
                RequireCapability(calls == 1, "Save As did not offer a recovery copy");
                CheckState();
                Shortcut(true);
                RequireCapability(calls == 1, "Duplicate picker");
                using var second = scenario is "Reconnect" or "ReconnectGone" ? NamedPipeProtocolConnection.CreateClient(pipe) : null;
                if (second != null) Pump(second.ConnectAsync(token));
                using var peer = second == null ? null : new NamedPipeProtocolConnection(second);
                if (peer != null) Pump(Task.Run(() => Request4F(peer, DesignerHostMessageTypes.Hello, path,
                    new HelloPayload(), token, DesignerHostMessageTypes.HelloAck)));
                if (scenario == "ReconnectGone")
                {
                    peer!.Dispose();
                    WaitForClosingState(() => server.GetValue(bridge) == null, "Replacement client did not disconnect");
                }
                if (scenario == "Conflict") Edit("Changed while choosing");
                if (scenario == "Disconnect") Disconnect();
                if (scenario == "LateAck")
                {
                    Pump(client.SendPatchAppliedAsync(rejected.Task.Result.RequestId, path, Buffer(expected, 3)));
                    Barrier();
                    CheckState();
                }
                if (scenario == "ReloadDuringPicker") Reload();
                var prior = status.Text;
                pick.SetResult(scenario == "Cancel" ? null : scenario == "NoFolder" ? path : folder);
                if (scenario == "ReloadDuringPicker")
                {
                    WaitForClosingState(() => !(bool)typeof(VsHostBridge).GetField("_savingCopy", flags)!.GetValue(bridge)!, "Picker still active");
                    RequireCapability(Copies().Length == 0 && status.Text == prior && !vm.HasUnsavedChanges &&
                        File.ReadAllBytes(path).SequenceEqual(original) && PatchCount() == 1, "Obsolete picker changed new session");
                    return;
                }
                WaitForClosingState(() => status.Text != prior, "No recovery result");
                Console.WriteLine($"{scenario} result={status.Text}");
                if (scenario == "Conflict")
                    RequireCapability(Named4C(vm, "Label").Text == "Changed while choosing" && vm.HasUnsavedChanges,
                        "Lost later edits");
                else CheckState();
                if (scenario is "Cancel" or "Conflict" or "Reconnect" or "ReconnectGone" or "NoFolder" or "Disconnect")
                {
                    var message = scenario switch
                    {
                        "Cancel" => "Создание копии AXAML отменено.",
                        "NoFolder" => "Не удалось сохранить копию AXAML.",
                        _ => "Копия отменена."
                    };
                    RequireCapability(Copies().Length == 0 && status.Text!.StartsWith(message), "Unexpected file or result");
                }
                else
                {
                    if (scenario == "Repeat")
                    {
                        vm.SaveAsEditorCommand!.Execute(null);
                        WaitForClosingState(() => calls == 2 && Copies().Count(p => p.EndsWith(".axaml.txt")) == 2,
                            "Second copy missing");
                        CheckState();
                    }
                    var files = Copies();
                    RequireCapability(files.Length == (scenario == "Repeat" ? 2 : 1) && files.Any(f => status.Text!.EndsWith(f)) &&
                        files.All(f => f.EndsWith(".axaml.txt") && File.ReadAllBytes(f).SequenceEqual(Encoding.UTF8.GetBytes(expected))),
                        "Wrong recovery content or unexpected files");
                    window.Close();
                    ClickCloseDecision(window, "Отмена");
                    RequireCapability(vm.HasUnsavedWorkspaceChanges && window.IsVisible, "Recovery bypassed dirty prompt");
                    RequireCapability(session.CanUndo, "Undo unavailable");
                    vm.UndoCommand.Execute(null);
                    RequireCapability(session.CanRedo && vm.CaptureLiveDocumentSnapshot() != live, "Undo did nothing");
                    vm.RedoCommand.Execute(null);
                    RequireCapability(vm.CaptureLiveDocumentSnapshot() == live && vm.HasUnsavedWorkspaceChanges, "Undo/Redo broken");
                    if (scenario == "Reload")
                    {
                        Reload();
                        Pump(client.SendPatchAppliedAsync(rejected.Task.Result.RequestId, path, Buffer(expected, 3)));
                        Barrier();
                        RequireCapability(File.ReadAllText(files.Single()) == expected && !vm.HasUnsavedChanges &&
                            Named4C(vm, "Label").Text == "VS only", "Late ACK changed reloaded buffer");
                        Edit("Fresh");
                        Shortcut(true);
                        WaitForClosingState(() => calls > 1 || PatchCount() == 2, "Normal Save As unavailable after reload");
                        RequireCapability(calls == 1 && patches.Last().ExpectedChecksum == manual.Checksum &&
                            patches.Last().ExpectedVersion == 2, "Recovery persisted after reload");
                    }
                }
            }
            if (connectedConflict && scenario != "Disconnect") Barrier();
            RequireCapability(PatchCount() == (scenario == "Reload" ? 2 : applied ? 1 : 0) &&
                manual.Text == source.Replace("Before", "VS only") &&
                File.ReadAllBytes(path).SequenceEqual(original) && File.ReadAllText(sibling) == "unrelated",
                "Patch replayed or existing file changed");
        }
        finally
        {
            Pump(client.ShutdownAsync());
            if (other != null)
            {
                using (other) { Pump(other.WaitForExitAsync(token)); RequireCapability(other.ExitCode == 0, "Restart host failed"); }
            }
            bridge.Dispose();
            window.CloseForBridgeShutdown();
            Dispose5AProfileVm(vm);
        }
    }
}
