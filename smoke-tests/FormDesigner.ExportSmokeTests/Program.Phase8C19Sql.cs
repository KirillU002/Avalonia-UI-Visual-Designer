using Avalonia.Controls;
using Avalonia.VisualTree;
using FormDesigner.Models;
using FormDesigner.ViewModels;
using Microsoft.Data.SqlClient;

namespace FormDesigner.ExportSmokeTests;

internal static partial class Program
{
    // Use the isolated LocalDB connection from the SQL Server smoke suite.
    private static int RunNullableSqlSortChecks(string output, Func<string, MainWindowViewModel> scene)
    {
        var connection = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("FORMDESIGNER_TEST_SQLSERVER"));
        if (!connection.IntegratedSecurity || !connection.DataSource.StartsWith(@"(localdb)\", StringComparison.OrdinalIgnoreCase)
            || connection.InitialCatalog != "FormDesignerPreviewP0" || connection.Password.Length != 0)
            throw new InvalidOperationException("Run with a dedicated Windows-authenticated LocalDB fixture.");

        foreach (var layout in new[] { "Grid", "Canvas" })
        {
            var vm = scene(layout);
            try
            {
                var source = vm.BindingSources.Single();
                source.Fields.Clear();
                source.SourceKind = "SqlServer";
                source.SourceConnectionString = connection.ConnectionString;
                source.SourceTableName = "Customers";
                source.SourceQuery = "SELECT Id, CASE Id WHEN 101 THEN 0 WHEN 303 THEN -1 ELSE CAST(NULL AS int) END AS Amount, 1 AS Band FROM dbo.Customers";
                source.UseDemoData = source.AllowPreviewSampleFallback = false;
                source.UseRealPreviewRowsIfAvailable = true;
                vm.SelectedBindingSource = source;
                vm.UseGlobalSqlServerSettings = false;
                Pump(vm.RefreshSelectedBindingSourceFromDatabaseAsync());
                var amount = source.Fields.Single(f => f.Path == "Amount");
                RequireCapability(amount.IsNullable && amount.TypeName == "int" && !source.Fields.Single(f => f.Path == "Id").IsNullable,
                    "Expected the actual INT NULL / INT NOT NULL schema.");
                var first = vm.Controls.Single(g => g.Name == "CustomerGrid");
                var second = vm.Controls.Single(g => g.Name == "ReviewGrid");
                first.InitialSort = new("Amount", BindingFieldModel.SortDirectionAscending);
                // Equal first keys force the nullable comparison at the second level.
                second.InitialSort = DataGridInitialSort.FromKeys(new DataGridSortKey[]
                {
                    new("Band", BindingFieldModel.SortDirectionAscending),
                    new("Amount", BindingFieldModel.SortDirectionDescending)
                });
                vm.LoadDocumentJson(vm.ExportWorkspaceJson());
                vm.DataGridExportMode = MainWindowViewModel.DataGridExportModeReal;
                vm.ExportSqlConnectionString = true;
                vm.UseCustomNuGetSource = false;
                vm.GenerateXaml();
                Pump(vm.ExportCurrentResultToProjectAsync(Path.Combine(output, layout)));
                foreach (var axaml in new[] { false, true })
                {
                    using var preview = ShowDataGridRegressionPreview(vm, axaml);
                    var grids = preview.Window.GetVisualDescendants().OfType<DataGrid>().ToList();
                    string[] Values(string grid) => grids.Single(g => g.Name == grid).ItemsSource!
                        .Cast<IReadOnlyDictionary<string, string>>().Select(row => $"{row["Id"]}={row["Amount"]}").ToArray();
                    var expected = new[] { "202=", "303=-1", "101=0" };
                    var left = Values("CustomerGrid");
                    var right = Values("ReviewGrid");
                    RequireCapability(left.SequenceEqual(expected) && right.SequenceEqual(expected.Reverse()),
                        $"Unexpected SQL rows {string.Join(",", left)} / {string.Join(",", right)}");
                    Console.WriteLine($"PASS SQL {layout} {(axaml ? "AXAML" : "Legacy")} Preview distinguishes NULL, -1, 0.");
                }
            }
            catch (Exception ex) { Console.WriteLine("FAIL SQL sort " + layout + " " + ex); return 1; }
            finally { Dispose5AProfileVm(vm); }
        }
        return 0;
    }
}
