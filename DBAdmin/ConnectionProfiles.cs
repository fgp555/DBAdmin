using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DBAdmin;

internal sealed record ConnectionProfile(string Name, string Group, string Engine, string Host, uint Port,
    string User, string Database, string Tls, string ProtectedCredentials, bool Raw, string SshHost, uint SshPort,
    string SshUser, string SshFingerprint)
{
    internal const string LegacyRecentGroup = "Recientes";
    internal const string RecentGroup = "Recent";

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayGroup => Group == LegacyRecentGroup ? RecentGroup : Group;

    public string Label => $"{(Group.Length == 0 ? "" : DisplayGroup + "/")}{Name} · {Engine}";
}

internal sealed record ProfileCredentials(string Password, string Raw, string SshPassword);

internal partial class ConnectionProfiles(string? filePath = null) : ObservableObject
{
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DBAdmin");
    private readonly string storagePath = filePath ?? Path.Combine(Folder, "connections.json");
    public string FavoritesPath => Path.ChangeExtension(storagePath, ".favorites.json");

    public ObservableCollection<ConnectionProfile> Items { get; } = [];

    [ObservableProperty] private string banner = "";
    [ObservableProperty] private bool succeeded;

    public void Load()
    {
        if (!File.Exists(storagePath))
            return;

        foreach (var profile in JsonSerializer.Deserialize<ConnectionProfile[]>(File.ReadAllText(storagePath)) ?? [])
            Items.Add(profile);
    }

    public ConnectionProfile Save(ConnectionProfile profile, ProfileCredentials credentials)
    {
        var encrypted = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(credentials), null, DataProtectionScope.CurrentUser);
        profile = profile with { ProtectedCredentials = Convert.ToBase64String(encrypted) };
        var prior = Items.FirstOrDefault(item => item.Name == profile.Name && item.Group == profile.Group);
        var updated = Items.Where(item => item != prior).Append(profile).ToArray();

        var directory = Path.GetDirectoryName(storagePath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(updated));
            File.Move(temporary, storagePath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }

        if (prior is not null)
            Items.Remove(prior);
        Items.Add(profile);
        return profile;
    }

    public ConnectionProfile Remember(ConnectionProfile profile, ProfileCredentials credentials, string address)
    {
        if (profile.Name.Length != 0 && !Items.Any(other =>
            other.Name == profile.Name && other.Group == profile.Group && !SameConnection(other)))
            return Save(profile, credentials);

        var group = Items.Any(other => other.Group == ConnectionProfile.LegacyRecentGroup && SameConnection(other))
            ? ConnectionProfile.LegacyRecentGroup : ConnectionProfile.RecentGroup;
        var title = profile.Name.Length != 0 ? profile.Name : $"{address} · {profile.Engine}";
        var name = title;
        for (var suffix = 2; Items.FirstOrDefault(item => item.Name == name && item.Group == group) is { } existing; suffix++)
        {
            if (SameConnection(existing))
                break;
            name = $"{title} ({suffix})";
        }

        return Save(profile with { Name = name, Group = group }, credentials);

        bool SameConnection(ConnectionProfile other)
        {
            var same = other.Engine == profile.Engine && other.Host == profile.Host && other.Port == profile.Port &&
                other.User == profile.User && other.Database == profile.Database && other.Raw == profile.Raw &&
                other.SshHost == profile.SshHost && other.SshPort == profile.SshPort && other.SshUser == profile.SshUser;
            if (!same || !profile.Raw)
                return same;

            try { return Read(other).Raw == credentials.Raw; }
            catch (CryptographicException) { return false; }
            catch (FormatException) { return false; }
            catch (JsonException) { return false; }
        }
    }

    public static ProfileCredentials Read(ConnectionProfile profile) =>
        JsonSerializer.Deserialize<ProfileCredentials>(
            ProtectedData.Unprotect(Convert.FromBase64String(profile.ProtectedCredentials), null, DataProtectionScope.CurrentUser))!;
}
