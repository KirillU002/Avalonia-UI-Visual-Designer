using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FormDesigner.ViewModels;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static void CheckIndependentPreview(MainWindowViewModel vm, bool axaml)
    {
        vm.BindingSources.Single().UseDemoData = true;
        using var preview = ShowDataGridRegressionPreview(vm, axaml);
        var window = preview.Window;

        (DataGrid Grid, TextBox Filter) FindTable(string name)
        {
            var model = vm.Controls.Single(c => c.Name == name);
            var header = model.DataGridColumns!.Single(f => f.Path == "Name").Header;
            var grid = window.GetVisualDescendants().OfType<DataGrid>()
                .Single(g => g.Columns.Any(c => Equals(c.Header, header)));
            // The different watermarks also guard against silent AXAML fallback to Legacy.
            var watermark = axaml ? "Фильтр: " + header : header;
            var filter = ((Control)grid.Parent!).GetVisualDescendants().OfType<TextBox>()
                .Single(t => t.Watermark == watermark);
            RequireCapability(filter.IsEffectivelyEnabled && filter.IsEffectivelyVisible && filter.Bounds.Width > 0,
                "Missing usable Name filter for " + name);
            return (grid, filter);
        }

        static object[] Rows(DataGrid grid) => grid.ItemsSource!.Cast<object>().ToArray();
        static string Name(object row) => ((IReadOnlyDictionary<string, string>)row)["Name"];
        static void ExpectRows(DataGrid grid, object[] expected, string step)
        {
            var actual = Rows(grid);
            RequireCapability(actual.SequenceEqual(expected, ReferenceEqualityComparer.Instance),
                $"{step}: expected {expected.Length} original row objects, got {actual.Length} rows.");
            if (expected.Length > 0)
                RequireCapability(grid.GetVisualDescendants().OfType<DataGridRow>().Any(r => ReferenceEquals(r.DataContext, expected[0])),
                    $"{step}: the first matching row was not realized.");
        }

        void SetFilter(TextBox filter, string text)
        {
            filter.Text = text;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }

        var (customers, left) = FindTable("CustomerGrid");
        var (review, right) = FindTable("ReviewGrid");
        var all = Rows(customers);
        ExpectRows(customers, all, "Initial customer view");
        ExpectRows(review, all, "Initial shared data");
        var second = all.Single(r => Name(r) == "Alice 2");
        var third = all.Single(r => Name(r) == "Alice 3");
        var prefix = all.Where(r => Name(r).StartsWith("Alice 2", StringComparison.Ordinal)).ToArray();
        var contains = all.Where(r => Name(r).Contains("lice 3", StringComparison.Ordinal)).ToArray();
        var replacement = all.Where(r => Name(r).Contains("lice 4", StringComparison.Ordinal)).ToArray();
        RequireCapability(replacement.Length > 0, "The preview fixture needs at least four demo rows.");
        customers.SelectedItem = second;
        review.SelectedItem = third;
        Dispatcher.UIThread.RunJobs();

        SetFilter(left, "alice 2");
        ExpectRows(customers, prefix, "StartsWith");
        ExpectRows(review, all, "Other view after StartsWith");
        RequireCapability(string.IsNullOrEmpty(right.Text) && customers.SelectedItem == second && review.SelectedItem == third,
            "The first filter changed its sibling or discarded a visible selection.");

        SetFilter(right, "lice 3");
        ExpectRows(review, contains, "Contains");
        ExpectRows(customers, prefix, "Other view after Contains");
        RequireCapability(left.Text == "alice 2" && customers.SelectedItem == second && review.SelectedItem == third,
            "Different queries on the same field changed the wrong selection.");

        SetFilter(left, "lice 3");
        ExpectRows(customers, Array.Empty<object>(), "StartsWith must reject a substring");
        ExpectRows(review, contains, "Contains must keep the same substring");
        RequireCapability(customers.SelectedItem == null && review.SelectedItem == third,
            "The empty view retained selection or cleared its sibling.");
        SetFilter(left, "");
        ExpectRows(customers, all, "Clear first filter");
        ExpectRows(review, contains, "Clear must be local");
        customers.SelectedItem = second;
        SetFilter(right, "lice 4");
        ExpectRows(review, replacement, "Hide selected row, keep other matches");
        RequireCapability(review.SelectedItem == null && customers.SelectedItem == second,
            "Filtering out the selected row silently selected a replacement or affected the other grid.");
        SetFilter(right, "");
        ExpectRows(review, all, "Clear second filter");

        SetFilter(left, "alice 2");
        SetFilter(right, "lice 3");
        window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Reset"))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var deadline = DateTime.UtcNow.AddSeconds(20);
        do { NativeItemsUiWait(40); } while (window.FindControl<Border>("LoadingOverlay")!.IsVisible && DateTime.UtcNow < deadline);
        window.UpdateLayout();
        var (resetCustomers, resetLeft) = FindTable("CustomerGrid");
        var (resetReview, resetRight) = FindTable("ReviewGrid");
        var resetRows = Rows(resetCustomers);
        RequireCapability(string.IsNullOrEmpty(resetLeft.Text) && string.IsNullOrEmpty(resetRight.Text) &&
            resetRows.Select(Name).SequenceEqual(all.Select(Name)), "Reset did not clear both filters and restore the data.");
        ExpectRows(resetReview, resetRows, "Shared row identity after Reset");
    }
}
