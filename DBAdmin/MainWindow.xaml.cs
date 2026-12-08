using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;

namespace DBAdmin;

public partial class MainWindow : Window
{
    private DatabaseSession? session => activeConnection?.Session;
    private readonly ConnectionProfiles profiles;
    private CancellationTokenSource? queryCancellation;
    private QueryResult? lastResult;
    private readonly ResultGridViewModel gridModel = new();
    private readonly Dictionary<(string?[] Row, int Column), (CellUpdate Change, string? Value)> disconnectedEdits = [];
    private Dictionary<(string?[] Row, int Column), (CellUpdate Change, string? Value)> pending => activeConnection?.Pending ?? disconnectedEdits;
    private string? lastSql;
    private DatabaseObject? browsedObject;
    private EditableTable? editableTable;
    private CellUpdate? cellUpdate;

    private sealed record CellUpdate(EditableTable Table, ResultSet Result, string?[] Row, int Index);
    private string endpoint => activeConnection?.Endpoint ?? "";
    private string engineName = "MySQL";
    private readonly HashSet<string> systemScopes = new(StringComparer.OrdinalIgnoreCase)
    {
        "information_schema", "mysql", "performance_schema", "sys", "master", "model", "msdb", "tempdb", "postgres"
    };
    private readonly List<(DatabaseObject? Object, string Sql)> disconnectedHistory = [];
    private List<(DatabaseObject? Object, string Sql)> history => activeConnection?.History ?? disconnectedHistory;
    private bool groupSystem = true;
    private sealed record MetadataBranch(DatabaseObject Object, string Kind);

    private sealed record DatabaseRoot(string Name);
    private string activeDatabase = "";
    private bool busy;
    private bool createCatalog;
    private bool closeRequested;
    private bool readyToClose;

    public MainWindow() : this(new ConnectionProfiles()) { }

    internal MainWindow(ConnectionProfiles profiles)
    {
        this.profiles = profiles;
        InitializeComponent();
        ConnectPanel.DataContext = profiles;
        InitializeTabs();
        ResultPane.DataContext = gridModel;
        Results.TargetUpdated += UpdateResultSortHeaders;
        BindingOperations.SetBinding(Results, ItemsControl.ItemsSourceProperty,
            new Binding(nameof(ResultGridViewModel.VisibleRows)) { NotifyOnTargetUpdated = true });
        try { profiles.Load(); }
        catch (Exception) { profiles.Banner = "Could not load saved profiles."; }
        LoadFavorites();
        if (profiles.Items.Count != 0)
        {
            ConnectPanel.Visibility = Visibility.Collapsed;
            Loaded += ReconnectOnStartup;
        }
        ShowSavedConnections();
        UpdateButtons();
    }

    private async void ReconnectOnStartup(object sender, RoutedEventArgs e)
    {
        Loaded -= ReconnectOnStartup;
        var saved = profiles.Items.ToArray();
        await PerformAsync(async () =>
        {
            var attempts = saved.Select(async profile =>
            {
                try
                {
                    var (database, tunnel) = await OpenConnectionAsync(profile, ConnectionProfiles.Read(profile));
                    return new ExplorerConnection(database, tunnel, profile, ConnectionAddress(profile, database));
                }
                catch (Exception) { return null; }
            });
            var opened = await Task.WhenAll(attempts);
            var failures = 0;
            foreach (var connection in opened.OfType<ExplorerConnection>())
            {
                if (closeRequested)
                {
                    try { await connection.Session.DisposeAsync(); }
                    finally { connection.Tunnel?.Dispose(); }
                    continue;
                }

                try
                {
                    connection.Scope = await connection.Session.ReadActiveDatabaseAsync();
                    connections.Add(connection);
                    AddServerRoot(connection);
                    await LoadDatabasesAsync(connection.Session);
                }
                catch (Exception)
                {
                    failures++;
                    await CloseSessionAsync(connection);
                }
            }

            if (closeRequested)
                return;

            var failed = opened.Count(connection => connection is null) + failures;
            SwitchConnection(connections.FirstOrDefault());
            ShowSavedConnections();
            Status.Text = failed == 0
                ? $"Restored connections: {connections.Count}."
                : $"Restored connections: {connections.Count} · Unavailable: {failed}.";
        }, "Restoring saved connections…");
    }

    private static string ConnectionAddress(ConnectionProfile profile, DatabaseSession database) =>
        profile.Engine == "SQLite" && !profile.Raw ? Path.GetFileName(profile.Database) :
        profile.Raw ? database.Database : $"{profile.Host}@{profile.Port}";

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        System.Windows.Interop.HwndSource.FromHwnd(handle)?.AddHook(MiddleDragWindowProc);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return;

        const int cornerPreferenceAttribute = 33;
        const int roundCorners = 2;
        var preference = roundCorners;
        if (DwmSetWindowAttribute(handle, cornerPreferenceAttribute, ref preference, sizeof(int)) >= 0)
        {
            var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
            // A small glass margin lets DWM own the outer shape instead of applying a WPF window region.
            chrome.GlassFrameThickness = new Thickness(1);
            chrome.CornerRadius = new CornerRadius(0);
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void ToggleWindowSize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    private void ShowConnection(object sender, RoutedEventArgs e)
    {
        ConnectPanel.Visibility = Visibility.Visible;
        Host.Focus();
    }

    private void EngineChanged(object sender, RoutedEventArgs e)
    {
        if (Host is null || PickSqliteFile is null || sender is not RadioButton engine)
            return;

        engineName = (string)engine.Tag;
        var postgres = engineName == "PostgreSQL";
        var sqlite = engineName == "SQLite";
        Port.Text = engineName switch { "SQL Server" => "1433", "PostgreSQL" => "5432", _ => "3306" };
        Username.Text = sqlite ? "" : postgres ? "postgres" : engineName == "SQL Server" ? "sa" : "root";
        Database.Text = postgres ? "postgres" : "";
        PickSqliteFile.Visibility = sqlite ? Visibility.Visible : Visibility.Collapsed;
        DatabaseLabel.Text = sqlite ? "SQLite file (required)" : "Database (optional)";
        ConnectionOptionsChanged(sender, e);
        SetPasswordVisibility(false);
        Password.Password = postgres ? "admin" : "";
    }

    private void SaveProfile(object sender, RoutedEventArgs e)
    {
        if (busy || ReadConnectionForm(saving: true) is not { } form)
            return;
        try
        {
            ProfilePicker.SelectedItem = profiles.Save(form.Profile, form.Credentials);
            ShowSavedConnections();
            SetConnectionBanner("Profile saved.", succeeded: true);
        }
        catch (Exception) { SetConnectionBanner("Could not save the profile."); }
    }

    private void LoadProfile(object sender, SelectionChangedEventArgs e)
    {
        if (ProfilePicker.SelectedItem is not ConnectionProfile profile)
            return;

        try
        {
            var credentials = ConnectionProfiles.Read(profile);
            EnginePicker.Children.OfType<RadioButton>().First(button => (string)button.Tag == profile.Engine).IsChecked = true;
            ProfileName.Text = profile.Name;
            GroupName.Text = profile.DisplayGroup;
            Host.Text = profile.Host;
            Port.Text = profile.Port.ToString(CultureInfo.InvariantCulture);
            Username.Text = profile.User;
            Database.Text = profile.Database;
            SetPasswordVisibility(false);
            Password.Password = credentials.Password;
            Tls.SelectedItem = Tls.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == profile.Tls) ?? Tls.Items[1];
            RawMode.IsChecked = profile.Raw;
            RawConnection.Password = credentials.Raw;
            UseSsh.IsChecked = profile.SshHost.Length != 0;
            SshHost.Text = profile.SshHost;
            SshPort.Text = profile.SshPort.ToString(CultureInfo.InvariantCulture);
            SshUser.Text = profile.SshUser;
            SshFingerprint.Text = profile.SshFingerprint;
            SshPassword.Password = credentials.SshPassword;
        }
        catch (Exception) { SetConnectionBanner("Could not read the profile using the current Windows account."); }
    }

