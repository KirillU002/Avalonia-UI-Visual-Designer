using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.ComponentModel;
using FormDesigner.DesignerSystem.Binding;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.DesignerSystem.Metadata;
using FormDesigner.Models;
using FormDesigner.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;

namespace FormDesigner.Views;

public partial class DataGridColumnEditorWindow : Window
{
    private DataGridColumnEditorViewModel? _editor;

    public DataGridColumnEditorWindow()
    {
        InitializeComponent();
    }

    public DataGridColumnEditorWindow(
        MainWindowViewModel owner,
        DesignControlModel dataGrid,
        BindingSourceModel? bindingSource)
        : this()
    {
        _editor = new DataGridColumnEditorViewModel(owner, dataGrid, bindingSource);
        DataContext = _editor;
        if (_editor.CanEditInitialSort) BindSortPickers(_editor);
        Title = dataGrid.Type == "Demo.TreeList"
            ? "Редактор колонок TreeList"
            : "Редактор колонок DataGrid";
        Closed += (_, _) => _editor.Dispose();
    }

    private void BindSortPickers(DataGridColumnEditorViewModel editor)
    {
        var first = this.FindControl<ComboBox>("InitialSortPicker")!;
        var level = this.FindControl<ComboBox>("SortLevelPicker")!;
        var key = this.FindControl<ComboBox>("SortKeyPicker")!;
        // A new ItemsSource can clear SelectedIndex even when the draft index
        // is unchanged. Install all lists and reapply selection as one update.
        bool updating = false;
        void Refresh()
        {
            updating = true;
            try
            {
                first.ItemsSource = editor.InitialSortChoices;
                level.ItemsSource = editor.SortLevelLabels;
                key.ItemsSource = editor.SortLevelChoices;
                first.SelectedItem = editor.SelectedInitialSort;
                level.SelectedIndex = editor.SelectedSortLevelIndex;
                key.SelectedItem = editor.SelectedSortKey;
            }
            finally { updating = false; }
        }
        first.SelectionChanged += (_, _) =>
        {
            if (!updating && first.SelectedItem is DataGridColumnEditorViewModel.SortChoice choice)
                editor.SelectedInitialSort = choice;
        };
        level.SelectionChanged += (_, _) =>
        {
            if (!updating) editor.SelectedSortLevelIndex = level.SelectedIndex;
        };
        key.SelectionChanged += (_, _) =>
        {
            if (!updating && key.SelectedItem is DataGridColumnEditorViewModel.SortChoice choice)
                editor.SelectedSortKey = choice;
        };
        void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(editor.SortKeys)) Refresh();
        }
        editor.PropertyChanged += Changed;
        Closed += (_, _) => editor.PropertyChanged -= Changed;
        Refresh();
    }

    internal DataGridColumnEditorWindow(MainWindowViewModel owner, DesignControlModel dataGrid, IReadOnlyList<StyleSourceValue> fields)
        : this()
    {
        Title = dataGrid.Name + " · Колонки AXAML";
        var document = owner.ActiveDocumentId;
        var columns = owner.SourceDataGridColumnOrder(dataGrid);
        var order = columns?.Origins.Ids.ToList() ?? new List<string>();
        var groups = new Dictionary<string, (TextBlock Heading, string Type, Button Up, Button Down, Button Delete)>();
        var edits = new List<(string ColumnId, StyleSourceValue Field, TextBox Input)>();
        var unbound = new HashSet<string>(StringComparer.Ordinal);
        string? pendingDelete = null;
        var list = new StackPanel { Spacing = 16 };
        AxamlRowCollection? collection = null;
        var error = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var choicesPanel = new StackPanel { Spacing = 6 };
        var sidebar = new ScrollViewer { Width = 284, Margin = new Thickness(14, 0, 0, 0), Content = choicesPanel, IsVisible = false };
        DockPanel.SetDock(sidebar, Dock.Right);
        var suggestions = new List<(AxamlColumnSuggestion Column, CheckBox Pick, TextBlock Status)>();
        var generationNote = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };

        void ShowFields()
        {
            // A collection change invalidates all prior choices, even if the
            // new row type has properties with the same names.
            suggestions.Clear();
            choicesPanel.Children.Clear();
            sidebar.IsVisible = false;
            if (columns is not { CanAppend: true, CanAddBinding: true }) return;
            var schema = collection?.Schema ?? columns.RowSchema;
            if (schema.Fields.Count == 0) return;
            sidebar.IsVisible = true;
            choicesPanel.Children.Add(new TextBlock { Text = "Добавить колонки из полей", FontWeight = Avalonia.Media.FontWeight.SemiBold });
            choicesPanel.Children.Add(generationNote);
            foreach (var column in AxamlColumnSuggestion.From(schema, columns.ReadOnlyGrid))
            {
                var name = column.Field.Name;
                var status = new TextBlock { FontSize = 12 };
                var type = AxamlDataGridRowSchema.ThreeState(column.Field) == true ? "Boolean?" : column.Field.TypeName["System.".Length..];
                var label = new TextBlock { Text = name + " · " + type,
                    TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
                var pick = new CheckBox { Content = new StackPanel { Children = { label, status } } };
                AutomationProperties.SetAutomationId(pick, "DataGrid.Generate." + name);
                AutomationProperties.SetName(pick, name);
                ToolTip.SetTip(pick, column.Binding);
                pick.IsCheckedChanged += (_, _) => { RefreshFields(); RefreshApply(); };
                suggestions.Add((column, pick, status));
                choicesPanel.Children.Add(pick);
            }
            if (suggestions.Count < schema.Fields.Count)
                choicesPanel.Children.Add(new TextBlock { Text = "Поля неподдерживаемых типов пропущены.", TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        }

        HashSet<string>? BoundPaths() => AxamlColumnSuggestion.BoundPaths(columns!, order,
            edits.Where(e => e.Field.Property == "Binding").ToDictionary(e => e.ColumnId,
                e => unbound.Contains(e.Field.Id) ? "" : e.Input.Text ?? "", StringComparer.Ordinal));

        void RefreshFields()
        {
            if (!sidebar.IsVisible) return;
            var paths = BoundPaths();
            generationNote.Text = suggestions.Count == 0 ? "Для этой коллекции нет подходящих полей."
                : paths == null ? "Не удалось проверить все привязки колонок. Проверьте Binding."
                : "Отмеченные поля будут добавлены в конец при нажатии «Применить».";
            foreach (var (column, pick, status) in suggestions)
            {
                var used = paths?.Contains(column.Field.Name) == true;
                // Keep a conflicting selection visible and removable. Applying
                // it must fail as a whole, not drop one choice silently.
                pick.IsEnabled = pick.IsChecked == true || paths != null && !used;
                var kind = AxamlDataGridRowSchema.ThreeState(column.Field) == true ? "Три состояния" : column.CheckBox ? "Флажок" : "Текст";
                status.Text = used ? "Уже привязано" : kind +
                    (column.Writable ? " · TwoWay" : " · OneWay · только чтение");
            }
        }

        void AddBlock(string id, string type, IEnumerable<StyleSourceValue> properties, bool draft = false)
        {
            var prefix = $"column/{columns!.Origins.Owner}/{id}/";
            var heading = new TextBlock { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, FontWeight = Avalonia.Media.FontWeight.SemiBold };
            var up = new Button { Content = "↑ Вверх" };
            var down = new Button { Content = "↓ Вниз" };
            var reason = draft ? null : columns!.DeleteBlockReason(id);
            var delete = new Button { Content = "Удалить", IsEnabled = reason == null };
            AutomationProperties.SetAutomationId(up, prefix + "MoveUp");
            AutomationProperties.SetAutomationId(down, prefix + "MoveDown");
            AutomationProperties.SetAutomationId(delete, prefix + "Delete");
            up.Click += (_, _) => Move(id, -1);
            down.Click += (_, _) => Move(id, 1);
            delete.Click += (_, _) => RequestDelete(id, prefix);
            groups.Add(id, (heading, type, up, down, delete));
            var buttons = new StackPanel { Spacing = 6, Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { up, down, delete } };
            DockPanel.SetDock(buttons, Dock.Right);
            var block = new StackPanel { Spacing = 5, Children = { new DockPanel { Children = { buttons, heading } } } };
            if (reason != null)
            {
                ToolTip.SetTip(delete, reason);
                block.Children.Add(new TextBlock { Text = reason, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            }
            foreach (var field in properties)
            {
                var input = new TextBox { Text = field.Value };
                AutomationProperties.SetAutomationId(input, field.Id);
                AutomationProperties.SetName(input, field.Property);
                if (field.ColumnAttributeSpan is null)
                    input.Watermark = field.Property switch
                    {
                        "Width" => "Не задано · Auto, 120, 2*, SizeToCells или SizeToHeader",
                        "Binding" => "Не задано · {Binding Title, Mode=TwoWay}",
                        "IsThreeState" => "Для bool? — True, для bool — False",
                        "IsReadOnly" or "IsVisible" => "Не задано · True или False",
                        _ => "Не задано · текст заголовка"
                    };
                edits.Add((id, field, input));
                if (field.Property == "Binding")
                    input.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) RefreshFields(); };
                var label = new TextBlock { Text = field.Property, Width = 165, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
                DockPanel.SetDock(label, Dock.Left);
                var row = new DockPanel { Children = { label } };
                if (field.Property == "Binding" && (field.CanRemoveBinding || field.ColumnAttributeSpan == null))
                {
                    var edit = new Button { Content = "fx", Margin = new Thickness(6, 0, 0, 0) };
                    AutomationProperties.SetAutomationId(edit, prefix + "EditBinding");
                    AutomationProperties.SetName(edit, "Изменить путь и режим привязки");
                    bool ReadDraft(out BindingEditorValue binding)
                    {
                        binding = new();
                        if (!input.IsEnabled) return false;
                        if (string.IsNullOrEmpty(input.Text)) return field.ColumnAttributeSpan == null;
                        return AxamlStyleValues.TrySimpleColumnBinding(input.Text, out binding);
                    }
                    void RefreshButton()
                    {
                        edit.IsEnabled = ReadDraft(out _);
                        ToolTip.SetTip(edit, edit.IsEnabled ? "Изменить путь и режим привязки"
                            : "Редактор доступен для простой привязки с путём и режимом.");
                    }
                    input.TextChanged += (_, _) => RefreshButton();
                    input.PropertyChanged += (_, e) => { if (e.Property == IsEnabledProperty) RefreshButton(); };
                    edit.Click += async (_, _) =>
                    {
                        if (!ReadDraft(out var binding)) return;
                        var original = input.Text ?? "";
                        var schema = collection?.Schema ?? columns.RowSchema;
                        var checkBox = AxamlSyntaxDocument.GetLocalName(type) == "DataGridCheckBoxColumn";
                        var dialog = new PropertyExpressionEditorWindow(original, binding, schema, checkBox);
                        var result = await dialog.ShowDialog<string?>(this);
                        if (result == null || !IsVisible || (input.Text ?? "") != original || !input.IsEnabled) return;
                        if (checkBox && AxamlStyleValues.TrySimpleColumnBinding(result, out var updated) &&
                            schema.ThreeStateFor(updated.Path) is { } required)
                        {
                            var state = edits.SingleOrDefault(e => e.ColumnId == id && e.Field.Property == "IsThreeState");
                            if (state.Input == null)
                            {
                                error.Text = "Режим IsThreeState защищён. Проверьте колонку в AXAML.";
                                return;
                            }
                            // Going back to the original path before Apply must
                            // also recover the original spelling or absence.
                            var initial = state.Field.Value;
                            state.Input.Text = required == (bool.TryParse(initial, out var enabled) && enabled)
                                ? initial : required.ToString();
                        }
                        input.Text = result;
                    };
                    RefreshButton();
                    DockPanel.SetDock(edit, Dock.Right);
                    row.Children.Add(edit);
                }
                if (field.CanRemoveBinding)
                {
                    var toggle = new Button { Content = "Убрать привязку", Margin = new Thickness(6, 0, 0, 0) };
                    AutomationProperties.SetAutomationId(toggle, prefix + "RemoveBinding");
                    ToolTip.SetTip(toggle, "После применения ячейки перестанут читать и записывать данные. Колонка останется в таблице.");
                    toggle.Click += (_, _) =>
                    {
                        if (!unbound.Remove(field.Id)) unbound.Add(field.Id);
                        input.IsEnabled = !unbound.Contains(field.Id);
                        toggle.Content = input.IsEnabled ? "Убрать привязку" : "Вернуть привязку";
                        label.Text = input.IsEnabled ? "Binding" : "Binding · убрать";
                        RefreshFields();
                    };
                    DockPanel.SetDock(toggle, Dock.Right);
                    row.Children.Add(toggle);
                }
                row.Children.Add(input);
                block.Children.Add(row);
            }
            list.Children.Add(block);
        }
        var apply = new Button { Content = "Применить" };
        var cancel = new Button { Content = "Отмена" };
        var addText = new Button { Content = "+ Текст", IsEnabled = columns?.CanAppend == true };
        var addCheck = new Button { Content = "+ Флажок", IsEnabled = columns?.CanAppend == true };
        AutomationProperties.SetAutomationId(addText, $"column/{columns?.Origins.Owner}/AddText");
        AutomationProperties.SetAutomationId(addCheck, $"column/{columns?.Origins.Owner}/AddCheckBox");
        var toolbar = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 12),
            Children = { addText, addCheck }
        };
        var top = new StackPanel { Spacing = 6 };
        DockPanel.SetDock(top, Dock.Top);
        if (columns is { CanAppend: true })
        {
            var source = columns.ItemsSource;
            var label = new TextBlock { Text = "Источник данных (ItemsSource)", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            if (source.Choices.Count > 0)
            {
                var choices = source.Choices.Select(c => c.Name + " · " + c.TypeName).ToList();
                var offset = source.Path == null ? 1 : 0;
                if (offset == 1) choices.Insert(0, "Не задан");
                var picker = new ComboBox
                {
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    ItemsSource = choices,
                    SelectedIndex = offset == 1 ? 0 : source.Choices.ToList().FindIndex(c => c.Name == source.Path)
                };
                AutomationProperties.SetAutomationId(picker, "DataGrid.ItemsSource");
                AutomationProperties.SetName(picker, "Коллекция ViewModel");
                picker.SelectionChanged += (_, _) =>
                {
                    collection = picker.SelectedIndex < offset ? null : source.Choices[picker.SelectedIndex - offset];
                    if (collection?.Name == source.Path) collection = null;
                    error.Text = "";
                    ShowFields();
                    RefreshOrder();
                };
                top.Children.Add(label);
                top.Children.Add(picker);
            }
            else
                top.Children.Add(new TextBlock { Text = "ItemsSource · " + source.Notice, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        }
        top.Children.Add(toolbar);
        var actions = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { apply, cancel } };
        var help = new TextBlock
        {
            Text = columns == null ? "Для добавления нужен именованный DataGrid без конфликтующих объявлений Columns."
                : columns.AppendBlockReason ?? (columns.NeedsBlock
                    ? "При применении первой колонки будет создан блок DataGrid.Columns."
                    : "Шаблоны и неизвестные колонки остаются на месте. Пустые поля «Не задано» не добавляются в AXAML.")
                    + " Новые привязки используют обычный Binding. Если поле Binding недоступно, проверьте выражение и режим компиляции в AXAML.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        };
        var confirmation = new StackPanel { Spacing = 6, IsVisible = false };
        var footer = new StackPanel { Spacing = 6, Children = { help, error, confirmation, actions } };
        DockPanel.SetDock(footer, Dock.Bottom);
        var fieldsByColumn = fields.ToLookup(f => f.Id[..(f.Id.LastIndexOf('/') + 1)]);
        for (var index = 0; index < order.Count; index++)
        {
            var id = order[index];
            AddBlock(id, columns!.Elements[index].Name, fieldsByColumn[$"column/{columns.Origins.Owner}/{id}/"]);
        }
        ShowFields();
        RefreshOrder();
        Content = new DockPanel { Margin = new Thickness(20), Children = { top, footer, sidebar, new ScrollViewer { Content = list } } };
        addText.Click += (_, _) => Append(false);
        addCheck.Click += (_, _) => Append(true);
        cancel.Click += (_, _) => Close();
        apply.Click += (_, _) =>
        {
            if (pendingDelete != null || columns == null) return;
            try
            {
                var changes = edits.Where(e => !unbound.Contains(e.Field.Id) && e.Field.Value != (e.Input.Text ?? ""))
                    .Select(e => (e.Field, e.Input.Text ?? "")).ToList();
                var removeBindings = edits.Where(e => unbound.Contains(e.Field.Id)).Select(e => e.Field).ToArray();
                var requested = order.ToList();
                var selected = suggestions.Where(s => s.Pick.IsChecked == true).Select(s => s.Column).ToArray();
                if (selected.Length != 0)
                {
                    var paths = BoundPaths() ?? throw new InvalidOperationException("Проверьте привязки существующих колонок.");
                    foreach (var column in selected)
                    {
                        if (!paths.Add(column.Field.Name))
                            throw new InvalidOperationException($"Поле {column.Field.Name} уже привязано. Снимите отметку или измените привязку.");
                        column.Append(columns, requested, changes);
                    }
                }
                owner.SaveSourceDataGridColumnDraft(document, dataGrid, columns, requested, changes, removeBindings, collection);
                Close();
            }
            catch (InvalidOperationException failure) { error.Text = failure.Message; }
        };

        void Append(bool checkBox)
        {
            if (pendingDelete != null || columns?.CanAppend != true) return;
            var id = AxamlColumnOrder.NewId(checkBox);
            order.Add(id);
            AddBlock(id, AxamlColumnOrder.TypeName(id), AxamlStyleValues.DraftFields(columns, id), draft: true);
            RefreshOrder();
            list.UpdateLayout();
            list.Children[^1].BringIntoView();
        }

        void Move(string id, int step)
        {
            var from = order.IndexOf(id);
            var to = from + step;
            if (pendingDelete != null || columns?.CanMove(from, to, order) != true) return;
            (order[from], order[to]) = (order[to], order[from]);
            list.Children.Move(from, to);
            RefreshOrder();
            list.UpdateLayout();
            groups[id].Heading.BringIntoView();
        }

        void RequestDelete(string id, string prefix)
        {
            if (pendingDelete != null || !groups.TryGetValue(id, out var group) || !group.Delete.IsEnabled) return;
            pendingDelete = id;
            list.IsEnabled = top.IsEnabled = sidebar.IsEnabled = apply.IsEnabled = false;
            var confirm = new Button { Content = "Подтвердить" };
            var keep = new Button { Content = "Отмена удаления" };
            AutomationProperties.SetAutomationId(confirm, prefix + "ConfirmDelete");
            AutomationProperties.SetAutomationId(keep, prefix + "CancelDelete");
            confirm.Click += (_, _) => FinishDelete(id, true);
            keep.Click += (_, _) => FinishDelete(id, false);
            confirmation.Children.Add(new TextBlock
            {
                Text = $"Удалить колонку «{group.Heading.Text}» вместе с её привязкой и настройками? AXAML изменится только после нажатия «Применить».",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
            confirmation.Children.Add(new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { confirm, keep }
            });
            confirmation.IsVisible = true;
            keep.Focus();
        }

        void FinishDelete(string id, bool remove)
        {
            if (pendingDelete != id) return;
            pendingDelete = null;
            confirmation.IsVisible = false;
            confirmation.Children.Clear();
            list.IsEnabled = top.IsEnabled = sidebar.IsEnabled = true;
            if (remove)
            {
                var index = order.IndexOf(id);
                order.RemoveAt(index);
                list.Children.RemoveAt(index);
                groups.Remove(id);
                edits.RemoveAll(e => e.ColumnId == id);
                error.Text = "";
            }
            else groups[id].Delete.Focus();
            RefreshOrder();
        }

        void RefreshOrder()
        {
            for (var i = 0; i < order.Count; i++)
            {
                var group = groups[order[i]];
                group.Heading.Text = $"{i + 1}. {group.Type}";
                group.Up.IsEnabled = columns!.CanMove(i, i - 1, order);
                group.Down.IsEnabled = columns.CanMove(i, i + 1, order);
            }
            RefreshFields();
            RefreshApply();
        }

        void RefreshApply()
        {
            apply.IsEnabled = pendingDelete == null && columns != null && (collection != null || edits.Count > 0 ||
                suggestions.Any(s => s.Pick.IsChecked == true) || !order.SequenceEqual(columns.Origins.Ids)
                || groups.Values.Any(g => g.Up.IsEnabled || g.Down.IsEnabled || g.Delete.IsEnabled));
        }
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e)
    {
        _editor?.CancelChanges();
        Close();
    }

    private void ApplyButton_Click(object? sender, RoutedEventArgs e)
    {
        try { _editor?.ApplyChanges(); Close(); }
        catch (InvalidOperationException error) { EditorError.Text = error.Message; }
    }

    private void AddSortLevel_Click(object? sender, RoutedEventArgs e) => _editor?.AddSortLevel();
    private void SortLevelUp_Click(object? sender, RoutedEventArgs e) => _editor?.MoveSortLevel(-1);
    private void SortLevelDown_Click(object? sender, RoutedEventArgs e) => _editor?.MoveSortLevel(1);
    private void RemoveSortLevel_Click(object? sender, RoutedEventArgs e) => _editor?.RemoveSortLevel();
    private void ClearSort_Click(object? sender, RoutedEventArgs e) => _editor?.ClearInitialSort();

    private void EditCellTemplateButton_Click(object? sender, RoutedEventArgs e)
    {
        if (Owner is not MainWindow designer || _editor is not { SelectedItem.Field: { } column } editor) return;
        var editing = sender is Button { Tag: "Editing" };
        try
        {
            Hide();
            designer.EditDataGridCellTemplate(editor.DataGrid, column, editing, editor.Schema, template =>
            {
                if (editing) column.CellEditingTemplate = template;
                else column.CellTemplate = template;
                if (template is not null) column.ColumnKind = "Template";
            }, () => Show(designer));
        }
        catch (InvalidOperationException error)
        {
            if (!IsVisible) Show(designer);
            EditorError.Text = error.Message;
        }
    }

    private void PickColumnPath_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: BindingFieldModel column } && _editor is { } editor)
            _ = PickColumnPathAsync(editor.Schema, field =>
            {
                column.Path = field.Path;
                column.TypeName = field.TypeName;
                column.IsNullable = field.IsNullable;
                column.CanWrite = field.CanWrite;
            });
    }

    private async System.Threading.Tasks.Task PickColumnPathAsync(IEnumerable<BindingFieldModel> schema, Action<BindingFieldModel> select)
    {
        var fields = schema.Where(f => f.CanRead).Select(f => new
        {
            Field = f,
            Caption = $"{f.Path} · {f.TypeName} · {(f.IsNullable ? "nullable" : "not null")} · {(f.CanWrite ? "чтение и запись" : "чтение")}"
        }).ToArray();
        var picker = new ListBox { ItemsSource = fields.Select(f => f.Caption).ToArray() };
        var apply = new Button { Content = "Выбрать" };
        var dialog = new Window
        {
            Title = "Путь из схемы BindingSource", Width = 480, Height = 350,
            Content = new DockPanel { Margin = new Avalonia.Thickness(12), Children = { apply, picker } }
        };
        DockPanel.SetDock(apply, Dock.Bottom);
        apply.Click += (_, _) =>
        {
            if (picker.SelectedIndex < 0) return;
            select(fields[picker.SelectedIndex].Field);
            dialog.Close();
        };
        await dialog.ShowDialog(this);
    }

    private void AddColumnButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_editor is { IsLocalLayout: true } editor)
            _ = PickColumnPathAsync(editor.MissingColumns(), field => editor.AddLocalColumns(new[] { field }));
        else
            _editor?.AddColumn();
    }

    private void DeleteColumnButton_Click(object? sender, RoutedEventArgs e)
    {
        _editor?.DeleteSelectedColumn();
    }

    private void DuplicateColumnButton_Click(object? sender, RoutedEventArgs e)
    {
        _editor?.DuplicateSelectedColumn();
    }

    private void MoveColumnUpButton_Click(object? sender, RoutedEventArgs e)
    {
        _editor?.MoveSelectedColumn(-1);
    }

    private void MoveColumnDownButton_Click(object? sender, RoutedEventArgs e)
    {
        _editor?.MoveSelectedColumn(1);
    }

    private void ShowAllColumnsButton_Click(object? sender, RoutedEventArgs e)
    {
        _editor?.SetAllColumnsVisible(true);
    }

    private void HideAllColumnsButton_Click(object? sender, RoutedEventArgs e)
    {
        _editor?.SetAllColumnsVisible(false);
    }

    private void ResetColumnWidthsButton_Click(object? sender, RoutedEventArgs e)
    {
        _editor?.ResetColumnWidths();
    }

    private void CreateColumnsFromBindingSourceButton_Click(object? sender, RoutedEventArgs e)
    {
        _editor?.CreateColumnsFromBindingSource();
    }

    private void ClearGroupingButton_Click(object? sender, RoutedEventArgs e)
    {
        _editor?.ClearGrouping();
    }

    private void RemoveSelectedGroupingButton_Click(object? sender, RoutedEventArgs e)
    {
        _editor?.RemoveSelectedGrouping();
    }

    private void SetColumnWidthPresetButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: BindingFieldModel field, Tag: string preset }
            && !string.IsNullOrWhiteSpace(preset))
        {
            _editor?.SetColumnWidthPreset(field, preset);
        }
    }
}

