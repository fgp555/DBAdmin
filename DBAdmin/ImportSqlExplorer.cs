using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace DBAdmin;

public partial class MainWindow
{
    private static bool CanImportSql(ExplorerConnection connection) =>
        connection.Profile.Engine is "MySQL" or "MariaDB" && !connection.Profile.Raw;

    private static string? DroppedSqlFile(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files &&
        string.Equals(Path.GetExtension(files[0]), ".sql", StringComparison.OrdinalIgnoreCase) ? files[0] : null;

    private void SqlFileDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;
        e.Effects = !busy && DroppedSqlFile(e) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void SqlFileDropped(object sender, DragEventArgs e)
    {
        if (DroppedSqlFile(e) is not { } file)
            return;
        e.Handled = true;
        await ImportSqlAsync(preferred: activeConnection, file);
    }

    private async Task ImportSqlAsync(ExplorerConnection? preferred, string? file = null)
    {
        if (busy || closeRequested)
            return;
        var available = connections.Where(CanImportSql).ToArray();
        if (available.Length == 0)
        {
            Status.Text = "Connect to MySQL or MariaDB using a profile with a server, port, and username to import SQL.";
            return;
        }

        if (file is null)
        {
            var picker = new OpenFileDialog { Filter = "SQL files (*.sql)|*.sql", CheckFileExists = true };
            if (picker.ShowDialog(this) != true)
                return;
            file = picker.FileName;
        }

        var inspected = false;
        await PerformAsync(async () =>
        {
            if (await Task.Run(() => SqlDumpImport.HasDatabaseDirectivesAsync(file)))
            {
                Status.Text = "The file contains USE or database-level statements. Export a single database's structure and data without those statements.";
                WorkspaceDialogs.ShowMessage(this, Status.Text, "Import SQL file", MessageBoxButton.OK);
                return;
            }
            inspected = true;
        }, "Checking the SQL file…");
        if (!inspected || closeRequested)
            return;

        var labels = available.Select(connection => connection.Profile.Name.Contains(connection.Endpoint, StringComparison.OrdinalIgnoreCase)
            ? connection.Profile.Name : $"{connection.Profile.Label} · {connection.Endpoint}").ToArray();
        var selected = Math.Max(0, Array.IndexOf(available, preferred));
        if (WorkspaceDialogs.ImportSql(this, file, labels, selected, SqlDumpImport.SuggestName(file)) is not { } target)
            return;

        var connection = available[target.Connection];
        var database = connection.Session;
        var imported = false;
        await PerformAsync(async () =>
        {
            try
            {
                await SqlDumpImport.RunAsync(database, connection.Profile, connection.Tunnel?.Port, target.Database, file);
                imported = true;
            }
            finally
            {
                if (database.IsOpen)
                    await LoadDatabasesAsync(database);
            }
        }, $"Importing {target.Database}…");
        if (!imported || closeRequested || !connections.Contains(connection))
            return;

        ExplorerFilter.Clear();
        connection.Root!.IsExpanded = true;
        if (Descendants(connection.Root.Items).FirstOrDefault(node => node.Tag as string == target.Database) is { } scope)
        {
            scope.IsSelected = true;
            scope.BringIntoView();
            await RefreshScopeAsync(scope);
        }
        Status.Text = $"Import complete · {target.Database}.";
    }
}