    private (ConnectionProfile Profile, ProfileCredentials Credentials)? ReadConnectionForm(bool saving = false)
    {
        var raw = RawMode.IsChecked == true;
        var ssh = UseSsh.IsChecked == true;
        var form = new ConnectionFormInput(engineName, ProfileName.Text, Host.Text, Port.Text, Username.Text,
            Database.Text, raw, !string.IsNullOrWhiteSpace(RawConnection.Password), ssh,
            SshHost.Text, SshPort.Text, SshUser.Text, SshFingerprint.Text);
        var result = ConnectionFormValidation.Check(form, saving);

        var fields = new (ConnectionField Field, TextBlock Label, FrameworkElement Input)[]
        {
            (ConnectionField.Name, ProfileNameError, ProfileName),
            (ConnectionField.Host, HostError, Host),
            (ConnectionField.Port, PortError, Port),
            (ConnectionField.User, UsernameError, Username),
            (ConnectionField.Database, DatabaseError, Database),
            (ConnectionField.RawConnection, RawError, RawConnection),
            (ConnectionField.Ssh, SshError, SshHost)
        };

        foreach (var (field, label, input) in fields)
        {
            var message = result.Errors.GetValueOrDefault(field, "");
            label.Text = message;
            System.Windows.Automation.AutomationProperties.SetHelpText(input, message);
        }

        if (result.Errors.Count != 0)
        {
            var first = fields.First(field => result.Errors.ContainsKey(field.Field));
            ConnectionTabs.SelectedItem = first.Field == ConnectionField.Ssh ? ConnectionSshTab : ConnectionMainTab;
            Dispatcher.BeginInvoke(() =>
            {
                first.Input.Focus();
                first.Label.BringIntoView();
            });
            SetConnectionBanner("Check the highlighted fields.");
            return null;
        }

        SetPasswordVisibility(false);
        var tls = (Tls.SelectedItem as ComboBoxItem)?.Tag as string ?? "Preferred";
        var group = GroupName.Text.Trim();
        if (group == ConnectionProfile.RecentGroup && ProfilePicker.SelectedItem is ConnectionProfile { Group: ConnectionProfile.LegacyRecentGroup })
            group = ConnectionProfile.LegacyRecentGroup;
        return (new ConnectionProfile(form.Name.Trim(), group, engineName, form.Host.Trim(), result.Port,
            form.User.Trim(), form.Database, tls, "", raw, ssh ? form.SshHost.Trim() : "", result.SshPort, form.SshUser.Trim(), form.SshFingerprint.Trim()),
            new ProfileCredentials(raw ? "" : Password.Password, raw ? RawConnection.Password : "", ssh ? SshPassword.Password : ""));
    }

    private void SetConnectionBanner(string message, bool succeeded = false)
    {
        profiles.Succeeded = succeeded;
        profiles.Banner = message;
        Status.Text = message;
        Status.Foreground = (System.Windows.Media.Brush)FindResource(succeeded ? "DBAdmin.SuccessText" : "WpfUi.ErrorText");
    }

