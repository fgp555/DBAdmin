using System.IO;
using System.Data;
using System.Diagnostics;
using System.Data.Common;
using MySqlConnector;

namespace DBAdmin;

internal sealed record ConnectionSettings(string Host, uint Port, string User, string Database, string Tls, bool PostgreSql = false, string Engine = "", string Raw = "");
internal sealed record DatabaseObject(string Schema, string Name, bool IsView, string Catalog = "");
internal sealed record ResultSet(string[] Columns, List<string?[]> Rows, bool IsLimited,
    Dictionary<string?[], object[]>? OriginalRows = null, string[]? Types = null);
internal sealed record TableColumn(string Name, bool IsPrimaryKey, bool IsEditable, string StoreType = "");
internal sealed record EditableTable(DatabaseObject Table, TableColumn[] Columns);
internal sealed record QueryResult(List<ResultSet> Sets, int AffectedRows, TimeSpan Elapsed, bool HasOmittedSets);

internal abstract class DatabaseSession(DbConnection connection) : IAsyncDisposable
{
    private const int RowLimit = 10_000;
    private const int ResultSetLimit = 25;

    public bool IsOpen => Connection.State == ConnectionState.Open;
    public string Database => Connection.Database;
    public virtual string ScopeLabel => "databases";
    public virtual string ScopeKind => "database";
    public virtual bool ShowDatabaseRoot => false;
    public virtual Task<string[]> ListCatalogsAsync() => Task.FromResult(new[] { Database });
    public virtual Task SwitchCatalogAsync(string catalog) => UseDatabaseAsync(catalog);

    protected async Task ReplaceConnectionAsync(DbConnection replacement)
    {
        var previous = Connection;
        Connection = replacement;
        await previous.DisposeAsync();
    }
    public virtual bool SupportsScopeChanges => true;
    protected DbConnection Connection { get; private set; } = connection;
    protected DbTransaction? ActiveTransaction { get; private set; }
    internal string Provider => Connection switch
    {
        MySqlConnection => "MySQL",
        Npgsql.NpgsqlConnection => "PostgreSQL",
        Microsoft.Data.Sqlite.SqliteConnection => "SQLite",
        _ => "SQL Server"
    };

    public async Task InTransactionAsync(Func<Task> action)
    {
        await using var transaction = await Connection.BeginTransactionAsync();
        ActiveTransaction = transaction;
        try
        {
            await action();
            await transaction.CommitAsync();
        }
        finally { ActiveTransaction = null; }
    }

    public async Task<bool> DeleteRowAsync(EditableTable table, ResultSet result, string?[] row)
    {
        using var command = Connection.CreateCommand();
        command.Transaction = ActiveTransaction;
        var predicates = new List<string>();
        foreach (var key in table.Columns.Where(column => column.IsPrimaryKey))
        {
            var name = $"@k{predicates.Count}";
            var value = result.OriginalRows![row][Array.IndexOf(result.Columns, key.Name)];
            var quoted = QuoteIdentifier(key.Name);
            predicates.Add(Provider == "MySQL" && value is string ? $"BINARY {quoted} = BINARY {name}" : $"{quoted} = {name}");
            AddParameter(command, name, value);
        }

        if (predicates.Count == 0)
            throw new InvalidOperationException("Deleting rows requires a primary key.");
        command.CommandText = $"DELETE FROM {Qualified(table.Table)} WHERE {string.Join(" AND ", predicates)}";
        return await command.ExecuteNonQueryAsync() == 1;
    }

    public async Task InsertRowAsync(DatabaseObject table, TableColumn[] columns, string?[] values)
    {
        using var command = Connection.CreateCommand();
        command.Transaction = ActiveTransaction;
        var fields = new List<string>();
        var parameters = new List<string>();
        for (var i = 0; i < columns.Length; i++)
        {
            if (values[i] is not string value)
                continue;
            var name = $"@v{i}";
            AddParameter(command, name, value);
            fields.Add(QuoteIdentifier(columns[i].Name));
            parameters.Add(Provider == "PostgreSQL" ?
                $"CAST({name} AS pg_catalog.{QuoteIdentifier(columns[i].StoreType)})" : name);
        }

        command.CommandText = fields.Count > 0
            ? $"INSERT INTO {Qualified(table)} ({string.Join(", ", fields)}) VALUES ({string.Join(", ", parameters)})"
            : $"INSERT INTO {Qualified(table)} " + (Provider == "MySQL" ? "() VALUES ()" : "DEFAULT VALUES");
        await command.ExecuteNonQueryAsync();
    }

