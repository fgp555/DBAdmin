using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DBAdmin;

internal sealed class WorkspaceDocument(string title, DatabaseObject? table = null) : ObservableObject
{
    public string Title { get; } = title;
    public DatabaseObject? Table { get; } = table;
    public string Draft { get; set; } = "";
    public string Section { get; set; } = "Data";
    public QueryResult? Result { get; set; }
    public EditableTable? Editable { get; set; }
    public string? Sql { get; set; }
    public DatabaseObject? Preview { get; set; }
}

public partial class MainWindow
{
    private readonly ObservableCollection<WorkspaceDocument> disconnectedDocuments = [];
    private ObservableCollection<WorkspaceDocument> documents => activeConnection?.Documents ?? disconnectedDocuments;
    private WorkspaceDocument? selectedDocument;
    private bool changingDocument;
    private bool changingScope;
    private int queryNumber;

    private void InitializeTabs()
    {
        WorkspaceTabs.ItemsSource = documents;
        OpenQueryTab();
    }

    private void OpenQueryTab()
    {
        if (!CanReplaceResults())
            return;
        var tab = new WorkspaceDocument($"Query {++queryNumber}");
        documents.Add(tab);
        WorkspaceTabs.SelectedItem = tab;
        Sql.Focus();
    }

    private void NewQueryTabClicked(object sender, RoutedEventArgs e) => OpenQueryTab();

    private void CloseWorkspaceTab(object sender, RoutedEventArgs e)
    {
        if (busy || sender is not Button { DataContext: WorkspaceDocument tab } || !documents.Contains(tab) ||
            (ReferenceEquals(tab, selectedDocument) && !CanReplaceResults()))
            return;
        documents.Remove(tab);
        if (documents.Count == 0)
            OpenQueryTab();
        else if (WorkspaceTabs.SelectedItem is null)
            WorkspaceTabs.SelectedIndex = 0;
    }

    private async void WorkspaceTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (changingDocument || !ReferenceEquals(e.Source, WorkspaceTabs) ||
            WorkspaceTabs.SelectedItem is not WorkspaceDocument next)
            return;
        if (!restoringConnection && !CanReplaceResults())
        {
            changingDocument = true;
            WorkspaceTabs.SelectedItem = selectedDocument;
            changingDocument = false;
            return;
        }

        SaveSelectedDocument();

        selectedDocument = next;
        var isQuery = next.Table is null;
        SqlEditorPanel.Visibility = SqlSplitter.Visibility = isQuery ? Visibility.Visible : Visibility.Collapsed;
        SqlEditorRow.MinHeight = isQuery ? 85 : 0;
        SqlEditorRow.Height = new GridLength(isQuery ? 155 : 0);
        ObjectActions.Visibility = isQuery ? Visibility.Collapsed : Visibility.Visible;
        ManagerActions.Visibility = MockActions.Visibility = DiagramPanel.Visibility = Visibility.Collapsed;
        ResultPane.Visibility = Visibility.Visible;
        if (isQuery)
            Sql.Text = next.Draft;

