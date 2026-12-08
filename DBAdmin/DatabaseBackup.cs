using System.Diagnostics;
using System.IO;

namespace DBAdmin;

internal static class DatabaseBackup
{
    public sealed record MySqlImportClient(string Executable, bool IsMariaDb);

    public static async Task<MySqlImportClient> ResolveImportClientAsync(string engine)
    {
        var candidates = engine == "MariaDB" ? new[] { "mariadb.exe", "mysql.exe" } : new[] { "mysql.exe", "mariadb.exe" };
        foreach (var executable in candidates)
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("--no-defaults");
            start.ArgumentList.Add("--version");
            try
            {
                using var process = Process.Start(start)!;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                var version = await stdout + await stderr;
                if (process.ExitCode == 0 && version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase))
                    return new MySqlImportClient(executable, IsMariaDb: true);
                if (process.ExitCode == 0 && version.Contains("MySQL", StringComparison.OrdinalIgnoreCase))
                    return new MySqlImportClient(executable, IsMariaDb: false);
            }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode is 2 or 3) { }
        }

        throw new InvalidOperationException("No compatible mysql.exe or mariadb.exe client was found on PATH.");
    }

    public static async Task RunAsync(ConnectionProfile profile, ProfileCredentials credentials, uint? tunnelPort,
        string database, string file, bool restore, MySqlImportClient? importClient = null)
    {
        var postgres = profile.Engine == "PostgreSQL";
        var executable = importClient?.Executable ?? (postgres, restore) switch
        {
            (true, true) => "pg_restore",
            (true, false) => "pg_dump",
            (false, true) => profile.Engine == "MariaDB" ? "mariadb" : "mysql",
            _ => profile.Engine == "MariaDB" ? "mariadb-dump" : "mysqldump"
        };
        var processInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            RedirectStandardOutput = true, RedirectStandardInput = restore && !postgres
        };
        var args = processInfo.ArgumentList;
        var host = tunnelPort.HasValue ? "127.0.0.1" : profile.Host;
        var port = tunnelPort ?? profile.Port;
        if (postgres)
        {
            processInfo.Environment["PGHOST"] = host;
            processInfo.Environment["PGPORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            processInfo.Environment["PGUSER"] = profile.User;
            processInfo.Environment["PGPASSWORD"] = credentials.Password;
            processInfo.Environment["PGDATABASE"] = database;
            processInfo.Environment["PGSSLMODE"] = profile.Tls switch
            {
                "Disabled" => "disable", "Required" => "require", "VerifyFull" => "verify-full", _ => "prefer"
            };
            args.Add("--no-password");
            if (restore)
            {
                var name = database.Replace("\\", "\\\\").Replace("'", "\\'");
                args.Add($"--dbname=dbname='{name}'");
                args.Add("--single-transaction");
                args.Add("--exit-on-error");
                args.Add("--clean");
                args.Add("--if-exists");
                args.Add("--");
                args.Add(file);
            }
            else
                args.Add("--format=custom");
        }
        else
        {
            args.Add("--no-defaults");
            args.Add("--protocol=TCP");
            args.Add($"--host={host}");
            args.Add($"--port={port}");
            args.Add($"--user={profile.User}");
            processInfo.Environment["MYSQL_PWD"] = credentials.Password;
            if (importClient?.IsMariaDb ?? (profile.Engine == "MariaDB"))
            {
                if (profile.Tls is "Required" or "VerifyFull")
                    { args.Add("--ssl"); args.Add("--ssl-verify-server-cert"); }
                else if (profile.Tls == "Disabled")
                    args.Add("--skip-ssl");
            }
            else
            {
                var mode = profile.Tls switch
                {
                    "Disabled" => "DISABLED", "Required" => "REQUIRED", "VerifyFull" => "VERIFY_IDENTITY", _ => "PREFERRED"
                };
                args.Add($"--ssl-mode={mode}");
            }
            if (!restore)
                foreach (var flag in new[] { "--single-transaction", "--routines", "--events", "--triggers", "--hex-blob" }) args.Add(flag);
            if (importClient is not null)
            {
                args.Add("--binary-mode");
                args.Add("--local-infile=0");
            }
            args.Add("--");
            args.Add(database);
        }

        var temporary = restore ? null : file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var process = new Process { StartInfo = processInfo };
            try { process.Start(); }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 2)
            {
                throw new InvalidOperationException($"This operation requires {executable} on PATH.");
            }

            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                if (temporary is not null)
                {
                    await using var output = File.Create(temporary);
                    await process.StandardOutput.BaseStream.CopyToAsync(output);
                }
                else
                {
                    var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                    if (!postgres)
                    {
                        await using var input = File.OpenRead(file);
                        await using (var pipe = process.StandardInput.BaseStream)
                            await input.CopyToAsync(pipe);
                    }
                    await output;
                }
                await process.WaitForExitAsync();
                if (process.ExitCode != 0)
                {
                    var detail = (await stderr).Trim();
                    if (credentials.Password.Length != 0)
                        detail = detail.Replace(credentials.Password, "••••", StringComparison.Ordinal);
                    throw new InvalidOperationException($"{executable} exited with code {process.ExitCode}. {detail}");
                }
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
            }
            if (temporary is not null)
                File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            if (temporary is not null)
                File.Delete(temporary);
        }
    }
}