    protected static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    public async Task<QueryResult> ExplainAsync(string sql)
    {
        if (Provider != "SQL Server")
            return await ExecuteAsync((Provider == "SQLite" ? "EXPLAIN QUERY PLAN " : "EXPLAIN ") + sql, default);

        await ExecuteAsync("SET SHOWPLAN_TEXT ON", default);
        try { return await ExecuteAsync(sql, default); }
        finally { await ExecuteAsync("SET SHOWPLAN_TEXT OFF", default); }
    }

    protected abstract string ScopeSqlType { get; }
    protected abstract string QuoteIdentifier(string identifier);

    public async Task DropCatalogAsync(string name)
    {
        if (Provider is "PostgreSQL" or "SQL Server" && Database.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            var catalogs = Provider == "PostgreSQL" ? await ListCatalogsAsync() : await ListDatabasesAsync();
            var alternative = catalogs.OrderBy(catalog => catalog != (Provider == "PostgreSQL" ? "postgres" : "master"))
                .FirstOrDefault(catalog => !catalog.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (alternative is null)
                throw new InvalidOperationException("Connect to another database on the server before dropping this one.");
            await SwitchCatalogAsync(alternative);
        }
        await ExecuteAsync($"DROP DATABASE {QuoteIdentifier(name)}", default);
    }

    public async Task<int> ClearTablesAsync(string scope, bool wholePostgresDatabase)
    {
        List<DatabaseObject> objects;
        if (Provider == "PostgreSQL")
        {
            var catalog = await InspectAsync("""
                SELECT n.nspname, c.relname FROM pg_catalog.pg_class c
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE c.relkind IN ('r', 'p') AND NOT c.relispartition
                    AND n.nspname <> 'information_schema' AND left(n.nspname, 3) <> 'pg_'
                    AND (@schema = '' OR n.nspname = @schema)
                """, new DatabaseObject(wholePostgresDatabase ? "" : scope, "", false));
            objects = catalog.Rows.Select(row => new DatabaseObject(row[0]!, row[1]!, false)).ToList();
        }
        else
            objects = (await ListObjectsAsync(scope)).Where(item => !item.IsView).ToList();

        if (objects.Count == 0)
            return 0;
        if (Provider == "PostgreSQL")
        {
            await ExecuteAsync($"TRUNCATE TABLE {string.Join(", ", objects.Select(Qualified))} RESTART IDENTITY RESTRICT", default);
            return objects.Count;
        }

        async Task Clear()
        {
            foreach (var table in objects)
            {
                using var command = Connection.CreateCommand();
                command.Transaction = ActiveTransaction;
                command.CommandText = $"{(Provider == "SQLite" ? "DELETE FROM" : "TRUNCATE TABLE")} {Qualified(table)}";
                await command.ExecuteNonQueryAsync();
            }
        }

        if (Provider == "MySQL")
        {
            var incoming = await InspectAsync("""
                SELECT 1 FROM information_schema.KEY_COLUMN_USAGE
                WHERE REFERENCED_TABLE_SCHEMA = @schema AND TABLE_SCHEMA <> @schema LIMIT 1
                """, new DatabaseObject(scope, "", false));
            if (incoming.Rows.Count != 0)
                throw new InvalidOperationException("Foreign keys in other databases reference these tables. The tables were not truncated.");

            var checks = (await ExecuteAsync("SELECT @@SESSION.FOREIGN_KEY_CHECKS", default)).Sets[0].Rows[0][0];
            await ExecuteAsync("SET SESSION FOREIGN_KEY_CHECKS = 0", default);
            try { await Clear(); }
            finally { await ExecuteAsync(checks == "0" ? "SET SESSION FOREIGN_KEY_CHECKS = 0" : "SET SESSION FOREIGN_KEY_CHECKS = 1", default); }
        }
        else
            await InTransactionAsync(async () =>
            {
                if (Provider == "SQLite")
                {
                    using var pragma = Connection.CreateCommand();
                    pragma.Transaction = ActiveTransaction;
                    pragma.CommandText = "PRAGMA defer_foreign_keys = ON";
                    await pragma.ExecuteNonQueryAsync();
                }
                await Clear();
            });
        return objects.Count;
    }

    public async Task TransferSqliteBackupAsync(string file, bool restore)
    {
        if (Connection is not Microsoft.Data.Sqlite.SqliteConnection current)
            throw new InvalidOperationException("This is not a SQLite connection.");
        if (Path.GetFullPath(current.DataSource).Equals(Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a file other than the open database.");

        var target = restore ? file : file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var settings = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = target, Pooling = false,
                Mode = restore ? Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly : Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate
            };
            await using (var external = new Microsoft.Data.Sqlite.SqliteConnection(settings.ConnectionString))
            {
                await external.OpenAsync();
                if (restore)
                    external.BackupDatabase(current);
                else
                    current.BackupDatabase(external);
            }
            if (!restore)
                File.Move(target, file, overwrite: true);
        }
        finally
        {
            if (!restore)
                File.Delete(target);
        }
    }

    public async Task CreateCatalogAsync(string name)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE {QuoteIdentifier(name)}";
        await command.ExecuteNonQueryAsync();
    }

