using DbExplorer.Core.Abstractions;
using DbExplorer.Core.Search;

namespace DbExplorer.Application.Compare;

/// <summary>
/// What a PostgreSQL view loses when it is dropped and created again from its definition: options, a materialized view's
/// indexes, triggers, comments, permissions and the owner. Read as the statements that put them back, the owner last
/// (after it changes, the rest may not be allowed any more).
/// </summary>
public static class PostgresViewExtras
{
    private const string Sql = """
        WITH v AS (
            SELECT c.oid, n.nspname, c.relname, c.relkind, c.relowner, c.relacl, c.reloptions,
                   format('%I.%I', n.nspname, c.relname) AS name,
                   CASE c.relkind WHEN 'm' THEN 'MATERIALIZED VIEW' ELSE 'VIEW' END AS kind
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('v', 'm') AND n.nspname <> 'information_schema' AND n.nspname NOT LIKE 'pg\_%')
        SELECT nspname, relname, statement FROM (
            SELECT nspname, relname, 1 AS step, format('ALTER %s %s SET (%s)', kind, name, array_to_string(reloptions, ', ')) AS statement
            FROM v WHERE reloptions IS NOT NULL
            UNION ALL
            SELECT nspname, relname, 2, pg_get_indexdef(i.indexrelid) FROM v JOIN pg_index i ON i.indrelid = v.oid
            UNION ALL
            SELECT nspname, relname, 3, pg_get_triggerdef(t.oid) FROM v JOIN pg_trigger t ON t.tgrelid = v.oid WHERE NOT t.tgisinternal
            UNION ALL
            SELECT nspname, relname, 4, format('COMMENT ON %s %s IS %L', kind, name, d.description)
            FROM v JOIN pg_description d ON d.objoid = v.oid AND d.classoid = 'pg_class'::regclass AND d.objsubid = 0
            UNION ALL
            SELECT nspname, relname, 5, format('COMMENT ON COLUMN %s.%I IS %L', name, a.attname, d.description)
            FROM v JOIN pg_description d ON d.objoid = v.oid AND d.classoid = 'pg_class'::regclass
                   JOIN pg_attribute a ON a.attrelid = v.oid AND a.attnum = d.objsubid AND a.attnum > 0
            UNION ALL
            SELECT nspname, relname, 6, format('GRANT %s ON %s TO %s%s', g.privilege_type, name,
                   CASE g.grantee WHEN 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(g.grantee)) END,
                   CASE WHEN g.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END)
            FROM v, aclexplode(v.relacl) g WHERE g.grantee <> v.relowner
            UNION ALL
            SELECT nspname, relname, 7, format('GRANT %s (%I) ON %s TO %s%s', g.privilege_type, a.attname, name,
                   CASE g.grantee WHEN 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(g.grantee)) END,
                   CASE WHEN g.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END)
            FROM v JOIN pg_attribute a ON a.attrelid = v.oid, aclexplode(a.attacl) g WHERE g.grantee <> v.relowner
            UNION ALL
            SELECT nspname, relname, 8, format('ALTER %s %s OWNER TO %I', kind, name, pg_get_userbyid(relowner))
            FROM v WHERE pg_get_userbyid(relowner) <> current_user) s
        ORDER BY nspname, relname, step, statement;
        """;

    public static async Task<ILookup<(string Schema, string Name), string>> LoadAsync(IDatabaseProvider provider, string? database, CancellationToken ct = default)
    {
        const int maxStatements = 100_000;
        var result = await provider.QueryReadOnlyAsync(Sql, database, new DataSearchOptions(1000, 30, 2000), maxStatements, ct);
        if (result.IsTruncated) throw new InvalidOperationException($"The views have more than {maxStatements:N0} permissions, indexes and comments.");
        return result.Rows.ToLookup(r => ((string)r[0]!, (string)r[1]!), r => (string)r[2]!);
    }
}
