using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using FormDesigner.DesignerSystem.Hosting;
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
        var dialog = window.OwnedWindows.OfType<UnsavedChangesWindow>().Single();
        dialog.UpdateLayout();
        var button = dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, caption));
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), dialog)!.Value;
        WaitForClosingState(() => dialog.InputHitTest(point) is Visual target &&
            target.GetVisualAncestors().Prepend(target).Contains(button), $"Cannot hit {caption} at {point} in {dialog.ClientSize}");

        // Route a real press/release through the native window's input root, including hit testing.
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        using var pointer = new Avalonia.Input.Pointer(42, PointerType.Mouse, true);
        var mouse = (IInputDevice)Activator.CreateInstance(typeof(MouseDevice), flags, null, new object[] { pointer }, null)!;
        var input = (Action<RawInputEventArgs>)typeof(Avalonia.Platform.ITopLevelImpl).GetProperty("Input")!.GetValue(dialog.PlatformImpl)!;
        foreach (var down in new[] { true, false })
            input((RawInputEventArgs)Activator.CreateInstance(typeof(RawPointerEventArgs), flags, null, new object[]
            {
                mouse, down ? 1000UL : 1050UL, dialog,
                down ? RawPointerEventType.LeftButtonDown : RawPointerEventType.LeftButtonUp,
                point, down ? RawInputModifiers.LeftMouseButton : RawInputModifiers.None
            }, null)!);
        WaitForClosingState(() => !dialog.IsVisible, "Button did not dismiss prompt: " + caption);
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
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { app.RequestedThemeVariant = previousTheme; }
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
                using var image = new RenderTargetBitmap(PixelSize.FromSize(dialog.ClientSize, 1));
                image.Render(dialog);
                var frame = Path.Combine(folder, $"prompt-{theme}.png");
                image.Save(frame);
                using var bitmap = SkiaSharp.SKBitmap.Decode(frame);
                // A white-on-white Fluent button still passes hit testing. Check the rendered labels too.
                foreach (var button in dialog.GetVisualDescendants().OfType<Button>())
                {
                    var origin = button.TranslatePoint(default, dialog)!.Value;
                    var ink = 0;
                    for (int y = 4; y < button.Bounds.Height - 4; y++)
                    for (int x = 4; x < button.Bounds.Width - 4; x++)
                    {
                        var color = bitmap.GetPixel((int)origin.X + x, (int)origin.Y + y);
                        if (color is { Alpha: > 200, Red: < 120, Green: < 120, Blue: < 120 }) ink++;
                    }
                    RequireCapability(ink > 20, $"Invisible prompt action '{button.Content}' in {theme}.");
                }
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