    public async Task ChangeScopeAsync(string name, bool create)
    {
        using var command = Connection.CreateCommand();
        var action = create ? "CREATE" : "DROP";
        command.CommandText = $"{action} {ScopeSqlType} {QuoteIdentifier(name)}";
        await command.ExecuteNonQueryAsync();
    }
    public virtual string FormatScope(string scope) => scope;

    public static Task<DatabaseSession> OpenAsync(ConnectionSettings settings, string password) =>
        settings.Engine is "SQLite" or "SQL Server" ? OtherSession.ConnectAsync(settings, password) :
        settings.PostgreSql ? PostgresSession.ConnectAsync(settings, password) : MySqlDatabaseSession.ConnectAsync(settings, password);

    public abstract Task<string[]> ListDatabasesAsync();
    public abstract Task<List<DatabaseObject>> ListObjectsAsync(string scope);
    public abstract Task UseDatabaseAsync(string scope);
    public abstract Task<string> ReadActiveDatabaseAsync();
    public abstract string Preview(DatabaseObject item);
    public abstract Task<TableColumn[]> ReadTableColumnsAsync(DatabaseObject item, CancellationToken cancellation);
    public abstract Task<bool> UpdateCellAsync(EditableTable table, ResultSet result, string?[] row, int index, string? value);

    public async Task<QueryResult> ExecuteAsync(string sql, CancellationToken cancellation, bool keepOriginals = false)
    {
        var timer = Stopwatch.StartNew();
        using var command = Connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellation).ConfigureAwait(false);
        var results = new List<ResultSet>();
        var remaining = RowLimit;
        var hasOmittedSets = false;

        do
        {
            if (reader.FieldCount == 0)
                continue;

            if (results.Count == ResultSetLimit)
            {
                hasOmittedSets = true;
                await DrainAsync(reader, cancellation).ConfigureAwait(false);
                continue;
            }

            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            var rows = new List<string?[]>();
            var originals = keepOriginals ? new Dictionary<string?[], object[]>() : null;
            var limited = false;
            while (await reader.ReadAsync(cancellation).ConfigureAwait(false))
            {
                cancellation.ThrowIfCancellationRequested();
                if (remaining == 0)
                {
                    limited = true;
                    continue;
                }

                var row = new string?[columns.Length];
                if (originals is null)
                {
                    for (var index = 0; index < columns.Length; index++)
                        row[index] = ResultFormatting.Format(reader.GetValue(index));
                }
                else
                {
                    var values = new object[columns.Length];
                    reader.GetValues(values);
                    for (var index = 0; index < columns.Length; index++)
                        row[index] = ResultFormatting.Format(values[index]);

                    originals.Add(row, values);
                }

                rows.Add(row);
                remaining--;
            }

            results.Add(new ResultSet(columns, rows, limited, originals, Enumerable.Range(0, reader.FieldCount).Select(reader.GetDataTypeName).ToArray()));
        } while (await reader.NextResultAsync(cancellation).ConfigureAwait(false));

