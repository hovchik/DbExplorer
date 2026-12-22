using DbExplorer.Application.Connections;
using DbExplorer.Application.Export;
using DbExplorer.Core.Connections;
using DbExplorer.Providers.Postgres;

namespace DbExplorer.Tests;

public class ReadOnlyConnectionTests
{
    [Theory]
    [InlineData("SELECT * FROM orders WHERE id = 1", false)]
    [InlineData("WITH x AS (SELECT 1 AS a) SELECT a FROM x", false)]
    [InlineData("SELECT * FROM t WHERE note = 'please delete me' -- update later", false)]
    [InlineData("SELECT updated_at, created_by FROM t /* DROP TABLE t */", false)]
    [InlineData("UPDATE t SET a = 1", true)]
    [InlineData("SELECT * INTO backup_t FROM t", true)]
    [InlineData("EXEC dbo.Cleanup", true)]
    [InlineData("truncate table t", true)]
    [InlineData("SELECT 'it''s' AS a; DELETE FROM t", true)]
    [InlineData("SELECT [update], \"delete\" FROM t", false)]
    [InlineData("SELECT [Customer's Name] FROM c\nDELETE FROM c", true)]
    [InlineData("SELECT 1 AS [a--b] DELETE FROM t", true)]
    [InlineData("SELECT 1 AS \"it's\" DELETE FROM t", true)]
    [InlineData("SELECT 1 AS # DELETE FROM t", true)]
    [InlineData("SELECT 1 AS\nDELIMITER DELETE\nFROM t", true)]
    [InlineData("/*!50000 DELETE FROM t */", true)]
    [InlineData("/*M! DELETE FROM t */", true)]
    [InlineData("SELECT 1 /* outer /* inner */; SET SESSION TRANSACTION READ WRITE; DELETE FROM t; -- */", true)]
    [InlineData("SELECT * FROM OPENQUERY(srv, 'DELETE FROM t')", true)]
    [InlineData("SELECT * FROM OPENROWSET('MSOLEDBSQL', 'srv', 'DELETE FROM t')", true)]
    public void Writes_are_recognized_outside_comments_and_strings(string sql, bool writes) =>
        Assert.All(Enum.GetValues<SqlDialect>(), d => Assert.Equal(writes, ReadOnlyGuard.MayWrite(sql, d)));

    [Theory]
    // PostgreSQL array subscripts nest; the lexer reads [ … ] as a quoted name.
    [InlineData("SELECT a[b[1]] FROM t; DELETE FROM t WHERE x[1] = 1", SqlDialect.Postgres, true)]
    [InlineData("SELECT a[b[1]], ']' ; DELETE FROM t; --'", SqlDialect.Postgres, true)]
    [InlineData("SELECT a[b[1]] FROM t", SqlDialect.Postgres, false)]
    [InlineData("SELECT a[1] FROM t WHERE note = 'x; delete'", SqlDialect.Postgres, false)]
    [InlineData("SELECT [a;b [update]]] FROM t", SqlDialect.SqlServer, false)]
    // MySQL: a backslash escapes a quote.
    [InlineData("SELECT \"it\\\"s\"; DELETE FROM t WHERE x = \"b\"", SqlDialect.MySql, true)]
    [InlineData("SELECT 'a\\''; DELETE FROM t WHERE x = 'b'", SqlDialect.MySql, true)]
    [InlineData("SELECT 'a\\', '; DELETE FROM t; -- '", SqlDialect.MySql, true)]
    [InlineData("SELECT 'it\\'s'", SqlDialect.MySql, false)]
    [InlineData("SELECT 'a\\\\', 'x; delete'", SqlDialect.MySql, false)]
    [InlineData("SELECT 'C:\\', 'x; delete'", SqlDialect.SqlServer, false)]
    // MySQL: -- starts a comment only before a space, and # starts one without.
    [InlineData("SELECT 5--2; DELETE FROM t", SqlDialect.MySql, true)]
    [InlineData("SELECT 5 -- 2; DELETE FROM t", SqlDialect.MySql, false)]
    [InlineData("SELECT 5\n--\n, 'x; delete'", SqlDialect.MySql, false)]
    [InlineData("SELECT 1 #it's\n; DELETE FROM t; -- '", SqlDialect.MySql, true)]
    [InlineData("SELECT 1 --DELETE FROM t;", SqlDialect.Postgres, false)]
    public void Text_the_engine_reads_differently_from_the_lexer_cannot_hide_a_statement(string sql, SqlDialect dialect, bool writes) =>
        Assert.Equal(writes, ReadOnlyGuard.MayWrite(sql, dialect));

