using Avalonia.Input;
using AvaloniaDesigner.Host.Protocol;
using AvaloniaDesigner.VsHost;
using FormDesigner.Views;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static void VerifyVsHostClosing(string folder)
    {
        const string document = "close-test";
        const string source = "<Window xmlns='https://github.com/avaloniaui'><Grid><!--keep--><TextBlock Name='Label' Text='Before'/></Grid></Window>";
        Directory.CreateDirectory(folder);
        foreach (var scenario in new[] { "Clean", "CancelDiscard", "Save", "CtrlS", "LateAck", "Snap", "ProjectData", "BeforeSnapshot" })
        {
            var buffer = CreateVsHostOpenDocumentPayload(source, 1);
            buffer.FilePath = Path.GetFullPath(Path.Combine(folder, scenario + ".axaml"));
            File.WriteAllText(buffer.FilePath, source);
            var vm = GridFirstVm();
            VsHostWindow window = null!;
            window = new VsHostWindow(CreateClosingHost(() => window)) { DataContext = vm, ShowInTaskbar = false };
            var pipe = $"{DesignerHostProtocol.PipePrefix}.close.{Guid.NewGuid():N}";
            using var bridge = new VsHostBridge(vm, window, pipe);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var token = cancel.Token;
            var closed = false;
            window.Closed += (_, _) => closed = true;
            Task? applying = null;
            window.ApplyRequested += (_, _) => applying = bridge.ApplyAsync();
            try
            {
                window.Show();
                bridge.Start();
                using var client = NamedPipeProtocolConnection.CreateClient(pipe);
                Pump(client.ConnectAsync(token));
                using var connection = new NamedPipeProtocolConnection(client);
                void Barrier() => Pump(Task.Run(() => Request4F(connection, DesignerHostMessageTypes.Hello, document,
                    new HelloPayload(), token, DesignerHostMessageTypes.HelloAck)));
                Barrier();
                Pump(Task.Run(() => Request4F(connection, DesignerHostMessageTypes.OpenDocument, document,
                    buffer, token, DesignerHostMessageTypes.DocumentOpened)));
                RequireCapability(!vm.HasUnsavedWorkspaceChanges, "Fresh AXAML already dirty.");
                void Edit(string text)
                {
                    vm.SelectSingleControl(Named4C(vm, "Label"));
                    vm.CommitPropertyGridTextEdit(GetPropertyGridRow(vm, "Text"), text);
                    vm.EndPropertyGridTextEdit();
                    RequireCapability(vm.HasUnsavedWorkspaceChanges, "Literal change did not mark the document dirty.");
                }

                if (scenario == "Snap")
                {
                    vm.IsGridSnapEnabled = !vm.IsGridSnapEnabled;
                    var patch = vm.CreateActiveAxamlPatch(source);
                    RequireCapability(vm.HasUnsavedWorkspaceChanges && patch.CanApply && !patch.HasChanges,
                        "Expected a workspace-only change.");
                    window.Close();
                    RequireCapability(applying == null, "Snap sent an empty patch.");
                }
                else if (scenario == "ProjectData")
                {
                    vm.IsGridSnapEnabled = !vm.IsGridSnapEnabled;
                    vm.AddBindingSource();
                    RequireCapability(vm.HasUnsavedWorkspaceChanges && !vm.CreateActiveAxamlPatch(source).HasChanges,
                        "Expected project data outside AXAML.");
                    window.Close();
                    ClickCloseDecision(window, "Отмена");
                    RequireCapability(window.IsVisible && vm.BindingSources.Count == 1, "Project data silently discarded.");
                    window.Close();
                    ClickCloseDecision(window, "Не сохранять");
                }
                else if (scenario == "BeforeSnapshot")
                {
                    Named4C(vm, "Label").Text = "rapid edit";
                    // Model a pending edit before either session or form reports it.
                    vm.ActiveSession.SetSavedSnapshot(vm.ActiveSession.CurrentSnapshot);
                    vm.ActiveFormDocument!.IsDirty = false;
                    RequireCapability(!vm.HasUnsavedWorkspaceChanges, "Test needs an edit ahead of the dirty flag.");
                    window.Close();
                    ClickCloseDecision(window, "Не сохранять");
                    RequireCapability(applying == null, "Discard sent a patch.");
                }
                else if (scenario == "Clean") window.Close();
                else
                {
                    Edit("After");
                    if (scenario == "CancelDiscard")
                    {
                        window.Close();
                        ClickCloseDecision(window, "Отмена");
                        RequireCapability(window.IsVisible && vm.HasUnsavedWorkspaceChanges && applying == null,
                            "Cancel lost the change or submitted it.");
                        window.Close();
                        ClickCloseDecision(window, "Не сохранять");
                        RequireCapability(applying == null, "Discard sent a patch.");
                    }
                    else
                    {
                        if (scenario == "Save")
                        {
                            window.Close();
                            ClickCloseDecision(window, "Сохранить");
                        }
                        else window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.S, KeyModifiers = KeyModifiers.Control });
                        WaitForClosingState(() => applying != null, "Apply was not requested by " + scenario);
                        var incoming = connection.ReceiveAsync(token);
                        Pump(incoming);
                        Pump(applying!);
                        var request = incoming.Result!;
                        RequireCapability(request.MessageType == DesignerHostMessageTypes.ApplyDesignerPatch && request.DocumentId == document
                            && window.IsVisible && vm.HasUnsavedWorkspaceChanges, "Closed or marked clean before ACK.");
                        if (scenario == "Save")
                        {
                            window.Close();
                            ClickCloseDecision(window, "Отмена");
                            RequireCapability(window.IsVisible && vm.HasUnsavedWorkspaceChanges, "Pending submission lost on close.");
                        }
                        var payload = connection.GetPayload<ApplyDesignerPatchPayload>(request)!;
                        RequireCapability(DesignerHostPatchGuard.Matches(buffer, payload), "Unexpected version or checksum.");
                        var text = source;
                        foreach (var edit in AvaloniaDesigner.VSIX.VsTextPatch.Validate(source, payload.Edits))
                            text = text.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
                        RequireCapability(text == source.Replace("Before", "After"), "Submit changed unrelated AXAML.");
                        if (scenario == "LateAck") Edit("Newer");
                        Pump(connection.SendAsync(DesignerHostMessageTypes.PatchApplied, request.RequestId, document,
                            new PatchAppliedPayload { Version = 2, Text = text, Checksum = DesignerHostProtocol.ComputeChecksum(text) }, token));
                        Barrier();
                        RequireCapability(window.IsVisible && vm.HasUnsavedWorkspaceChanges == (scenario == "LateAck")
                            && vm.CreateActiveAxamlPatch(text).PatchedText == (scenario == "LateAck" ? text.Replace("After", "Newer") : text),
                            "ACK saved the wrong revision or closed the host.");
                        window.Close();
                        if (scenario == "LateAck") ClickCloseDecision(window, "Не сохранять");
                    }
                }
                RequireCapability(!window.OwnedWindows.OfType<UnsavedChangesWindow>().Any(), "Unexpected close prompt: " + scenario);
                WaitForClosingState(() => closed, "VsHost did not close: " + scenario);
                RequireCapability(File.ReadAllText(buffer.FilePath) == source, "VsHost wrote the VS-owned AXAML.");
                Console.WriteLine("PASS VSHOST_CLOSE_" + scenario);
            }
            finally
            {
                if (!closed) window.CloseForBridgeShutdown();
                Dispose5AProfileVm(vm);
            }
        }
    }
}