        return new QueryResult(results, reader.RecordsAffected, timer.Elapsed, hasOmittedSets);
    }

    internal string Qualified(DatabaseObject item) => string.Join(".", new[] { item.Catalog, item.Schema, item.Name }
        .Where(part => part.Length != 0).Select(QuoteIdentifier));

    internal async Task<long> CountTableRowsAsync(DatabaseObject table, CancellationToken cancellation)
    {
        using var command = Connection.CreateCommand();
        var count = Provider == "SQL Server" ? "COUNT_BIG(*)" : "COUNT(*)";
        command.CommandText = $"SELECT {count} FROM {Qualified(table)}";
        command.CommandTimeout = 5;
        var result = await command.ExecuteScalarAsync(cancellation);
        return Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    internal string Identifier(string name) => QuoteIdentifier(name);

    internal async Task<ResultSet> InspectAsync(string sql, DatabaseObject item, CancellationToken cancellation = default)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in new[] { ("@schema", item.Schema), ("@table", item.Name) })
        {
            if (!sql.Contains(name, StringComparison.Ordinal))
                continue;
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellation);
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var rows = new List<string?[]>();
        while (await reader.ReadAsync(cancellation))
            rows.Add(Enumerable.Range(0, columns.Length).Select(i => ResultFormatting.Format(reader.GetValue(i))).ToArray());
        return new ResultSet(columns, rows, false);
    }

    private static async Task DrainAsync(DbDataReader reader, CancellationToken cancellation)
    {
        while (await reader.ReadAsync(cancellation).ConfigureAwait(false))
            cancellation.ThrowIfCancellationRequested();
    }

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}

internal sealed class MySqlDatabaseSession : DatabaseSession
{
    private readonly MySqlConnection connection;

    private MySqlDatabaseSession(MySqlConnection connection) : base(connection) => this.connection = connection;