        lastSql = next.Sql;
        browsedObject = next.Preview;
        SetResult(next.Result, next.Editable);
        if (next.Table is not null)
        {
            changingDocument = true;
            ObjectSections.SelectedItem = ObjectSections.Items.OfType<TabItem>().First(item => (string)item.Tag == next.Section);
            changingDocument = false;
            if (next.Section != "Data")
                await ShowSectionAsync(next.Section);
        }
    }

    private void SaveSelectedDocument()
    {
        if (selectedDocument is { } previous)
        {
            if (previous.Table is null)
                previous.Draft = Sql.Text;
            previous.Result = lastResult;
            previous.Editable = editableTable;
            previous.Sql = lastSql;
            previous.Preview = browsedObject;
        }
    }

    private async Task OpenTableTabAsync(DatabaseObject item, string section = "Data", bool refresh = false)
    {
        if (busy || session is null || !CanReplaceResults())
            return;
        var tab = documents.FirstOrDefault(document => document.Table == item);
        if (tab is null)
        {
            tab = new WorkspaceDocument(item.Name, item);
            documents.Add(tab);
        }

        if (!ReferenceEquals(tab, selectedDocument))
            tab.Section = section;
        WorkspaceTabs.SelectedItem = tab;
        var target = ObjectSections.Items.OfType<TabItem>().First(entry => (string)entry.Tag == section);
        if (ObjectSections.SelectedItem != target)
            ObjectSections.SelectedItem = target;
        else if (tab.Result is null || refresh)
            await ShowSectionAsync(section, force: true);
    }

    private async void ObjectSectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (changingDocument || !ReferenceEquals(e.Source, ObjectSections) ||
            ObjectSections.SelectedItem is not TabItem { Tag: string section } || selectedDocument?.Table is null)
            return;
        if (!CanReplaceResults())
        {
            changingDocument = true;
            ObjectSections.SelectedItem = ObjectSections.Items.OfType<TabItem>().First(item => (string)item.Tag == selectedDocument.Section);
            changingDocument = false;
            return;
        }
        await ShowSectionAsync(section, force: true);
    }

    private async Task ShowSectionAsync(string section, bool force = false)
    {
        if (selectedDocument is not { Table: { } item } tab || session is not { } current || busy)
            return;

        tab.Section = section;
        ManagerActions.Visibility = section == "Manager" && !item.IsView ? Visibility.Visible : Visibility.Collapsed;
        MockActions.Visibility = section == "Mock" && !item.IsView ? Visibility.Visible : Visibility.Collapsed;
        DiagramPanel.Visibility = section == "ER" ? Visibility.Visible : Visibility.Collapsed;
        ResultPane.Visibility = section is "ER" or "Mock" ? Visibility.Collapsed : Visibility.Visible;
        if (section == "Data")
        {
            if (force || tab.Result is null)
            {
                var sql = current.Provider == "SQL Server" ? $"SELECT TOP (10001) * FROM {current.Qualified(item)}" :
                    $"SELECT * FROM {current.Qualified(item)} LIMIT 10001";
                await ExecuteAsync(current, sql, $"{item.Schema}.{item.Name}", item);
            }
        }
        else if (section != "Mock")
        {
            await PerformAsync(async () =>
            {
                var data = section switch
                {
                    "Properties" => await ObjectMetadata.PropertiesAsync(current, item),
                    "ER" => await ObjectMetadata.ForeignKeysAsync(current, item),
                    _ => await ObjectMetadata.ColumnsAsync(current, item)
                };
                if (section == "ER")
                    DrawRelationships(item, data);
                else
                    SetResult(new QueryResult([data], -1, TimeSpan.Zero, false));
            }, "Reading structure…");
        }
    }

    private void DrawRelationships(DatabaseObject item, ResultSet foreign)
    {
        Diagram.Children.Clear();
        var rows = foreign.Rows.GroupBy(row => (Schema: row[2], Table: row[3])).ToArray();
        Diagram.Height = Math.Max(200, rows.Length * 95 + 80);
        AddEntity(item.Name, rows.Length == 0 ? "No foreign keys" :
            string.Join("\n", foreign.Rows.Select(row => row[1]).Distinct()), 22, 35);
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var y = 25 + i * 95;
            Diagram.Children.Add(new Line
            {
                X1 = 236, X2 = 358, Y1 = 65, Y2 = y + 28, Stroke = Brushes.DeepSkyBlue, StrokeThickness = 1.5
            });
            AddEntity($"{row.Key.Schema}.{row.Key.Table}", string.Join("\n", row.Select(c => $"{c[1]} → {c[4]}")), 358, y);
        }
    }

    private void AddEntity(string title, string description, double x, double y)
    {
        var panel = new StackPanel { Margin = new Thickness(10) };
        panel.Children.Add(new TextBlock { Text = title, Foreground = Brushes.LightSkyBlue, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = description, Foreground = Brushes.WhiteSmoke, TextWrapping = TextWrapping.Wrap });
        var box = new Border { Width = 214, MinHeight = 58, Child = panel, Background = Brushes.DarkSlateGray, CornerRadius = new CornerRadius(4) };
        Canvas.SetLeft(box, x);
        Canvas.SetTop(box, y);
        Diagram.Children.Add(box);
    }

    private async void QueryScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (changingScope || busy || session is not { } current || ScopePicker.SelectedItem is not string scope || scope == activeDatabase)
            return;

        await PerformAsync(async () =>
        {
            await current.UseDatabaseAsync(scope);
            activeDatabase = await current.ReadActiveDatabaseAsync();
            ApplyConnectionState();
            UpdateScopeHighlight();
        }, "Switching context…");
    }

    private void SynchronizeScope()
    {
        changingScope = true;
        ScopePicker.SelectedItem = activeDatabase;
        changingScope = false;
    }

    private void FormatQuery(object sender, RoutedEventArgs e)
    {
        // Keep literals, comments and quoted identifiers intact. Only replace existing whitespace before clauses.
        const string pattern = """(?is)(--[^\r\n]*|/\*.*?\*/|\$\w*\$.*?\$\w*\$|'(?:''|\\.|[^'])*'|"(?:""|[^"])*"|`(?:``|[^`])*`|\[(?:\]\]|[^\]])*\])|[ \t]+(?=(?:FROM|WHERE|INNER\s+JOIN|LEFT\s+JOIN|GROUP\s+BY|ORDER\s+BY|HAVING|LIMIT|OFFSET)\b)""";
        var original = Sql.SelectionLength > 0 ? Sql.SelectedText : Sql.Text;
        var formatted = Regex.Replace(original, pattern, match => match.Groups[1].Success ? match.Value : Environment.NewLine);
        if (Sql.SelectionLength > 0)
            Sql.SelectedText = formatted;
        else
            Sql.Text = formatted;
    }

    private void ShowQueryHistory(object sender, RoutedEventArgs e)
    {
        var table = selectedDocument?.Table;
        var entries = history.Where(entry => table is null || entry.Object == table)
            .Select(entry => entry.Sql).Reverse().ToArray();
        WorkspaceDialogs.ShowText(this, table is null ? "SQL history" : $"History for {table.Name}",
            entries.Length == 0 ? "No queries in this session." : string.Join("\n\n", entries));
    }

    private async void ShowActiveDdl(object sender, RoutedEventArgs e)
    {
        if (selectedDocument?.Table is { } table)
            await ShowDdlAsync(table);
    }

    private async Task ShowDdlAsync(DatabaseObject item)
    {
        if (session is not { } current || busy)
            return;
        string? ddl = null;
        await PerformAsync(async () => ddl = await ObjectMetadata.DdlAsync(current, item), "Reading DDL…");
        if (ddl is not null)
            WorkspaceDialogs.ShowText(this, $"DDL · {item.Name}", ddl);
    }

    private async void ViewIndexes(object sender, RoutedEventArgs e)
    {
        if (session is not { } current || selectedDocument?.Table is not { } item || busy)
            return;
        await PerformAsync(async () =>
        {
            var data = await ObjectMetadata.IndexesAsync(current, item);
            SetResult(new QueryResult([data], -1, TimeSpan.Zero, false));
        }, "Reading indexes…");
    }

    private async void GenerateMock(object sender, RoutedEventArgs e)
    {
        if (session is not { } current || selectedDocument?.Table is not { IsView: false } table ||
            busy || !int.TryParse(MockCount.Text, out var count) || count is < 1 or > 1000)
        {
            Status.Text = "Enter a test row count between 1 and 1,000.";
            return;
        }
        if (WorkspaceDialogs.ShowMessage(this, $"Insert {count} test rows into {table.Name}?", "Generate data",
                MessageBoxButton.YesNo, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        await PerformAsync(async () =>
        {
            var columns = (await current.ReadTableColumnsAsync(table, default))
                .Where(column => column.IsEditable && (!column.IsPrimaryKey || MockKeys.IsChecked == true)).ToArray();
            await current.InTransactionAsync(async () =>
            {
                for (var row = 0; row < count; row++)
                {
                    var values = columns.Select(column => MockValue(column, row)).ToArray();
                    await current.InsertRowAsync(table, columns, values);
                }
            });
            Status.Text = $"Inserted {count} test rows.";
        }, "Generating data…");
    }

    private static string? MockValue(TableColumn column, int index)
    {
        var type = column.StoreType.ToLowerInvariant();
        if (type.Contains("int") || type is "numeric" or "decimal" or "float" or "double" or "float4" or "float8")
            return (column.IsPrimaryKey ? Random.Shared.Next(1, 120) : index % 100 + 1).ToString(CultureInfo.InvariantCulture);
        if (type is "date") return "2026-01-01";
        if (type is "time") return "12:00:00";
        if (type is "timestamp" or "datetime") return "2026-01-01 12:00:00";
        if (type is "bool") return "false";
        if (type is "json" or "jsonb") return "{\"mock\":true}";
        if (type is "uuid") return Guid.NewGuid().ToString();
        if (type is "enum" or "set" or "year") return null;
        return $"p{index + 1}";
    }

    private async Task RenameObjectAsync(DatabaseObject item)
    {
        if (session is not { } current || busy || !CanReplaceResults())
            return;
        var value = WorkspaceDialogs.Ask(this, $"Rename {item.Name}", "New name")?[0]?.Trim();
        if (string.IsNullOrEmpty(value))
            return;
        var old = current.Qualified(item);
        var name = current.Identifier(value);
        var sql = current.Provider switch
        {
            "MySQL" => $"RENAME TABLE {old} TO {current.Identifier(item.Schema)}.{name}",
            "SQL Server" => $"EXEC sys.sp_rename {SqlLiteral(old)}, {SqlLiteral(value)}",
            _ => $"ALTER {(item.IsView ? "VIEW" : "TABLE")} {old} RENAME TO {name}"
        };
        await PerformAsync(async () =>
        {
            await current.ExecuteAsync(sql, default);
            RemoveObjectTab(item);
            await LoadDatabasesAsync(current);
            Status.Text = $"Renamed {item.Name}.";
        }, "Renaming object…");
    }

    private async Task DeleteObjectAsync(DatabaseObject item)
    {
        if (session is not { } current || busy || !CanReplaceResults() ||
            WorkspaceDialogs.ShowMessage(this, $"Drop {current.Qualified(item)}?", "Drop object", MessageBoxButton.YesNo, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await PerformAsync(async () =>
        {
            await current.ExecuteAsync($"DROP {(item.IsView ? "VIEW" : "TABLE")} {current.Qualified(item)}", default);
            RemoveObjectTab(item);
            await LoadDatabasesAsync(current);
            Status.Text = $"Dropped {item.Name}.";
        }, "Dropping object…");
    }

    private void RemoveObjectTab(DatabaseObject item)
    {
        if (documents.FirstOrDefault(document => document.Table == item) is { } tab)
            documents.Remove(tab);
        if (documents.Count == 0)
            OpenQueryTab();
    }

    private static string SqlLiteral(string value) => "N'" + value.Replace("'", "''") + "'";

    private async void ManageObject(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action } || selectedDocument?.Table is not { IsView: false } item ||
            session is not { } current || busy)
            return;
        var labels = action switch
        {
            "AddColumn" or "EditColumn" => new[] { "Column", "SQL type (for example, varchar(100))" },
            "AddIndex" => ["Index name", "Comma-separated columns"],
            "RenameIndex" => ["Index", "New name"],
            _ => ["Name"]
        };
        var input = WorkspaceDialogs.Ask(this, "Manage structure", labels)?.Select(value => value!.Trim()).ToArray();
        if (input is null || input.Any(string.IsNullOrWhiteSpace))
            return;
        if ((action is "DropColumn" or "DropIndex") && WorkspaceDialogs.ShowMessage(this, $"Drop {input[0]} from {item.Name}?",
            "Confirm change", MessageBoxButton.YesNo, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        var name = current.Identifier(input[0]);
        var table = current.Qualified(item);
        var provider = current.Provider;
        var type = input.ElementAtOrDefault(1) ?? "";
        if ((action is "AddColumn" or "EditColumn") && !Regex.IsMatch(type,
            @"^[A-Za-z][A-Za-z0-9_]*(?:\s+(?:precision|varying|unsigned))?(?:\(\d+(?:\s*,\s*\d+)?\)|\(max\))?$", RegexOptions.IgnoreCase))
        {
            Status.Text = "Enter a valid SQL type without constraints or additional statements.";
            return;
        }
        var schemaIndex = $"{current.Identifier(item.Schema)}.{name}";
        var newName = current.Identifier(type);
        var sql = action switch
        {
            "AddColumn" => $"ALTER TABLE {table} ADD {(provider == "SQL Server" ? "" : "COLUMN ")}{name} {type}",
            "EditColumn" when provider == "MySQL" => $"ALTER TABLE {table} MODIFY COLUMN {name} {type}",
            "EditColumn" when provider == "PostgreSQL" => $"ALTER TABLE {table} ALTER COLUMN {name} TYPE {type}",
            "EditColumn" when provider == "SQL Server" => $"ALTER TABLE {table} ALTER COLUMN {name} {type}",
            "DropColumn" => $"ALTER TABLE {table} DROP COLUMN {name}",
            "AddIndex" when provider == "SQLite" => $"CREATE INDEX {schemaIndex} ON {current.Identifier(item.Name)} ({string.Join(", ", type.Split(',').Select(column => current.Identifier(column.Trim())))})",
            "AddIndex" => $"CREATE INDEX {name} ON {table} ({string.Join(", ", type.Split(',').Select(column => current.Identifier(column.Trim())))})",
            "DropIndex" when provider is "MySQL" or "SQL Server" => $"DROP INDEX {name} ON {table}",
            "DropIndex" => $"DROP INDEX {schemaIndex}",
            "RenameIndex" when provider == "MySQL" => $"ALTER TABLE {table} RENAME INDEX {name} TO {newName}",
            "RenameIndex" when provider == "SQL Server" => $"EXEC sys.sp_rename {SqlLiteral(table + "." + name)}, {SqlLiteral(type)}, N'INDEX'",
            "RenameIndex" when provider == "PostgreSQL" => $"ALTER INDEX {schemaIndex} RENAME TO {newName}",
            _ => ""
        };
        if (sql.Length == 0)
        {
            Status.Text = "This database engine does not support this change directly.";
            return;
        }
        await PerformAsync(async () =>
        {
            await current.ExecuteAsync(sql, default);
            Status.Text = "Structure updated.";
        }, "Updating structure…");
        if (action.Contains("Index", StringComparison.Ordinal))
            ViewIndexes(sender, e);
        else
            await ShowSectionAsync("Manager", force: true);
    }
}
