namespace DBAdmin;

internal static class ObjectMetadata
{
    public static Task<ResultSet> ColumnsAsync(DatabaseSession session, DatabaseObject item) =>
        session.InspectAsync(session.Provider switch
        {
            "MySQL" => """
                SELECT COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, COLUMN_DEFAULT, COLUMN_KEY, EXTRA
                FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table ORDER BY ORDINAL_POSITION
                """,
            "PostgreSQL" => """
                SELECT a.attname AS column_name, pg_catalog.format_type(a.atttypid,a.atttypmod) AS data_type,
                    CASE WHEN a.attnotnull THEN 'NO' ELSE 'YES' END AS is_nullable,
                    pg_catalog.pg_get_expr(d.adbin,d.adrelid) AS column_default
                FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = c.oid AND d.adnum = a.attnum
                WHERE n.nspname = @schema AND c.relname = @table AND a.attnum > 0 AND NOT a.attisdropped
                ORDER BY a.attnum
                """,
            "SQLite" => $"SELECT name, type, CASE \"notnull\" WHEN 1 THEN 'NO' ELSE 'YES' END, dflt_value FROM pragma_table_info(@table)",
            _ => $"""
                SELECT COLUMN_NAME, CASE
                  WHEN CHARACTER_MAXIMUM_LENGTH = -1 THEN DATA_TYPE + '(max)'
                  WHEN CHARACTER_MAXIMUM_LENGTH IS NOT NULL THEN DATA_TYPE + '(' + CAST(CHARACTER_MAXIMUM_LENGTH AS varchar(10)) + ')'
                  WHEN DATA_TYPE IN ('decimal','numeric') THEN DATA_TYPE + '(' + CAST(NUMERIC_PRECISION AS varchar(10)) + ',' + CAST(NUMERIC_SCALE AS varchar(10)) + ')'
                  ELSE DATA_TYPE END, IS_NULLABLE, COLUMN_DEFAULT
                FROM {session.Identifier(item.Catalog)}.INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table ORDER BY ORDINAL_POSITION
                """
        }, item);

    public static Task<ResultSet> IndexesAsync(DatabaseSession session, DatabaseObject item) =>
        session.InspectAsync(session.Provider switch
        {
            "MySQL" => """
                SELECT INDEX_NAME, COLUMN_NAME, INDEX_TYPE, NON_UNIQUE FROM information_schema.STATISTICS
                WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table ORDER BY INDEX_NAME, SEQ_IN_INDEX
                """,
            "PostgreSQL" => "SELECT indexname, indexdef FROM pg_catalog.pg_indexes WHERE schemaname = @schema AND tablename = @table",
            "SQLite" => "SELECT name, \"unique\", origin, partial FROM pragma_index_list(@table)",
            _ => $"""
                SELECT i.name, i.type_desc, i.is_unique FROM {session.Identifier(item.Catalog)}.sys.indexes i
                JOIN {session.Identifier(item.Catalog)}.sys.objects o ON o.object_id = i.object_id
                JOIN {session.Identifier(item.Catalog)}.sys.schemas s ON s.schema_id = o.schema_id
                WHERE s.name = @schema AND o.name = @table AND i.name IS NOT NULL
                """
        }, item);

    public static Task<ResultSet> ForeignKeysAsync(DatabaseSession session, DatabaseObject item) =>
        session.InspectAsync(session.Provider switch
        {
            "MySQL" => """
                SELECT CONSTRAINT_NAME, COLUMN_NAME, REFERENCED_TABLE_SCHEMA, REFERENCED_TABLE_NAME, REFERENCED_COLUMN_NAME
                FROM information_schema.KEY_COLUMN_USAGE WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table
                  AND REFERENCED_TABLE_NAME IS NOT NULL ORDER BY CONSTRAINT_NAME, ORDINAL_POSITION
                """,
            "PostgreSQL" => """
                SELECT con.conname, la.attname, rn.nspname, rc.relname, ra.attname
                FROM pg_catalog.pg_constraint con
                JOIN pg_catalog.pg_class lc ON lc.oid = con.conrelid JOIN pg_catalog.pg_namespace ln ON ln.oid = lc.relnamespace
                JOIN pg_catalog.pg_class rc ON rc.oid = con.confrelid JOIN pg_catalog.pg_namespace rn ON rn.oid = rc.relnamespace
                CROSS JOIN LATERAL unnest(con.conkey, con.confkey) AS keys(local_id, remote_id)
                JOIN pg_catalog.pg_attribute la ON la.attrelid = lc.oid AND la.attnum = keys.local_id
                JOIN pg_catalog.pg_attribute ra ON ra.attrelid = rc.oid AND ra.attnum = keys.remote_id
                WHERE con.contype = 'f' AND ln.nspname = @schema AND lc.relname = @table
                """,
            "SQLite" => "SELECT id, \"from\", 'main', \"table\", \"to\" FROM pragma_foreign_key_list(@table)",
            _ => SqlServerForeignKeys(session.Identifier(item.Catalog))
        }, item);

