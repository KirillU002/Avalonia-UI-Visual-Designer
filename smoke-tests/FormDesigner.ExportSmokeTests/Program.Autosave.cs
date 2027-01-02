using Avalonia.Controls;
using Avalonia.Input;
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
    private static int RunAutosaveChecks()
    {
        int failed = 0;
        foreach (var scenario in new[] { "Exact", "LaterEdit", "Discard", "Reload", "Close", "SwitchBack",
                     "NewerFile", "PublishDenied", "NoDirectory", "PendingRecovery", "SaveAndEdit",
                     "SameStamp", "NewerRead", "LegacyRestore" })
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
            if (scenario == "Exact")
            {
                Edit("Redo");
                vm.UndoCommand.Execute(null);
                RequireCapability(vm.ActiveSession.RedoSnapshots.Count != 0, "Missing Redo fixture");
            }
            // Large enough to span multiple writes. The first UI turn owns every
            // operation up to Finish, including cancellation or a newer edit.
            var resource = new DesignerResourceModel { Content =
                new string('a', 65531) + "😀\r\n\"'\\<>&+ёж" + new string('b', 2_000_000) };
            vm.CurrentProject.Resources.Add(resource);
            var project = new ProjectWorkspaceService();
            var undo = vm.ActiveSession.GetUndoSnapshotsForPersistence().ToArray();
            var redo = vm.ActiveSession.GetRedoSnapshotsForPersistence().ToArray();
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
