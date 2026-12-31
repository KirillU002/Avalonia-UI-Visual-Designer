using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FormDesigner.Models;
using FormDesigner.ViewModels;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    private static void CheckMultiSortPreview(MainWindowViewModel vm, bool axaml)
    {
        static Dictionary<string, string> Row(string id, string name, string score, bool enabled) =>
            new() { ["Email"] = id, ["Name"] = name, ["Score"] = score, ["Enabled"] = enabled.ToString() };

        // Supply the preview loader's representation of NULL (an empty cell)
        // without opening a connection. B and H tie on both keys.
        var data = new[]
        {
            Row("A", "alpha", "0", false), Row("B", "ALPHA", "2", true), Row("C", "beta", "", false),
            Row("D", "Beta", "10", true), Row("E", "Alpha", "10", true), Row("F", "beta", "0", false),
            Row("G", "alpha", "", false), Row("H", "Alpha", "2", true), Row("I", "BETA", "2", true)
        };
        using var provider = UseSqlPreviewRowsProvider((_, _, _, _) =>
            Task.FromResult<IReadOnlyList<Dictionary<string, string>>>(data));
        var source = vm.BindingSources.Single();
        source.SourceKind = "SqlServer";
        source.SourceConnectionString = ContractSqlProfile;
        source.SourceTableName = "Customers";
        source.UseRealPreviewRowsIfAvailable = true;
        source.UseDemoData = false;
        source.Fields.Add(new() { Path = "Score", Header = "Score", ColumnKind = "Text", TypeName = "int?", IsNullable = true, Width = "85" });
        const string asc = BindingFieldModel.SortDirectionAscending, desc = BindingFieldModel.SortDirectionDescending;
        vm.Controls.Single(c => c.Name == "CustomerGrid").InitialSort =
            DataGridInitialSort.FromKeys(new DataGridSortKey[] { new("Name", asc), new("Score", desc) });
        vm.Controls.Single(c => c.Name == "ReviewGrid").InitialSort =
            DataGridInitialSort.FromKeys(new DataGridSortKey[] { new("Name", desc), new("Score", asc) });

        using var preview = ShowDataGridRegressionPreview(vm, axaml);
        var window = preview.Window;
        (DataGrid Grid, TextBox Filter) Table(string name)
        {
            var grid = window.GetVisualDescendants().OfType<DataGrid>().Single(g => g.Name == name);
            var filter = ((Control)grid.Parent!).GetVisualDescendants().OfType<TextBox>()
                .Single(t => t.Watermark == (axaml ? "Фильтр: Enabled" : "Enabled"));
            RequireCapability(filter.IsEffectivelyVisible && filter.IsEffectivelyEnabled && string.IsNullOrEmpty(filter.Text),
                $"Missing or stale Enabled filter on {name}.");
            return (grid, filter);
        }

        static object[] Rows(DataGrid grid) => grid.ItemsSource!.Cast<object>().ToArray();
        static char Id(object row) => ((IReadOnlyDictionary<string, string>)row)["Email"].Single();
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
            var byId = Rows(customers).ToDictionary(Id);

            void Expect(DataGrid grid, string ids)
            {
                var expected = ids.Select(id => byId[id]).ToArray();
                var actual = Rows(grid);
                RequireCapability(actual.SequenceEqual(expected, ReferenceEqualityComparer.Instance),
                    $"{step} {grid.Name}: expected shared rows {ids}, got {string.Concat(actual.Select(Id))}.");
                var top = grid.GetVisualDescendants().OfType<DataGridRow>()
                    .Where(r => r.IsEffectivelyVisible && r.Bounds.Height > 0)
                    .OrderBy(r => r.TranslatePoint(default, grid)!.Value.Y).Take(2).ToArray();
                RequireCapability(top.Length == 2 && top.Select(r => r.DataContext).SequenceEqual(expected.Take(2), ReferenceEqualityComparer.Instance),
                    $"{step} {grid.Name}: incorrect rendered row order for {ids}.");
                for (var i = 0; i < top.Length; i++)
                    RequireCapability(top[i].GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == ids[i].ToString()),
                        $"{step} {grid.Name}: missing displayed Email {ids[i]}.");
            }

            Expect(customers, "EBHAGDIFC");
            Expect(review, "CFIDGABHE");
            customers.SelectedItem = byId['E'];
            review.SelectedItem = byId['C'];
            left.SetCurrentValue(TextBox.TextProperty, "tr");
            Flush();
            Expect(customers, "EBHDI");
            Expect(review, "CFIDGABHE");
            right.SetCurrentValue(TextBox.TextProperty, "als");
            Flush();
            Expect(review, "CFGA");
            Expect(customers, "EBHDI");
            RequireCapability(customers.SelectedItem == byId['E'] && review.SelectedItem == byId['C'],
                $"{step}: filtering lost a visible selection.");
            left.SetCurrentValue(TextBox.TextProperty, "fa");
            Flush();
            Expect(customers, "AGFC");
            Expect(review, "CFGA");
            RequireCapability(customers.SelectedItem == null && review.SelectedItem == byId['C'],
                $"{step}: hiding the selected row must clear only its own selection.");
        }
    }
}
