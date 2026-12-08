using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

namespace DBAdmin;

internal sealed class OtherSession(DbConnection connection, bool sqlite) : DatabaseSession(connection)
{
    protected override string ScopeSqlType => "DATABASE";
    public override bool SupportsScopeChanges => !sqlite;

    public static async Task<DatabaseSession> ConnectAsync(ConnectionSettings settings, string password)
    {
        var sqlite = settings.Engine == "SQLite";
        DbConnection connection;
        if (sqlite)
        {
            var options = settings.Raw.Length == 0
                ? new SqliteConnectionStringBuilder { DataSource = settings.Database, Mode = SqliteOpenMode.ReadWrite }
                : new SqliteConnectionStringBuilder(settings.Raw);
            options.Pooling = false;
            options.ForeignKeys ??= true;
            connection = new SqliteConnection(options.ConnectionString);
        }
        else
        {
            var options = settings.Raw.Length == 0
                ? new SqlConnectionStringBuilder
                {
                    DataSource = $"tcp:{settings.Host},{settings.Port}", UserID = settings.User, Password = password,
                    InitialCatalog = settings.Database, Encrypt = settings.Tls == "Disabled" ? SqlConnectionEncryptOption.Optional :
                        SqlConnectionEncryptOption.Mandatory,
                    ConnectTimeout = 8
                }
                : new SqlConnectionStringBuilder(settings.Raw);
            options.Pooling = false;
            options.PersistSecurityInfo = false;
            connection = new SqlConnection(options.ConnectionString);
        }

        try
        {
            await connection.OpenAsync();
            return new OtherSession(connection, sqlite);
        }
        catch
        {
            await connection.DisposeAsync();
            throw new InvalidOperationException($"Could not open {settings.Engine}. Check the database file or the server settings and permissions.");
        }
    }

    public override async Task<string[]> ListDatabasesAsync()
    {
        if (sqlite)
            return ["main"];

        var result = await ExecuteAsync("SELECT name FROM sys.databases WHERE HAS_DBACCESS(name) = 1 ORDER BY name", default);
        return result.Sets[0].Rows.Select(row => row[0]!).ToArray();
    }

    public override async Task<List<DatabaseObject>> ListObjectsAsync(string scope)
    {
        var sql = sqlite ? "SELECT 'main', name, type FROM main.sqlite_schema WHERE type IN ('table','view') AND name NOT GLOB 'sqlite_*' ORDER BY name"
            : $"SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM {QuoteIdentifier(scope)}.INFORMATION_SCHEMA.TABLES ORDER BY TABLE_SCHEMA, TABLE_NAME";
        var result = await ExecuteAsync(sql, default);
        return result.Sets[0].Rows.Select(row => new DatabaseObject(row[0]!, row[1]!,
            string.Equals(row[2], "view", StringComparison.OrdinalIgnoreCase), sqlite ? "" : scope)).ToList();
    }

    public override Task UseDatabaseAsync(string scope) => sqlite ? Task.CompletedTask : Connection.ChangeDatabaseAsync(scope);

    public override Task<string> ReadActiveDatabaseAsync() => Task.FromResult(sqlite ? "main" : Connection.Database);

    public override string Preview(DatabaseObject item) => sqlite ? $"SELECT * FROM {Qualified(item)} LIMIT 100"
        : $"SELECT TOP (100) * FROM {Qualified(item)}";

    protected override string QuoteIdentifier(string identifier) => sqlite
        ? "\"" + identifier.Replace("\"", "\"\"") + "\""
        : "[" + identifier.Replace("]", "]]") + "]";

    public override async Task<TableColumn[]> ReadTableColumnsAsync(DatabaseObject item, CancellationToken cancellation)
    {
        var catalog = sqlite ? "" : QuoteIdentifier(item.Catalog);
        var sql = sqlite ? """
            SELECT name, type, pk, hidden FROM pragma_table_xinfo(@table)
            """ : $"""
            SELECT col.name, tp.name,
              CASE WHEN EXISTS(SELECT 1 FROM {catalog}.sys.indexes i JOIN {catalog}.sys.index_columns ic
              ON ic.object_id = i.object_id AND ic.index_id = i.index_id
              WHERE i.object_id = ob.object_id AND i.is_primary_key = 1 AND ic.column_id = col.column_id AND ic.key_ordinal > 0)
              THEN 1 ELSE 0 END,
              CASE WHEN col.is_computed = 1 OR col.is_identity = 1 OR col.generated_always_type <> 0 THEN 1 ELSE 0 END
            FROM {catalog}.sys.columns col JOIN {catalog}.sys.objects ob ON ob.object_id = col.object_id
            JOIN {catalog}.sys.schemas s ON s.schema_id = ob.schema_id
            JOIN {catalog}.sys.types tp ON tp.user_type_id = col.user_type_id
            WHERE s.name = @schema AND ob.name = @table ORDER BY col.column_id
            """;
        var results = await InspectAsync(sql, item, cancellation);
        return results.Rows.Select(row => new TableColumn(row[0]!, row[2] != "0",
            row[3] == "0" && IsScalar(row[1] ?? ""), row[1] ?? "")).ToArray();
    }

    private bool IsScalar(string type) => sqlite
        ? !type.Contains("BLOB", StringComparison.OrdinalIgnoreCase)
        : type is "char" or "nchar" or "varchar" or "nvarchar" or "decimal" or "numeric" or "bigint" or "int" or
            "smallint" or "tinyint" or "bit" or "date" or "datetime" or "datetime2" or "smalldatetime" or "time" or
            "float" or "real" or "uniqueidentifier" or "money" or "smallmoney";

    public override async Task<bool> UpdateCellAsync(EditableTable table, ResultSet result, string?[] row, int index, string? value)
    {
        var original = result.OriginalRows![row];
        using var command = Connection.CreateCommand();
        command.Transaction = ActiveTransaction;
        var keyClauses = new List<string>();
        foreach (var key in table.Columns.Where(column => column.IsPrimaryKey))
        {
            var member = Array.IndexOf(result.Columns, key.Name);
            if (member < 0 || original[member] is DBNull)
                return false;
            var placeholder = $"@pk{keyClauses.Count}";
            keyClauses.Add($"{QuoteIdentifier(key.Name)} = {placeholder}");
            AddParameter(command, placeholder, original[member]);
        }
        if (keyClauses.Count == 0)
            return false;
        var name = QuoteIdentifier(result.Columns[index]);
        AddParameter(command, "@value", (object?)value ?? DBNull.Value);
        if (original[index] is DBNull)
            keyClauses.Add($"{name} IS NULL");
        else
        {
            keyClauses.Add(sqlite && original[index] is string ? $"{name} COLLATE BINARY = @original" : $"{name} = @original");
            AddParameter(command, "@original", original[index]);
        }

        command.CommandText = $"UPDATE {Qualified(table.Table)} SET {name} = @value WHERE {string.Join(" AND ", keyClauses)}";
        return await command.ExecuteNonQueryAsync() == 1;
    }
}