public sealed partial class DataGridColumnEditorViewModel : ObservableObject, IDisposable
{
    public sealed record OwnerChoice(string? GridId, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<OwnerChoice> CrudOwners { get; } = Array.Empty<OwnerChoice>();
    public sealed record SortChoice(DataGridInitialSort? Sort, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly List<DataGridSortKey> _sortKeys = new();
    private readonly Dictionary<DataGridSortKey, SortChoice> _availableKeys = new();
    private DataGridSortKey? _nextKey;
    private int _sortLevelIndex;
    private bool _refreshingSort;
    private SortChoice? _selectedInitialSort;
    private SortChoice? _selectedSortKey;

    public bool CanEditInitialSort => SupportsNativeColumnEditor && !_owner.IsAxamlRoundTripDocument;
    public IReadOnlyList<DataGridSortKey> SortKeys => _sortKeys.AsReadOnly();
    public IReadOnlyList<SortChoice> InitialSortChoices { get; private set; } = Array.Empty<SortChoice>();
    public IReadOnlyList<SortChoice> SortLevelChoices { get; private set; } = Array.Empty<SortChoice>();
    public IReadOnlyList<string> SortLevelLabels { get; private set; } = Array.Empty<string>();
    public bool HasSortLevels => _sortKeys.Count != 0;
    public bool HasAdditionalSortLevels => _sortKeys.Count > 1;
    public bool CanAddSortLevel => _nextKey != null;
    public bool CanMoveSortLevelUp => _sortLevelIndex > 0;
    public bool CanMoveSortLevelDown => _sortLevelIndex >= 0 && _sortLevelIndex + 1 < _sortKeys.Count;

    public int SelectedSortLevelIndex
    {
        get => _sortLevelIndex;
        set
        {
            if (_refreshingSort || value < 0 || value >= _sortKeys.Count || value == _sortLevelIndex) return;
            _sortLevelIndex = value;
            RefreshSortPickers();
        }
    }

    // Both pickers edit the same draft. The original picker always addresses
    // the first key, including its explicit option to turn sorting off.
    public SortChoice? SelectedInitialSort
    {
        get => _selectedInitialSort;
        set
        {
            if (_refreshingSort || _selectedInitialSort == value) return;
            _selectedInitialSort = value;
            if (value == null || !InitialSortChoices.Contains(value)) { OnPropertyChanged(); return; }
            if (value.Sort == null) ClearInitialSort();
            else SetSortKey(0, value.Sort);
        }
    }

    public SortChoice? SelectedSortKey
    {
        get => _selectedSortKey;
        set
        {
            if (_refreshingSort || _selectedSortKey == value) return;
            _selectedSortKey = value;
            if (value?.Sort == null || !SortLevelChoices.Contains(value)) { OnPropertyChanged(); return; }
            SetSortKey(_sortLevelIndex, value.Sort);
        }
    }

    private void SetSortKey(int index, DataGridInitialSort sort)
    {
        var key = new DataGridSortKey(sort.Path, sort.Direction);
        if (index == _sortKeys.Count) _sortKeys.Add(key);
        else _sortKeys[index] = key;
        _sortLevelIndex = index;
        RefreshSortPickers();
    }

    public void AddSortLevel()
    {
        if (_nextKey == null) return;
        _sortLevelIndex = _sortKeys.Count;
        _sortKeys.Add(_nextKey);
        RefreshSortPickers();
    }

    public void MoveSortLevel(int delta)
    {
        if (delta != -1 && delta != 1) return;
        var index = _sortLevelIndex;
        var next = index + delta;
        if (index < 0 || next < 0 || next >= _sortKeys.Count) return;
        (_sortKeys[index], _sortKeys[next]) = (_sortKeys[next], _sortKeys[index]);
        _sortLevelIndex = next;
        RefreshSortPickers();
    }

    public void RemoveSortLevel()
    {
        if (!HasSortLevels) return;
        _sortKeys.RemoveAt(_sortLevelIndex);
        RefreshSortPickers();
    }

    public void ClearInitialSort()
    {
        _sortKeys.Clear();
        RefreshSortPickers();
    }

    private void RefreshInitialSortChoices()
    {
        if (!CanEditInitialSort) return;
        _availableKeys.Clear();
        var schema = IsLocalLayout ? _targetBindingSource!.Fields : _bindingSource.Fields;
        var fields = RestoreSourceColumns ? schema : _bindingSource.Fields;
        var byPath = schema.ToLookup(f => f.Path, StringComparer.Ordinal);
        foreach (var group in fields.GroupBy(c => c.Path, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(group.Key) || group.Count() != 1) continue;
            var column = group.Single();
            var matches = byPath[column.Path];
            if (!column.IsVisible || matches.Count() != 1 || !DataGridInitialSort.CanSort(matches.Single())) continue;
            var caption = column.Header == column.Path ? column.Path : $"{column.Path} · {column.Header}";
            Add(BindingFieldModel.SortDirectionAscending, "↑ ");
            Add(BindingFieldModel.SortDirectionDescending, "↓ ");
            void Add(string direction, string arrow) =>
                _availableKeys.Add(new(column.Path, direction), new(new(column.Path, direction), arrow + caption));
        }
        RefreshSortPickers();
    }

    private void RefreshSortPickers()
    {
        var used = _sortKeys.Select(k => k.Path).ToHashSet(StringComparer.Ordinal);
        _nextKey = _availableKeys.Keys.FirstOrDefault(k => !used.Contains(k.Path));
        _sortLevelIndex = HasSortLevels ? Math.Clamp(_sortLevelIndex, 0, _sortKeys.Count - 1) : -1;
        SortChoice Current(DataGridSortKey key) => _availableKeys.TryGetValue(key, out var item)
            ? item : new(new(key.Path, key.Direction), $"Недоступно · {key.Path}");
        List<SortChoice> Choices(int index)
        {
            var blocked = _sortKeys.Where((_, i) => i != index).Select(k => k.Path).ToHashSet(StringComparer.Ordinal);
            var choices = _availableKeys.Where(p => !blocked.Contains(p.Key.Path)).Select(p => p.Value).ToList();
            if (index >= 0 && index < _sortKeys.Count && !choices.Contains(Current(_sortKeys[index])))
                choices.Add(Current(_sortKeys[index]));
            return choices;
        }

        var first = Choices(0);
        first.Insert(0, new(null, "Без начальной сортировки"));
        IReadOnlyList<SortChoice> levels = HasSortLevels ? Choices(_sortLevelIndex) : Array.Empty<SortChoice>();
        var labels = _sortKeys.Select((key, i) => $"{i + 1}. {Current(key).Label}").ToArray();
        _selectedInitialSort = HasSortLevels ? Current(_sortKeys[0]) : first[0];
        _selectedSortKey = HasSortLevels ? Current(_sortKeys[_sortLevelIndex]) : null;

        // Replacing ItemsSource transiently clears a ComboBox selection. Such
        // notifications must not delete an existing or unavailable key.
        _refreshingSort = true;
        try
        {
            if (!InitialSortChoices.SequenceEqual(first))
            {
                InitialSortChoices = first;
                OnPropertyChanged(nameof(InitialSortChoices));
            }
            OnPropertyChanged(nameof(SelectedInitialSort));
            if (!SortLevelLabels.SequenceEqual(labels))
            {
                SortLevelLabels = labels;
                OnPropertyChanged(nameof(SortLevelLabels));
            }
            OnPropertyChanged(nameof(SelectedSortLevelIndex));
            if (!SortLevelChoices.SequenceEqual(levels))
            {
                SortLevelChoices = levels;
                OnPropertyChanged(nameof(SortLevelChoices));
            }
            OnPropertyChanged(nameof(SelectedSortKey));
            OnPropertyChanged(nameof(SortKeys));
            OnPropertyChanged(nameof(HasSortLevels));
            OnPropertyChanged(nameof(HasAdditionalSortLevels));
            OnPropertyChanged(nameof(CanAddSortLevel));
            OnPropertyChanged(nameof(CanMoveSortLevelUp));
            OnPropertyChanged(nameof(CanMoveSortLevelDown));
        }
        finally { _refreshingSort = false; }
    }

    partial void OnRestoreSourceColumnsChanged(bool value) => RefreshInitialSortChoices();
    public bool CanRestoreSourceColumns { get; }
    [ObservableProperty] private OwnerChoice? selectedCrudOwner;
    [ObservableProperty] private bool restoreSourceColumns;
    [ObservableProperty] private bool independentGridFilters;
    private readonly long _settingsRevision;
    private readonly long _layoutRevision;
    private readonly List<(DesignControlModel Grid, string Id, string Name)> _initialPeers = new();

    private readonly MainWindowViewModel _owner;
    private readonly DesignControlModel _dataGrid;
    private readonly BindingSourceModel? _targetBindingSource;
    private readonly BindingSourceModel _bindingSource;
    private readonly Dictionary<BindingFieldModel, DataGridColumnEditorFieldItem> _itemsByField = new();
    private readonly bool _isNewManualBindingSource;
    private readonly string _documentId;
    private readonly string _gridId;
    private readonly string _bindingSourceId;
    private readonly string? _originalFields;
    private readonly string? _originalLayout;
    private readonly string? _initialDraft;
    private readonly bool _originalAutoGenerate;
    private bool _isDisposed;

    [ObservableProperty]
    private string searchText = string.Empty;

    [ObservableProperty]
    private DataGridColumnEditorFieldItem? selectedItem;

    public DataGridColumnEditorViewModel(
        MainWindowViewModel owner,
        DesignControlModel dataGrid,
        BindingSourceModel? bindingSource)
    {
        _owner = owner;
        _dataGrid = dataGrid;
        _targetBindingSource = bindingSource;
        _documentId = owner.ActiveDocumentId;
        _gridId = dataGrid.Id;
        _bindingSourceId = dataGrid.BindingSourceId;
        _originalAutoGenerate = dataGrid.AutoGenerateColumns;
        _layoutRevision = dataGrid.GridLayoutRevision;
        _originalFields = bindingSource is null ? null : JsonSerializer.Serialize(bindingSource.Fields);
        _isNewManualBindingSource = bindingSource is null;
        _bindingSource = bindingSource?.Clone() ?? CreateManualBindingSource(dataGrid, owner.BindingSources);
        IsLocalLayout = bindingSource != null && owner.UsesLocalGridColumns(dataGrid);
        if (IsLocalLayout)
        {
            _settingsRevision = bindingSource!.GridSettingsRevision;
            IndependentGridFilters = bindingSource.IndependentGridFilters;
            CanRestoreSourceColumns = dataGrid.DataGridColumns != null;
            var choices = new List<OwnerChoice> { new(null, "Автоматически (по настройкам проекта)") };
            foreach (var grid in owner.GridsForSource(dataGrid.BindingSourceId))
            {
                _initialPeers.Add((grid, grid.Id, grid.Name));
                choices.Add(new(grid.Id, $"{choices.Count}. {ControlDisplayName(grid)}"));
            }
            CrudOwners = choices;
            SelectedCrudOwner = choices.FirstOrDefault(c => c.GridId == bindingSource.CrudOwnerGridId);

            // The picker and templates keep the full schema. Only the presentation
            // of this grid is copied into the editable list.
            _originalLayout = JsonSerializer.Serialize(dataGrid.DataGridColumns);
            _bindingSource.Fields.Clear();
            foreach (var column in DataGridColumnLayout.Resolve(dataGrid, bindingSource!))
                _bindingSource.Fields.Add(DataGridColumnLayout.Copy(column));
        }
        _initialDraft = JsonSerializer.Serialize(_bindingSource.Fields);
        if (dataGrid.InitialSort is { } sort) _sortKeys.AddRange(sort.Keys());
        RefreshInitialSortChoices();

        if (_bindingSource is not null)
        {
            _bindingSource.Fields.CollectionChanged += BindingFields_CollectionChanged;
            foreach (var field in _bindingSource.Fields)
                AttachField(field);
        }

        RebuildFilteredFields();
        SelectedItem = FilteredFields.FirstOrDefault();
        _owner.TraceDocumentDebug(
            "DATAGRID_COLUMN_EDITOR_OPENED",
            $"grid={ControlDisplayName(dataGrid)}; sourceKey={DataSourceIdentity.BuildKey(_bindingSource!)}; newManual={_isNewManualBindingSource}; columns={_bindingSource!.Fields.Count}",
            toOutput: false);
    }

    public ObservableCollection<DataGridColumnEditorFieldItem> FilteredFields { get; } = new();
    public IReadOnlyList<string> ColumnKinds { get; } = new[] { "Auto", "Text", "CheckBox", "Template" };
    public IReadOnlyList<string> ColumnBindingModes { get; } = new[] { "Default", "OneWay", "TwoWay", "OneTime" };
    public bool SupportsNativeColumnEditor => _dataGrid.Type == DesignerControlTypes.DataGrid;
    public bool IsLocalLayout { get; }
    public bool CanEditSchema => !IsLocalLayout;
    public bool CanAddColumn => !IsLocalLayout || MissingColumns().Any();
    internal DesignControlModel DataGrid => _dataGrid;
    internal IReadOnlyList<BindingFieldModel> Schema => _targetBindingSource?.Fields.ToArray() ?? _bindingSource.Fields.ToArray();

    public IReadOnlyList<string> AvailableColumnAlignments => _owner.AvailableColumnAlignments;

    public IReadOnlyList<string> AvailableColumnTextTrimmings => _owner.AvailableColumnTextTrimmings;

    public IReadOnlyList<string> AvailableColumnTextWrappings => _owner.AvailableColumnTextWrappings;

    public IReadOnlyList<string> AvailableFieldSortDirections => _owner.AvailableFieldSortDirections;

    public IReadOnlyList<string> AvailableFieldSummaryTypes => _owner.AvailableFieldSummaryTypes;

    public IReadOnlyList<InteractionOptionModel> AvailableColumnAlignmentOptions { get; } =
    new[]
    {
        new InteractionOptionModel(BindingFieldModel.AlignmentLeft, "Слева", "Текст прижимается к левому краю."),
        new InteractionOptionModel(BindingFieldModel.AlignmentCenter, "По центру", "Текст выравнивается по центру колонки."),
        new InteractionOptionModel(BindingFieldModel.AlignmentRight, "Справа", "Удобно для чисел, сумм и идентификаторов.")
    };

    public IReadOnlyList<InteractionOptionModel> AvailableColumnTextTrimmingOptions { get; } =
    new[]
    {
        new InteractionOptionModel(BindingFieldModel.TextTrimmingNone, "Не обрезать", "Показывать текст полностью, если хватает места."),
        new InteractionOptionModel(BindingFieldModel.TextTrimmingCharacterEllipsis, "Обрезать символами", "Длинный текст завершается многоточием."),
        new InteractionOptionModel(BindingFieldModel.TextTrimmingWordEllipsis, "Обрезать словами", "Текст обрезается по словам с многоточием.")
    };

    public IReadOnlyList<InteractionOptionModel> AvailableColumnTextWrappingOptions { get; } =
    new[]
    {
        new InteractionOptionModel(BindingFieldModel.TextWrappingNoWrap, "В одну строку", "Текст не переносится."),
        new InteractionOptionModel(BindingFieldModel.TextWrappingWrap, "Переносить", "Текст может занимать несколько строк.")
    };

    public IReadOnlyList<InteractionOptionModel> AvailableFieldSortDirectionOptions { get; } =
    new[]
    {
        new InteractionOptionModel(BindingFieldModel.SortDirectionNone, "Нет", "Колонка не сортируется по умолчанию."),
        new InteractionOptionModel(BindingFieldModel.SortDirectionAscending, "По возрастанию", "Сортировка от меньшего к большему."),
        new InteractionOptionModel(BindingFieldModel.SortDirectionDescending, "По убыванию", "Сортировка от большего к меньшему.")
    };

    public IReadOnlyList<InteractionOptionModel> AvailableFieldSummaryTypeOptions { get; } =
    new[]
    {
        new InteractionOptionModel(BindingFieldModel.SummaryTypeNone, "Нет", "Итог для колонки не показывается."),
        new InteractionOptionModel(BindingFieldModel.SummaryTypeCount, "Количество", "Подсчитать количество строк."),
        new InteractionOptionModel(BindingFieldModel.SummaryTypeSum, "Сумма", "Сложить числовые значения."),
        new InteractionOptionModel(BindingFieldModel.SummaryTypeAvg, "Среднее", "Показать среднее значение."),
        new InteractionOptionModel(BindingFieldModel.SummaryTypeMin, "Минимум", "Показать минимальное значение."),
        new InteractionOptionModel(BindingFieldModel.SummaryTypeMax, "Максимум", "Показать максимальное значение.")
    };

    public bool HasBindingSource => _bindingSource is not null;

    public bool HasNoBindingSource => _bindingSource is null;

    public bool HasSelectedField => SelectedItem is not null;

    public bool HasNoSelectedField => SelectedItem is null;

    public bool HasGroupedFields => _bindingSource?.Fields.Any(field => field.GroupOrder >= 0) == true;

    public bool CanRemoveSelectedGrouping => SelectedField?.GroupOrder >= 0;

    public BindingFieldModel? SelectedField => SelectedItem?.Field;

    public string SourceIdentityText => _bindingSource is null
        ? "Source: none"
        : DataSourceIdentity.BuildDisplayName(_bindingSource);

    public string HeaderText
    {
        get
        {
            var controlName = string.IsNullOrWhiteSpace(_dataGrid.Name) ? "DataGrid" : _dataGrid.Name;
            if (IsLocalLayout) return $"{controlName} · Индивидуальные колонки";
            return _bindingSource is null
                ? $"{controlName}: источник данных не выбран"
                : $"{controlName}: колонки источника {_bindingSource.Name}";
        }
    }

    public string SummaryText
    {
        get
        {
            if (_bindingSource is null)
                return "Редактор колонок станет доступен после выбора BindingSource.";

            var totalCount = _bindingSource.Fields.Count;
            var visibleCount = _bindingSource.Fields.Count(field => field.IsVisible);
            if (IsLocalLayout)
                return $"Видимых колонок {visibleCount} из {totalCount}. Колонки настраиваются отдельно. Основная таблица определяет выбранную запись для всего источника.";
            var hiddenCount = totalCount - visibleCount;
            var sortableCount = _bindingSource.Fields.Count(field => field.AllowSort && field.IsSortable);
            var sortedCount = _bindingSource.Fields.Count(field => !string.Equals(field.SortDirection, BindingFieldModel.SortDirectionNone, StringComparison.OrdinalIgnoreCase));
            var groupedCount = _bindingSource.Fields.Count(field => field.GroupOrder >= 0);
            var summaryCount = _bindingSource.Fields.Count(field => BindingFieldModel.NormalizeSummaryType(field.SummaryType) != BindingFieldModel.SummaryTypeNone);

            return $"Всего: {totalCount}, видимых: {visibleCount}, скрытых: {hiddenCount}, сортируемых: {sortableCount}, сортировок: {sortedCount}, группировок: {groupedCount}, итогов: {summaryCount}. Изменения сразу отражаются в preview.";
        }
    }

    public void AddColumn()
    {
        if (_bindingSource is null)
            return;

        if (IsLocalLayout)
        {
            AddLocalColumns(MissingColumns().Take(1).ToArray());
            return;
        }

        var index = _bindingSource.Fields.Count + 1;
        var path = CreateUniquePath($"Field{index}");
        var field = new BindingFieldModel
        {
            Header = $"Колонка {index}",
            Path = path,
            SampleValue = $"Значение {index}",
            Width = "*",
            TypeName = "string",
            VisibleIndex = _bindingSource.Fields.Count
        };

        _owner.BeginUndoBatch();
        try
        {
            _bindingSource.Fields.Add(field);
            SearchText = string.Empty;
            SelectField(field);
            _owner.StatusText = $"Добавлена колонка «{field.Header}»";
        }
        finally
        {
            _owner.CommitUndoBatch();
        }
    }

    public void DeleteSelectedColumn()
    {
        if (_bindingSource is null || SelectedItem is null)
            return;

        var field = SelectedItem.Field;
        var orderedFields = OrderedFields().ToList();
        var removedIndex = orderedFields.IndexOf(field);

        _owner.BeginUndoBatch();
        try
        {
            _bindingSource.Fields.Remove(field);
            NormalizeVisibleIndexes(OrderedFields());

            var nextField = OrderedFields().ElementAtOrDefault(Math.Max(0, removedIndex - 1));
            SelectField(nextField);
            _owner.StatusText = $"Удалена колонка «{field.Header}»";
        }
        finally
        {
            _owner.CommitUndoBatch();
        }
    }

    public void DuplicateSelectedColumn()
    {
        if (IsLocalLayout || _bindingSource is null || SelectedItem is null)
            return;

        var sourceField = SelectedItem.Field;
        var orderedFields = OrderedFields().ToList();
        var insertIndex = Math.Max(0, orderedFields.IndexOf(sourceField)) + 1;
        var clone = sourceField.Clone();
        clone.Header = CreateUniqueHeader($"{sourceField.Header} Copy");
        clone.Path = CreateUniquePath($"{sourceField.Path}Copy");
        clone.VisibleIndex = insertIndex;

        _owner.BeginUndoBatch();
        try
        {
            _bindingSource.Fields.Add(clone);
            orderedFields.Insert(Math.Clamp(insertIndex, 0, orderedFields.Count), clone);
            NormalizeVisibleIndexes(orderedFields);
            RebuildFilteredFields(clone);
            _owner.StatusText = $"Колонка «{sourceField.Header}» продублирована";
        }
        finally
        {
            _owner.CommitUndoBatch();
        }
    }

    public void MoveSelectedColumn(int direction)
    {
        if (_bindingSource is null || SelectedItem is null || direction == 0)
            return;

        var moved = SelectedItem.Field;
        var orderedFields = OrderedFields().ToList();
        var currentIndex = orderedFields.IndexOf(moved);
        var targetIndex = Math.Clamp(currentIndex + direction, 0, orderedFields.Count - 1);
        if (currentIndex < 0 || currentIndex == targetIndex)
            return;

        _owner.BeginUndoBatch();
        try
        {
            (orderedFields[currentIndex], orderedFields[targetIndex]) = (orderedFields[targetIndex], orderedFields[currentIndex]);
            NormalizeVisibleIndexes(orderedFields);
            RebuildFilteredFields(moved);
            _owner.StatusText = $"Порядок колонки «{moved.Header}» изменен";
        }
        finally
        {
            _owner.CommitUndoBatch();
        }
    }

    public void SetAllColumnsVisible(bool isVisible)
    {
        if (_bindingSource is null)
            return;

        _owner.BeginUndoBatch();
        try
        {
            foreach (var field in _bindingSource.Fields)
                field.IsVisible = isVisible;

            OnPropertyChanged(nameof(SummaryText));
            _owner.StatusText = isVisible
                ? "Все колонки DataGrid показаны"
                : "Все колонки DataGrid скрыты";
        }
        finally
        {
            _owner.CommitUndoBatch();
        }
    }

    public void ResetColumnWidths()
    {
        if (_bindingSource is null)
            return;

        _owner.BeginUndoBatch();
        try
        {
            foreach (var field in _bindingSource.Fields)
                field.Width = "*";

            _owner.StatusText = "Ширины колонок DataGrid сброшены";
        }
        finally
        {
            _owner.CommitUndoBatch();
        }
    }

    internal IEnumerable<BindingFieldModel> MissingColumns()
    {
        var existing = _bindingSource.Fields.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        return Schema.GroupBy(f => f.Path, StringComparer.Ordinal)
            .Where(group => !string.IsNullOrWhiteSpace(group.Key) && !existing.Contains(group.Key) && group.Count() == 1)
            .Select(group => group.Single()).Where(field => field.CanRead);
    }

    internal void AddLocalColumns(IReadOnlyList<BindingFieldModel> fields)
    {
        if (!IsLocalLayout || fields.Count == 0) return;
        var ordered = OrderedFields().ToList();
        foreach (var field in fields)
        {
            var column = DataGridColumnLayout.Copy(field);
            column.IsVisible = true;
            _bindingSource.Fields.Add(column);
            ordered.Add(column);
        }
        NormalizeVisibleIndexes(ordered);
        SearchText = string.Empty;
        RebuildFilteredFields(ordered[^1]);
    }

    public void CreateColumnsFromBindingSource()
    {
        if (_bindingSource is null)
            return;

        if (IsLocalLayout)
        {
            AddLocalColumns(MissingColumns().ToArray());
            return;
        }

        var beforeCount = _bindingSource.Fields.Count;
        _owner.BeginUndoBatch();
        try
        {
            if (_bindingSource.Fields.Count == 0)
            {
                _bindingSource.Fields.Add(new BindingFieldModel
                {
                    Header = "Id",
                    Path = "Id",
                    SampleValue = "1",
                    Width = "80",
                    TypeName = "int",
                    VisibleIndex = 0
                });
                _bindingSource.Fields.Add(new BindingFieldModel
                {
                    Header = "Name",
                    Path = "Name",
                    SampleValue = "Customer",
                    Width = "2*",
                    TypeName = "string",
                    VisibleIndex = 1
                });
                _bindingSource.Fields.Add(new BindingFieldModel
                {
                    Header = "Status",
                    Path = "Status",
                    SampleValue = "Active",
                    Width = "*",
                    TypeName = "string",
                    VisibleIndex = 2
                });
            }

            var index = 0;
            foreach (var field in _bindingSource.Fields)
            {
                if (string.IsNullOrWhiteSpace(field.Header))
                    field.Header = string.IsNullOrWhiteSpace(field.Path) ? $"Column {index + 1}" : field.Path;
                if (string.IsNullOrWhiteSpace(field.Path))
                    field.Path = CreateUniquePath($"Field{index + 1}");
                if (string.IsNullOrWhiteSpace(field.Width))
                    field.Width = "*";

                field.IsVisible = true;
                field.VisibleIndex = index++;
            }

            RebuildFilteredFields(SelectedItem?.Field);
            _owner.TraceDocumentDebug(
                "DATAGRID_COLUMNS_SYNCED_FROM_SOURCE",
                $"sourceKey={DataSourceIdentity.BuildKey(_bindingSource)}; schemaColumns={_bindingSource.Fields.Count}; added={Math.Max(0, _bindingSource.Fields.Count - beforeCount)}; removed=0; kept={Math.Min(beforeCount, _bindingSource.Fields.Count)}",
                toOutput: false);
            _owner.StatusText = $"Колонки DataGrid собраны из BindingSource «{_bindingSource.Name}»";
        }
        finally
        {
            _owner.CommitUndoBatch();
        }
    }

    public void ApplyChanges()
    {
        if (_bindingSource is null)
            return;

        var target = _targetBindingSource;
        if (_isDisposed || _owner.ActiveDocumentId != _documentId || !_owner.Controls.Contains(_dataGrid) || _dataGrid.Id != _gridId
            || _dataGrid.BindingSourceId != _bindingSourceId || _dataGrid.AutoGenerateColumns != _originalAutoGenerate
            || _layoutRevision != _dataGrid.GridLayoutRevision
            || target is null && !string.IsNullOrEmpty(_dataGrid.BindingSourceId)
            || target is not null && (!ReferenceEquals(_owner.GetBindingSource(_bindingSourceId), target)
                || _originalFields != JsonSerializer.Serialize(target.Fields)
                || IsLocalLayout != _owner.UsesLocalGridColumns(_dataGrid)
                || IsLocalLayout && (_originalLayout != JsonSerializer.Serialize(_dataGrid.DataGridColumns)
                    || _settingsRevision != target.GridSettingsRevision
                    || !_initialPeers.SequenceEqual(_owner.GridsForSource(_bindingSourceId).Select(g => (g, g.Id, g.Name))))))
            throw new InvalidOperationException("Документ или схема источника изменились. Откройте редактор колонок заново.");
        if (CanEditInitialSort && (SelectedInitialSort == null || !InitialSortChoices.Contains(SelectedInitialSort) ||
            HasSortLevels && (SelectedSortKey == null || !SortLevelChoices.Contains(SelectedSortKey))))
            throw new InvalidOperationException("Выберите начальную сортировку заново или отключите её.");
        if (_sortKeys.Select(k => k.Path).Distinct(StringComparer.Ordinal).Count() != _sortKeys.Count)
            throw new InvalidOperationException("Одно поле нельзя выбрать для нескольких уровней сортировки.");
        if (CanEditInitialSort && _sortKeys.FirstOrDefault(key => !_availableKeys.ContainsKey(key)) is { } missing)
            throw new InvalidOperationException($"Таблица «{_dataGrid.Name}». Поле «{missing.Path}» недоступно для начальной сортировки. Замените поле или уберите уровень.");
        var sort = _dataGrid.InitialSort is { } original && _sortKeys.SequenceEqual(original.Keys())
            ? original : DataGridInitialSort.FromKeys(_sortKeys);
        if (IsLocalLayout)
        {
            if (SelectedCrudOwner == null || !CrudOwners.Any(c => ReferenceEquals(c, SelectedCrudOwner)))
                throw new InvalidOperationException("Выберите основную таблицу для команд работы с записями.");
            // Neither selecting the owner nor resetting a layout writes the
            // draft into the shared schema or normalizes legacy column values.
            if (RestoreSourceColumns || _initialDraft == JsonSerializer.Serialize(_bindingSource.Fields))
            {
                _owner.CommitGridConfiguration(_dataGrid, null, RestoreSourceColumns, SelectedCrudOwner.GridId, sort, IndependentGridFilters);
                return;
            }
        }
        else if (CanEditInitialSort)
        {
            if (sort != null)
                MainWindowViewModel.ValidateInitialSort(_dataGrid.Name, sort, _bindingSource.Fields, null, _bindingSource.SourceKind);
            if (target != null && sort != _dataGrid.InitialSort && _initialDraft == JsonSerializer.Serialize(_bindingSource.Fields))
            {
                _owner.CommitInitialSort(_dataGrid, sort);
                return;
            }
        }
        if (_bindingSource.Fields.Any(f => f.IsVisible && f.ColumnKind == "Template" && f.CellTemplate is null))
            throw new InvalidOperationException("Создайте CellTemplate для каждой видимой колонки Template.");
        if (_bindingSource.Fields.Any(f => f.ColumnBindingMode == "TwoWay" && !f.CanWrite))
            throw new InvalidOperationException("TwoWay доступен только для полей, поддерживающих запись.");
        if (_bindingSource.Fields.Where(f => f.IsVisible).Any(f => !string.IsNullOrWhiteSpace(f.Width)
            && !FormDesigner.DesignerSystem.AxamlRoundTrip.AxamlStyleValues.TryReadDataGridColumnValue("Width", f.Width.Trim(), out _)))
            throw new InvalidOperationException("Ширина колонки должна быть Auto, SizeToCells, SizeToHeader, числом или весом со звёздочкой.");
        if (IsLocalLayout)
        {
            if (!_bindingSource.Fields.Any(f => f.IsVisible))
                throw new InvalidOperationException("Оставьте хотя бы одну видимую колонку.");
            if (target == null || !DataGridColumnLayout.MatchesSchema(_bindingSource.Fields, target))
                throw new InvalidOperationException("Проверьте пути колонок. Для каждой колонки требуется уникальное поле источника.");
            var schema = target.Fields.ToLookup(f => f.Path, StringComparer.Ordinal);
            foreach (var field in _bindingSource.Fields)
            {
                var matching = schema[field.Path].Single();
                if (!matching.CanRead)
                    throw new InvalidOperationException($"Поле «{field.Path}» недоступно для чтения.");
                if (field.ColumnBindingMode == "TwoWay" && !matching.CanWrite)
                    throw new InvalidOperationException($"Поле «{field.Path}» доступно только для чтения.");
            }
            _owner.CommitGridConfiguration(_dataGrid, _bindingSource.Fields.Select(DataGridColumnLayout.Copy).ToList(),
                false, SelectedCrudOwner!.GridId, sort, IndependentGridFilters);
            _owner.StatusText = $"Колонки таблицы «{ControlDisplayName(_dataGrid)}» обновлены";
            return;
        }
        var previousFields = target?.Fields.Select(field => field.Clone()).ToList() ?? new List<BindingFieldModel>();
        var nextCount = _bindingSource.Fields.Count;
        _owner.BeginGridEditorUndoBatch();
        try
        {
            if (target is null)
            {
                target = _bindingSource.Clone();
                _owner.BindingSources.Add(target);
                _dataGrid.BindingSourceId = target.Id;
                _owner.SelectedBindingSource = target;
                if (_owner.SelectedControl?.Id == _dataGrid.Id)
                    _owner.SelectedBindingSourceForControl = target;
                _owner.TraceDocumentDebug(
                    "DATAGRID_MANUAL_BINDING_SOURCE_CREATED",
                    $"grid={ControlDisplayName(_dataGrid)}; sourceKey={DataSourceIdentity.BuildKey(target)}; columns={target.Fields.Count}",
                    toOutput: false);
            }
            else
            {
                target.Name = _bindingSource.Name;
                target.Path = _bindingSource.Path;
                target.ItemTypeName = _bindingSource.ItemTypeName;
                target.Description = _bindingSource.Description;
                target.SourceKind = _bindingSource.SourceKind;
                target.SourceAssemblyPath = _bindingSource.SourceAssemblyPath;
                target.SourceTypeFullName = _bindingSource.SourceTypeFullName;
                target.SourceTableName = _bindingSource.SourceTableName;
                target.SourceConnectionString = _bindingSource.SourceConnectionString;
                target.SourceSchemaName = _bindingSource.SourceSchemaName;
                target.SourceQuery = _bindingSource.SourceQuery;
                // Removing each item keeps the existing collection subscription
                // contract informed about which models to detach.
                for (var index = target.Fields.Count - 1; index >= 0; index--) target.Fields.RemoveAt(index);
                foreach (var field in _bindingSource.Fields)
                    target.Fields.Add(field.Clone());
                _owner.SelectedBindingSource = target;
                if (_owner.SelectedControl?.Id == _dataGrid.Id)
                    _owner.SelectedBindingSourceForControl = target;
            }

            _dataGrid.AutoGenerateColumns = false;
            if (CanEditInitialSort) _dataGrid.InitialSort = sort;

            var added = _bindingSource.Fields.Count(field => previousFields.All(previous => !string.Equals(previous.Path, field.Path, StringComparison.OrdinalIgnoreCase)));
            var removed = previousFields.Count(field => _bindingSource.Fields.All(next => !string.Equals(next.Path, field.Path, StringComparison.OrdinalIgnoreCase)));
            var updated = _bindingSource.Fields.Count(field => previousFields.Any(previous => string.Equals(previous.Path, field.Path, StringComparison.OrdinalIgnoreCase) && !AreFieldsEquivalent(previous, field)));
            var reordered = HasColumnOrderChanged(previousFields, _bindingSource.Fields);

            _owner.TraceDocumentDebug(
                "DATAGRID_COLUMN_EDITOR_APPLY",
                $"grid={ControlDisplayName(_dataGrid)}; sourceKey={DataSourceIdentity.BuildKey(target)}; added={added}; removed={removed}; updated={updated}; reordered={reordered}; newManual={_isNewManualBindingSource}",
                toOutput: false);
            _owner.StatusText = $"DataGrid columns applied: {previousFields.Count} -> {nextCount}";
        }
        finally
        {
            _owner.CommitGridEditorUndoBatch();
        }
    }

    public void CancelChanges()
    {
        if (_bindingSource is null)
            return;

        _owner.TraceDocumentDebug(
            "DATAGRID_COLUMN_EDITOR_CANCELLED",
            $"grid={ControlDisplayName(_dataGrid)}; sourceKey={DataSourceIdentity.BuildKey(_bindingSource)}; newManual={_isNewManualBindingSource}; columns={_bindingSource.Fields.Count}",
            toOutput: false);
    }

    public void ClearGrouping()
    {
        if (_bindingSource is null || !HasGroupedFields)
            return;

        _owner.BeginUndoBatch();
        try
        {
            foreach (var field in _bindingSource.Fields.Where(field => field.GroupOrder >= 0))
                field.GroupOrder = -1;

            RaiseGroupingProperties();
            _owner.StatusText = "Группировка DataGrid очищена";
        }
        finally
        {
            _owner.CommitUndoBatch();
        }
    }

    public void RemoveSelectedGrouping()
    {
        if (_bindingSource is null || SelectedField is not { GroupOrder: >= 0 } field)
            return;

        _owner.BeginUndoBatch();
        try
        {
            field.GroupOrder = -1;
            NormalizeGroupOrders();
            RaiseGroupingProperties();
            _owner.StatusText = $"Группировка колонки «{field.Header}» снята";
        }
        finally
        {
            _owner.CommitUndoBatch();
        }
    }

    public void SetColumnWidthPreset(BindingFieldModel field, string preset)
    {
        if (_bindingSource is null || !_bindingSource.Fields.Contains(field) || string.IsNullOrWhiteSpace(preset))
            return;

        _owner.BeginUndoBatch();
        try
        {
            field.Width = preset;
            _owner.StatusText = $"Ширина колонки «{field.Header}» установлена: {preset}";
        }
        finally
        {
            _owner.CommitUndoBatch();
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;

        if (_bindingSource is not null)
            _bindingSource.Fields.CollectionChanged -= BindingFields_CollectionChanged;

        foreach (var field in _itemsByField.Keys.ToList())
            DetachField(field);
    }

    partial void OnSearchTextChanged(string value)
    {
        RebuildFilteredFields(SelectedItem?.Field);
    }

    partial void OnSelectedItemChanged(DataGridColumnEditorFieldItem? value)
    {
        OnPropertyChanged(nameof(SelectedField));
        OnPropertyChanged(nameof(HasSelectedField));
        OnPropertyChanged(nameof(HasNoSelectedField));
        OnPropertyChanged(nameof(CanRemoveSelectedGrouping));
    }

    private void BindingFields_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (BindingFieldModel field in e.OldItems)
                DetachField(field);
        }

        if (e.NewItems is not null)
        {
            foreach (BindingFieldModel field in e.NewItems)
                AttachField(field);
        }

        RebuildFilteredFields(SelectedItem?.Field);
        RefreshInitialSortChoices();
        OnPropertyChanged(nameof(CanAddColumn));
        OnPropertyChanged(nameof(SummaryText));
        RaiseGroupingProperties();
    }

    private void Field_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BindingFieldModel.Header) or nameof(BindingFieldModel.Path)
            or nameof(BindingFieldModel.AllowSort) or nameof(BindingFieldModel.IsSortable)
            or nameof(BindingFieldModel.IsVisible) or nameof(BindingFieldModel.TypeName) or nameof(BindingFieldModel.CanRead))
            RefreshInitialSortChoices();
        if (e.PropertyName is nameof(BindingFieldModel.Header)
            or nameof(BindingFieldModel.Path)
            or nameof(BindingFieldModel.SampleValue)
            or nameof(BindingFieldModel.VisibleIndex))
        {
            RebuildFilteredFields(SelectedItem?.Field);
        }

        OnPropertyChanged(nameof(SummaryText));
        if (e.PropertyName is nameof(BindingFieldModel.GroupOrder))
            RaiseGroupingProperties();
    }

    private void AttachField(BindingFieldModel field)
    {
        if (_itemsByField.ContainsKey(field))
            return;

        field.PropertyChanged += Field_PropertyChanged;
        _itemsByField[field] = new DataGridColumnEditorFieldItem(field);
    }

    private void DetachField(BindingFieldModel field)
    {
        field.PropertyChanged -= Field_PropertyChanged;

        if (_itemsByField.Remove(field, out var item))
            item.Dispose();
    }

    private void RebuildFilteredFields(BindingFieldModel? preferredField = null)
    {
        FilteredFields.Clear();

        if (_bindingSource is null)
            return;

        var search = SearchText?.Trim();
        foreach (var field in OrderedFields())
        {
            if (!IsFieldMatch(field, search))
                continue;

            if (!_itemsByField.TryGetValue(field, out var item))
            {
                AttachField(field);
                item = _itemsByField[field];
            }

            FilteredFields.Add(item);
        }

        if (preferredField is not null)
            SelectField(preferredField);
        else if (SelectedItem is null || !FilteredFields.Contains(SelectedItem))
            SelectedItem = FilteredFields.FirstOrDefault();
    }

    private void SelectField(BindingFieldModel? field)
    {
        if (field is null)
        {
            SelectedItem = FilteredFields.FirstOrDefault();
            return;
        }

        if (_itemsByField.TryGetValue(field, out var item) && FilteredFields.Contains(item))
            SelectedItem = item;
        else
            SelectedItem = FilteredFields.FirstOrDefault();
    }

    private IEnumerable<BindingFieldModel> OrderedFields()
    {
        return _bindingSource?.Fields
            .Select((field, index) => new { Field = field, Index = index })
            .OrderBy(item => item.Field.VisibleIndex < 0 ? int.MaxValue : item.Field.VisibleIndex)
            .ThenBy(item => item.Index)
            .Select(item => item.Field)
            ?? Enumerable.Empty<BindingFieldModel>();
    }

    private void NormalizeVisibleIndexes(IEnumerable<BindingFieldModel> orderedFields)
    {
        var index = 0;
        foreach (var field in orderedFields)
            field.VisibleIndex = index++;
    }

    private void NormalizeGroupOrders()
    {
        if (_bindingSource is null)
            return;

        var groupedFields = _bindingSource.Fields
            .Where(field => field.GroupOrder >= 0)
            .OrderBy(field => field.GroupOrder)
            .ThenBy(field => field.Header)
            .ToList();

        for (var index = 0; index < groupedFields.Count; index++)
            groupedFields[index].GroupOrder = index;
    }

    private void RaiseGroupingProperties()
    {
        OnPropertyChanged(nameof(HasGroupedFields));
        OnPropertyChanged(nameof(CanRemoveSelectedGrouping));
        OnPropertyChanged(nameof(SummaryText));
    }

    private bool IsFieldMatch(BindingFieldModel field, string? search)
    {
        if (string.IsNullOrWhiteSpace(search))
            return true;

        return Contains(field.Header, search)
            || Contains(field.Path, search)
            || Contains(field.SampleValue, search);
    }

    private static bool Contains(string? value, string search)
    {
        return value?.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private string CreateUniquePath(string candidate)
    {
        if (_bindingSource is null)
            return candidate;

        var usedPaths = _bindingSource.Fields
            .Select(field => field.Path)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!usedPaths.Contains(candidate))
            return candidate;

        var suffix = 2;
        while (usedPaths.Contains($"{candidate}{suffix}"))
            suffix++;

        return $"{candidate}{suffix}";
    }

    private string CreateUniqueHeader(string candidate)
    {
        if (_bindingSource is null)
            return candidate;

        var usedHeaders = _bindingSource.Fields
            .Select(field => field.Header)
            .Where(header => !string.IsNullOrWhiteSpace(header))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!usedHeaders.Contains(candidate))
            return candidate;

        var suffix = 2;
        while (usedHeaders.Contains($"{candidate} {suffix}"))
            suffix++;

        return $"{candidate} {suffix}";
    }

    private static BindingSourceModel CreateManualBindingSource(DesignControlModel dataGrid, IEnumerable<BindingSourceModel> existingSources)
    {
        var gridName = string.IsNullOrWhiteSpace(dataGrid.Name) ? "DataGrid" : dataGrid.Name.Trim();
        var sourceName = CreateUniqueName($"{gridName}Source", existingSources.Select(source => source.Name));
        var path = CreateUniqueName($"{gridName}Items", existingSources.Select(source => source.Path));
        var source = new BindingSourceModel
        {
            Name = sourceName,
            Path = path,
            ItemTypeName = SanitizeIdentifier($"{gridName}Row", "DataGridRow"),
            Description = "Manual DataGrid columns created from Column Editor.",
            SourceKind = "Manual"
        };

        source.Fields.Add(new BindingFieldModel
        {
            Header = "Id",
            Path = "Id",
            SampleValue = "1",
            Width = "80",
            TypeName = "int",
            VisibleIndex = 0
        });
        source.Fields.Add(new BindingFieldModel
        {
            Header = "Name",
            Path = "Name",
            SampleValue = "Sample",
            Width = "2*",
            TypeName = "string",
            VisibleIndex = 1
        });
        source.Fields.Add(new BindingFieldModel
        {
            Header = "IsActive",
            Path = "IsActive",
            SampleValue = "true",
            Width = "*",
            TypeName = "bool",
            VisibleIndex = 2
        });

        return source;
    }

    private static string CreateUniqueName(string baseName, IEnumerable<string> existingNames)
    {
        var used = existingNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(baseName))
            return baseName;

        var index = 2;
        while (used.Contains($"{baseName}{index}"))
            index++;

        return $"{baseName}{index}";
    }

    private static string SanitizeIdentifier(string value, string fallback)
    {
        var text = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        var chars = text.Where(char.IsLetterOrDigit).ToArray();
        var result = chars.Length == 0 ? fallback : new string(chars);
        return char.IsDigit(result[0]) ? fallback : result;
    }

    private static string ControlDisplayName(DesignControlModel control)
    {
        return string.IsNullOrWhiteSpace(control.Name) ? control.Type : control.Name;
    }

    private static bool AreFieldsEquivalent(BindingFieldModel left, BindingFieldModel right)
    {
        return string.Equals(left.Header, right.Header, StringComparison.Ordinal)
            && string.Equals(left.Path, right.Path, StringComparison.Ordinal)
            && string.Equals(left.SampleValue, right.SampleValue, StringComparison.Ordinal)
            && string.Equals(left.Width, right.Width, StringComparison.Ordinal)
            && string.Equals(left.TypeName, right.TypeName, StringComparison.Ordinal)
            && left.IsVisible == right.IsVisible
            && left.AllowResize == right.AllowResize
            && left.AllowSort == right.AllowSort
            && left.VisibleIndex == right.VisibleIndex
            && string.Equals(left.TextWrapping, right.TextWrapping, StringComparison.Ordinal)
            && string.Equals(left.TextTrimming, right.TextTrimming, StringComparison.Ordinal);
    }

    private static bool HasColumnOrderChanged(IReadOnlyList<BindingFieldModel> previous, IEnumerable<BindingFieldModel> next)
    {
        var previousOrder = previous
            .OrderBy(field => field.VisibleIndex < 0 ? int.MaxValue : field.VisibleIndex)
            .Select(field => field.Path)
            .ToList();
        var nextOrder = next
            .OrderBy(field => field.VisibleIndex < 0 ? int.MaxValue : field.VisibleIndex)
            .Select(field => field.Path)
            .ToList();
        return !previousOrder.SequenceEqual(nextOrder, StringComparer.OrdinalIgnoreCase);
    }
}

