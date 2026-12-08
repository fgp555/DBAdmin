using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DBAdmin;

public partial class MainWindow
{
    private sealed class ExplorerConnection(DatabaseSession session, SshTunnel? tunnel, ConnectionProfile profile, string endpoint)
    {
        public DatabaseSession Session { get; } = session;
        public SshTunnel? Tunnel { get; } = tunnel;
        public ConnectionProfile Profile { get; } = profile;
        public string Endpoint { get; } = endpoint;
        public TreeViewItem? Root { get; set; }
        public string Scope { get; set; } = "";
        public string[] Scopes { get; set; } = [];
        public SemaphoreSlim TableCountGate { get; } = new(1);
        public CancellationTokenSource TableCounts { get; set; } = new();
        public ObservableCollection<WorkspaceDocument> Documents { get; } = [];
        public WorkspaceDocument? SelectedDocument { get; set; }
        public List<(DatabaseObject? Object, string Sql)> History { get; } = [];
        public Dictionary<(string?[] Row, int Column), (CellUpdate Change, string? Value)> Pending { get; } = [];
    }

    private readonly List<ExplorerConnection> connections = [];
    private readonly List<TreeViewItem> savedConnectionNodes = [];
    private ExplorerConnection? activeConnection;
    private ExplorerConnection? createTarget;
    private bool restoringConnection;

    private static ExplorerConnection? GetConnection(TreeViewItem node)
    {
        for (TreeViewItem? parent = node; parent is not null;
             parent = ItemsControl.ItemsControlFromItemContainer(parent) as TreeViewItem)
            if (parent.Tag is ExplorerConnection connection)
                return connection;
        return null;
    }

    private bool ActivateNodeConnection(TreeViewItem node)
    {
        if (GetConnection(node) is not { } connection || !connections.Contains(connection) || busy)
            return false;
        SwitchConnection(connection);
        return true;
    }

    private void SwitchConnection(ExplorerConnection? next)
    {
        if (ReferenceEquals(activeConnection, next))
            return;

        CloseCellEditor();
        if (activeConnection is { } previous)
        {
            SaveSelectedDocument();
            previous.SelectedDocument = selectedDocument;
            previous.Scope = activeDatabase;
            if (previous.Root is { } oldRoot)
                oldRoot.FontWeight = FontWeights.Normal;
        }

        activeConnection = next;
        activeDatabase = next?.Scope ?? "";
        if (next?.Root is { } root)
            root.FontWeight = FontWeights.SemiBold;
        selectedDocument = null;
        lastSql = null;
        browsedObject = null;
        SetResult(null);

        restoringConnection = true;
        changingDocument = true;
        changingScope = true;
        try
        {
            ScopePicker.ItemsSource = next?.Scopes;
            WorkspaceTabs.ItemsSource = documents;
            WorkspaceTabs.SelectedItem = null;
        }
        finally
        {
            changingScope = false;
            changingDocument = false;
        }

        try
        {
            if (documents.Count == 0)
                documents.Add(new WorkspaceDocument($"Query {++queryNumber}"));
            WorkspaceTabs.SelectedItem = next?.SelectedDocument is { } selected && documents.Contains(selected) ? selected : documents[0];
            ApplyConnectionState();
            UpdateScopeHighlight();
        }
        finally { restoringConnection = false; }
    }

    private ImageSource EngineLogo(string engine) => (ImageSource)FindResource(engine switch
    {
        "PostgreSQL" => "PostgreSqlLogo",
        "MariaDB" => "MariaDbLogo",
        "SQLite" => "SqliteLogo",
        "SQL Server" => "SqlServerLogo",
        _ => "MySqlLogo"
    });

    private DockPanel ConnectionLabel(string engine, string label, bool connected)
    {
        var icon = new Image { Style = (Style)FindResource("DatabaseLogo"), Source = EngineLogo(engine) };
        var status = new System.Windows.Shapes.Ellipse
        {
            Width = 6, Height = 6, Fill = connected ? Brushes.LightGreen : Brushes.Gray,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0),
            ToolTip = connected ? "Connected" : null
        };
        var text = new TextBlock
        {
            Text = label, ToolTip = label, MaxWidth = 170, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        };
        var header = new DockPanel { ToolTip = $"{engine} · {label}" };
        header.Children.Add(new Border { Style = (Style)FindResource("DatabaseLogoBadge"), Child = icon });
        header.Children.Add(status);
        header.Children.Add(text);
        System.Windows.Automation.AutomationProperties.SetName(header, $"{engine} · {label}");
        return header;
    }
}