    private void AdjustPort(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string step } && int.TryParse(Port.Text, out var port))
            Port.Text = Math.Clamp((long)port + int.Parse(step, CultureInfo.InvariantCulture), 1, 65535).ToString(CultureInfo.InvariantCulture);
    }

    private void ChooseSqliteFile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "SQLite (*.db;*.sqlite;*.sqlite3)|*.db;*.sqlite;*.sqlite3|All files|*.*" };
        if (dialog.ShowDialog(this) == true)
            Database.Text = dialog.FileName;
    }

    private void ConnectionOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (RawConnection is null || Tls is null)
            return;

        var raw = RawMode.IsChecked == true;
        var sqlite = engineName == "SQLite";
        RawConnection.Visibility = raw ? Visibility.Visible : Visibility.Collapsed;
        Host.IsEnabled = Port.IsEnabled = Username.IsEnabled = !raw && !sqlite;
        Database.IsEnabled = PickSqliteFile.IsEnabled = !raw;
        Tls.IsEnabled = !raw && !sqlite;
    }

    private void AdvancedConnection(object sender, RoutedEventArgs e)
    {
        Tls.Focus();
        if (Tls.IsEnabled)
            Tls.IsDropDownOpen = true;
    }

    private void HideConnection(object sender, RoutedEventArgs e) => ConnectPanel.Visibility = Visibility.Collapsed;

    private void ShowSavedConnections()
    {
        Explorer.Items.Filter = null;
        foreach (var old in savedConnectionNodes)
            Explorer.Items.Remove(old);
        savedConnectionNodes.Clear();
        var offline = profiles.Items.Where(profile => !connections.Any(connection =>
            connection.Profile.Name == profile.Name && connection.Profile.Group == profile.Group));
        foreach (var group in offline.GroupBy(profile => profile.DisplayGroup).OrderBy(group => group.Key))
        {
            var groupNode = group.Key.Length == 0 ? null : new TreeViewItem { Header = group.Key, IsExpanded = true };
            if (groupNode is not null)
            {
                Explorer.Items.Add(groupNode);
                savedConnectionNodes.Add(groupNode);
            }

            foreach (var profile in group)
            {
                var node = new TreeViewItem { Header = ConnectionLabel(profile.Engine, profile.Label, connected: false), Tag = profile };
                if (groupNode is null)
                {
                    Explorer.Items.Add(node);
                    savedConnectionNodes.Add(node);
                }
                else
                    groupNode.Items.Add(node);
            }
        }

        ApplyExplorerFilter();
        ExplorerEmpty.Visibility = savedConnectionNodes.Count == 0 && connections.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TogglePassword(object sender, RoutedEventArgs e)
    {
        var show = VisiblePassword.Visibility != Visibility.Visible;
        SetPasswordVisibility(show);
        if (show)
        {
            VisiblePassword.Focus();
            VisiblePassword.CaretIndex = VisiblePassword.Text.Length;
        }
        else
        {
            Password.Focus();
        }
    }

    private void SetPasswordVisibility(bool show)
    {
        if (show)
        {
            VisiblePassword.Text = Password.Password;
            Password.Clear();
        }
        else if (VisiblePassword.Visibility == Visibility.Visible)
        {
            Password.Password = VisiblePassword.Text;
            VisiblePassword.Clear();
        }

        VisiblePassword.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Password.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        PasswordToggle.Content = show ? "\uED1A" : "\uE890";
        var label = show ? "Hide password" : "Show password";
        PasswordToggle.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(PasswordToggle, label);
    }

    private async void TestConnection(object sender, RoutedEventArgs e)
    {
        if (busy || ReadConnectionForm() is not { } form)
            return;

        await PerformAsync(async () =>
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var (opened, tunnel) = await OpenConnectionAsync(form.Profile, form.Credentials);
                var elapsed = timer.Elapsed;
                try { await opened.DisposeAsync(); }
                finally { tunnel?.Dispose(); }
                SetConnectionBanner($"Connection test succeeded · {ConnectionFormValidation.FormatElapsed(elapsed)}", succeeded: true);
            }
            catch (Exception error) { ShowConnectionError(error); }
        }, "Testing connection…");
    }

    private static async Task<(DatabaseSession Session, SshTunnel? Tunnel)> OpenConnectionAsync(
        ConnectionProfile profile, ProfileCredentials credentials)
    {
        SshTunnel? tunnel = null;
        try
        {
            if (profile.SshHost.Length > 0)
                tunnel = await Task.Run(() => SshTunnel.Open(profile, credentials.SshPassword));
            var database = await OpenDatabaseAsync(profile, credentials, tunnel?.Port);
            return (database, tunnel);
        }
        catch
        {
            tunnel?.Dispose();
            throw;
        }
    }

    private static Task<DatabaseSession> OpenDatabaseAsync(ConnectionProfile profile, ProfileCredentials credentials, uint? forwardedPort)
    {
        var settings = new ConnectionSettings(forwardedPort.HasValue ? "127.0.0.1" : profile.Host, forwardedPort ?? profile.Port,
            profile.User, profile.Database, profile.Tls, profile.Engine == "PostgreSQL", profile.Engine, credentials.Raw);
        return DatabaseSession.OpenAsync(settings, credentials.Password);
    }

    private void ShowConnectionError(Exception error) =>
        SetConnectionBanner(error is InvalidOperationException ? error.Message :
            "Could not connect. Check the server and SSH tunnel settings.");

    private async void Connect(object sender, RoutedEventArgs e)
    {
        if (busy || ReadConnectionForm() is not { } form)
            return;

        var (profile, credentials) = form;
        await PerformAsync(async () =>
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            DatabaseSession opened;
            SshTunnel? tunnel;
            try { (opened, tunnel) = await OpenConnectionAsync(profile, credentials); }
            catch (Exception error) { ShowConnectionError(error); return; }
            var elapsed = timer.Elapsed;

            var address = ConnectionAddress(profile, opened);
            var saved = true;
            try { profile = profiles.Remember(profile, credentials, address); }
            catch (Exception) { saved = false; }
            var next = new ExplorerConnection(opened, tunnel, profile, address);
            connections.Add(next);
            AddServerRoot(next);
            Password.Clear();
            RawConnection.Clear();
            SshPassword.Clear();
            ConnectPanel.Visibility = Visibility.Collapsed;
            SwitchConnection(next);
            ShowSavedConnections();
            activeDatabase = await opened.ReadActiveDatabaseAsync();
            ApplyConnectionState();
            await LoadDatabasesAsync(opened);
            var message = $"Connected · {ConnectionFormValidation.FormatElapsed(elapsed)}";
            SetConnectionBanner(saved ? message : message + " · Could not save the profile.", succeeded: saved);
        }, "Connecting…");
    }

    private async Task DisconnectAsync(ExplorerConnection connection)
    {
        if (busy || !connections.Contains(connection))
            return;
        if (connection.Pending.Count != 0 && WorkspaceDialogs.ShowMessage(this,
                $"Disconnect from {connection.Endpoint} and discard unsaved changes?",
                "Disconnect server", MessageBoxButton.YesNo, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        await PerformAsync(async () =>
        {
            await CloseSessionAsync(connection);
            Status.Text = $"Disconnected · {connection.Endpoint}.";
        }, "Disconnecting…");
    }

    private async Task CloseSessionAsync(ExplorerConnection connection)
    {
        connection.TableCounts.Cancel();
        connection.TableCounts.Dispose();
        connections.Remove(connection);
        if (ReferenceEquals(activeConnection, connection))
            SwitchConnection(connections.LastOrDefault());
        Explorer.Items.Filter = null;
        if (connection.Root is not null)
            Explorer.Items.Remove(connection.Root);
        if (ReferenceEquals(createTarget, connection))
        {
            createTarget = null;
            CreateScopePanel.Visibility = Visibility.Collapsed;
            NewScopeName.Clear();
        }
        ShowSavedConnections();
        try { await connection.Session.DisposeAsync(); }
        finally { connection.Tunnel?.Dispose(); }
    }

    private void ApplyConnectionState()
    {
        var connected = session is not null;
        Workspace.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        if (!connected)
            ConnectPanel.Visibility = Visibility.Visible;
        var engine = activeConnection?.Profile.Engine ?? "";
        ConnectionStatus.Text = connected ? $"{engine} · {endpoint}" : "Not connected";
        EngineLogoBadge.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        EngineIcon.Source = connected ? EngineLogo(engine) : null;
        var scope = session?.FormatScope(activeDatabase) ?? "";
        EditorTitle.Text = scope.Length == 0 ? "SQL editor" : $"SQL editor · {scope}";
        SynchronizeScope();
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var connected = session is not null;
        NewConnectionIcon.IsEnabled = ConnectButton.IsEnabled = TestConnectionButton.IsEnabled = SaveConnectionButton.IsEnabled = !busy;
        RefreshButton.IsEnabled = RunButton.IsEnabled = !busy && connected;
        Explorer.IsEnabled = WorkspaceTabs.IsEnabled = ObjectSections.IsEnabled = !busy;
        CreateScopePanel.IsEnabled = !busy && connected;
        CancelButton.IsEnabled = queryCancellation is { IsCancellationRequested: false };
        ExportButton.IsEnabled = !busy && SelectedResult is not null;
        AddRowButton.IsEnabled = DeleteRowsButton.IsEnabled = !busy && editableTable is not null;
        SaveRowsButton.IsEnabled = !busy && pending.Count > 0;
    }

    private async void Refresh(object sender, RoutedEventArgs e)
    {
        if (session is { } current)
            await PerformAsync(() => LoadDatabasesAsync(current), "Refreshing the explorer…");
    }

    private async Task LoadDatabasesAsync(DatabaseSession current)
    {
        var connection = connections.Single(candidate => candidate.Session == current);
        var databases = await current.ListDatabasesAsync();
        connection.TableCounts.Cancel();
        connection.TableCounts.Dispose();
        connection.TableCounts = new CancellationTokenSource();
        var server = connection.Root!;
        server.Items.Filter = null;
        server.Items.Clear();
        var items = server.Items;
        TreeViewItem? activeCatalog = null;
        if (current.ShowDatabaseRoot)
        {
            var catalogs = await current.ListCatalogsAsync();
            foreach (var catalog in catalogs)
            {
                var active = catalog == current.Database;
                var database = new TreeViewItem
                {
                    Tag = new DatabaseRoot(catalog),
                    ContextMenu = (ContextMenu)FindResource("ScopeMenu"), IsExpanded = active,
                    FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = active ? System.Windows.Media.Brushes.DeepSkyBlue : Foreground
                };
                database.Header = BuildScopeHeader(database, catalog);
                if (active)
                {
                    activeCatalog = database;
                    items = database.Items;
                }
                else
                {
                    database.Items.Add(new TreeViewItem { Header = "Open the database to load its schemas", IsEnabled = false });
                    database.Expanded += ExpandCatalog;
                }
                AddMenuAction(database.ContextMenu, "Create schema", "+", async (_, _) =>
                {
                    if (!ActivateNodeConnection(database))
                        return;
                    if (current.Database != catalog)
                        await OpenNodeAsync(database);
                    if (session == current && current.Database == catalog)
                        ShowNewScope(createDatabase: false);
                });
                AddMenuAction(database.ContextMenu, "Open PowerShell terminal", "\uE756", (_, _) => OpenTerminalForNode(database));
                AddDatabaseMaintenance(database, current);
                server.Items.Add(database);
            }
        }

        if (activeCatalog is not null && databases is ["public"])
        {
            await LoadTableNodesAsync(current, "public", activeCatalog);
        }
        else
        {
            var system = new TreeViewItem { Header = "System" };
            foreach (var database in databases)
            {
                var node = new TreeViewItem { Tag = database, ContextMenu = (ContextMenu)FindResource("ScopeMenu") };
                node.Header = BuildScopeHeader(node, database);
                AddMenuAction(node.ContextMenu, "Open PowerShell terminal", "\uE756", (_, _) => OpenTerminalForNode(node));
                AddDatabaseMaintenance(node, current);
                if (current.SupportsScopeChanges)
                    AddMenuAction(node.ContextMenu, $"Drop {current.ScopeKind}", "\uE74D", DropScope);
                node.Items.Add(new TreeViewItem { Header = "Loading…", IsEnabled = false });
                node.Expanded += LoadSchema;
                (groupSystem && systemScopes.Contains(database) ? system.Items : items).Add(node);
            }
            if (system.Items.Count != 0)
                items.Add(system);
        }

        connection.Scopes = databases;
        if (ReferenceEquals(activeConnection, connection))
        {
            ScopePicker.ItemsSource = databases;
            UpdateScopeHighlight();
            SynchronizeScope();
        }
        ApplyExplorerFilter();
        Status.Text = $"Available {current.ScopeLabel}: {databases.Length}.";
    }

    private async void ExpandCatalog(object sender, RoutedEventArgs e)
    {
        if (sender is TreeViewItem node && ReferenceEquals(e.OriginalSource, node))
            await OpenNodeAsync(node);
    }

    private void AddServerRoot(ExplorerConnection connection)
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(ScopeAction("\uE72C", "Refresh server", async (_, _) =>
            await PerformAsync(() => LoadDatabasesAsync(connection.Session), "Refreshing server…")));
        if (connection.Session.SupportsScopeChanges)
            actions.Children.Add(ScopeAction("+", "Create database", (_, _) =>
                ShowNewScope(createDatabase: true, target: connection)));
        actions.Children.Add(ScopeAction("\uE74D", "Disconnect server", async (_, _) =>
            await DisconnectAsync(connection)));
        actions.Children.Add(ScopeAction("\uE756", "Open PowerShell terminal", (_, _) =>
            OpenTerminal(connection)));
        actions.Children.Add(ScopeAction("\uE71C", "Filter explorer", ToggleFilter));
        foreach (var button in actions.Children.OfType<Button>())
            button.Width = 18;
        DockPanel.SetDock(actions, Dock.Right);
        var header = new DockPanel { MinHeight = 27, Background = System.Windows.Media.Brushes.Transparent, Children = { actions, ConnectionLabel(connection.Profile.Engine, connection.Endpoint, connected: true) } };

        connection.Root = new TreeViewItem
        {
            Tag = connection, IsExpanded = true,
            Header = header
        };
        if (CanImportSql(connection))
        {
            var menu = new ContextMenu();
            AddMenuAction(menu, "Import SQL file…", "\uE8B5", async (_, _) => await ImportSqlAsync(connection));
            connection.Root.ContextMenu = menu;
        }
        Explorer.Items.Filter = null;
        ConfigureRowActions(connection.Root, header, actions);
        Explorer.Items.Insert(connections.Count - 1 + (favoritesRoot is null ? 0 : 1), connection.Root);
    }

    private DockPanel BuildScopeHeader(TreeViewItem node, string name)
    {
        const double actionHeight = 20;
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(ScopeAction("\uE72C", "Refresh", async (_, _) =>
        {
            if (node.Tag is DatabaseRoot && GetConnection(node) is { } connection)
                await PerformAsync(() => LoadDatabasesAsync(connection.Session), "Refreshing databases…");
            else
                await RefreshScopeAsync(node);
        }));
        actions.Children.Add(ScopeAction("\uE756", "Open PowerShell terminal", (_, _) => OpenTerminalForNode(node)));
        actions.Children.Add(ScopeAction("\uE71C", "Filter", ToggleFilter));
        actions.Children.Add(ScopeAction("\uE8A5", "New SQL query here",
            async (_, _) => await NewQueryInScopeAsync(node)));
        foreach (var button in actions.Children.OfType<Button>())
        {
            button.Width = 22;
            button.Height = actionHeight;
        }
        DockPanel.SetDock(actions, Dock.Right);
        var text = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var panel = new DockPanel
        {
            MinHeight = actionHeight,
            Background = System.Windows.Media.Brushes.Transparent,
            ToolTip = name,
            Children = { actions, text }
        };

        ConfigureRowActions(node, panel, actions, showOnlyOnHover: true);
        return panel;
    }

    private void ConfigureRowActions(TreeViewItem node, FrameworkElement header, FrameworkElement actions,
        bool showOnlyOnHover = false)
    {
        actions.Margin = new Thickness(4, 0, 0, 0);

        void UpdateActions()
        {
            var active = header.IsMouseOver || header.IsKeyboardFocusWithin || (showOnlyOnHover && node.IsKeyboardFocused);
            actions.Visibility = showOnlyOnHover && !active ? Visibility.Collapsed : Visibility.Visible;
            actions.Opacity = showOnlyOnHover || active ? 1 : 0.55;
        }

        header.MouseEnter += (_, _) => UpdateActions();
        header.MouseLeave += (_, _) => UpdateActions();
        header.IsKeyboardFocusWithinChanged += (_, _) => UpdateActions();
        node.IsKeyboardFocusedChanged += (_, _) => UpdateActions();
        UpdateActions();

        node.Loaded += (_, _) =>
        {
            // Reserve the indentation and scrollbar gutter so each strip ends at the same edge.
            var indentation = header.TranslatePoint(new Point(0, 0), Explorer).X +
                (FindExplorerScrollViewer() is { } scroll ? scroll.HorizontalOffset : 0);
            if (indentation < 0)
                return;
            header.SetBinding(WidthProperty, new Binding(nameof(ActualWidth))
            {
                Source = Explorer,
                Converter = new ExplorerActionWidth(indentation + 14)
            });
        };
    }

    private ScrollViewer? FindExplorerScrollViewer() =>
        Explorer.Template.FindName("_tv_scrollviewer_", Explorer) as ScrollViewer;

    private sealed class ExplorerActionWidth(double inset) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            Math.Max(0, (double)value - inset);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    private DockPanel ObjectHeader(string label, string glyph)
    {
        return new DockPanel
        {
            Tag = label, ToolTip = label,
            Children =
            {
                new TextBlock { Style = (Style)FindResource("WpfUi.Icon"), Text = glyph, FontSize = 14, Margin = new Thickness(0, 0, 5, 0) },
                new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }
            }
        };
    }

    private Button ScopeAction(string glyph, string label, RoutedEventHandler click)
    {
        var button = new Button { Style = (Style)FindResource("ExplorerActionIcon"), Content = glyph, ToolTip = label, Width = 25, Height = 27 };
        if (glyph == "+")
            button.ContentTemplate = (DataTemplate)FindResource("AddIconTemplate");
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        button.Click += click;
        return button;
    }

    private async void LoadSchema(object sender, RoutedEventArgs e)
    {
        if (sender is TreeViewItem node && ReferenceEquals(e.OriginalSource, node))
            await RefreshScopeAsync(node);
    }

    private async Task RefreshScopeAsync(TreeViewItem node)
    {
        if (node.Tag is not string scope || !ActivateNodeConnection(node) || session is not { } current)
            return;

        await PerformAsync(async () =>
        {
            var count = await LoadTableNodesAsync(current, scope, node);
            node.Expanded -= LoadSchema;
            node.IsExpanded = true;
            ApplyExplorerFilter();
            Status.Text = $"{scope} · Tables: {count}.";
        }, "Loading tables…");
    }

    private async Task<int> LoadTableNodesAsync(DatabaseSession current, string scope, TreeViewItem parent)
    {
        var tables = (await current.ListObjectsAsync(scope)).Where(item => !item.IsView).ToArray();
        parent.Items.Clear();
        if (parent.Header is DockPanel header)
            SetExplorerCount(header.Children.OfType<TextBlock>().Single(), tables.Length, "tables");

        var labels = new List<(DatabaseObject Table, TextBlock Label)>(tables.Length);
        foreach (var table in tables)
        {
            var node = BuildObjectNode(table);
            parent.Items.Add(node);
            labels.Add((table, (TextBlock)node.Header));
        }
        if (tables.Length == 0)
            parent.Items.Add(new TreeViewItem { Header = "No tables", IsEnabled = false });
        else
            _ = LoadRowCountsAsync(connections.Single(connection => connection.Session == current), current.Database, labels);
        return tables.Length;
    }

    private TreeViewItem BuildObjectNode(DatabaseObject item)
    {
        var name = item.Catalog.Length > 0 ? $"{item.Schema}.{item.Name}" : item.Name;
        var label = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center };
        var node = new TreeViewItem { Header = label, Tag = item, ToolTip = name };
        var menu = new ContextMenu();
        AddMenuAction(menu, "View data", "\uE80A", async (_, _) => { if (ActivateNodeConnection(node)) await OpenTableTabAsync(item); });
        AddMenuAction(menu, "View structure", "\uE8A5", async (_, _) => { if (ActivateNodeConnection(node)) await OpenTableTabAsync(item, "Manager"); });
        AddMenuAction(menu, "Generate CREATE statement", "\uE943", async (_, _) => { if (ActivateNodeConnection(node)) await ShowDdlAsync(item); });
        AddMenuAction(menu, "Copy name", "\uE8C8", (_, _) => CopyLabel(item.Name));
        if (!item.IsView)
            AddFavoriteMenuAction(menu, node, item);
        AddMenuAction(menu, "Rename", "\uE8AC", async (_, _) => { if (ActivateNodeConnection(node)) await RenameObjectAsync(item); });
        AddMenuAction(menu, "Delete", "\uE74D", async (_, _) => { if (ActivateNodeConnection(node)) await DeleteObjectAsync(item); });
        AddMenuAction(menu, "Refresh", "\uE72C", async (_, _) => { if (ActivateNodeConnection(node)) await OpenTableTabAsync(item, refresh: true); });
        node.ContextMenu = menu;
        foreach (var kind in new[] { "Columns", "Indexes", "Foreign keys" })
        {
            var branch = new TreeViewItem { Header = kind, Tag = new MetadataBranch(item, kind) };
            branch.Items.Add(new TreeViewItem { Header = "Loading…", IsEnabled = false });
            branch.Expanded += LoadObjectMetadata;
            node.Items.Add(branch);
        }

        return node;
    }

    private MenuItem AddMenuAction(ContextMenu menu, string label, string glyph, RoutedEventHandler click)
    {
        var item = new MenuItem
        {
            Header = label,
            Icon = glyph == "+"
                ? new ContentControl { Content = glyph, ContentTemplate = (DataTemplate)FindResource("AddIconTemplate") }
                : new TextBlock { Text = glyph, FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") }
        };
        item.Click += click;
        menu.Items.Add(item);
        return item;
    }

    private async void LoadObjectMetadata(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeViewItem { Tag: MetadataBranch branch } node ||
            !ReferenceEquals(node, e.OriginalSource) || !ActivateNodeConnection(node) || session is not { } current)
            return;
        await PerformAsync(async () =>
        {
            var data = branch.Kind switch
            {
                "Columns" => await ObjectMetadata.ColumnsAsync(current, branch.Object),
                "Indexes" => await ObjectMetadata.IndexesAsync(current, branch.Object),
                _ => await ObjectMetadata.ForeignKeysAsync(current, branch.Object)
            };
            node.Items.Clear();
            foreach (var row in data.Rows)
                node.Items.Add(new TreeViewItem { Header = string.Join(" · ", row.Where(value => value is not null).Take(branch.Kind == "Columns" ? 2 : 5)) });
            if (node.Items.Count == 0)
                node.Items.Add(new TreeViewItem { Header = "No objects", IsEnabled = false });
            node.Expanded -= LoadObjectMetadata;
        }, "Loading metadata…");
    }

    private async void Explorer_SelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        UpdateButtons();
        if (e.NewValue is not TreeViewItem node || !ActivateNodeConnection(node))
            return;
        if (node.Tag is DatabaseObject item)
            await OpenTableTabAsync(item);
    }

    private async void ActivateAlreadySelectedTable(object sender, MouseButtonEventArgs e)
    {
        if (busy || e.OriginalSource is not DependencyObject source)
            return;

        for (DependencyObject? element = source; element is not null && element != Explorer;
             element = element is FrameworkContentElement content ? content.Parent : System.Windows.Media.VisualTreeHelper.GetParent(element))
        {
            if (element is ButtonBase or ScrollBar)
                return;
            if (element is not TreeViewItem node)
                continue;
            if (node is { IsSelected: true, Tag: DatabaseObject item } &&
                selectedDocument?.Table != item && ActivateNodeConnection(node))
                await OpenTableTabAsync(item);
            return;
        }
    }

    private static TreeViewItem? MenuNode(object sender) =>
        sender is MenuItem item && ItemsControl.ItemsControlFromItemContainer(item) is ContextMenu menu
            ? menu.PlacementTarget as TreeViewItem : null;

    private void CopyScopeName(object sender, RoutedEventArgs e)
    {
        if (MenuNode(sender) is { } node)
            CopyLabel(NodeLabel(node));
    }

    private void CopyLabel(string name)
    {

        try
        {
            Clipboard.SetText(name);
            Status.Text = "Name copied.";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Status.Text = "The clipboard is unavailable.";
        }
    }

    private async void ActivateScope(object sender, RoutedEventArgs e)
    {
        if (MenuNode(sender) is { } node)
            await OpenNodeAsync(node);
    }

    private async void RefreshScope(object sender, RoutedEventArgs e)
    {
        if (MenuNode(sender) is { } node && ActivateNodeConnection(node) && session is { } current)
        {
            if (node.Tag is DatabaseRoot)
                await PerformAsync(() => LoadDatabasesAsync(current), "Refreshing schemas…");
            else
                await RefreshScopeAsync(node);
        }
    }

    private void ShowNewScope(bool createDatabase, ExplorerConnection? target = null)
    {
        createTarget = target ?? activeConnection;
        createCatalog = createDatabase;
        NewScopeName.ToolTip = createDatabase ? "Database name" : "Schema name";
        CreateScopePanel.Visibility = Visibility.Visible;
        NewScopeName.Focus();
    }

    private void CreateScopeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CreateScope(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CreateScopePanel.Visibility = Visibility.Collapsed;
            Explorer.Focus();
        }
    }

    private async void CreateScope(object sender, RoutedEventArgs e)
    {
        if (busy || createTarget is not { } target || !connections.Contains(target)) return;
        var current = target.Session;
        var name = NewScopeName.Text.Trim();
        if (name.Length == 0)
        {
            Status.Text = createCatalog ? "Enter the database name." : "Enter the schema name.";
            return;
        }

        await PerformAsync(async () =>
        {
            if (createCatalog)
                await current.CreateCatalogAsync(name);
            else
                await current.ChangeScopeAsync(name, create: true);
            NewScopeName.Clear();
            CreateScopePanel.Visibility = Visibility.Collapsed;
            await LoadDatabasesAsync(current);
            Status.Text = $"Created {name}.";
        }, "Creating…");
    }

    private async void DropScope(object sender, RoutedEventArgs e)
    {
        if (MenuNode(sender) is not TreeViewItem { Tag: string name } node || !ActivateNodeConnection(node) || session is not { } current)
            return;

        var confirmation = WorkspaceDialogs.AskForName(this, $"Drop {current.ScopeKind} · {name} · {endpoint}",
            "This action is permanent.", name);
        if (!string.Equals(confirmation, name, StringComparison.Ordinal) || !CanReplaceResults())
            return;

        await PerformAsync(async () =>
        {
            await current.ChangeScopeAsync(name, create: false);
            if (editableTable?.Table.Schema == name)
                SetResult(null);
            activeDatabase = await current.ReadActiveDatabaseAsync();
            ApplyConnectionState();
            await LoadDatabasesAsync(current);
            Status.Text = $"Dropped {name}.";
        }, "Dropping…");
    }

    private void OpenTerminalForNode(TreeViewItem node)
    {
        if (GetConnection(node) is not { } connection)
            return;

        if (node.Tag is DatabaseRoot catalog)
            OpenTerminal(connection, catalog.Name);
        else if (node.Tag is string scope)
        {
            if (connection.Session.ShowDatabaseRoot)
                OpenTerminal(connection, schema: scope);
            else
                OpenTerminal(connection, scope);
        }
    }

    private void OpenTerminal(ExplorerConnection connection, string? catalog = null, string? schema = null)
    {
        try
        {
            if (connection.Session.ShowDatabaseRoot && catalog is null)
                schema ??= (ReferenceEquals(connection, activeConnection) ? activeDatabase : connection.Scope) is { Length: > 0 } current
                    ? current : null;

            var profile = connection.Profile;
            string? password = null;
            var credentialMessage = "";
            if (!profile.Raw && profile.Engine != "SQLite" && !string.IsNullOrEmpty(profile.ProtectedCredentials))
            {
                try { password = ConnectionProfiles.Read(profile)?.Password; }
                catch (Exception error) when (error is System.Security.Cryptography.CryptographicException
                    or FormatException or System.Text.Json.JsonException)
                {
                    credentialMessage = " Could not read the saved password.";
                }
            }

            var start = DatabaseTerminal.CreateStartInfo(profile, connection.Tunnel?.Port,
                catalog ?? connection.Session.Database, schema, password);
            using var process = System.Diagnostics.Process.Start(start);
            Status.Text = $"PowerShell terminal opened · {connection.Endpoint}.{credentialMessage}";
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            Status.Text = $"Could not open the terminal. {error.Message}";
        }
    }

    private void ToggleFilter(object sender, RoutedEventArgs e)
    {
        if (ExplorerFilter.Visibility == Visibility.Visible)
        {
            ExplorerFilter.Clear();
            ExplorerFilter.Visibility = Visibility.Collapsed;
            Explorer.Focus();
        }
        else
        {
            ExplorerFilter.Visibility = Visibility.Visible;
            ExplorerFilter.Focus();
        }
    }

    private void FilterExplorer(object sender, TextChangedEventArgs e) => ApplyExplorerFilter();

    private void ApplyExplorerFilter()
    {
        if (ExplorerFilter is null)
            return;
        var term = ExplorerFilter.Text.Trim();
        FilterNodes(Explorer.Items, term);
    }

    private static bool FilterNodes(ItemCollection items, string term)
    {
        items.Filter = null;
        if (term.Length == 0)
        {
            foreach (var node in items.OfType<TreeViewItem>())
                FilterNodes(node.Items, "");
            return items.Count != 0;
        }
        var matches = new HashSet<TreeViewItem>();
        foreach (var node in items.OfType<TreeViewItem>())
        {
            var exact = NodeLabel(node).Contains(term, StringComparison.OrdinalIgnoreCase);
            if (FilterNodes(node.Items, exact ? "" : term) || exact)
                matches.Add(node);
        }
        items.Filter = item => item is TreeViewItem node && matches.Contains(node);
        return items.Count != 0;
    }

    private static string NodeLabel(TreeViewItem node) => node.Tag switch
    {
        string scope => scope,
        DatabaseRoot database => database.Name,
        ExplorerConnection connection => connection.Endpoint + " " + connection.Profile.Engine,
        ConnectionProfile profile => profile.Label,
        FavoriteTable favorite => $"{favorite.Table.Name} {favorite.Context}",
        DatabaseObject item => item.Name,
        _ => node.Header is FrameworkElement { Tag: string label } ? label : node.Header as string ?? ""
    };

    private void UpdateScopeHighlight()
    {
        foreach (var node in Descendants(Explorer.Items).Where(node => node.Tag is string))
        {
            var connection = GetConnection(node);
            var scope = connection == activeConnection ? activeDatabase : connection?.Scope;
            var active = NodeLabel(node) == scope;
            node.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            node.Foreground = active ? (System.Windows.Media.Brush)FindResource("WpfUi.Focus") : Foreground;
            System.Windows.Automation.AutomationProperties.SetItemStatus(node, active ? "Active" : "");
        }
    }

    private static IEnumerable<TreeViewItem> Descendants(ItemCollection items)
    {
        foreach (var node in items.OfType<TreeViewItem>())
        {
            yield return node;
            foreach (var child in Descendants(node.Items))
                yield return child;
        }
    }

    private void CollapseExplorer(object sender, RoutedEventArgs e)
    {
        foreach (var node in Descendants(Explorer.Items))
            node.IsExpanded = false;
    }

    private async void ExplorerSettings(object sender, RoutedEventArgs e)
    {
        var answer = WorkspaceDialogs.ShowMessage(this, "Group system databases under a separate node?", "Explorer",
            MessageBoxButton.YesNoCancel, groupSystem ? MessageBoxResult.Yes : MessageBoxResult.No);
        if (answer == MessageBoxResult.Cancel)
            return;
        groupSystem = answer == MessageBoxResult.Yes;
        if (session is { } current)
            await PerformAsync(() => LoadDatabasesAsync(current), "Refreshing the explorer…");
    }

    private async void ScopeNewQuery(object sender, RoutedEventArgs e)
    {
        if (MenuNode(sender) is { } node)
            await NewQueryInScopeAsync(node);
    }

    private async Task NewQueryInScopeAsync(TreeViewItem node)
    {
        if (busy || GetConnection(node) is not { } owner || !connections.Contains(owner))
            return;

        await OpenNodeAsync(node);
        if (!ReferenceEquals(owner, activeConnection))
            return;
        var matches = node.Tag switch
        {
            DatabaseRoot catalog => owner.Session.Database == catalog.Name,
            string scope => activeDatabase == scope ||
                (owner.Session.Provider is "MySQL" or "SQL Server" && owner.Session.Database == scope),
            _ => false
        };
        if (matches)
            OpenQueryTab();
    }

    private void ScopeProperties(object sender, RoutedEventArgs e)
    {
        if (MenuNode(sender) is { } node && ActivateNodeConnection(node) && session is { } current)
            WorkspaceDialogs.ShowText(this, "Properties", $"{NodeLabel(node)}\nEngine: {current.Provider}\nServer: {endpoint}\nActive context: {current.FormatScope(activeDatabase)}");
    }

    private async void ScopeScript(object sender, RoutedEventArgs e)
    {
        if (MenuNode(sender) is not TreeViewItem { Tag: string scope } node || !ActivateNodeConnection(node) || session is not { } current)
            return;
        string? script = null;
        await PerformAsync(async () =>
        {
            if (current.Provider == "SQLite")
            {
                var definitions = await current.InspectAsync("SELECT sql FROM main.sqlite_schema WHERE sql IS NOT NULL ORDER BY rowid",
                    new DatabaseObject("main", "", false));
                script = string.Join(";\n\n", definitions.Rows.Select(row => row[0])) + ";";
            }
            else
            {
                var objects = await current.ListObjectsAsync(scope);
                var definitions = new List<string>();
                foreach (var item in objects)
                    definitions.Add((await ObjectMetadata.DdlAsync(current, item)).TrimEnd().TrimEnd(';'));
                script = string.Join(";\n\n", definitions) + (definitions.Count == 0 ? "" : ";");
            }
        }, "Generating schema script…");
        if (script is not null)
            WorkspaceDialogs.ShowText(this, $"Structure of {scope}", script);
    }

    private async void OpenDatabaseOnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
            return;

        for (DependencyObject? element = source; element is not null && element != Explorer;
             element = element is FrameworkContentElement content ? content.Parent : System.Windows.Media.VisualTreeHelper.GetParent(element))
        {
            if (element is ButtonBase or ScrollBar)
                return;
            if (element is TreeViewItem { Tag: DatabaseObject item } tableNode)
            {
                e.Handled = true;
                if (ActivateNodeConnection(tableNode)) await OpenTableTabAsync(item);
                return;
            }
            if (element is TreeViewItem { Tag: string or DatabaseRoot or ConnectionProfile } node)
            {
                e.Handled = true;
                await OpenNodeAsync(node);
                return;
            }
        }
    }

    private async void Explorer_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Explorer.SelectedItem is not TreeViewItem node)
            return;

        e.Handled = true;
        if (node.Tag is DatabaseObject item) { if (ActivateNodeConnection(node)) await OpenTableTabAsync(item); }
        else await OpenNodeAsync(node);
    }

    private async Task OpenNodeAsync(TreeViewItem node)
    {
        if (busy)
            return;
        if (node.Tag is FavoriteTable favorite)
        {
            await OpenFavoriteAsync(favorite);
            return;
        }
        if (node.Tag is ConnectionProfile profile)
        {
            ConnectPanel.Visibility = Visibility.Visible;
            ProfilePicker.SelectedIndex = -1;
            ProfilePicker.SelectedItem = profile;
            return;
        }
        if (!ActivateNodeConnection(node) || session is not { } current)
            return;

        if (node.Tag is DatabaseObject item)
        {
            await ExecuteAsync(current, current.Preview(item), $"{item.Schema}.{item.Name}", item);
        }
        else if (node.Tag is DatabaseRoot catalog)
            await ActivateCatalogAsync(current, catalog.Name);
        else if (node.Tag is string)
        {
            await PerformAsync(async () =>
            {
                await current.UseDatabaseAsync(node.Tag as string ?? "");
                activeDatabase = await current.ReadActiveDatabaseAsync();
                ApplyConnectionState();
                Status.Text = $"Active context: {current.FormatScope(activeDatabase)}.";
            }, "Switching the active database…");
            UpdateScopeHighlight();
            if (!node.IsExpanded && session == current)
                node.IsExpanded = true;
        }
    }

    private async Task ActivateCatalogAsync(DatabaseSession current, string catalog)
    {
        if (!CanReplaceResults())
            return;

        await PerformAsync(async () =>
        {
            if (current.Database != catalog)
            {
                await current.SwitchCatalogAsync(catalog);
                foreach (var document in documents.ToArray())
                {
                    if (document.Table is not null)
                        documents.Remove(document);
                    document.Result = null;
                    document.Editable = null;
                    document.Sql = null;
                    document.Preview = null;
                }
                if (documents.Count == 0)
                    OpenQueryTab();
                lastSql = null;
                browsedObject = null;
                SetResult(null);
            }
            else
            {
                await current.UseDatabaseAsync("");
            }
            activeDatabase = await current.ReadActiveDatabaseAsync();
            ApplyConnectionState();
            await LoadDatabasesAsync(current);
        }, "Switching databases…");
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F5 || session is null)
            return;

        e.Handled = true;
        Run(sender, e);
    }

    private async void Run(object sender, RoutedEventArgs e)
    {
        if (busy || session is not { } current)
            return;

        if (selectedDocument?.Table is not null)
        {
            await ShowSectionAsync("Data", force: true);
            return;
        }

        var sql = string.IsNullOrWhiteSpace(Sql.SelectedText) ? Sql.Text : Sql.SelectedText;
        if (string.IsNullOrWhiteSpace(sql))
        {
            Status.Text = "Enter a SQL query.";
            return;
        }

        await ExecuteAsync(current, sql, "SQL query");
    }

    private async Task ExecuteAsync(DatabaseSession current, string sql, string description, DatabaseObject? preview = null)
    {
        if (!CanReplaceResults())
            return;
        using var cancellation = new CancellationTokenSource();
        queryCancellation = cancellation;
        try
        {
            await PerformAsync(async () =>
            {
                try
                {
                    EditableTable? table = null;
                    if (preview is { IsView: false })
                    {
                        var columns = await current.ReadTableColumnsAsync(preview, cancellation.Token);
                        if (columns.Any(column => column.IsPrimaryKey))
                            table = new EditableTable(preview, columns);
                    }

                    var result = await current.ExecuteAsync(sql, cancellation.Token, table is not null);
                    if (preview is not null && result.Sets.Count > 0)
                    {
                        var definitions = await ObjectMetadata.ColumnsAsync(current, preview);
                        var types = definitions.Rows.Where(row => row[0] is not null)
                            .ToDictionary(row => row[0]!, row => row[1] ?? "");
                        var first = result.Sets[0];
                        result.Sets[0] = first with { Types = first.Columns.Select(name => types.GetValueOrDefault(name, "")).ToArray() };
                    }
                    history.Add((preview, sql));
                    if (history.Count > 250) history.RemoveAt(0);
                    lastSql = sql;
                    browsedObject = preview;
                    SetResult(result, table);
                    ResultTitle.ToolTip = sql;
                    var affected = result.AffectedRows >= 0 ? $" · Rows affected: {result.AffectedRows}" : "";
                    var omitted = result.HasOmittedSets ? " · Showing up to 25 result sets" : "";
                    Status.Text = $"{description} · {result.Elapsed.TotalMilliseconds:N0} ms{affected}{omitted}";
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    Status.Text = "Query canceled.";
                }
                finally
                {
                    queryCancellation = null;
                    UpdateButtons();
                    if (current.IsOpen && !closeRequested)
                    {
                        try
                        {
                            activeDatabase = await current.ReadActiveDatabaseAsync();
                            ApplyConnectionState();
                        }
                        catch (Exception)
                        {
                            activeDatabase = "";
                            ApplyConnectionState();
                            Status.Text += " · Could not read the active database.";
                        }
                    }
                }
            }, "Running query…");
        }
        finally
        {
            queryCancellation = null;
            UpdateButtons();
        }
    }

    private void Cancel(object sender, RoutedEventArgs e)
    {
        queryCancellation?.Cancel();
        Status.Text = "Canceling query…";
        UpdateButtons();
    }

    private ResultSet? SelectedResult =>
        lastResult is not null && ResultPicker.SelectedIndex is var index && index >= 0
            ? lastResult.Sets[index] : null;

    private void SetResult(QueryResult? result, EditableTable? table = null)
    {
        CloseCellEditor();
        lastResult = result;
        editableTable = table;
        ResultTitle.ToolTip = null;
        var count = result?.Sets.Count ?? 0;
        ResultPicker.ItemsSource = Enumerable.Range(1, count).Select(index => $"Result set {index}").ToArray();
        ResultPicker.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        ResultPicker.SelectedIndex = count == 0 ? -1 : 0;
        ShowResult();
    }

    private void SelectResult(object sender, SelectionChangedEventArgs e) => ShowResult();

    private void ShowResult()
    {
        var result = SelectedResult;
        gridModel.Reset(result, lastResult?.Elapsed);
        FilterColumnBox.ItemsSource = result?.Columns;
        Results.Columns.Clear();

        if (result is null)
        {
            ResultTitle.Text = "Results";
            UpdateButtons();
            return;
        }

        for (var index = 0; index < result.Columns.Length; index++)
        {
            var cellIndex = index;
            var path = $"[{index}]";
            var value = new Binding { Converter = new CellValueConverter(row =>
                pending.TryGetValue((row, cellIndex), out var staged) ? staged.Value : row[cellIndex]) };
            var style = new Style(typeof(TextBlock));
            var nullTrigger = new DataTrigger { Binding = value, Value = null };
            nullTrigger.Setters.Add(new Setter(TextBlock.FontStyleProperty, FontStyles.Italic));
            nullTrigger.Setters.Add(new Setter(TextBlock.OpacityProperty, 0.65));
            style.Triggers.Add(nullTrigger);
            var cell = new FrameworkElementFactory(typeof(DockPanel));
            var reveal = new FrameworkElementFactory(typeof(Button));
            reveal.SetValue(DockPanel.DockProperty, Dock.Right);
            reveal.SetValue(FrameworkElement.StyleProperty, FindResource("ExplorerIcon"));
            reveal.SetValue(ContentControl.ContentProperty, "\uE721");
            reveal.SetValue(FrameworkElement.TagProperty, cellIndex);
            reveal.SetValue(FrameworkElement.ToolTipProperty, "View contents");
            reveal.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, "View contents");
            reveal.SetBinding(UIElement.VisibilityProperty, new Binding
            {
                Converter = new CellValueConverter(row => row[cellIndex]?.Length >= 100 ? Visibility.Visible : Visibility.Collapsed)
            });
            reveal.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(ViewLongCell));
            cell.AppendChild(reveal);

            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetValue(FrameworkElement.StyleProperty, style);
            text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            text.SetBinding(TextBlock.TextProperty, new Binding
            {
                Converter = value.Converter, TargetNullValue = "NULL"
            });
            cell.AppendChild(text);

            var filter = ScopeAction("\uE71C", $"Filter by {result.Columns[index]}", (_, _) =>
            {
                gridModel.FilterColumn = cellIndex;
                FilterColumnBox.Focus();
            });
            DockPanel.SetDock(filter, Dock.Right);
            var title = new DockPanel
            {
                Children =
                {
                    new TextBlock { Style = (Style)FindResource("ResultSortArrow") },
                    new TextBlock { Text = result.Columns[index], TextTrimming = TextTrimming.CharacterEllipsis }
                }
            };
            var heading = new DockPanel { Children = { filter, new StackPanel
            {
                Children =
                {
                    title,
                    new TextBlock { Text = result.Types?.ElementAtOrDefault(index) ?? "", Opacity = .66, FontSize = 11 }
                }
            } } };
            Results.Columns.Add(new DataGridTemplateColumn
            {
                Header = heading, CellTemplate = new DataTemplate { VisualTree = cell }, SortMemberPath = path,
                MinWidth = 90, MaxWidth = 460
            });
        }

        AddUtilityColumns();
        var limit = result.IsLimited ? " (limited to 10,000 per run)" : "";
        ResultTitle.Text = $"Rows: {result.Rows.Count:N0}{limit}";
        UpdateButtons();
    }

    private void EditCellOnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;

        OpenCellEditor(e);
    }

    private void EditCellOnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F2)
            OpenCellEditor(e);
    }

    private void OpenCellEditor(RoutedEventArgs e)
    {
        if (busy || HasCellDraft || editableTable is not { } table || SelectedResult is not { } result ||
            e.OriginalSource is not DependencyObject source)
            return;

        while (source is not DataGridCell)
        {
            var parent = source is FrameworkContentElement text ? text.Parent :
                System.Windows.Media.VisualTreeHelper.GetParent(source);
            if (parent is null || parent == Results)
                return;
            source = parent;
        }

        var cell = (DataGridCell)source;
        if (cell.DataContext is not string?[] row || cell.Column.SortMemberPath is not { } path)
            return;

        if (!ColumnIndex(cell.Column, out var index) ||
            !table.Columns.Any(column => column.IsEditable && column.Name == result.Columns[index]) ||
            table.Columns.Any(column => column.IsPrimaryKey && !result.Columns.Contains(column.Name)))
            return;

        e.Handled = true;
        cellUpdate = new CellUpdate(table, result, row, index);
        CellEditor.PlacementTarget = cell;
        CellValue.Text = row[index] ?? "";
        CellIsNull.IsChecked = row[index] is null;
        CellEditor.IsOpen = true;
        CellValue.Focus();
        CellValue.SelectAll();
    }

    private void CellValueChanged(object sender, TextChangedEventArgs e)
    {
        if (CellEditor.IsOpen)
            CellIsNull.IsChecked = false;
    }

    private string? CellEditorValue => CellIsNull.IsChecked == true ? null : CellValue.Text;

    private bool HasCellDraft => cellUpdate is { } update && CellEditorValue != update.Row[update.Index];

    private void DismissUnchangedCellEditor(object sender, MouseButtonEventArgs e)
    {
        if (CellEditor.IsOpen && !CellEditor.Child.IsMouseOver && !HasCellDraft)
            CloseCellEditor();
    }

    private void HideCellEditor(object? sender, EventArgs e)
    {
        if (HasCellDraft)
            CellEditor.IsOpen = false;
        else
            CloseCellEditor();
    }

    private void RestoreCellEditor(object? sender, EventArgs e)
    {
        if (HasCellDraft && !CellEditor.IsOpen)
        {
            CellEditor.IsOpen = true;
            CellValue.Focus();
        }
    }

    private void CloseCellEditor()
    {
        cellUpdate = null;
        CellEditor.IsOpen = false;
        CellEditor.PlacementTarget = null;
    }

    private void CancelCell(object sender, RoutedEventArgs e) => CloseCellEditor();

    private void CellEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelCell(sender, e);
        }
        else if (e.Key == Key.Enter && e.OriginalSource is not Button)
        {
            e.Handled = true;
            SaveCell(sender, e);
        }
    }

    private async void SaveCell(object sender, RoutedEventArgs e)
    {
        if (busy || session is not { } current || cellUpdate is not { } update)
            return;

        var value = CellEditorValue;
        CloseCellEditor();
        if (value == update.Row[update.Index])
            return;

        await PerformAsync(async () =>
        {
            var updated = await current.UpdateCellAsync(update.Table, update.Result, update.Row, update.Index, value);
            var sql = lastSql ?? current.Preview(update.Table.Table);
            SetResult(null);
            var result = await current.ExecuteAsync(sql, CancellationToken.None, keepOriginals: true);
            SetResult(result, update.Table);
            ResultTitle.ToolTip = sql;
            Status.Text = updated ? "Cell updated." : "The row changed or no longer exists. The results were refreshed.";
        }, "Saving cell…");
    }

    private void AddUtilityColumns()
    {
        var select = new FrameworkElementFactory(typeof(CheckBox));
        select.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        select.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, "Check row");
        select.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler(LoadCheckedRow));
        select.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(CheckRow));
        var details = new FrameworkElementFactory(typeof(Button));
        details.SetValue(ContentControl.ContentProperty, "\uE76C");
        details.SetValue(FrameworkElement.StyleProperty, FindResource("ExplorerIcon"));
        details.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, "Row details");
        details.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(ToggleRowDetails));
        Results.Columns.Insert(0, new DataGridTemplateColumn
        {
            Header = "", Width = 32, CanUserSort = false, CellTemplate = new DataTemplate { VisualTree = details }
        });
        Results.Columns.Insert(0, new DataGridTemplateColumn
        {
            Header = "", Width = 32, CanUserSort = false, CellTemplate = new DataTemplate { VisualTree = select }
        });
    }

    private void LoadCheckedRow(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: string?[] row } box)
            box.IsChecked = gridModel.Selected.Contains(row);
    }

    private void CheckRow(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: string?[] row } box)
            return;
        if (box.IsChecked == true)
            gridModel.Selected.Add(row);
        else
            gridModel.Selected.Remove(row);
    }

    private void LoadResultRow(object sender, DataGridRowEventArgs e)
    {
        e.Row.DetailsVisibility = Visibility.Collapsed;
        if (SelectedResult is { } result && e.Row.Item is string?[] row)
            e.Row.Tag = result.Columns.Select((column, index) => new KeyValuePair<string, string?>(column, row[index])).ToArray();
    }

    private void ToggleRowDetails(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: string?[] value } &&
            Results.ItemContainerGenerator.ContainerFromItem(value) is DataGridRow row)
            row.DetailsVisibility = row.DetailsVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SortResults(object sender, DataGridSortingEventArgs e)
    {
        if (!ColumnIndex(e.Column, out var index))
            return;

        e.Handled = true;
        gridModel.ToggleSort(index);
    }

    private void UpdateResultSortHeaders(object? sender, DataTransferEventArgs e)
    {
        if (e.Property != ItemsControl.ItemsSourceProperty)
            return;

        foreach (var column in Results.Columns)
            column.SortDirection = ColumnIndex(column, out var index) ? gridModel.GetSortDirection(index) : null;
    }

    private static bool ColumnIndex(DataGridColumn? column, out int index)
    {
        index = -1;
        var path = column?.SortMemberPath;
        return path is { Length: >= 3 } && int.TryParse(path.AsSpan(1, path.Length - 2), out index);
    }

    private sealed class CellValueConverter(Func<string?[], object?> convert) : IValueConverter
    {
        public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is string?[] row ? convert(row) : null;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    private void ViewLongCell(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index, DataContext: string?[] row } && SelectedResult is { } result)
            WorkspaceDialogs.ShowText(this, result.Columns[index], row[index] ?? "NULL");
    }

    private void ViewCellContent(object sender, RoutedEventArgs e)
    {
        if (SelectedResult is { } result && Results.CurrentCell.Item is string?[] row && ColumnIndex(Results.CurrentCell.Column, out var index))
            WorkspaceDialogs.ShowText(this, result.Columns[index], row[index] ?? "NULL");
    }

    private void ClearResultFilter(object sender, RoutedEventArgs e)
    {
        gridModel.FilterColumn = -1;
        gridModel.FilterValue = "";
    }

    private bool CanReplaceResults()
    {
        if (pending.Count == 0)
            return true;
        if (WorkspaceDialogs.ShowMessage(this, "Discard unsaved changes?", "Unsaved changes",
            MessageBoxButton.YesNo, MessageBoxResult.No) != MessageBoxResult.Yes)
            return false;
        pending.Clear();
        return true;
    }

    private async void RefreshData(object sender, RoutedEventArgs e)
    {
        if (session is { } current && lastSql is { } sql)
            await ExecuteAsync(current, sql, "Refresh", browsedObject);
    }

    private async void ExplainQuery(object sender, RoutedEventArgs e)
    {
        if (session is not { } current || busy || !CanReplaceResults())
            return;
        var sql = (string.IsNullOrWhiteSpace(Sql.SelectedText) ? Sql.Text : Sql.SelectedText).Trim().TrimEnd(';');
        if (!System.Text.RegularExpressions.Regex.IsMatch(sql, @"^SELECT\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
            sql.Contains(';'))
        {
            Status.Text = "Select a single SELECT query to explain.";
            return;
        }

        await PerformAsync(async () =>
        {
            var result = await current.ExplainAsync(sql);
            SetResult(result);
            Status.Text = "Estimated plan.";
        }, "Reading the execution plan…");
    }

    private async void AddDataRow(object sender, RoutedEventArgs e)
    {
        if (busy || session is not { } current || editableTable is not { } table || !CanReplaceResults())
            return;
        var columns = table.Columns.Where(column => column.IsEditable).ToArray();
        var values = WorkspaceDialogs.Ask(this, "Add row · Leave fields blank to use defaults", columns.Select(column => column.Name).ToArray());
        if (values is null)
            return;

        await PerformAsync(async () =>
        {
            await current.InsertRowAsync(table.Table, columns, values.Select(value => value == "" ? null : value).ToArray());
            await ReloadTableAsync(current, table);
            Status.Text = "Row inserted.";
        }, "Inserting row…");
    }

    private async void DeleteDataRows(object sender, RoutedEventArgs e)
    {
        if (busy || session is not { } current || editableTable is not { } table ||
            SelectedResult is not { } result || gridModel.Selected.Count == 0)
            return;
        var rows = gridModel.Selected.ToArray();
        if (WorkspaceDialogs.ShowMessage(this, $"Delete {rows.Length} rows from {table.Table.Name}?", "Delete rows",
            MessageBoxButton.YesNo, MessageBoxResult.No) != MessageBoxResult.Yes || !CanReplaceResults())
            return;

        await PerformAsync(async () =>
        {
            await current.InTransactionAsync(async () =>
            {
                foreach (var row in rows)
                    if (!await current.DeleteRowAsync(table, result, row))
                        throw new InvalidOperationException("A row no longer exists. The batch was canceled.");
            });
            await ReloadTableAsync(current, table);
            Status.Text = $"Rows deleted: {rows.Length}.";
        }, "Deleting rows…");
    }

    private async void SaveDataChanges(object sender, RoutedEventArgs e)
    {
        if (busy || session is not { } current || editableTable is not { } table || pending.Count == 0)
            return;
        var edits = pending.Values.ToArray();
        await PerformAsync(async () =>
        {
            await current.InTransactionAsync(async () =>
            {
                // Keys are applied last so the saved original identity addresses earlier changes.
                foreach (var (edit, value) in edits.OrderBy(entry =>
                    table.Columns.Any(column => column.IsPrimaryKey && column.Name == entry.Change.Result.Columns[entry.Change.Index])))
                    if (!await current.UpdateCellAsync(edit.Table, edit.Result, edit.Row, edit.Index, value))
                        throw new InvalidOperationException("A cell changed on the server. The batch was canceled.");
            });
            pending.Clear();
            await ReloadTableAsync(current, table);
            Status.Text = $"Changes saved: {edits.Length}.";
        }, "Saving changes…");
    }

    private async Task ReloadTableAsync(DatabaseSession current, EditableTable table)
    {
        var sql = current.Preview(table.Table);
        SetResult(await current.ExecuteAsync(sql, CancellationToken.None, keepOriginals: true), table);
        ResultTitle.ToolTip = sql;
    }

    private async void Export(object sender, RoutedEventArgs e)
    {
        if (busy || SelectedResult is not { } result)
            return;

        var dialog = new SaveFileDialog
        {
            Filter = "CSV UTF-8 (*.csv)|*.csv", DefaultExt = ".csv", FileName = "results.csv"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        await PerformAsync(async () =>
        {
            // Keep the exported order consistent with any grid sorting.
            var visible = result with { Rows = gridModel.FilteredRows.ToList() };
            await ResultFormatting.ExportAsync(dialog.FileName, visible);
            Status.Text = $"Exported {visible.Rows.Count:N0} rows to {Path.GetFileName(dialog.FileName)}.";
        }, "Exporting…");
    }

    private async Task PerformAsync(Func<Task> action, string status)
    {
        if (busy)
            return;

        busy = true;
        UpdateButtons();
        Status.Foreground = Foreground;
        Status.Text = status;
        try
        {
            await action();
        }
        catch (Exception error)
        {
            Status.Text = error.Message;
        }
        finally
        {
            if (session is { IsOpen: false })
            {
                await CloseSessionAsync(activeConnection!);
                Status.Text += " · The session closed. You can reconnect.";
            }

            busy = false;
            UpdateButtons();
            if (closeRequested)
                Close();
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || readyToClose || !busy && connections.Count == 0)
            return;

        e.Cancel = true;
        closeRequested = true;
        if (busy)
        {
            queryCancellation?.Cancel();
            return;
        }

        if (connections.Any(connection => connection.Pending.Count > 0) &&
            WorkspaceDialogs.ShowMessage(this, "Close all connections and discard unsaved changes?",
                "Close DBAdmin", MessageBoxButton.YesNo, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            closeRequested = false;
            return;
        }
        foreach (var connection in connections.ToArray())
            await CloseSessionAsync(connection);
        readyToClose = true;
        await Dispatcher.InvokeAsync(Close);
    }
}
