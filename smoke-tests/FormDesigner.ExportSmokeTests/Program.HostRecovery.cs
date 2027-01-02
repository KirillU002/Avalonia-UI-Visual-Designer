using System.Diagnostics;
using System.Reflection;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using AvaloniaDesigner.Host.Protocol;
using AvaloniaDesigner.VSIX;
using AvaloniaDesigner.VsHost;
using FormDesigner.Views;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    // Stage the VSIX's VsHost/ directory next to the runner for the client restart.
    private static int RunHostRecoveryChecks(string folder)
    {
        RequireCapability(!Directory.Exists(folder), "Use a fresh recovery test directory");
        var failures = 0;
        foreach (var scenario in new[]
        {
            "Restart", "LostAck", "Redo", "Cancel", "Conflict", "Batch", "Workspace", "Structure",
            "Clean", "Repeat", "Reconnect", "ReconnectGone", "WrongForm", "NoFolder"
        })
        {
            try
            {
                VerifyHostRecovery(Directory.CreateDirectory(Path.Combine(folder, scenario)).FullName, scenario);
                Console.WriteLine("PASS RECOVERY_" + scenario);
            }
            catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL RECOVERY_{scenario} {ex}"); }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void VerifyHostRecovery(string folder, string scenario)
    {
        const string source = "<Window xmlns='https://github.com/avaloniaui'>\r\n  <Grid Name='Host'><!--keep-->" +
            "<TextBlock Name='Label' Text='Before'/><TextBlock Text='{Binding Value}'/></Grid>\r\n</Window>";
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
        window = new VsHostWindow(host) { DataContext = vm, ShowInTaskbar = false, ShowActivated = false };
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
            if (scenario == "Structure")
            {
                vm.InsertAxamlControl("Button", Named4C(vm, "Host").Id, 0, 0);
                expected = Text4C(vm);
                RequireCapability(expected.Contains("Button") && expected.Contains("<!--keep-->"), "No structural change");
            }
            else if (scenario == "Workspace") vm.AddBindingSource();
            else if (scenario == "WrongForm") vm.CreateNewForm("Grid");
            else if (scenario != "Clean") Edit("Local");
            var applied = scenario is "LostAck" or "Redo";
            if (applied)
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
            connection.Dispose();
            Pump(receive);
            WaitForClosingState(() => server.GetValue(bridge) == null, "Old server did not disconnect");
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
            RequireCapability(calls == 0, "Disconnected Ctrl+S chose a destination");
            Shortcut(true);
            Console.WriteLine($"{scenario} picker={calls} status={status.Text}");
            if (scenario is "Clean" or "Workspace" or "WrongForm" or "Batch")
            {
                RequireCapability(calls == 0 && Copies().Length == 0, "Unsafe recovery");
                CheckState();
                if (scenario == "Batch") vm.CommitUndoBatch();
            }
            else
            {
                RequireCapability(calls == 1, "Disconnected Save As did not offer a recovery copy");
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
                var prior = status.Text;
                pick.SetResult(scenario == "Cancel" ? null : scenario == "NoFolder" ? path : folder);
                WaitForClosingState(() => status.Text != prior, "No recovery result");
                Console.WriteLine($"{scenario} result={status.Text}");
                if (scenario == "Conflict")
                    RequireCapability(Named4C(vm, "Label").Text == "Changed while choosing" && vm.HasUnsavedChanges,
                        "Lost later edits");
                else CheckState();
                if (scenario is "Cancel" or "Conflict" or "Reconnect" or "ReconnectGone" or "NoFolder")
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
                }
            }
            RequireCapability(PatchCount() == (applied ? 1 : 0) &&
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
