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

    private static void VerifyProjectRefresh(string folder, string scenario)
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
                ClickWindowControl(window, window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, caption)));
            }
            DesignerHostEnvelope Request(bool reload = false)
            {
                Click(reload ? "Перезагрузить из Visual Studio" : "Обновить компоненты");
                var read = requests.Reader.ReadAsync(cancel.Token).AsTask();
                Pump(read);
                var expected = reload ? DesignerHostMessageTypes.ReloadRequested : DesignerHostMessageTypes.ProjectRefreshRequested;
                RequireCapability(read.Result.DocumentId == path && read.Result.MessageType == expected, "Wrong request intent or document");
                return read.Result;
            }
            void Edit()
            {
                vm.SelectSingleControl(Named4C(vm, "Label"));
                vm.CommitPropertyGridTextEdit(GetPropertyGridRow(vm, "Text"), "Local");
                vm.EndPropertyGridTextEdit();
                RequireCapability(vm.HasUnsavedChanges && vm.ActiveSession.CanUndo, "Expected undoable edit");
            }
            void Ack(long baseVersion)
            {
                var read = patches.Reader.ReadAsync(cancel.Token).AsTask();
                Pump(read);
                var (request, patch) = read.Result;
                var baseline = Buffer(baseVersion);
                RequireCapability(request.DocumentId == path && patch.ExpectedVersion == baseVersion &&
                    patch.ExpectedChecksum == baseline.Checksum && vm.HasUnsavedChanges && window.IsVisible, "Wrong patch baseline");
                var text = source;
                foreach (var edit in VsTextPatch.Validate(source, patch.Edits))
                    text = text.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
                RequireCapability(text == source.Replace("Before", "Local"), "Unexpected patch or lost comment");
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
                try
                {
                    Pump(client.ReloadDocumentAsync(response, request));
                    throw new Exception("Stale refresh accepted");
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("Обновление компонентов отменено")) { }
                RequireCapability(ReferenceEquals(vm.ActiveSession, session) && vm.HasUnsavedChanges == dirty &&
                    session.Revision == revision && selected == vm.SelectedControl?.Id &&
                    undo.SequenceEqual(session.UndoSnapshots) && redo.SequenceEqual(session.RedoSnapshots) &&
                    Named4C(vm, "Label").Text == text, "Rejected refresh changed the session");
            }

            // Hold the VS response until after the UI operation, without depending on delays.
            if (scenario != "Selection") vm.SelectSingleControl(Named4C(vm, "Label"));
            var pending = Request();
            var initial = vm.ActiveSession;
            var startRevision = initial.Revision;
            if (scenario is "Clean" or "CleanWithProject" or "Superseded")
            {
                if (scenario == "Superseded")
                {
                    var newer = Request();
                    Reject(pending, Buffer(2));
                    pending = newer;
                }
                RequireCapability(vm.ActiveAxamlSourceDocument!.Recognition.ProjectControls.Count == 0, "Unexpected initial catalog");
                Pump(client.ReloadDocumentAsync(Buffer(3), pending));
                RequireCapability(!ReferenceEquals(initial, vm.ActiveSession) && !vm.HasUnsavedChanges, "Clean refresh lost");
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
                Edit();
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
                    var explicitRequest = Request(reload: true);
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
                if (scenario == "CaptureFailed") Pump(client.SendProjectRefreshFailureAsync(pending));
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
            RequireCapability(File.ReadAllText(path) == source && !patches.Reader.TryPeek(out _), "Unexpected write or duplicate patch");
            client.Dispose();
            Pump(receive);
            Console.WriteLine("PASS PROJECT_REFRESH_" + scenario);
        }
        finally
        {
            if (window.IsVisible) window.CloseForBridgeShutdown();
            Dispose5AProfileVm(vm);
        }
    }
}
