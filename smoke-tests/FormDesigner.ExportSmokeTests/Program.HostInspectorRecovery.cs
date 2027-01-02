using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaDesigner.Host.Protocol;
using AvaloniaDesigner.VsHost;
using FormDesigner.Controls;
using FormDesigner.Views;
using System.Reflection;
using System.Text;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static int RunHostInspectorChecks(string folder)
    {
        RequireCapability(!Directory.Exists(folder), "Use a fresh Inspector test directory");
        var failures = 0;
        foreach (var scenario in new[] { "HintEscape", "CloseDraft", "HostShutdown", "InvalidEnter", "InvalidBlur",
            "Enter", "LostFocus", "CancelDirty", "CleanFocus", "Refocus", "DirtyClose", "InvalidCorrect",
            "InvalidCleanClose", "InvalidCollapsed", "DelayedReload", "StandaloneEscape",
            "PickerReturn", "PickerCancel", "PickerNewDraft" })
        {
            try
            {
                if (scenario == "StandaloneEscape") VerifyStandaloneEscape();
                else VerifyInspectorRecovery(Directory.CreateDirectory(Path.Combine(folder, scenario)).FullName, scenario);
                Console.WriteLine("PASS INSPECTOR_RECOVERY_" + scenario);
            }
            catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL INSPECTOR_RECOVERY_{scenario} {ex}"); }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void EnterText(PropertyGridTextEditor field, string text)
    {
        field.Focus();
        field.SelectAll();
        field.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = text });
        RequireCapability(field.IsFocused && field.Text == text, "No active text edit");
    }

    private static void InspectorKey(Control target, Key key) => target.RaiseEvent(new KeyEventArgs
    {
        RoutedEvent = InputElement.KeyDownEvent, Key = key,
        KeyModifiers = key == Key.S ? KeyModifiers.Control | KeyModifiers.Shift : KeyModifiers.None
    });

    private static void VerifyStandaloneEscape()
    {
        var vm = Phase3Source("Width='200'");
        MainWindow window = null!;
        window = new MainWindow(CreateClosingHost(() => window)) { DataContext = vm, ShowInTaskbar = false };
        try
        {
            window.Show();
            vm.CloseStartScreenCommand.Execute(null);
            window.UpdateLayout();
            var field = window.GetVisualDescendants().OfType<PropertyGridTextEditor>()
                .Single(x => x.Row?.Key == "Width" && x.IsEffectivelyVisible);
            var before = vm.CaptureLiveDocumentSnapshot();
            var history = vm.ActiveSession.UndoSnapshots.Count;
            var accepted = field.Text;
            foreach (var value in new[] { "oops", "bad" })
            {
                EnterText(field, value);
                InspectorKey(field, Key.Enter);
                RequireCapability(field.Row!.HasValidationError && field.Text == value, "Invalid draft not retained");
            }
            InspectorKey(field, Key.Escape);
            RequireCapability(field.Text == accepted && field.Row!.Value == accepted && !field.Row.HasValidationError &&
                vm.CaptureLiveDocumentSnapshot() == before && vm.ActiveSession.UndoSnapshots.Count == history,
                "Standalone Esc failed to restore last valid value");
        }
        finally
        {
            window.CloseForExternalHost();
            Dispose5AProfileVm(vm);
        }
    }

    private static void VerifyInspectorRecovery(string folder, string scenario)
    {
        const string source = "<Window xmlns='https://github.com/avaloniaui'>\r\n" +
            "<Grid><!--keep--><TextBox Name='Input' Width='200' Text='Before'/></Grid>\r\n</Window>";
        var buffer = CreateVsHostOpenDocumentPayload(source, 1);
        var path = buffer.FilePath = Path.Combine(folder, "Draft.axaml");
        File.WriteAllText(path, source, Encoding.UTF8);
        var disk = File.ReadAllBytes(path);
        var vm = GridFirstVm();
        VsHostWindow window = null!;
        var host = (TestDesignerHostServices)CreateClosingHost(() => window);
        window = new VsHostWindow(host) { DataContext = vm, ShowInTaskbar = false };
        var pipe = $"{DesignerHostProtocol.PipePrefix}.inspector.{Guid.NewGuid():N}";
        using var bridge = new VsHostBridge(vm, window, pipe);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = cancel.Token;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var server = typeof(VsHostBridge).GetField("_connection", flags)!;
        var status = (TextBlock)typeof(VsHostWindow).GetField("_statusText", flags)!.GetValue(window)!;
        var calls = 0;
        host.FilePicker.PickFolder = () => { calls++; return Task.FromResult<string?>(scenario == "CancelDirty" ? null : folder); };
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.ApplyRequested += async (_, _) => await bridge.ApplyAsync();
        try
        {
            window.Show();
            bridge.Start();
            using var stream = NamedPipeProtocolConnection.CreateClient(pipe);
            Pump(stream.ConnectAsync(token));
            using var connection = new NamedPipeProtocolConnection(stream);
            Pump(Task.Run(() => Request4F(connection, DesignerHostMessageTypes.OpenDocument, path, buffer, token,
                DesignerHostMessageTypes.DocumentOpened)));
            vm.SelectSingleControl(Named4C(vm, "Input"));
            var id = vm.SelectedControl!.Id;
            var session = vm.ActiveSession;
            var undo = session.UndoSnapshots.Count;
            window.UpdateLayout();
            PropertyGridTextEditor Editor(string key) => window.GetVisualDescendants().OfType<PropertyGridTextEditor>()
                .Single(x => x.Row?.Key == key && x.Row.ContextControlId == id && x.IsEffectivelyVisible);
            void Blur() => window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Подробнее").Focus();
            void Disconnect()
            {
                connection.Dispose();
                WaitForClosingState(() => closed || server.GetValue(bridge) == null, "Still connected");
                Dispatcher.UIThread.RunJobs();
            }
            var invalid = scenario.StartsWith("Invalid", StringComparison.Ordinal);
            DesignerHostEnvelope? reload = null;
            if (scenario == "DelayedReload")
            {
                var request = connection.ReceiveAsync(token);
                Pump(Task.WhenAll(request, bridge.RequestReloadAsync()));
                reload = request.Result;
                RequireCapability(reload?.MessageType == DesignerHostMessageTypes.ReloadRequested, "Missing reload request");
            }
            else if (scenario != "HostShutdown") Disconnect();
            if ((invalid && scenario != "InvalidCleanClose") || scenario is "DirtyClose" or "Refocus")
            {
                EnterText(Editor("Text"), "Local");
                InspectorKey(Editor("Text"), Key.Enter);
                Blur();
                window.UpdateLayout();
            }
            var input = Editor(invalid ? "Width" : "Text");
            var original = input.Text;
            var draft = invalid ? "oops" : "Draft";
            if (scenario == "CleanFocus")
            {
                input.Focus();
                RequireCapability(input.IsFocused, "Focus failed");
                window.Close();
                WaitForClosingState(() => closed, "Unchanged focus prevented close");
                return;
            }
            if (scenario == "Refocus")
            {
                input.Focus();
                RequireCapability(input.IsFocused && vm.IsUndoBatchActive && input.Text == "Local", "Expected active Inspector");
                InspectorKey(input, Key.S);
                RequireCapability(calls == 0 && status.Text!.Contains("Enter") && status.Text.Contains("Esc"),
                    "No guidance on returning to an unchanged field");
                InspectorKey(input, Key.Escape);
                RequireCapability(input.Text == "Local" && vm.HasUnsavedChanges && session.UndoSnapshots.Count == undo + 1,
                    "Esc discarded the previous edit");
                return;
            }
            EnterText(input, draft);
            var baseline = vm.CaptureLiveDocumentSnapshot();
            RequireCapability(vm.IsUndoBatchActive, "Input did not open a batch");
            if (reload != null)
            {
                var replacement = CreateVsHostOpenDocumentPayload(source.Replace("Before", "VS"), 2);
                replacement.FilePath = path;
                Pump(connection.SendAsync(DesignerHostMessageTypes.ReloadDocument, reload.RequestId, path, replacement, token));
                var result = connection.ReceiveAsync(token);
                Pump(result);
                RequireCapability(result.Result?.MessageType == DesignerHostMessageTypes.Error &&
                    connection.GetPayload<ErrorPayload>(result.Result)?.Code == "RELOAD_STALE" && input.Text == draft &&
                    ReferenceEquals(vm.ActiveSession, session) && vm.CaptureLiveDocumentSnapshot() == baseline,
                    "Delayed Reload replaced a draft");
                return;
            }
            if (scenario == "HostShutdown")
            {
                Pump(connection.SendAsync(DesignerHostMessageTypes.HostShutdown, "stop", "", new EmptyPayload(), token));
                Disconnect();
            }
            else if (scenario is "CloseDraft" or "DirtyClose")
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
            else if (scenario == "HintEscape") InspectorKey(input, Key.S);
            else if (invalid)
            {
                if (scenario is "InvalidBlur" or "InvalidCollapsed") Blur(); else InspectorKey(input, Key.Enter);
                Dispatcher.UIThread.RunJobs();
                Console.WriteLine($"{scenario} text={input.Text} row={input.Row?.Value} error={input.Row?.HasValidationError} batch={vm.IsUndoBatchActive}");
                if (scenario == "InvalidCleanClose") window.Close();
                else if (scenario == "InvalidCollapsed")
                {
                    var category = vm.PropertyGridCategories.Single(c => c.Rows.Contains(input.Row!));
                    category.IsExpanded = false;
                    window.UpdateLayout();
                    RequireCapability(!input.IsEffectivelyVisible, "Expected collapsed width editor");
                    InspectorKey(window, Key.S);
                    category.IsExpanded = true;
                    window.UpdateLayout();
                }
                else InspectorKey(window, Key.S);
            }
            Console.WriteLine($"{scenario} visible={window.IsVisible} dirty={vm.HasUnsavedWorkspaceChanges} text={input.Text} " +
                $"batch={vm.IsUndoBatchActive} picker={calls} status={status.Text}");
            RequireCapability(!closed && window.IsVisible && !window.OwnedWindows.Any() && ReferenceEquals(session, vm.ActiveSession) &&
                vm.SelectedControl?.Id == id && vm.CaptureLiveDocumentSnapshot() == baseline && input.Text == draft &&
                calls == 0 && Directory.GetFiles(folder).Length == 1, "Draft lost, changed or exported");
            if (invalid)
            {
                RequireCapability(input.Row!.HasValidationError && status.Text!.Contains("Esc"), "Missing invalid input hint");
                window.Close();
                Dispatcher.UIThread.RunJobs();
                RequireCapability(!closed && !window.OwnedWindows.Any() && input.Text == draft &&
                    vm.CaptureLiveDocumentSnapshot() == baseline, "Close lost rejected text");
                input.Focus();
                if (scenario == "InvalidCorrect")
                {
                    EnterText(input, "250");
                    InspectorKey(input, Key.Enter);
                    Blur();
                    RequireCapability(!input.Row.HasValidationError && Named4C(vm, "Input").Width == 250 &&
                        session.UndoSnapshots.Count == undo + 2, "Corrected width missing");
                    InspectorKey(window, Key.S);
                    WaitForClosingState(() => Directory.GetFiles(folder, "*.axaml.txt").Length == 1, "Corrected copy missing");
                    RequireCapability(calls == 1 && File.ReadAllText(Directory.GetFiles(folder, "*.axaml.txt").Single()) ==
                        source.Replace("Before", "Local").Replace("200", "250"), "Wrong corrected copy");
                    vm.UndoCommand.Execute(null);
                    RequireCapability(Named4C(vm, "Input").Width == 200 && Named4C(vm, "Input").Text == "Local",
                        "Correction damaged previous edit");
                    vm.RedoCommand.Execute(null);
                    RequireCapability(Named4C(vm, "Input").Width == 250, "Correction did not survive redo");
                    return;
                }
                InspectorKey(input, Key.Escape);
                if (scenario == "InvalidCleanClose")
                {
                    RequireCapability(input.Text == original && !input.Row.HasValidationError && !vm.HasUnsavedChanges &&
                        session.UndoSnapshots.Count == undo, "Esc changed a clean document");
                    window.Close();
                    WaitForClosingState(() => closed, "Esc left clean host blocked");
                    return;
                }
                RequireCapability(input.Text == original && !input.Row.HasValidationError && input.Row.Value == original &&
                    session.UndoSnapshots.Count == undo + 1 && vm.HasUnsavedWorkspaceChanges, "Esc did not restore valid value");
            }
            else if (scenario is "HintEscape" or "CloseDraft" or "HostShutdown" or "DirtyClose")
            {
                var previous = scenario == "DirtyClose";
                RequireCapability(input.IsFocused && vm.HasUnsavedWorkspaceChanges == previous &&
                    status.Text!.Contains("Enter") && status.Text.Contains("Esc"), "No actionable draft hint");
                InspectorKey(input, Key.Escape);
                RequireCapability(input.Text == original && !vm.IsUndoBatchActive && session.UndoSnapshots.Count == undo + (previous ? 1 : 0) &&
                    vm.HasUnsavedWorkspaceChanges == previous && Named4C(vm, "Input").Text == original, "Esc committed the draft");
                if (!previous) return;
            }
            else if (scenario == "LostFocus") Blur();
            else InspectorKey(input, Key.Enter);

            var expected = invalid || scenario == "DirtyClose" ? "Local" : draft;
            RequireCapability(!vm.IsUndoBatchActive && vm.HasUnsavedWorkspaceChanges && session.UndoSnapshots.Count == undo + 1 &&
                Named4C(vm, "Input").Text == expected, "Expected exactly one accepted edit");
            var nativeFocus = scenario.StartsWith("Picker", StringComparison.Ordinal);
            if (nativeFocus)
            {
                RequireCapability(input.IsFocused, "Expected focus in the accepted field");
                host.FilePicker.PickFolder = () =>
                {
                    calls++;
                    // A native folder picker deactivates the host, then restores keyboard focus.
                    var target = window.FocusManager?.GetFocusedElement();
                    Blur();
                    target?.Focus();
                    if (scenario == "PickerNewDraft") EnterText(input, "Later");
                    Console.WriteLine($"{scenario} restored={target?.GetType().Name} batch={vm.IsUndoBatchActive}");
                    return Task.FromResult<string?>(scenario == "PickerCancel" ? null : folder);
                };
            }
            InspectorKey(nativeFocus ? input : window, Key.S);
            if (scenario == "PickerNewDraft")
            {
                RequireCapability(calls == 1 && Directory.GetFiles(folder).Length == 1 && input.Text == "Later" &&
                    vm.IsUndoBatchActive && vm.HasUnsavedChanges && Named4C(vm, "Input").Text == expected &&
                    status.Text!.Contains("Копия отменена"), "Late draft was lost or a stale copy was written");
                InspectorKey(input, Key.Escape);
            }
            else if (scenario is "CancelDirty" or "PickerCancel")
            {
                RequireCapability(calls == 1 && Directory.GetFiles(folder).Length == 1, "Cancel wrote a file");
                RequireCapability(status.Text!.Contains("Создание копии AXAML отменено"), "Cancel reported a stale document");
            }
            else
            {
                RequireCapability(!status.Text!.Contains("Копия отменена"), "Restored focus rejected a valid copy");
                WaitForClosingState(() => Directory.GetFiles(folder, "*.axaml.txt").Length == 1, "Copy missing");
                RequireCapability(calls == 1 && File.ReadAllText(Directory.GetFiles(folder, "*.axaml.txt").Single()) ==
                    source.Replace("Before", expected), "Incorrect accepted text");
            }
            window.Close();
            ClickCloseDecision(window, "Отмена");
            RequireCapability(!closed && vm.HasUnsavedWorkspaceChanges, "Cancel lost dirty state");
            Console.WriteLine($"{scenario} after cancel focused={input.IsFocused} batch={vm.IsUndoBatchActive} undo={session.UndoSnapshots.Count}");
            // Return focus to the surface toolbar for document history, outside TextBox history.
            Blur();
            RequireCapability(!vm.IsUndoBatchActive && session.UndoSnapshots.Count == undo + 1,
                "Closing or leaving the editor created a second edit");
            vm.UndoCommand.Execute(null);
            RequireCapability(!vm.HasUnsavedWorkspaceChanges && Named4C(vm, "Input").Text == "Before", "Undo lost baseline");
            vm.RedoCommand.Execute(null);
            RequireCapability(vm.HasUnsavedWorkspaceChanges && Named4C(vm, "Input").Text == expected, "Redo lost edit");
        }
        finally
        {
            bridge.Dispose();
            if (!closed) window.CloseForExternalHost();
            Dispose5AProfileVm(vm);
            RequireCapability(File.ReadAllBytes(path).SequenceEqual(disk), "Original file changed");
        }
    }
}