    public static async Task<DatabaseSession> ConnectAsync(ConnectionSettings settings, string password)
    {
        var options = settings.Raw.Length > 0 ? new MySqlConnectionStringBuilder(settings.Raw) : new MySqlConnectionStringBuilder
        {
            Server = settings.Host,
            Port = settings.Port,
            UserID = settings.User,
            Password = password,
            Database = settings.Database,
            SslMode = Enum.Parse<MySqlSslMode>(settings.Tls),
            Pooling = false,
            AllowUserVariables = true,
            ConnectionTimeout = 8,
            DefaultCommandTimeout = 30
        };

        options.Pooling = false;
        options.PersistSecurityInfo = false;
        var connection = new MySqlConnection(options.ConnectionString);
        try
        {
            await connection.OpenAsync();
            return new MySqlDatabaseSession(connection);
        }
        catch (MySqlException error)
        {
            await connection.DisposeAsync();
            var message = error.Number switch
            {
                1044 or 1045 or 1698 => "Access denied. Check the username, password, and permissions.",
                1049 => "The specified database does not exist.",
                _ => $"Could not connect (code {error.Number}). Check the server, port, and TLS mode."
            };
            throw new InvalidOperationException(message);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public override async Task<string[]> ListDatabasesAsync()
    {
        using var command = new MySqlCommand("SHOW DATABASES", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var names = new List<string>();
        while (await reader.ReadAsync())
            names.Add(reader.GetString(0));

        return names.ToArray();
    }

    public override async Task<List<DatabaseObject>> ListObjectsAsync(string schema)
    {
        using var command = new MySqlCommand(
            """
            SELECT TABLE_NAME, TABLE_TYPE
            FROM information_schema.TABLES
            WHERE BINARY TABLE_SCHEMA = BINARY @schema
            ORDER BY TABLE_NAME
            """, connection);
        command.Parameters.AddWithValue("@schema", schema);

        await using var reader = await command.ExecuteReaderAsync();
        var objects = new List<DatabaseObject>();
        while (await reader.ReadAsync())
            objects.Add(new DatabaseObject(schema, reader.GetString(0), reader.GetString(1) == "VIEW"));

        return objects;
    }

    public override Task UseDatabaseAsync(string database) => connection.ChangeDatabaseAsync(database);

    public override async Task<string> ReadActiveDatabaseAsync()
    {
        using var command = new MySqlCommand("SELECT DATABASE()", connection) { CommandTimeout = 5 };
        return await command.ExecuteScalarAsync() as string ?? "";
    }

    public override string Preview(DatabaseObject item) =>
        $"SELECT * FROM {QuoteIdentifier(item.Schema)}.{QuoteIdentifier(item.Name)} LIMIT 100;";

    protected override string ScopeSqlType => "DATABASE";
    protected override string QuoteIdentifier(string name) => "`" + name.Replace("`", "``") + "`";

    public override async Task<TableColumn[]> ReadTableColumnsAsync(DatabaseObject item, CancellationToken cancellation)
    {
        using var command = new MySqlCommand(
            """
            SELECT c.COLUMN_NAME, EXISTS (
                SELECT 1 FROM information_schema.KEY_COLUMN_USAGE k
                WHERE BINARY k.TABLE_SCHEMA = BINARY c.TABLE_SCHEMA
                  AND BINARY k.TABLE_NAME = BINARY c.TABLE_NAME
                  AND k.COLUMN_NAME = c.COLUMN_NAME
                  AND k.CONSTRAINT_NAME = 'PRIMARY'
            ), c.DATA_TYPE, c.EXTRA
            FROM information_schema.COLUMNS c
            WHERE BINARY c.TABLE_SCHEMA = BINARY @schema AND BINARY c.TABLE_NAME = BINARY @table
            """, connection);
        command.Parameters.AddWithValue("@schema", item.Schema);
        command.Parameters.AddWithValue("@table", item.Name);
        await using var reader = await command.ExecuteReaderAsync(cancellation);
        var columns = new List<TableColumn>();
        while (await reader.ReadAsync(cancellation))
        {
            var type = reader.GetString(2);
            var extra = reader.GetString(3);
            var editable = IsEditableType(type) &&
                !extra.Contains("VIRTUAL GENERATED", StringComparison.OrdinalIgnoreCase) &&
                !extra.Contains("STORED GENERATED", StringComparison.OrdinalIgnoreCase);
            columns.Add(new TableColumn(reader.GetString(0), reader.GetBoolean(1), editable, type));
        }

        return columns.ToArray();
    }

    private static bool IsEditableType(string type) => type is
        "char" or "varchar" or "tinytext" or "text" or "mediumtext" or "longtext" or "enum" or "set" or "json" or
        "tinyint" or "smallint" or "mediumint" or "int" or "bigint" or "decimal" or "float" or "double" or
        "date" or "datetime" or "timestamp" or "time" or "year";

    public override async Task<bool> UpdateCellAsync(EditableTable table, ResultSet result, string?[] row, int index, string? value)
    {
        var original = result.OriginalRows![row];
        var column = QuoteIdentifier(result.Columns[index]);
        using var command = new MySqlCommand { Connection = connection, Transaction = (MySqlTransaction?)ActiveTransaction };
        command.Parameters.AddWithValue("@value", (object?)value ?? DBNull.Value);
        command.Parameters.AddWithValue("@original", original[index]);

        var keys = new List<string>();
        foreach (var key in table.Columns.Where(candidate => candidate.IsPrimaryKey))
        {
            var parameter = $"@key{keys.Count}";
            var keyValue = original[Array.IndexOf(result.Columns, key.Name)];
            var keyColumn = QuoteIdentifier(key.Name);
            keys.Add($"{keyColumn} = {parameter}");
            if (keyValue is string)
                keys.Add($"BINARY {keyColumn} = BINARY {parameter}");
            command.Parameters.AddWithValue(parameter, keyValue);
        }

        // Compare text byte-for-byte so case-only concurrent changes are detected.
        var comparison = original[index] is string ? $"BINARY {column} <=> BINARY @original" : $"{column} <=> @original";
        command.CommandText = $"""
            UPDATE {QuoteIdentifier(table.Table.Schema)}.{QuoteIdentifier(table.Table.Name)}
            SET {column} = @value
            WHERE {string.Join(" AND ", keys)} AND ({comparison})
            LIMIT 1
            """;
        return await command.ExecuteNonQueryAsync() == 1;
    }
}
