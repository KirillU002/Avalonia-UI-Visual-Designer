using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using FormDesigner.DesignerSystem.Hosting;
using FormDesigner.Models;
using FormDesigner.Services;
using FormDesigner.Views;
using System.Diagnostics;
using System.Reflection;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static IDesignerHostServices CreateClosingHost(Func<Window?> owner) =>
        new TestDesignerHostServices(useUiScheduler: true) { NativeDialogs = new StandaloneDesignerDialogService(owner) };

    private static void WaitForClosingState(Func<bool> ready, string error)
    {
        var clock = Stopwatch.StartNew();
        while (!ready() && clock.Elapsed < TimeSpan.FromSeconds(10)) NativeItemsUiWait(10);
        RequireCapability(ready(), error);
    }

    private static void ClickCloseDecision(MainWindow window, string caption)
    {
        WaitForClosingState(() => window.OwnedWindows.OfType<UnsavedChangesWindow>().Any(), "Missing prompt for " + caption);
        ClickDialogAction(window.OwnedWindows.OfType<UnsavedChangesWindow>().Single(), caption);
    }

    private static void ClickDialogAction(Window dialog, string caption)
    {
        dialog.UpdateLayout();
        var button = dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, caption));
        ClickWindowControl(dialog, button);
        WaitForClosingState(() => !dialog.IsVisible, "Button did not dismiss prompt: " + caption);
    }

    private static void ClickWindowControl(Window dialog, Control control, bool leaveWindow = false)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), dialog)!.Value;
        WaitForClosingState(() => dialog.InputHitTest(point) is Visual target &&
            target.GetVisualAncestors().Prepend(target).Contains(control),
            $"Cannot hit {control} at {point} in {dialog.ClientSize}");

        // Route a real press/release through the native window's input root, including hit testing.
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        using var pointer = new Avalonia.Input.Pointer(42, PointerType.Mouse, true);
        var mouse = (IInputDevice)Activator.CreateInstance(typeof(MouseDevice), flags, null, new object[] { pointer }, null)!;
        var input = (Action<RawInputEventArgs>)typeof(Avalonia.Platform.ITopLevelImpl).GetProperty("Input")!.GetValue(dialog.PlatformImpl)!;
        void Send(RawPointerEventType type, ulong timestamp, RawInputModifiers modifiers) =>
            input((RawInputEventArgs)Activator.CreateInstance(typeof(RawPointerEventArgs), flags, null, new object[]
            {
                mouse, timestamp, dialog, type, point, modifiers
            }, null)!);
        Send(RawPointerEventType.LeftButtonDown, 1000, RawInputModifiers.LeftMouseButton);
        Send(RawPointerEventType.LeftButtonUp, 1050, RawInputModifiers.None);
        if (leaveWindow)
        {
            // Each toolbar click owns a temporary mouse. End its hover before disposing
            // the pointer, while the window and its compositor are still alive.
            Send(RawPointerEventType.LeaveWindow, 1060, RawInputModifiers.None);
            RequireCapability(!control.IsPointerOver, "Temporary mouse still hovering over the toolbar");
        }
    }

    private static int RunClosingChecks(string folder)
    {
        var app = Application.Current!;
        var previousTheme = app.RequestedThemeVariant;
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                app.RequestedThemeVariant = theme;
                foreach (var scenario in new[] { "Clean", "CancelDiscard", "Save", "CtrlS" })
                    VerifyStandaloneClosing(folder, scenario, theme);
            }
            app.RequestedThemeVariant = ThemeVariant.Dark;
            VerifyVsHostClosing(folder);
            foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                app.RequestedThemeVariant = theme;
                VerifyFileDialogs(folder, theme);
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { app.RequestedThemeVariant = previousTheme; }
    }

    private static void VerifyFileDialogs(string folder, ThemeVariant theme)
    {
        const string file = "Sample.formdesigner.json";
        var backup = new BackupFileModel { DisplayName = "Sample", FilePath = file + ".bak", SizeBytes = 1024 };
        var draft = new RecoveryDraftFileModel { DocumentDisplayName = "Sample", DocumentPath = file };
        var errors = new List<string>();
        // Match MainWindow's light surface, even when the application follows a dark system theme.
        var owner = new Window { ShowInTaskbar = false, RequestedThemeVariant = ThemeVariant.Light, Width = 640, Height = 420 };
        owner.Show();
        try
        {
            Check(new RecoveryWindow(draft), RecoveryDialogResult.OpenNormally, "Открыть обычный документ",
                "Восстановить черновик", "Удалить recovery");
            Check(new RecentFileUnavailableWindow(file), RecentFileUnavailableDialogResult.Keep, "Оставить", "Удалить из Recent");
            Check(new BackupRestoreWindow(file, new[] { backup }), backup, "Восстановить выбранный", "Отмена");
        }
        finally { owner.Close(); }
        RequireCapability(errors.Count == 0, string.Join(Environment.NewLine, errors));

        void Check<T>(Window dialog, T expected, params string[] captions)
        {
            try
            {
                var result = dialog.ShowDialog<T>(owner);
                NativeItemsUiWait(100);
                var name = dialog.GetType().Name;
                var actions = captions.Select(caption => dialog.GetVisualDescendants().OfType<Button>()
                    .Single(b => Equals(b.Content, caption)));
                var failures = CheckRenderedActions(dialog, Path.Combine(folder, $"{name}-{theme}.png"), actions);
                errors.AddRange(failures);
                ClickDialogAction(dialog, captions[0]);
                WaitForClosingState(() => result.IsCompleted, name + " did not return a decision.");
                RequireCapability(Equals(result.GetAwaiter().GetResult(), expected), name + " returned the wrong decision.");
                if (failures.Count == 0) Console.WriteLine($"PASS FILE_DIALOG_{theme}_{name}");
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }
    }

    private static List<string> CheckRenderedActions(Window dialog, string frame, IEnumerable<Button> actions)
    {
        using var image = new RenderTargetBitmap(PixelSize.FromSize(dialog.ClientSize, 1));
        image.Render(dialog);
        image.Save(frame);
        using var bitmap = SkiaSharp.SKBitmap.Decode(frame);
        var errors = new List<string>();
        // White-on-white Fluent buttons pass hit testing. Inspect text inside the button, excluding its border.
        foreach (var button in actions)
        {
            var origin = button.TranslatePoint(default, dialog)!.Value;
            var rect = new Rect(origin, button.Bounds.Size);
            if (!new Rect(dialog.ClientSize).Contains(rect))
            {
                errors.Add($"{Path.GetFileName(frame)}: clipped '{button.Content}' at {rect}.");
                continue;
            }
            var ink = 0;
            for (int y = 4; y < button.Bounds.Height - 4; y++)
            for (int x = 4; x < button.Bounds.Width - 4; x++)
            {
                var color = bitmap.GetPixel((int)origin.X + x, (int)origin.Y + y);
                if (color is { Alpha: > 200, Red: < 120, Green: < 120, Blue: < 120 }) ink++;
            }
            if (ink <= 20) errors.Add($"{Path.GetFileName(frame)}: invisible action '{button.Content}'.");
        }
        return errors;
    }

    private static void VerifyStandaloneClosing(string folder, string scenario, ThemeVariant theme)
    {
        var path = Path.GetFullPath(Path.Combine(folder, $"{theme}-{scenario}.formdesigner.json"));
        var vm = CreateViewModel("CloseTest");
        var control = vm.CreateControl("TextBox", 20, 20);
        control.Text = "Before";
        File.WriteAllText(path, vm.ExportWorkspaceJson());
        var bytes = File.ReadAllBytes(path);
        MainWindow window = null!;
        window = new MainWindow(CreateClosingHost(() => window)) { DataContext = vm, ShowInTaskbar = false };
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            window.Show();
            vm.LoadDocumentJson(File.ReadAllText(path), path);
            vm.CloseStartScreenCommand.Execute(null);
            NativeItemsUiWait(150);
            RequireCapability(!vm.HasUnsavedWorkspaceChanges, "Clean project marked dirty after opening.");
            if (scenario != "Clean")
            {
                vm.SelectSingleControl(vm.Controls.Single());
                vm.CommitPropertyGridTextEdit(GetPropertyGridRow(vm, "Text"), "After");
                vm.EndPropertyGridTextEdit();
                RequireCapability(vm.HasUnsavedWorkspaceChanges && vm.Controls.Single().Text == "After", "Edit not tracked.");
            }
            if (scenario == "CtrlS")
            {
                GridEditorUndo(vm);
                RequireCapability(vm.Controls.Single().Text == "Before" && !vm.HasUnsavedWorkspaceChanges, "Undo did not restore the clean revision.");
                GridEditorUndo(vm, redo: true);
                RequireCapability(vm.Controls.Single().Text == "After" && vm.HasUnsavedWorkspaceChanges, "Redo did not restore the dirty revision.");
                window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.S, KeyModifiers = KeyModifiers.Control });
                WaitForClosingState(() => !vm.HasUnsavedWorkspaceChanges, "Ctrl+S did not save: " + vm.StatusText);
            }
            window.Close();
            if (scenario == "CancelDiscard")
            {
                var dialog = window.OwnedWindows.OfType<UnsavedChangesWindow>().Single();
                NativeItemsUiWait(100);
                var errors = CheckRenderedActions(dialog, Path.Combine(folder, $"prompt-{theme}.png"),
                    dialog.GetVisualDescendants().OfType<Button>());
                RequireCapability(errors.Count == 0, string.Join(Environment.NewLine, errors));
                ClickCloseDecision(window, "Отмена");
                RequireCapability(window.IsVisible && vm.HasUnsavedWorkspaceChanges && vm.Controls.Single().Text == "After"
                    && File.ReadAllBytes(path).SequenceEqual(bytes), "Cancel changed the project.");
                window.Close();
                ClickCloseDecision(window, "Не сохранять");
            }
            else if (scenario == "Save") ClickCloseDecision(window, "Сохранить");
            WaitForClosingState(() => closed, "Window did not close: " + scenario + " " + vm.StatusText);
            var saved = scenario is "Save" or "CtrlS";
            if (!saved) RequireCapability(File.ReadAllBytes(path).SequenceEqual(bytes), "Original file was rewritten.");
            else RequireCapability(!vm.HasUnsavedWorkspaceChanges, "Save left dirty state.");
            var reopened = CreateViewModel("Reopened");
            try
            {
                reopened.LoadDocumentJson(File.ReadAllText(path), path);
                RequireCapability(!reopened.HasUnsavedWorkspaceChanges && reopened.Controls.Single().Text == (saved ? "After" : "Before"),
                    "Wrong saved revision after reopen.");
            }
            finally { Dispose5AProfileVm(reopened); }
            Console.WriteLine($"PASS STANDALONE_CLOSE_{theme}_{scenario}");
        }
        finally
        {
            if (!closed) window.CloseForExternalHost();
            Dispose5AProfileVm(vm);
        }
    }
}