    private static string SqlServerForeignKeys(string catalog) => $"""
        SELECT k.name, la.name, rs.name, rt.name, ra.name
        FROM {catalog}.sys.foreign_key_columns f
        JOIN {catalog}.sys.foreign_keys k ON k.object_id = f.constraint_object_id
        JOIN {catalog}.sys.objects lt ON lt.object_id = f.parent_object_id
        JOIN {catalog}.sys.schemas ls ON ls.schema_id = lt.schema_id
        JOIN {catalog}.sys.columns la ON la.object_id = lt.object_id AND la.column_id = f.parent_column_id
        JOIN {catalog}.sys.objects rt ON rt.object_id = f.referenced_object_id
        JOIN {catalog}.sys.schemas rs ON rs.schema_id = rt.schema_id
        JOIN {catalog}.sys.columns ra ON ra.object_id = rt.object_id AND ra.column_id = f.referenced_column_id
        WHERE ls.name = @schema AND lt.name = @table
        """;

    public static async Task<ResultSet> PropertiesAsync(DatabaseSession session, DatabaseObject item)
    {
        if (session.Provider == "MySQL")
            return await session.InspectAsync("""
                SELECT TABLE_NAME, ENGINE, TABLE_COLLATION, TABLE_ROWS, DATA_LENGTH + INDEX_LENGTH AS size_bytes, TABLE_COMMENT
                FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table
                """, item);
        if (session.Provider == "PostgreSQL")
            return await session.InspectAsync("""
                SELECT c.relname, am.amname, d.datcollate, c.reltuples::bigint AS estimated_rows,
                  pg_catalog.pg_total_relation_size(c.oid) AS size_bytes, pg_catalog.obj_description(c.oid) AS comment
                FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                JOIN pg_catalog.pg_database d ON d.datname = current_database()
                LEFT JOIN pg_catalog.pg_am am ON am.oid = c.relam
                WHERE n.nspname = @schema AND c.relname = @table
                """, item);
        return await session.InspectAsync($"SELECT @table AS object_name, COUNT(*) AS total_rows FROM {session.Qualified(item)}", item);
    }

    public static async Task<string> DdlAsync(DatabaseSession session, DatabaseObject item)
    {
        var name = session.Qualified(item);
        if (session.Provider == "MySQL")
        {
            var result = await session.InspectAsync($"SHOW CREATE {(item.IsView ? "VIEW" : "TABLE")} {name}", item);
            return result.Rows.FirstOrDefault()?.ElementAtOrDefault(1) ?? "";
        }
        if (session.Provider == "SQLite")
        {
            var result = await session.InspectAsync("SELECT sql FROM main.sqlite_schema WHERE name = @table", item);
            return result.Rows.FirstOrDefault()?.FirstOrDefault() ?? "";
        }
        if (item.IsView)
        {
            var sql = session.Provider == "PostgreSQL"
                ? "SELECT definition FROM pg_catalog.pg_views WHERE schemaname = @schema AND viewname = @table"
                : $"SELECT VIEW_DEFINITION FROM {session.Identifier(item.Catalog)}.INFORMATION_SCHEMA.VIEWS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table";
            var view = await session.InspectAsync(sql, item);
            return session.Provider == "PostgreSQL"
                ? $"CREATE VIEW {name} AS\n{view.Rows.FirstOrDefault()?[0]}"
                : view.Rows.FirstOrDefault()?[0] ?? "";
        }

        var columns = await ColumnsAsync(session, item);
        var keys = await session.ReadTableColumnsAsync(item, default);
        var primary = keys.Where(column => column.IsPrimaryKey).Select(column => session.Identifier(column.Name)).ToArray();
        var foreign = await ForeignKeysAsync(session, item);
        var lines = columns.Rows.Select(row => $"  {session.Identifier(row[0]!)} {row[1]}" +
            (row[3] is null ? "" : $" DEFAULT {row[3]}") + (row[2] == "NO" ? " NOT NULL" : "")).ToList();
        if (primary.Length > 0)
            lines.Add($"  PRIMARY KEY ({string.Join(", ", primary)})");
        foreach (var group in foreign.Rows.GroupBy(row => row[0]))
        {
            var reference = group.First();
            lines.Add($"  CONSTRAINT {session.Identifier(group.Key!)} FOREIGN KEY ({string.Join(", ", group.Select(row => session.Identifier(row[1]!)))}) " +
                $"REFERENCES {session.Identifier(reference[2]!)}.{session.Identifier(reference[3]!)} ({string.Join(", ", group.Select(row => session.Identifier(row[4]!)))})");
        }
        return $"CREATE TABLE {name} (\n{string.Join(",\n", lines)}\n);";
    }
}
