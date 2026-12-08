using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace DBAdmin;

internal static partial class SqlDumpImport
{
    [GeneratedRegex(@"^\s*(?:(?:/\*![0-9]*|/\*M![0-9]*)\s*)?(?:USE\b|(?:CREATE|ALTER|DROP)\s+(?:DATABASE|SCHEMA)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex DatabaseDirective();

    [GeneratedRegex(@"^[a-zA-Z0-9_]{1,64}\z")]
    private static partial Regex DatabaseName();

    public static bool IsValidName(string name) => DatabaseName().IsMatch(name);

    public static string SuggestName(string file)
    {
        var name = Regex.Replace(Path.GetFileNameWithoutExtension(file), @"[-_]\d{6}$", "");
        name = Regex.Replace(name, "[^a-zA-Z0-9_]+", "_").Trim('_');
        return name.Length == 0 ? "sql_import" : name[..Math.Min(64, name.Length)];
    }

    public static async Task<bool> HasDatabaseDirectivesAsync(string file)
    {
        using var reader = new StreamReader(file);
        while (await reader.ReadLineAsync() is { } line)
            if (DatabaseDirective().IsMatch(line))
                return true;
        return false;
    }

    public static async Task RunAsync(DatabaseSession session, ConnectionProfile profile, uint? tunnelPort, string name, string file)
    {
        if (!IsValidName(name))
            throw new ArgumentException("The database name must contain 1 to 64 letters, digits, or underscores.");

        var client = await DatabaseBackup.ResolveImportClientAsync(profile.Engine);
        // MySQL interprets underscores in database grants as wildcards unless partial_revokes is enabled.
        var variables = await session.ExecuteAsync("SHOW VARIABLES LIKE 'partial_revokes'", default);
        var literalGrants = variables.Sets.FirstOrDefault()?.Rows.FirstOrDefault()?.ElementAtOrDefault(1) == "ON";
        var grantName = literalGrants ? name : name.Replace("_", @"\_", StringComparison.Ordinal);
        var user = "dbadmin_" + RandomNumberGenerator.GetHexString(16).ToLowerInvariant();
        var account = $"'{user}'@'%'";
        var password = RandomNumberGenerator.GetHexString(48);

        try
        {
            await session.ExecuteAsync($"CREATE USER {account} IDENTIFIED BY '{password}'", default);
        }
        catch (Exception error)
        {
            throw new InvalidOperationException("The connection needs permission to create the temporary import account.", error);
        }

        try
        {
            // CREATE DATABASE without IF NOT EXISTS makes an existing name a hard failure.
            await session.CreateCatalogAsync(name);
            try
            {
                await session.ExecuteAsync($"GRANT SELECT, INSERT, UPDATE, DELETE, CREATE, DROP, ALTER, INDEX, REFERENCES, LOCK TABLES, CREATE TEMPORARY TABLES ON `{grantName}`.* TO {account}", default);
                await DatabaseBackup.RunAsync(profile with { User = user }, new ProfileCredentials(password, "", ""),
                    tunnelPort, name, file, restore: true, importClient: client);
            }
            catch (Exception error)
            {
                throw new InvalidOperationException($"The import did not finish. The new database {name} may contain partial data. {error.Message}", error);
            }
        }
        finally
        {
            await session.ExecuteAsync($"DROP USER {account}", default);
        }
    }
}
