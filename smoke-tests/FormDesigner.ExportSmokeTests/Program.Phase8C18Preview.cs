using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FormDesigner.ViewModels;
using System.Globalization;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static void CheckInitialSortPreview(MainWindowViewModel vm, bool axaml) =>
        CheckSortedPreviewViews(vm, axaml, numeric: false);

    private static void CheckNumericSortPreview(MainWindowViewModel vm, bool axaml)
    {
        // The layout already exists. The current schema determines the sort type.
        var field = vm.BindingSources.Single().Fields.Single(f => f.Path == "Name");
        field.TypeName = "int";
        field.SampleValue = "8";
        CheckSortedPreviewViews(vm, axaml, numeric: true);
    }

    private static void CheckSortedPreviewViews(MainWindowViewModel vm, bool axaml, bool numeric, bool sharedFilters = false)
    {
        RequireCapability(vm.BindingSources.Single().IndependentGridFilters == !sharedFilters, "Unexpected filter mode.");
        vm.BindingSources.Single().UseDemoData = true;
        using var preview = ShowDataGridRegressionPreview(vm, axaml);
        var window = preview.Window;

        (DataGrid Grid, TextBox Filter) Table(string name)
        {
            var columns = vm.Controls.Single(c => c.Name == name).DataGridColumns;
            var header = (columns?.Single(f => f.Path == "Enabled") ??
                vm.BindingSources.Single().Fields.Single(f => f.Path == "Enabled")).Header;
            var grid = window.GetVisualDescendants().OfType<DataGrid>().Single(g => g.Name == name);
            var watermark = axaml ? "Фильтр: " + header : header;
            var filter = ((Control)grid.Parent!).GetVisualDescendants().OfType<TextBox>()
                .Single(t => t.Watermark == watermark);
            RequireCapability(filter.IsEffectivelyEnabled && filter.IsEffectivelyVisible && string.IsNullOrEmpty(filter.Text),
                "Missing or stale Enabled filter: " + name);
            return (grid, filter);
        }

        static object[] Rows(DataGrid grid) => grid.ItemsSource!.Cast<object>().ToArray();
        static string Value(object row, string path) => ((IReadOnlyDictionary<string, string>)row)[path];
        static string Name(object row) => Value(row, "Name");
        static void Expect(DataGrid grid, object[] expected, string step)
        {
            var actual = Rows(grid);
            RequireCapability(expected.Length >= 2 && actual.SequenceEqual(expected, ReferenceEqualityComparer.Instance),
                $"{step}: wrong order or copied objects. Expected {string.Join(", ", expected.Select(Name))}, " +
                $"got {string.Join(", ", actual.Select(Name))}.");
            // Verify the actual rendered order independently of ItemsSource enumeration.
            var top = grid.GetVisualDescendants().OfType<DataGridRow>()
                .Where(r => r.IsEffectivelyVisible && r.Bounds.Height > 0)
                .OrderBy(r => r.TranslatePoint(default, grid)!.Value.Y).Take(2).ToArray();
            RequireCapability(top.Length == 2 && top.Select(r => r.DataContext).SequenceEqual(expected.Take(2), ReferenceEqualityComparer.Instance),
                $"{step}: displayed rows differ from the sorted view.");
            for (var i = 0; i < top.Length; i++)
                RequireCapability(top[i].GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == Name(expected[i])),
                    $"{step}: missing displayed Name {Name(expected[i])} at index {i}.");
        }

        void Flush()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }

        DataGrid? previous = null;
        foreach (var step in new[] { "Open", "Reset", "Reload" })
        {
            if (previous != null)
            {
                window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, step))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var deadline = DateTime.UtcNow.AddSeconds(20);
                do { NativeItemsUiWait(40); } while (window.FindControl<Border>("LoadingOverlay")!.IsVisible && DateTime.UtcNow < deadline);
                Flush();
            }
            var (customers, left) = Table("CustomerGrid");
            var (review, right) = Table("ReviewGrid");
            RequireCapability(customers != previous && !ReferenceEquals(customers.ItemsSource, review.ItemsSource),
                $"{step}: expected two independent, freshly loaded views.");
            previous = customers;
            var rows = Rows(customers);
            var byName = rows.ToDictionary(Name, StringComparer.Ordinal);
            var names = numeric
                ? Enumerable.Range(8, rows.Length).Select(i => i.ToString(CultureInfo.InvariantCulture))
                : Enumerable.Range(1, rows.Length).Select(i => i == 1 ? "Alice" : $"Alice {i}").Order(StringComparer.OrdinalIgnoreCase);
            RequireCapability(rows.Length >= 4 && names.All(byName.ContainsKey), $"{step}: unexpected demo data.");
            var ascending = names.Select(n => byName[n]).ToArray();
            var descending = ascending.Reverse().ToArray();
            Expect(customers, ascending, step + " ascending");
            Expect(review, descending, step + " descending");

            var enabled = ascending.Where(r => Value(r, "Enabled").Equals("True", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (sharedFilters)
            {
                // ReviewGrid uses Contains for independent filters. A shared
                // query must use CustomerGrid's StartsWith even when entered here.
                right.SetCurrentValue(TextBox.TextProperty, "rue");
                Flush();
                RequireCapability(left.Text == "rue" && Rows(customers).Length == 0 && Rows(review).Length == 0,
                    "Shared filter did not use the first grid's StartsWith predicate.");
                right.SetCurrentValue(TextBox.TextProperty, "true");
                Flush();
                Expect(customers, enabled, "Shared filter ascending");
                Expect(review, enabled.Reverse().ToArray(), "Shared filter descending");
                left.SetCurrentValue(TextBox.TextProperty, "");
                Flush();
                RequireCapability(string.IsNullOrEmpty(right.Text), "Clearing the first filter left text in the second.");
                Expect(customers, ascending, "Clear shared filter ascending");
                Expect(review, descending, "Clear shared filter descending");
                return;
            }

            left.Text = "true";
            Flush();
            Expect(customers, enabled, step + " filter ascending");
            Expect(review, descending, step + " sibling unchanged");
            right.Text = "false";
            Flush();
            Expect(review, descending.Where(r => Value(r, "Enabled").Equals("False", StringComparison.OrdinalIgnoreCase)).ToArray(),
                step + " filter descending");
            Expect(customers, enabled, step + " sibling still filtered");
        }
    }
}
