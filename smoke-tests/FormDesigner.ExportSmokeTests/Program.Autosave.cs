using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FormDesigner.Controls;
using FormDesigner.Models;
using FormDesigner.Services;
using FormDesigner.Views;
using System.Reflection;
using System.Text.Json;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static StreamReader OpenRecoveryReader(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    private static int RunAutosaveChecks()
    {
        int failed = 0;
        foreach (var scenario in new[] { "Exact", "LaterEdit", "Discard", "Reload", "Close", "SwitchBack",
                     "NewerFile", "PublishDenied", "NoDirectory", "PendingRecovery", "SaveAndEdit",
                     "SameStamp", "NewerRead", "LegacyRestore", "DiskSave", "DiskSaveDenied", "History", "SameContent", "ChangedContent" })
        {
            try { CheckAutosave(scenario); Console.WriteLine("PASS AUTOSAVE_" + scenario); }
            catch (Exception ex) { failed++; Console.Error.WriteLine("FAIL AUTOSAVE_" + scenario + " " + ex); }
        }
        return failed == 0 ? 0 : 1;
    }

    private static void CheckAutosave(string scenario)
    {
        var vm = GridFirstVm();
        MainWindow window = null!;
        window = new MainWindow(CreateClosingHost(() => window)) { DataContext = vm, ShowInTaskbar = false };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainWindow);
        var service = (AutosaveRecoveryService)type.GetField("_autosaveRecoveryService", flags)!.GetValue(window)!;
        bool Busy() => (bool)type.GetField("_isAutosaveRunning", flags)!.GetValue(window)!;
        void Tick() => type.GetMethod("AutosaveTimer_Tick", flags)!.Invoke(window, new object?[] { null, EventArgs.Empty });
        void Finish() => DropPumpUntil(() => !Busy(), "autosave publication");
        RecoveryDraftFileModel Read()
        {
            var task = service.TryLoadDraftAsync();
            Pump(task);
            return task.Result ?? throw new Exception("Recovery not readable: " + vm.AutosaveStatusText);
        }
        var path = service.RecoveryFilePath;
        try
        {
            window.Show();
            vm.CloseStartScreenCommand.Execute(null);
            DropPumpUntil(() => !(bool)type.GetField("_hasUnresolvedRecoveryDraft", flags)!.GetValue(window)!, "startup");
            var first = vm.ActiveDocumentId;
            vm.CreateControl("TextBox", 20, 20).Text = "Первая";
            var second = vm.CreateNewForm("Canvas");
            var box = vm.CreateControl("TextBox", 30, 30);
            box.Text = "Before";
            vm.SelectSingleControl(box);
            window.UpdateLayout();
            void Edit(string text)
            {
                var field = window.GetVisualDescendants().OfType<PropertyGridTextEditor>().Single(x =>
                    x.IsEffectivelyVisible && x.Row?.Key == "Text" && x.Row.ContextControlId == box.Id);
                EnterText(field, text);
                InspectorKey(field, Key.Enter);
            }
            if (scenario is "SameContent" or "ChangedContent")
            {
                Edit("Кавычки \" & ёж 😀");
                box.PlaceholderText = new string('a', 70_000);
                var property = new DesignPropertyValueModel { Key = "Extra", ValueJson = "1" };
                box.CustomProperties.Add(property);
                vm.ExportDocumentJson();
                var previous = vm.ActiveSession.CurrentSnapshot;
                var revision = vm.ActiveSession.Revision;
                var priorUndo = vm.ActiveSession.GetUndoSnapshotsForPersistence().ToArray();
                var priorRedo = vm.ActiveSession.GetRedoSnapshotsForPersistence().ToArray();
                var inactive = vm.Workspace.Project.Forms.Single(f => f.Id == first);
                var inactiveHistory = inactive.CurrentSnapshot;
                inactive.Document.FormTitle = "Несохранённый заголовок";
                if (scenario == "ChangedContent")
                    property.ValueJson = "2"; // Same length, not an Inspector transaction.
                var expected = vm.CaptureLiveDocumentSnapshot();
                RequireCapability(previous.Length == expected.Length && previous.Length > 70_000 &&
                    (previous == expected) == (scenario == "SameContent") && vm.ActiveSession.CurrentSnapshot == previous &&
                    vm.ActiveSession.Revision == revision,
                    "Expected the existing snapshot to predate a direct model edit");
                Tick();
                var workspace = new ProjectWorkspaceService();
                var expectedJson = workspace.SerializeWorkspace(vm.Workspace);
                inactive.Document.FormTitle = "После захвата";
                Finish();
                var recovery = Read();
                RequireCapability(recovery.DocumentJson == expectedJson, "Captured workspace differs from explicit serialization");
                RequireCapability(workspace.TryDeserializeWorkspace(recovery.DocumentJson, out var saved), "Invalid recovery");
                var active = saved.Project.Forms.Single(f => f.Id == second.Id);
                var other = saved.Project.Forms.Single(f => f.Id == first);
                RequireCapability(other.Document.FormTitle == "Несохранённый заголовок" && other.CurrentSnapshot == inactiveHistory &&
                    active.Document.Controls.Single().PlaceholderText == box.PlaceholderText &&
                    active.Document.Controls.Single().CustomProperties.Single(p => p.Key == "Extra").ValueJson == property.ValueJson &&
                    active.CurrentSnapshot == expected && vm.ActiveSession.CurrentSnapshot == expected &&
                    vm.ActiveSession.Revision > revision && vm.HasUnsavedWorkspaceChanges &&
                    active.UndoSnapshots.SequenceEqual(priorUndo) && active.RedoSnapshots.SequenceEqual(priorRedo) &&
                    vm.ActiveSession.GetUndoSnapshotsForPersistence().SequenceEqual(priorUndo) &&
                    vm.ActiveSession.GetRedoSnapshotsForPersistence().SequenceEqual(priorRedo),
                    "Autosave changed history or reused stale content");
                if (scenario == "SameContent")
                    RequireCapability(ReferenceEquals(previous, vm.ActiveSession.CurrentSnapshot),
                        "Autosave allocated a duplicate long snapshot");
                return;
            }
            if (scenario == "Exact")
            {
                Edit("Redo");
                vm.UndoCommand.Execute(null);
                RequireCapability(vm.ActiveSession.RedoSnapshots.Count != 0, "Missing Redo fixture");
            }
            if (scenario == "History")
            {
                Edit("History");
                // Exercise multiple writer buffers, including increasingly large escaped tokens.
                for (int i = 0; i < 20; i++)
                {
                    var document = JsonSerializer.Deserialize<DesignerDocumentFileModel>(vm.ActiveSession.CurrentSnapshot)!;
                    document.Controls.Single().Text = $"Шаг {i} 😀\r\n\"<&>\\" + new string('a', 65_531 + i * 137);
                    var snapshot = JsonSerializer.Serialize(document);
                    if (i < 15) vm.ActiveSession.PushUndoSnapshot(snapshot);
                    else vm.ActiveSession.PushRedoSnapshot(snapshot);
                }
            }
            // Large enough to span multiple writes. The first UI turn owns every
            // operation up to Finish, including cancellation or a newer edit.
            var resource = new DesignerResourceModel { Content =
                new string('a', 65531) + "😀\r\n\"'\\<>&+ёж" + new string('b', 2_000_000) };
            vm.CurrentProject.Resources.Add(resource);
            var project = new ProjectWorkspaceService();
            var undo = vm.ActiveSession.GetUndoSnapshotsForPersistence().ToArray();
            var redo = vm.ActiveSession.GetRedoSnapshotsForPersistence().ToArray();
            if (scenario is "DiskSave" or "DiskSaveDenied")
            {
                var denied = scenario == "DiskSaveDenied";
                var folder = Directory.CreateDirectory(Path.Combine(service.RecoveryDirectoryPath, "documents"));
                var disk = Path.Combine(folder.FullName, "project.json");
                var initial = (Task<bool>)type.GetMethod("SaveDocumentToPathAsync", flags)!.Invoke(window, new object[] { disk })!;
                Pump(initial);
                RequireCapability(initial.Result && !vm.HasUnsavedWorkspaceChanges, "Initial save failed");
                var before = File.ReadAllText(disk);
                Edit("A");
                Tick();
                Finish();
                var a = Read().DocumentJson;
                RequireCapability(project.TryDeserializeWorkspace(a, out var savedA) &&
                    savedA.Project.Forms.Single(f => f.Id == second.Id).Document.Controls.Single().Text == "A", "Missing A");
                using var reader = OpenRecoveryReader(path);
                Tick();
                var pendingA = project.SerializeWorkspace(vm.Workspace); // Each capture updates UpdatedUtc.
                RequireCapability(Busy() && SpinWait.SpinUntil(() =>
                {
                    var temp = Directory.EnumerateFiles(service.RecoveryDirectoryPath, "*.tmp").SingleOrDefault();
                    if (temp == null) return false;
                    try { return JsonSerializer.Deserialize<RecoveryDraftFileModel>(File.ReadAllText(temp))?.DocumentJson == pendingA; }
                    catch (IOException) { return false; } // Still open for exclusive writing.
                }, TimeSpan.FromSeconds(15)), "A did not reach publication");
                Edit("B");
                RequireCapability(vm.Controls.Single().Text == "B" && vm.HasUnsavedWorkspaceChanges, "Missing B");
                bool released = false;
                Dispatcher.UIThread.Post(() => released = true, DispatcherPriority.Normal);
                using (var locked = denied ? File.Open(disk, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
                {
                    // Await only Save's continuations. A's publication requires Normal priority.
                    var previous = SynchronizationContext.Current;
                    try
                    {
                        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(DispatcherPriority.Send));
                        var save = (Task<bool>)type.GetMethod("SaveCurrentDocumentAsync", flags)!.Invoke(window, null)!;
                        RequireCapability(SpinWait.SpinUntil(() =>
                        {
                            Dispatcher.UIThread.RunJobs(DispatcherPriority.Send);
                            return save.IsCompleted;
                        }, TimeSpan.FromSeconds(15)) && save.Result == !denied, "Explicit Save failed to settle " + vm.StatusText);
                    }
                    finally { SynchronizationContext.SetSynchronizationContext(previous); }
                }
                var written = File.ReadAllText(disk);
                RequireCapability(Busy() && !released && (denied ? written == before :
                    project.TryDeserializeWorkspace(written, out var savedB) &&
                    savedB.Project.Forms.Single(f => f.Id == second.Id).Document.Controls.Single().Text == "B") &&
                    vm.HasUnsavedWorkspaceChanges == denied, "Wrong disk or saved state before releasing A");
                Finish();
                var current = service.TryLoadDraftAsync();
                Pump(current);
                RequireCapability(released && File.ReadAllText(disk) == written &&
                    vm.HasUnsavedWorkspaceChanges == denied && vm.Controls.Single().Text == "B" &&
                    (denied ? current.Result?.DocumentJson is string draft && (draft == a || draft == pendingA)
                            : current.Result == null && !File.Exists(path)) &&
                    JsonSerializer.Deserialize<RecoveryDraftFileModel>(reader.ReadToEnd())?.DocumentJson == a,
                    "Stale publication, lost recovery or corrupt open reader");
                vm.UndoCommand.Execute(null);
                RequireCapability(vm.Controls.Single().Text == "A" && vm.HasUnsavedWorkspaceChanges, "Undo to A");
                vm.RedoCommand.Execute(null);
                RequireCapability(vm.Controls.Single().Text == "B" && vm.HasUnsavedWorkspaceChanges == denied, "Redo to B");
                RequireCapability(!Directory.EnumerateFiles(service.RecoveryDirectoryPath, "*.tmp", SearchOption.AllDirectories).Any(),
                    "Abandoned temporary file after explicit Save");
                return;
            }
            if (scenario == "LegacyRestore")
            {
                var legacy = new RecoveryDraftFileModel { DocumentJson = vm.ExportWorkspaceJson() };
                Directory.CreateDirectory(service.RecoveryDirectoryPath);
                File.WriteAllText(path, JsonSerializer.Serialize(legacy, new JsonSerializerOptions { WriteIndented = true }));
                var restore = (Task<bool>)type.GetMethod("CheckRecoveryOnStartupAsync", flags)!.Invoke(window, null)!;
                DropPumpUntil(() => window.OwnedWindows.OfType<RecoveryWindow>().Any(), "legacy dialog");
                var dialog = window.OwnedWindows.OfType<RecoveryWindow>().Single();
                dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Восстановить черновик")
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(restore);
                RequireCapability(restore.Result && vm.HasUnsavedWorkspaceChanges && vm.CurrentProject.Forms.Count == 2 &&
                    vm.CurrentProject.Resources.Single().Content == resource.Content && vm.Controls.Single().Text == "Before",
                    "Legacy recovery not restored");
                return;
            }
            if (scenario == "SameStamp")
                Pump(service.SaveDraftAsync(new RecoveryDraftFileModel { DocumentJson = "old" }));
            if (scenario == "NoDirectory")
            {
                var blocked = Path.Combine(service.RecoveryDirectoryPath, "blocked");
                Directory.CreateDirectory(service.RecoveryDirectoryPath);
                File.WriteAllText(blocked, "not a directory");
                var broken = new AutosaveRecoveryService(blocked);
                try { Pump(broken.SaveDraftAsync(new RecoveryDraftFileModel { DocumentJson = "test" })); }
                catch (IOException) { RequireCapability(File.ReadAllText(blocked) == "not a directory", "Changed blocking file"); return; }
                throw new Exception("Invalid directory accepted");
            }
            if (scenario == "PublishDenied")
            {
                Pump(service.SaveDraftAsync(new RecoveryDraftFileModel { DocumentJson = "previous" }));
                using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Tick();
                    Finish();
                    RequireCapability(Read().DocumentJson == "previous" && vm.HasUnsavedWorkspaceChanges &&
                        vm.AutosaveStatusText.Contains("Ошибка"), "Failed publication lost its predecessor or error");
                }
            }
            else
            {
                Tick();
                RequireCapability(Busy(), "Must exercise in-flight write");
                switch (scenario)
                {
                    case "History":
                        RequireCapability(undo.Length >= 15 && redo.Length == 5, "Missing history fixture");
                        goto case "Exact";
                    case "Exact":
                        var expected = project.SerializeWorkspace(vm.Workspace);
                        Finish();
                        var actual = Read();
                        RequireCapability(actual.DocumentJson == expected && actual.SessionId == vm.DocumentSessionId &&
                            actual.HasUnsavedChanges && vm.HasUnsavedWorkspaceChanges, "Snapshot or state changed");
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(actual, new JsonSerializerOptions { WriteIndented = true });
                        RequireCapability(File.ReadAllBytes(path).SequenceEqual(bytes), "Recovery encoding changed");
                        RequireCapability(project.TryDeserializeWorkspace(actual.DocumentJson, out var saved) &&
                            saved.Project.Forms.Count == 2 && saved.Project.Resources.Single().Content == resource.Content &&
                            saved.Project.Forms.Single(f => f.Id == second.Id).UndoSnapshots.SequenceEqual(undo) &&
                            saved.Project.Forms.Single(f => f.Id == second.Id).RedoSnapshots.SequenceEqual(redo), "History changed");
                        break;
                    case "LaterEdit":
                        resource.Content = "changed resource";
                        Edit("Later");
                        Finish();
                        var older = Read();
                        RequireCapability(!older.DocumentJson.Contains("changed resource") && !older.DocumentJson.Contains("Later") &&
                            box.Text == "Later" && vm.HasUnsavedWorkspaceChanges, "Mixed versions or cleared dirty");
                        Tick();
                        Finish();
                        RequireCapability(Read().DocumentJson == project.SerializeWorkspace(vm.Workspace), "Next tick stale");
                        vm.UndoCommand.Execute(null);
                        RequireCapability(vm.Controls.Single().Text == "Before", "Later edit lost Undo");
                        vm.RedoCommand.Execute(null);
                        RequireCapability(vm.Controls.Single().Text == "Later", "Later edit lost Redo");
                        break;
                    case "SaveAndEdit":
                        var save = vm.ExportWorkspaceJson();
                        Edit("Changed while saving");
                        vm.MarkWorkspaceSaved(vm.CurrentDocumentPath, save);
                        Finish();
                        RequireCapability(!File.Exists(path) && vm.HasUnsavedWorkspaceChanges &&
                            box.Text == "Changed while saving", "Old autosave crossed a manual save");
                        Tick();
                        Finish();
                        RequireCapability(Read().DocumentJson == project.SerializeWorkspace(vm.Workspace), "Next recovery missing");
                        break;
                    case "Discard":
                        RequireCapability((bool)type.GetMethod("TryDeleteCurrentRecoveryDraft", flags)!.Invoke(window, null)!, "Discard failed");
                        break;
                    case "Reload":
                        vm.LoadDocumentJson(GridFirstLegacyJson());
                        break;
                    case "Close":
                        window.CloseForExternalHost();
                        break;
                    case "SwitchBack":
                        vm.SetActiveForm(first, "autosave-switch");
                        vm.SetActiveForm(second.Id, "autosave-return");
                        break;
                    case "NewerFile":
                    case "NewerRead":
                        Directory.CreateDirectory(service.RecoveryDirectoryPath);
                        File.WriteAllText(path, "newer");
                        if (scenario == "NewerRead") Pump(service.TryLoadDraftAsync());
                        Finish();
                        RequireCapability(File.ReadAllText(path) == "newer", "Older writer overwrote newer file");
                        break;
                    case "SameStamp":
                        var when = File.GetLastWriteTimeUtc(path);
                        var newer = File.ReadAllText(path).Replace("\"old\"", "\"new\"");
                        File.WriteAllText(path, newer);
                        File.SetLastWriteTimeUtc(path, when);
                        Finish();
                        RequireCapability(!service.TryDeleteDraft() && File.ReadAllText(path) == newer &&
                            newer.Contains("\"new\""), "Changed recovery with same timestamp/length was overwritten or deleted");
                        break;
                    case "PendingRecovery":
                        Pump((Task)type.GetMethod("CheckRecoveryOnStartupAsync", flags)!.Invoke(window, null)!);
                        break;
                }
                Finish();
                if (scenario is "Discard" or "Reload" or "Close" or "SwitchBack" or "PendingRecovery")
                    RequireCapability(!File.Exists(path), "A stale draft was published after " + scenario);
            }
            RequireCapability(!Directory.Exists(service.RecoveryDirectoryPath) ||
                !Directory.EnumerateFiles(service.RecoveryDirectoryPath, "*.tmp").Any(), "Abandoned temporary file");
        }
        finally
        {
            if (window.IsVisible) window.CloseForExternalHost();
            Dispose5AProfileVm(vm);
        }
    }
}