    [Theory]
    // SQL Server runs a bare procedure name as the first statement of a batch.
    [InlineData("sp_rename 'dbo.Orders', 'x'")]
    [InlineData("dbo.usp_Purge")]
    [InlineData("[dbo].[usp_Purge] 1")]
    [InlineData("SELECT 1\nGO\nusp_Purge")]
    [InlineData("-- cleanup\nsp_executesql N'DELETE FROM t'")]
    [InlineData("EXEC (@sql)")]
    [InlineData("EXECUTE('DELETE FROM t')")]
    [InlineData("EXEC sp_executesql N'DELETE FROM t'")]
    [InlineData("DISABLE TRIGGER trg ON dbo.Orders")]
    [InlineData("enable trigger all on database")]
    [InlineData("UPDATETEXT t.c @ptr 0 NULL 'x'")]
    [InlineData("WRITETEXT t.c @ptr 'x'")]
    [InlineData("SHUTDOWN WITH NOWAIT")]
    [InlineData("RECONFIGURE")]
    // MySQL
    [InlineData("REPLACE t SET a = 1")]
    [InlineData("RENAME TABLE a TO b")]
    [InlineData("SET GLOBAL max_connections = 10")]
    [InlineData("SET @@GLOBAL.max_connections = 10")]
    [InlineData("SET @a = 1, GLOBAL max_connections = 10")]
    [InlineData("SET @a = 1 SET @b = 2,\n @@GLOBAL.max_connections = 10")]
    [InlineData("LOAD DATA INFILE 'x' INTO TABLE t")]
    public void Procedure_calls_and_admin_statements_count_as_writes(string sql) =>
        Assert.All(Enum.GetValues<SqlDialect>(), d => Assert.True(ReadOnlyGuard.MayWrite(sql, d)));

    [Theory]
    [InlineData("SET NOCOUNT ON; SELECT * FROM t")]
    [InlineData("DECLARE @n int = 1; SELECT @n; PRINT 'done'")]
    [InlineData("SHOW TABLES")]
    [InlineData("EXPLAIN SELECT * FROM t")]
    [InlineData("SELECT REPLACE(name, 'a', 'b'), @@GLOBAL.max_connections FROM t")]
    [InlineData("SET SESSION sql_mode = 'ANSI'; SELECT 1")]
    [InlineData("IF 1 = 1 BEGIN SELECT 1 END")]
    [InlineData("SELECT 1\nGO\nSELECT 2")]
    [InlineData("(SELECT 1) UNION (SELECT 2)")]
    [InlineData("USE shop; SELECT * FROM dbo.Orders")]
    public void Reads_and_session_settings_do_not(string sql) =>
        Assert.All(Enum.GetValues<SqlDialect>(), d => Assert.False(ReadOnlyGuard.MayWrite(sql, d)));

    [Theory]
    [InlineData("SET @total = @total + 1, @x = 2\n", 400_000)]
    [InlineData(" ", 400_000)]
    public void Long_scripts_without_semicolons_are_checked_in_time(string repeated, int length) =>
        Assert.False(ReadOnlyGuard.MayWrite("SET " + string.Concat(Enumerable.Repeat(repeated, length / repeated.Length)) + "@y = 1", SqlDialect.SqlServer));

    [Fact]
    public void Refusal_names_the_connection_and_how_to_allow_writes()
    {
        var profile = new ConnectionProfile { Name = "prod", Folder = "Shop", ReadOnly = true };
        var message = ReadOnlyGuard.Refusal(profile, "The script");
        Assert.StartsWith("The script was not run: Shop / prod is a read-only connection.", message);
        Assert.EndsWith("(read-only)", profile.ToString());
    }

    [Fact]
    public void Postgres_opens_read_only_connections_read_only_on_the_server()
    {
        var profile = new ConnectionProfile { Host = "db", Database = "shop", UserName = "u", ReadOnly = true };
        Assert.Contains("default_transaction_read_only=on", PostgresSql.BuildConnectionString(profile));
        profile.ReadOnly = false;
        Assert.DoesNotContain("default_transaction_read_only", PostgresSql.BuildConnectionString(profile));
    }
}
