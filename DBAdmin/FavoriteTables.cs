using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DBAdmin;

public partial class MainWindow
{
    private sealed record FavoriteTable(string Group, string Profile, string Database, DatabaseObject Table)
    {
        [JsonIgnore]
        public string Context => string.Join(" · ", new[] { Profile, Database, Table.Schema }
            .Where(part => part.Length != 0).Distinct(StringComparer.Ordinal));

        public bool Matches(ConnectionProfile profile) => Group == profile.Group && Profile == profile.Name;
    }

    private const string AddFavoriteLabel = "Add to favorites";
    private const string RemoveFavoriteLabel = "Remove from favorites";
    private List<FavoriteTable> favorites = [];
    private TreeViewItem? favoritesRoot;

    private void LoadFavorites()
    {
        try
        {
            if (File.Exists(profiles.FavoritesPath))
                favorites = JsonSerializer.Deserialize<List<FavoriteTable>>(File.ReadAllText(profiles.FavoritesPath)) ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Status.Text = "Could not load favorites.";
        }
        RefreshFavorites();
    }

    private void AddFavoriteMenuAction(ContextMenu menu, TreeViewItem node, DatabaseObject table)
    {
        FavoriteTable? GetFavorite() => GetConnection(node) is { } connection
            ? new FavoriteTable(connection.Profile.Group, connection.Profile.Name,
                connection.Session.ShowDatabaseRoot ? connection.Session.Database : table.Catalog, table)
            : null;

        var item = AddMenuAction(menu, AddFavoriteLabel, "\uE734", (_, _) =>
        {
            if (GetFavorite() is not { } favorite)
                return;
            if (!profiles.Items.Any(favorite.Matches))
            {
                Status.Text = "Save the connection profile to add this table to favorites.";
                return;
            }
            SetFavorite(favorite, !favorites.Contains(favorite));
        });
        menu.Opened += (_, _) =>
        {
            item.Header = GetFavorite() is { } favorite && favorites.Contains(favorite)
                ? RemoveFavoriteLabel : AddFavoriteLabel;
        };
    }

    private void SetFavorite(FavoriteTable favorite, bool add)
    {
        var updated = add ? favorites.Append(favorite).ToList() : favorites.Where(item => item != favorite).ToList();
        var path = profiles.FavoritesPath;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(updated));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = "Could not save favorites.";
            return;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        favorites = updated;
        RefreshFavorites();
        Status.Text = add ? $"Added to favorites · {favorite.Table.Name}" : $"Removed from favorites · {favorite.Table.Name}";
    }

    private void RefreshFavorites()
    {
        Explorer.Items.Filter = null;
        if (favorites.Count == 0)
        {
            if (favoritesRoot is not null)
                Explorer.Items.Remove(favoritesRoot);
            favoritesRoot = null;
        }
        else
        {
            if (favoritesRoot is null)
            {
                favoritesRoot = new TreeViewItem { Header = ObjectHeader("Favorites", "\uE734"), IsExpanded = true };
                Explorer.Items.Insert(0, favoritesRoot);
            }
            favoritesRoot.Items.Filter = null;
            favoritesRoot.Items.Clear();
            foreach (var favorite in favorites)
                favoritesRoot.Items.Add(BuildFavoriteNode(favorite));
        }
        ApplyExplorerFilter();
    }

    private TreeViewItem BuildFavoriteNode(FavoriteTable favorite)
    {
        var context = new TextBlock { Text = favorite.Context, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        context.SetResourceReference(TextBlock.ForegroundProperty, "WpfUi.TextMuted");
        var button = new Button
        {
            MaxWidth = 212,
            Padding = new Thickness(4, 2, 4, 2),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            ToolTip = $"{favorite.Table.Name} · {favorite.Context}",
            Content = new StackPanel
            {
                Children = { new TextBlock { Text = favorite.Table.Name, TextTrimming = TextTrimming.CharacterEllipsis }, context }
            }
        };
        System.Windows.Automation.AutomationProperties.SetName(button, $"Open table {favorite.Table.Name} · {favorite.Context}");
        button.Click += async (_, _) => await OpenFavoriteAsync(favorite);
        var menu = new ContextMenu();
        AddMenuAction(menu, RemoveFavoriteLabel, "\uE734", (_, _) => SetFavorite(favorite, add: false));
        return new TreeViewItem { Header = button, Tag = favorite, ContextMenu = menu };
    }

    private async Task OpenFavoriteAsync(FavoriteTable favorite)
    {
        if (busy || closeRequested)
            return;

        var connection = connections.FirstOrDefault(candidate => favorite.Matches(candidate.Profile));
        if (connection is null)
        {
            var profile = profiles.Items.FirstOrDefault(favorite.Matches);
            if (profile is null)
            {
                Status.Text = $"The connection profile for {favorite.Table.Name} is no longer saved.";
                return;
            }

            await PerformAsync(async () =>
            {
                var (database, tunnel) = await OpenConnectionAsync(profile, ConnectionProfiles.Read(profile));
                var reopened = new ExplorerConnection(database, tunnel, profile, ConnectionAddress(profile, database));
                connections.Add(reopened);
                try
                {
                    reopened.Scope = await database.ReadActiveDatabaseAsync();
                    AddServerRoot(reopened);
                    await LoadDatabasesAsync(database);
                    connection = reopened;
                    ShowSavedConnections();
                }
                catch
                {
                    await CloseSessionAsync(reopened);
                    throw;
                }
            }, "Reconnecting to open the favorite…");
        }

        if (connection is null || closeRequested)
            return;

        SwitchConnection(connection);
        ConnectPanel.Visibility = Visibility.Collapsed;
        var current = connection.Session;
        if (current.ShowDatabaseRoot && current.Database != favorite.Database)
        {
            await ActivateCatalogAsync(current, favorite.Database);
            if (current.Database != favorite.Database || closeRequested || activeConnection != connection)
                return;
        }
        await OpenTableTabAsync(favorite.Table);
    }
}
