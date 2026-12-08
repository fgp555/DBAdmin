using System.Security.Cryptography;
using Renci.SshNet;

namespace DBAdmin;

internal sealed class SshTunnel(SshClient client, ForwardedPortLocal forward) : IDisposable
{
    public uint Port => forward.BoundPort;

    public static SshTunnel Open(ConnectionProfile profile, string password)
    {
        var expected = profile.SshFingerprint.Trim();
        if (!expected.StartsWith("SHA256:", StringComparison.Ordinal))
            throw new InvalidOperationException("Enter the SSH server's SHA-256 fingerprint.");

        var client = new SshClient(profile.SshHost, (int)profile.SshPort, profile.SshUser, password);
        client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(8);
        client.HostKeyReceived += (_, e) =>
        {
            var actual = "SHA256:" + Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=');
            e.CanTrust = string.Equals(actual, expected.TrimEnd('='), StringComparison.Ordinal);
        };

        try
        {
            client.Connect();
            var forward = new ForwardedPortLocal("127.0.0.1", 0, profile.Host, profile.Port);
            client.AddForwardedPort(forward);
            forward.Start();
            return new SshTunnel(client, forward);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public void Dispose() => client.Dispose();
}