public sealed partial class DataGridColumnEditorFieldItem : ObservableObject, IDisposable
{
    public DataGridColumnEditorFieldItem(BindingFieldModel field)
    {
        Field = field;
        Field.PropertyChanged += Field_PropertyChanged;
    }

    public BindingFieldModel Field { get; }

    public string Title => string.IsNullOrWhiteSpace(Field.Header) ? Field.Path : Field.Header;

    public string Subtitle => string.IsNullOrWhiteSpace(Field.Path) ? "Path не задан" : Field.Path;

    public bool IsHidden => !Field.IsVisible;

    public bool IsSorted => !string.Equals(Field.SortDirection, BindingFieldModel.SortDirectionNone, StringComparison.OrdinalIgnoreCase);

    public bool IsGrouped => Field.GroupOrder >= 0;

    public bool HasSummary => BindingFieldModel.NormalizeSummaryType(Field.SummaryType) != BindingFieldModel.SummaryTypeNone;

    public string VisibleIndexText => Field.VisibleIndex >= 0 ? $"#{Field.VisibleIndex + 1}" : string.Empty;

    public void Dispose()
    {
        Field.PropertyChanged -= Field_PropertyChanged;
    }

    private void Field_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(IsHidden));
        OnPropertyChanged(nameof(IsSorted));
        OnPropertyChanged(nameof(IsGrouped));
        OnPropertyChanged(nameof(HasSummary));
        OnPropertyChanged(nameof(VisibleIndexText));
    }
}
