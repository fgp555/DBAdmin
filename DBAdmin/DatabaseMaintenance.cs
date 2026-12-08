using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace DBAdmin;

public partial class MainWindow
{
    private void AddDatabaseMaintenance(TreeViewItem node, DatabaseSession database)
    {
        AddMenuAction(node.ContextMenu, "Truncate all tables…", "\uE74C",
            async (_, _) => await MaintainDatabaseAsync(node, "truncate"));
        if (node.Tag is DatabaseRoot)
            AddMenuAction(node.ContextMenu, "Drop database…", "\uE74D",
                async (_, _) => await MaintainDatabaseAsync(node, "drop"));

        if (database.Provider == "SQL Server" || (database.Provider == "PostgreSQL" && node.Tag is not DatabaseRoot))
            return;

        AddMenuAction(node.ContextMenu, "Create backup…", "\uE74E",
            async (_, _) => await MaintainDatabaseAsync(node, "backup"));
        AddMenuAction(node.ContextMenu, "Restore backup…", "\uE777",
            async (_, _) => await MaintainDatabaseAsync(node, "restore"));
    }

    private async Task MaintainDatabaseAsync(TreeViewItem node, string operation)
    {
        if (!ActivateNodeConnection(node) || activeConnection is not { } connection)
            return;
        var database = connection.Session;
        var wholeCatalog = node.Tag is DatabaseRoot;
        var name = NodeLabel(node);
        var destructive = operation != "backup";
        var target = database.Provider == "PostgreSQL" && !wholeCatalog ? $"{database.Database}/{name}" : name;
        if (destructive && systemScopes.Contains(name) && !(wholeCatalog && name == "postgres" && operation == "restore"))
        {
            Status.Text = "This operation is disabled for system databases and schemas.";
            return;
        }

        string? file = null;
        if (operation is "backup" or "restore")
        {
            if (connection.Profile.Raw && database.Provider != "SQLite")
            {
                Status.Text = "Use a profile with a server, port, and username to create or restore a backup.";
                return;
            }

            var (extension, filter) = database.Provider switch
            {
                "PostgreSQL" => (".dump", "PostgreSQL backup (*.dump)|*.dump"),
                "SQLite" => (".sqlite", "SQLite database (*.sqlite;*.db;*.sqlite3)|*.sqlite;*.db;*.sqlite3"),
                _ => (".sql", "SQL backup (*.sql)|*.sql")
            };
            FileDialog dialog = operation == "backup"
                ? new SaveFileDialog { DefaultExt = extension, Filter = filter, FileName = "backup" + extension }
                : new OpenFileDialog { Filter = filter };
            if (dialog.ShowDialog(this) != true)
                return;
            file = dialog.FileName;
        }

        if (destructive)
        {
            var warning = operation switch
            {
                "drop" => "This permanently deletes the database structure and data.",
                "truncate" when database.Provider == "MySQL" => "This deletes the data. In MySQL and MariaDB, truncation may be partial if a table fails.",
                "truncate" => "This deletes all table data and keeps the table structure.",
                _ => "The backup may replace existing objects and data. Use a trusted file."
            };
            var confirmation = WorkspaceDialogs.AskForName(this, $"Confirm {operation} · {target} · {connection.Endpoint}",
                warning, name);
            if (confirmation is null)
                return;
            if (!string.Equals(confirmation, name, StringComparison.Ordinal))
            {
                Status.Text = "The name does not match. The operation was canceled.";
                return;
            }
            if (!CanReplaceResults())
                return;
        }

        await PerformAsync(async () =>
        {
            string message;
            try
            {
                switch (operation)
                {
                    case "drop":
                        await database.DropCatalogAsync(name);
                        message = $"Dropped database {name}.";
                        break;
                    case "truncate":
                        if (wholeCatalog && database.Database != name)
                            await database.SwitchCatalogAsync(name);
                        var count = await database.ClearTablesAsync(name, wholeCatalog);
                        message = $"Tables truncated in {target}: {count}.";
                        break;
                    default:
                        var restore = operation == "restore";
                        if (database.Provider == "SQLite")
                            await database.TransferSqliteBackupAsync(file!, restore);
                        else
                            await DatabaseBackup.RunAsync(connection.Profile, ConnectionProfiles.Read(connection.Profile),
                                connection.Tunnel?.Port, name, file!, restore);
                        message = restore ? $"Restored the backup to {target}." : $"Created a backup for {target}.";
                        break;
                }
            }
            finally
            {
                if (destructive && database.IsOpen)
                {
                    SetResult(null);
                    lastSql = null;
                    browsedObject = null;
                    foreach (var document in documents)
                    {
                        document.Result = null;
                        document.Editable = null;
                        document.Sql = null;
                        document.Preview = null;
                    }
                    foreach (var document in documents.Where(item => item.Table is not null).ToArray())
                        documents.Remove(document);
                    if (documents.Count == 0)
                        OpenQueryTab();
                    activeDatabase = await database.ReadActiveDatabaseAsync();
                    ApplyConnectionState();
                    await LoadDatabasesAsync(database);
                }
            }
            Status.Text = message;
        }, $"Operation in progress · {target}…");
    }
}
