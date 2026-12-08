using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace DBAdmin.Tests;

[TestClass]
public sealed class ConnectionFormValidationTests
{
    private static ConnectionFormInput Remote => new("MySQL", "Local", "localhost", "3306", "root", "");

    [TestMethod]
    [DataRow("localhost", "1", 1)]
    [DataRow("db.example.org", "65535", 65535)]
    [DataRow(" 127.0.0.1 ", "3306", 3306)]
    [DataRow("::1", "5432", 5432)]
    public void AcceptsHostsAndPorts(string host, string port, int expected)
    {
        var result = ConnectionFormValidation.Check(Remote with { Host = host, Port = port }, saving: false);
        Assert.IsEmpty(result.Errors);
        Assert.AreEqual((uint)expected, result.Port);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("0")]
    [DataRow("-1")]
    [DataRow("65536")]
    [DataRow("54x2")]
    public void ReportsInvalidPort(string port)
    {
        var result = ConnectionFormValidation.Check(Remote with { Port = port }, saving: false);
        Assert.IsTrue(result.Errors.ContainsKey(ConnectionField.Port));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("http://localhost")]
    [DataRow("localhost:3306")]
    [DataRow("db internal")]
    public void ReportsInvalidHost(string host)
    {
        var result = ConnectionFormValidation.Check(Remote with { Host = host }, saving: false);
        Assert.IsTrue(result.Errors.ContainsKey(ConnectionField.Host));
    }

    [TestMethod]
    public void RequiresProfileNameOnlyWhenSaving()
    {
        var form = Remote with { Name = " " };
        Assert.IsEmpty(ConnectionFormValidation.Check(form, saving: false).Errors);
        Assert.IsTrue(ConnectionFormValidation.Check(form, saving: true).Errors.ContainsKey(ConnectionField.Name));
    }

    [TestMethod]
    public void ReportsHostPortAndUserTogether()
    {
        var result = ConnectionFormValidation.Check(Remote with { Host = "", Port = "", User = "" }, saving: false);
        CollectionAssert.AreEquivalent(new[] { ConnectionField.Host, ConnectionField.Port, ConnectionField.User },
            result.Errors.Keys.ToArray());
    }

    [TestMethod]
    public void RequiresAnSqliteFileWithoutHostOrPort()
    {
        var sqlite = Remote with { Engine = "SQLite", Host = "", Port = "", User = "" };
        var result = ConnectionFormValidation.Check(sqlite, saving: true);
        CollectionAssert.AreEqual(new[] { ConnectionField.Database }, result.Errors.Keys.ToArray());
        Assert.IsEmpty(ConnectionFormValidation.Check(sqlite with { Database = @"C:\data\test.db" }, saving: true).Errors);
    }

    [TestMethod]
    public void RawModeRequiresOnlyItsOwnConnectionString()
    {
        var raw = Remote with { UseRaw = true, Host = "", Port = "", Database = "" };
        CollectionAssert.AreEqual(new[] { ConnectionField.RawConnection },
            ConnectionFormValidation.Check(raw, saving: false).Errors.Keys.ToArray());
        Assert.IsEmpty(ConnectionFormValidation.Check(raw with { HasRawConnectionString = true }, saving: false).Errors);
    }

    [TestMethod]
    public void ValidatesTunnelAndRejectsIncompatibleMode()
    {
        var valid = Remote with { UseSsh = true, SshHost = "gateway.example.org", SshPort = "22",
            SshUser = "user", SshFingerprint = "SHA256:example" };
        Assert.IsEmpty(ConnectionFormValidation.Check(valid, saving: false).Errors);
        Assert.IsTrue(ConnectionFormValidation.Check(valid with { SshPort = "0" }, saving: false).Errors.ContainsKey(ConnectionField.Ssh));
        Assert.IsTrue(ConnectionFormValidation.Check(valid with { UseRaw = true, HasRawConnectionString = true }, saving: false).Errors.ContainsKey(ConnectionField.Ssh));
    }

    [TestMethod]
    [DataRow(0.0, "0 ms")]
    [DataRow(12.4, "12 ms")]
    [DataRow(12.8, "13 ms")]
    [DataRow(4321.0, "4321 ms")]
    public void FormatsElapsedMilliseconds(double milliseconds, string expected) =>
        Assert.AreEqual(expected, ConnectionFormValidation.FormatElapsed(TimeSpan.FromMilliseconds(milliseconds)));
}

