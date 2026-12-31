using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using FormDesigner.Localization;
using FormDesigner.Models;
using FormDesigner.Services;
using FormDesigner.ViewModels;
using FormDesigner.Views;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static int RunSettingsHelpChecks(string folder)
    {
        Directory.CreateDirectory(folder);
        var app = Application.Current!;
        var original = app.RequestedThemeVariant;
        var host = new TestDesignerHostServices(useUiScheduler: true);
        var settings = new AppSettingsService(host.Paths.UserDataDirectory);
        var vm = CreateViewModel("SettingsHelp");
        var main = new MainWindow(host) { DataContext = vm, ShowInTaskbar = false };
        var errors = new List<string>();
        try
        {
            main.Show();
            vm.CloseStartScreenCommand.Execute(null);
            NativeItemsUiWait(180);
            var snapshot = vm.ActiveSession.CurrentSnapshot;
            foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                app.RequestedThemeVariant = theme;
                Check("Settings", () => Settings(theme));
                Check("Help", () => Help(theme));

                void Check(string name, Action test)
                {
                    var before = errors.Count;
                    try { test(); }
                    catch (Exception ex) { errors.Add($"{name}-{theme}: {ex}"); }
                    finally { foreach (var w in main.OwnedWindows.ToArray()) w.Close(); }
                    Console.WriteLine($"{(before == errors.Count ? "PASS" : "FAIL")} {name}-{theme}");
                }
            }
            if (vm.ActiveSession.CurrentSnapshot != snapshot) errors.Add("Settings or Help changed the design.");
            foreach (var error in errors) Console.Error.WriteLine(error);
            return errors.Count == 0 ? 0 : 1;
        }
        finally
        {
            main.CloseForExternalHost();
            Dispose5AProfileVm(vm);
            app.RequestedThemeVariant = original;
        }

        void Settings(ThemeVariant theme)
        {
            var window = Open<SettingsWindow>("⚙");
            var editor = (SettingsWindowViewModel)window.DataContext!;
            var combo = window.GetVisualDescendants().OfType<ComboBox>()
                .Single(c => ReferenceEquals(c.ItemsSource, editor.ThemeOptions));
            var mode = theme == ThemeVariant.Dark ? SettingsTextCatalog.ThemeDark : SettingsTextCatalog.ThemeLight;
            app.RequestedThemeVariant = theme == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;
            combo.SelectedItem = FindSettingsOption(editor.ThemeOptions, mode);
            RequireCapability(app.RequestedThemeVariant != theme, "A draft theme was applied before confirmation.");
            Click(window, editor.Texts.Apply);
            WaitForClosingState(() => File.Exists(settings.SettingsFilePath) && settings.Load().General.Theme == mode,
                "Theme was not written to the isolated profile.");
            RequireCapability(window.IsVisible && vm.AppThemeMode == mode && app.RequestedThemeVariant == theme, "Apply failed.");
            Capture(window, $"General-{theme}", combo.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.Text == editor.SelectedThemeOption!.DisplayName), ButtonFor(window, editor.Texts.Apply));
            var section = window.GetVisualDescendants().OfType<ListBoxItem>()
                .Single(i => i.DataContext is SettingsSectionModel { Id: "interface" });
            Press(window, section);
            RequireCapability(editor.IsInterfaceSelected, "Settings navigation failed.");
            var toggle = window.GetVisualDescendants().OfType<CheckBox>().Single(c => Equals(c.Content, editor.Texts.PropertyTooltips));
            var initial = vm.ShowPropertyTooltips;
            Capture(window, $"Interface-{theme}", toggle.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Text == editor.Texts.PropertyTooltips), ButtonFor(window, editor.Texts.Save));
            Press(window, toggle);
            RequireCapability(editor.IsDirty && editor.ShowPropertyTooltips != initial, "Checkbox did not toggle.");
            Click(window, editor.Texts.Cancel);
            RequireCapability(!window.IsVisible && vm.ShowPropertyTooltips == initial, "Cancel applied an edit.");
            window = Open<SettingsWindow>("⚙");
            editor = (SettingsWindowViewModel)window.DataContext!;
            RequireCapability(editor.SelectedThemeOption?.Value == mode && editor.ShowPropertyTooltips == initial, "Wrong reopened settings.");
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            WaitForClosingState(() => window.ClientSize == new Size(window.MinWidth, window.MinHeight), "Wrong settings size.");
            Capture(window, $"Footer-{theme}", ButtonFor(window, editor.Texts.ResetAll), ButtonFor(window, editor.Texts.Apply),
                ButtonFor(window, editor.Texts.Save), ButtonFor(window, editor.Texts.Cancel));
            var next = theme == ThemeVariant.Dark ? SettingsTextCatalog.ThemeLight : SettingsTextCatalog.ThemeSystem;
            editor.SelectedThemeOption = FindSettingsOption(editor.ThemeOptions, next);
            Click(window, editor.Texts.Save);
            WaitForClosingState(() => !window.IsVisible, "Save did not close the settings window.");
            RequireCapability(vm.AppThemeMode == next && settings.Load().General.Theme == next &&
                app.RequestedThemeVariant == (theme == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Default), "Save failed.");
            app.RequestedThemeVariant = theme;
        }

        void Help(ThemeVariant theme)
        {
            var window = Open<HelpWindow>(vm.HelpEditorCommand!.Title);
            var help = (HelpWindowViewModel)window.DataContext!;
            var search = window.FindControl<TextBox>("HelpSearchTextBox")!;
            var count = help.Sections.Count;
            Press(window, search);
            search.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "DataGrid" });
            NativeItemsUiWait(60);
            RequireCapability(help.SearchQuery == "DataGrid" && help.Sections.Count > 0 && help.Sections.Count < count, "Search did not filter.");
            Capture(window, $"Help-{theme}", search.GetVisualDescendants().OfType<TextPresenter>().Single(),
                ButtonFor(window, "Очистить"), ButtonFor(window, "Вперёд"));
            Click(window, "Очистить");
            RequireCapability(search.Text == "" && help.Sections.Count == count, "Clear did not reset search.");
            var subtitle = window.GetVisualDescendants().OfType<ListBoxItem>().Single(i => i.IsSelected)
                .GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == help.SelectedSection!.Subtitle);
            Capture(window, $"Cleared-{theme}", ButtonFor(window, "Очистить"), subtitle);
            var section = window.GetVisualDescendants().OfType<ListBoxItem>().First(i => i.DataContext is HelpSection && !i.IsSelected);
            Press(window, section);
            RequireCapability(ReferenceEquals(help.SelectedSection, section.DataContext), "Wrong help section.");
            var index = help.SelectedSlideIndex;
            Click(window, "Вперёд");
            RequireCapability(help.SelectedSlideIndex == (index + 1) % help.CarouselSlides.Count, "Next failed.");
            Click(window, "Назад");
            RequireCapability(help.SelectedSlideIndex == index, "Back failed.");
            var dots = window.GetVisualDescendants().OfType<Button>().Where(b => b.CommandParameter is HelpCarouselSlide).ToArray();
            RequireCapability(dots.Length == help.CarouselSlides.Count && dots.Length > 1, "Missing slide buttons.");
            var names = dots.Select(b => ControlAutomationPeer.CreatePeerForElement(b)?.GetName()).ToArray();
            Console.WriteLine($"SLIDES {theme} named={names.Count(n => !string.IsNullOrWhiteSpace(n))}/{names.Length}");
            if (!names.SequenceEqual(dots.Select(b => ((HelpCarouselSlide)b.CommandParameter!).Title)))
                errors.Add($"Help-{theme}: slide buttons missing accessible titles.");
            var dot = dots.First(b => b.CommandParameter != help.SelectedSlide);
            Press(window, dot);
            RequireCapability(ReferenceEquals(help.SelectedSlide, dot.CommandParameter), "Slide selector failed.");
            window.WindowState = WindowState.Normal;
            WaitForClosingState(() => window.WindowState == WindowState.Normal, "Help did not restore.");
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            WaitForClosingState(() => window.ClientSize == new Size(window.MinWidth, window.MinHeight), "Wrong compact size.");
            window.UpdateLayout();
            Capture(window, $"Compact-{theme}", ButtonFor(window, "Очистить"), ButtonFor(window, "Назад"), ButtonFor(window, "Вперёд"));
            Click(window, "Очистить");
            foreach (var target in new[] { dots[^1], dots[0] })
            {
                Press(window, target);
                RequireCapability(ReferenceEquals(help.SelectedSlide, target.CommandParameter), "Overlapping slide controls.");
            }
            window.WindowState = WindowState.Maximized;
            WaitForClosingState(() => window.WindowState == WindowState.Maximized, "Help did not maximize.");
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            RequireCapability(!window.IsVisible, "Escape did not close help.");
        }

        T Open<T>(string caption) where T : Window
        {
            Click(main, caption);
            var window = main.OwnedWindows.OfType<T>().Single(w => w.IsVisible);
            Console.WriteLine($"OPEN {window.GetType().Name} size={window.ClientSize} scale={window.RenderScaling}");
            return window;
        }

        static Button ButtonFor(Window window, string caption) => window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, caption));
        static void Click(Window window, string caption) => Press(window, ButtonFor(window, caption));
        static void Press(Window window, Control control)
        {
            window.UpdateLayout();
            ClickWindowControl(window, control);
            NativeItemsUiWait(80);
        }

        void Capture(Window window, string name, params Control[] labels)
        {
            foreach (var scale in name.StartsWith("Cleared-") ? new[] { 1.0 } : new[] { 1.0, 1.25, 1.5 })
            {
                // At fractional bitmap DPI capture inside Help's shadow layer, in its own coordinates.
                Visual root = scale != 1 && window is HelpWindow && window.Content is Border { Child: { } inner }
                    ? inner : window;
                var size = root.Bounds.Size;
                using var frame = new RenderTargetBitmap(PixelSize.FromSize(size, scale), new Vector(96 * scale, 96 * scale));
                frame.Render(root);
                var path = Path.Combine(folder, $"{name}-{scale * 100:0}.png");
                frame.Save(path);
                using var bitmap = SkiaSharp.SKBitmap.Decode(path);
                foreach (var label in labels)
                {
                    var origin = label.TranslatePoint(default, root)!.Value;
                    var bounds = new Rect(origin, label.Bounds.Size);
                    RequireCapability(new Rect(size).Contains(bounds), $"Clipped {name} {label} at {bounds}.");
                    // Exclude the border. Require contrasting text inside each label, in either palette.
                    var min = 1.0;
                    var max = 0.0;
                    for (int y = (int)((bounds.Y + 3) * scale); y < (bounds.Bottom - 3) * scale; y++)
                    for (int x = (int)((bounds.X + 3) * scale); x < (bounds.Right - 3) * scale; x++)
                    {
                        var pixel = bitmap.GetPixel(x, y);
                        var lightness = .2126 * Linear(pixel.Red) + .7152 * Linear(pixel.Green) + .0722 * Linear(pixel.Blue);
                        min = Math.Min(min, lightness);
                        max = Math.Max(max, lightness);
                    }
                    var contrast = (max + .05) / (min + .05);
                    Console.WriteLine($"CONTRAST {name} {scale} {label.GetType().Name} {contrast:F2}");
                    if (contrast < 4.5) errors.Add($"{name} {scale} unreadable {label} at {bounds}.");
                }
            }
        }

        static double Linear(byte channel)
        {
            double c = channel / 255.0;
            return c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
        }
    }
}
