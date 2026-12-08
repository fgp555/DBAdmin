using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace DBAdmin;

internal static class DatabaseTerminal
{
    public static ProcessStartInfo CreateStartInfo(ConnectionProfile profile, uint? forwardedPort, string database, string? schema,
        string? password = null)
    {
        if (profile.Raw)
            throw new InvalidOperationException("Open a profile with connection settings to launch the client in PowerShell.");

        var host = forwardedPort.HasValue ? "127.0.0.1" : profile.Host;
        var port = (forwardedPort ?? profile.Port).ToString(CultureInfo.InvariantCulture);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false
        };
        var environment = start.Environment;
        string client;
        string[] arguments;
        string? passwordVariable = null;
        switch (profile.Engine)
        {
            case "PostgreSQL":
                client = "psql.exe";
                arguments = password is null ? ["-X"] : ["-X", "-w"];
                environment["PGHOST"] = host;
                environment["PGPORT"] = port;
                environment["PGUSER"] = profile.User;
                environment["PGDATABASE"] = string.IsNullOrEmpty(database) ? profile.User : database;
                environment["PGSSLMODE"] = profile.Tls switch
                {
                    "Disabled" => "disable", "Required" => "require", "VerifyFull" => "verify-full", _ => "prefer"
                };
                passwordVariable = "PGPASSWORD";
                if (schema is not null)
                    environment["PGOPTIONS"] = "-csearch_path=" + EscapePgOption("\"" + schema.Replace("\"", "\"\"") + "\"");
                break;
            case "SQL Server":
                client = "sqlcmd.exe";
                arguments = ["-S", $"tcp:{host},{port}", "-U", profile.User];
                if (profile.Tls != "Disabled")
                    arguments = [.. arguments, "-N"];
                if (database.Length > 0)
                    arguments = [.. arguments, "-d", database];
                passwordVariable = "SQLCMDPASSWORD";
                break;
            case "SQLite":
                client = "sqlite3.exe";
                arguments = [Path.GetFullPath(profile.Database)];
                break;
            default:
                client = profile.Engine == "MariaDB" ? "mariadb.exe" : "mysql.exe";
                arguments = ["--no-defaults", "--protocol=TCP", $"--host={host}", $"--port={port}", $"--user={profile.User}"];
                if (password is null)
                    arguments = [.. arguments, "--password"];
                else if (password.Length == 0)
                    arguments = [.. arguments, "--skip-password"];
                if (database.Length > 0)
                    arguments = [.. arguments, $"--database={database}"];
                passwordVariable = "MYSQL_PWD";
                break;
        }

        environment.Remove("DBADMIN_TERMINAL_PASSWORD");
        environment.Remove("DBADMIN_TERMINAL_PASSWORD_VARIABLE");
        if (passwordVariable is not null)
        {
            environment.Remove(passwordVariable);
            if (!string.IsNullOrEmpty(password))
            {
                environment["DBADMIN_TERMINAL_PASSWORD_VARIABLE"] = passwordVariable;
                environment["DBADMIN_TERMINAL_PASSWORD"] = password;
            }
        }

        environment["DBADMIN_TERMINAL_CLIENT"] = client;
        environment["DBADMIN_TERMINAL_ARGUMENTS"] = JsonSerializer.Serialize(arguments);
        environment["DBADMIN_TERMINAL_ENGINE"] = profile.Engine;
        environment["DBADMIN_TERMINAL_TLS"] = profile.Tls;
        const string script = """
            $clientName = $env:DBADMIN_TERMINAL_CLIENT
            $clientArgs = @(ConvertFrom-Json $env:DBADMIN_TERMINAL_ARGUMENTS)
            $engine = $env:DBADMIN_TERMINAL_ENGINE
            $tls = $env:DBADMIN_TERMINAL_TLS
            $passwordVariable = $env:DBADMIN_TERMINAL_PASSWORD_VARIABLE
            $password = $env:DBADMIN_TERMINAL_PASSWORD
            Remove-Item Env:DBADMIN_TERMINAL_PASSWORD_VARIABLE, Env:DBADMIN_TERMINAL_PASSWORD -ErrorAction SilentlyContinue
            Remove-Item Env:DBADMIN_TERMINAL_CLIENT, Env:DBADMIN_TERMINAL_ARGUMENTS, Env:DBADMIN_TERMINAL_ENGINE, Env:DBADMIN_TERMINAL_TLS

            $client = Get-Command -Name $clientName -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
            if (-not $client) {
                Remove-Variable password
                Write-Host "$clientName was not found on PATH." -ForegroundColor Yellow
                return
            }

            if ($engine -in @('MySQL', 'MariaDB')) {
                $version = & $client.Source --no-defaults --version
                if ($version -match 'MariaDB') {
                    if ($tls -eq 'Disabled') { $clientArgs += '--skip-ssl' }
                    elseif ($tls -in @('Required', 'VerifyFull')) { $clientArgs += '--ssl', '--ssl-verify-server-cert' }
                } else {
                    $ssl = @{ Disabled = 'DISABLED'; Preferred = 'PREFERRED'; Required = 'REQUIRED'; VerifyFull = 'VERIFY_IDENTITY' }[$tls]
                    if ($ssl) { $clientArgs += "--ssl-mode=$ssl" }
                }
            }
            try {
                if ($passwordVariable) {
                    [Environment]::SetEnvironmentVariable($passwordVariable, $password, 'Process')
                }
                Remove-Variable password
                & $client.Source @clientArgs
            } finally {
                if ($passwordVariable) {
                    [Environment]::SetEnvironmentVariable($passwordVariable, $null, 'Process')
                }
            }
            """;
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NoExit", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(argument);

        return start;
    }

    private static string EscapePgOption(string value) =>
        string.Concat(value.Select(character => char.IsWhiteSpace(character) || character == '\\' ? "\\" + character : character.ToString()));
}
