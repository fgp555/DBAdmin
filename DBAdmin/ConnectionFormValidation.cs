using System.Globalization;

namespace DBAdmin;

internal enum ConnectionField
{
    Name,
    Host,
    Port,
    User,
    Database,
    RawConnection,
    Ssh
}

internal sealed record ConnectionFormInput(string Engine, string Name, string Host, string Port, string User,
    string Database, bool UseRaw = false, bool HasRawConnectionString = false, bool UseSsh = false,
    string SshHost = "", string SshPort = "", string SshUser = "", string SshFingerprint = "");

internal sealed record ConnectionFormCheck(uint Port, uint SshPort, IReadOnlyDictionary<ConnectionField, string> Errors);

internal static class ConnectionFormValidation
{
    public static ConnectionFormCheck Check(ConnectionFormInput form, bool saving)
    {
        var errors = new Dictionary<ConnectionField, string>();
        var sqlite = form.Engine == "SQLite";
        var portIsValid = TryPort(form.Port, out var port);
        var sshPortIsValid = TryPort(form.SshPort, out var sshPort);

        if (saving && string.IsNullOrWhiteSpace(form.Name))
            errors[ConnectionField.Name] = "Enter a name to save the connection.";

        if (form.UseRaw)
        {
            if (!form.HasRawConnectionString)
                errors[ConnectionField.RawConnection] = "Enter the connection string.";
        }
        else if (sqlite)
        {
            if (string.IsNullOrWhiteSpace(form.Database))
                errors[ConnectionField.Database] = "Choose a SQLite file.";
        }
        else
        {
            if (!ValidHost(form.Host))
                errors[ConnectionField.Host] = "Enter a DNS name or an IP address without the port.";
            if (!portIsValid)
                errors[ConnectionField.Port] = "Enter a port from 1 to 65535.";
            if (string.IsNullOrWhiteSpace(form.User))
                errors[ConnectionField.User] = "Enter the username.";
        }

        if (form.UseSsh)
        {
            if (sqlite || form.UseRaw)
                errors[ConnectionField.Ssh] = "An SSH tunnel requires the server settings for a remote connection.";
            else if (!ValidHost(form.SshHost) || !sshPortIsValid || string.IsNullOrWhiteSpace(form.SshUser) ||
                string.IsNullOrWhiteSpace(form.SshFingerprint))
                errors[ConnectionField.Ssh] = "Enter the SSH server, port, username, and fingerprint.";
        }

        return new ConnectionFormCheck(portIsValid ? port : 0, sshPortIsValid ? sshPort : 0, errors);
    }

    public static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms";

    private static bool ValidHost(string value) =>
        Uri.CheckHostName(value.Trim()) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;

    private static bool TryPort(string value, out uint port) =>
        uint.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;
}
