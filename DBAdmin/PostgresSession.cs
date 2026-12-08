using Npgsql;
using NpgsqlTypes;

namespace DBAdmin;

internal sealed class PostgresSession(NpgsqlConnection initial, NpgsqlConnectionStringBuilder settings) : DatabaseSession(initial)
{
    public override string ScopeLabel => "schemas";
    public override string ScopeKind => "schema";
    public override bool ShowDatabaseRoot => true;
    protected override string ScopeSqlType => "SCHEMA";
    public override string FormatScope(string scope) => scope.Length == 0 ? Database : $"{Database} / {scope}";

    public static async Task<DatabaseSession> ConnectAsync(ConnectionSettings settings, string password)
    {
        var options = settings.Raw.Length > 0 ? new NpgsqlConnectionStringBuilder(settings.Raw) : new NpgsqlConnectionStringBuilder
        {
            Host = settings.Host,
            Port = (int)settings.Port,
            Username = settings.User,
            Password = password,
            Database = string.IsNullOrEmpty(settings.Database) ? settings.User : settings.Database,
            SslMode = settings.Tls == "Disabled" ? SslMode.Disable : Enum.Parse<SslMode>(settings.Tls.Replace("Preferred", "Prefer").Replace("Required", "Require")),
            Pooling = false,
            Timeout = 8,
            CommandTimeout = 30
        };

        options.Pooling = false;
        options.PersistSecurityInfo = false;
        var connection = new NpgsqlConnection(options.ConnectionString);
        try
        {
            await connection.OpenAsync();
            return new PostgresSession(connection, options);
        }
        catch (NpgsqlException error)
        {
            await connection.DisposeAsync();
            var message = error.SqlState switch
            {
                "28P01" or "28000" or "42501" => "Access denied. Check the PostgreSQL credentials and permissions.",
                "3D000" => "The specified database does not exist.",
                _ => "Could not connect to PostgreSQL. Check the server, port, and TLS mode."
            };
            throw new InvalidOperationException(message);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private NpgsqlConnection Pg => (NpgsqlConnection)Connection;

    public override async Task<string[]> ListCatalogsAsync()
    {
        using var command = new NpgsqlCommand("""
            SELECT datname FROM pg_catalog.pg_database
            WHERE datallowconn AND NOT datistemplate AND pg_catalog.has_database_privilege(oid, 'CONNECT')
            ORDER BY datname
            """, Pg);
        await using var reader = await command.ExecuteReaderAsync();
        var catalogs = new List<string>();
        while (await reader.ReadAsync())
            catalogs.Add(reader.GetString(0));
        return catalogs.ToArray();
    }

    public override async Task SwitchCatalogAsync(string catalog)
    {
        if (string.Equals(Database, catalog, StringComparison.Ordinal))
            return;
        var options = new NpgsqlConnectionStringBuilder(settings.ConnectionString) { Database = catalog };
        var next = new NpgsqlConnection(options.ConnectionString);
        try { await next.OpenAsync(); }
        catch
        {
            await next.DisposeAsync();
            throw new InvalidOperationException("Could not switch to the selected PostgreSQL database.");
        }

        await ReplaceConnectionAsync(next);
    }

    public override async Task<string[]> ListDatabasesAsync()
    {
        using var command = new NpgsqlCommand("""
            SELECT nspname FROM pg_catalog.pg_namespace
            WHERE pg_catalog.has_schema_privilege(oid, 'USAGE')
              AND nspname NOT IN ('pg_catalog', 'information_schema')
              AND left(nspname, 3) <> 'pg_'
            ORDER BY nspname
            """, Pg);
        await using var reader = await command.ExecuteReaderAsync();
        var names = new List<string>();
        while (await reader.ReadAsync())
            names.Add(reader.GetString(0));
        return names.ToArray();
    }

    public override async Task<List<DatabaseObject>> ListObjectsAsync(string scope)
    {
        using var command = new NpgsqlCommand("""
            SELECT c.relname, c.relkind IN ('v', 'm', 'f')
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
              AND pg_catalog.has_table_privilege(c.oid, 'SELECT')
            ORDER BY c.relname
            """, Pg);
        command.Parameters.AddWithValue("schema", scope);
        await using var reader = await command.ExecuteReaderAsync();
        var objects = new List<DatabaseObject>();
        while (await reader.ReadAsync())
            objects.Add(new DatabaseObject(scope, reader.GetString(0), reader.GetBoolean(1)));
        return objects;
    }

    public override async Task UseDatabaseAsync(string scope)
    {
        using var command = new NpgsqlCommand("""
            SELECT pg_catalog.set_config('search_path', CASE WHEN @schema = '' THEN reset_val ELSE pg_catalog.quote_ident(@schema) END, false) FROM pg_catalog.pg_settings WHERE name = 'search_path'
            """, Pg);
        command.Parameters.AddWithValue("schema", scope);
        await command.ExecuteScalarAsync();
    }

    public override async Task<string> ReadActiveDatabaseAsync()
    {
        using var command = new NpgsqlCommand("SELECT pg_catalog.current_schema()", Pg) { CommandTimeout = 5 };
        return await command.ExecuteScalarAsync() as string ?? "";
    }

    public override string Preview(DatabaseObject item) =>
        $"SELECT * FROM {QuoteIdentifier(item.Schema)}.{QuoteIdentifier(item.Name)} LIMIT 100;";

    protected override string QuoteIdentifier(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    public override async Task<TableColumn[]> ReadTableColumnsAsync(DatabaseObject item, CancellationToken cancellation)
    {
        using var command = new NpgsqlCommand("""
            SELECT a.attname, EXISTS (
                SELECT 1 FROM pg_catalog.pg_constraint key
                WHERE key.conrelid = c.oid AND key.contype = 'p' AND a.attnum = ANY(key.conkey)
            ), CASE WHEN tn.nspname = 'pg_catalog' THEN t.typname ELSE '' END,
            a.attgenerated = '' AND a.attidentity <> 'a'
              AND pg_catalog.has_column_privilege(c.oid, a.attnum, 'UPDATE')
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid
            JOIN pg_catalog.pg_type t ON t.oid = a.atttypid
            JOIN pg_catalog.pg_namespace tn ON tn.oid = t.typnamespace
            WHERE n.nspname = @schema AND c.relname = @table AND a.attnum > 0 AND NOT a.attisdropped
            """, Pg);
        command.Parameters.AddWithValue("schema", item.Schema);
        command.Parameters.AddWithValue("table", item.Name);
        await using var reader = await command.ExecuteReaderAsync(cancellation);
        var columns = new List<TableColumn>();
        while (await reader.ReadAsync(cancellation))
        {
            var type = reader.GetString(2);
            columns.Add(new TableColumn(reader.GetString(0), reader.GetBoolean(1),
                reader.GetBoolean(3) && IsSupportedType(type), type));
        }

        return columns.Any(column => column.IsPrimaryKey && !IsSupportedType(column.StoreType))
            ? [] : columns.ToArray();
    }

    private static bool IsSupportedType(string type) => type is
        "text" or "varchar" or "bpchar" or "name" or "uuid" or "json" or "jsonb" or
        "int2" or "int4" or "int8" or "numeric" or "float4" or "float8" or "bool" or
        "date" or "timestamp" or "time";

    public override async Task<bool> UpdateCellAsync(EditableTable table, ResultSet result, string?[] row, int index, string? value)
    {
        var originals = result.OriginalRows![row];
        var column = table.Columns.Single(candidate => candidate.Name == result.Columns[index]);
        using var command = new NpgsqlCommand { Connection = Pg, Transaction = (NpgsqlTransaction?)ActiveTransaction };
        command.Parameters.AddWithValue("value", NpgsqlDbType.Text, (object?)value ?? DBNull.Value);
        var keyPredicates = new List<string>();
        foreach (var key in table.Columns.Where(candidate => candidate.IsPrimaryKey))
        {
            var original = originals[Array.IndexOf(result.Columns, key.Name)];
            keyPredicates.Add(MatchOriginal(command, key, $"key{keyPredicates.Count}", original));
        }

        var unchanged = MatchOriginal(command, column, "original", originals[index]);
        command.CommandText = $"""
            UPDATE {QuoteIdentifier(table.Table.Schema)}.{QuoteIdentifier(table.Table.Name)}
            SET {QuoteIdentifier(column.Name)} = CAST(@value AS pg_catalog.{QuoteIdentifier(column.StoreType)})
            WHERE {string.Join(" AND ", keyPredicates)} AND {unchanged}
            """;
        return await command.ExecuteNonQueryAsync() == 1;
    }

    private string MatchOriginal(NpgsqlCommand command, TableColumn column, string parameter, object value)
    {
        var name = QuoteIdentifier(column.Name);
        if (value is DBNull)
            return $"{name} IS NULL";

        command.Parameters.AddWithValue(parameter, value);
        return value is string
            ? $"({name}::text COLLATE \"C\") = (@{parameter} COLLATE \"C\")"
            : $"{name} = @{parameter}";
    }
}
