using DbExplorer.Application;
using DbExplorer.Application.Copy;
using DbExplorer.Application.Lab;
using DbExplorer.Application.Metadata;
using DbExplorer.Application.Query;
using DbExplorer.Application.Sessions;
using DbExplorer.Core.Connections;
using DbExplorer.Core.Models;
using DbExplorer.Providers.Postgres;
using Npgsql;

namespace DbExplorer.Tests;

/// <summary>
/// Copying tables page by page on a real PostgreSQL server when the key is read as text (citext, enum, domain): text sorts
/// another way than the type itself. Skipped unless DBEXPLORER_TEST_PG is set to "host;port;user;password" of a server where
/// the user may create the database dbx_copy_test.
/// </summary>
public sealed class PostgresCopyIntegrationTests
{
    private const string Database = "dbx_copy_test";
    private static readonly string? Settings = Environment.GetEnvironmentVariable("DBEXPLORER_TEST_PG");

    private static ConnectionProfile Profile(string database)
    {
        var p = Settings!.Split(';');
        return new ConnectionProfile
        {
            ProviderKey = PostgresProviderFactory.ProviderKey, Host = p[0], Port = int.Parse(p[1]), UserName = p[2], Password = p[3], Database = database, Name = database
        };
    }

    private static async Task<object?> Run(string database, string sql)
    {
        await using var cn = new NpgsqlConnection(PostgresSql.BuildConnectionString(Profile(database)));
        await cn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, cn);
        return await cmd.ExecuteScalarAsync();
    }

    [SkippableFact]
    public async Task Every_row_arrives_when_the_key_is_read_as_text()
    {
        Skip.If(Settings is null);
        await Run("postgres", $"DROP DATABASE IF EXISTS {Database} WITH (FORCE)");
        await Run("postgres", $"CREATE DATABASE {Database} TEMPLATE template0 LC_COLLATE 'C' LC_CTYPE 'C'");
        await Run(Database, """
            CREATE EXTENSION citext;
            CREATE TYPE state AS ENUM ('open', 'closed', 'archived');
            CREATE DOMAIN order_no AS bigint;
            CREATE SCHEMA copy;
            CREATE TABLE by_mail (id citext PRIMARY KEY);
            CREATE TABLE by_state (id state, n integer, PRIMARY KEY (id, n));
            CREATE TABLE by_number (id order_no PRIMARY KEY);
            CREATE TABLE copy.by_mail (LIKE by_mail INCLUDING ALL);
            CREATE TABLE copy.by_state (LIKE by_state INCLUDING ALL);
            CREATE TABLE copy.by_number (LIKE by_number INCLUDING ALL);
            INSERT INTO by_mail SELECT CASE WHEN g % 2 = 0 THEN 'User' ELSE 'user' END || g FROM generate_series(1, 40) g;
            INSERT INTO by_state SELECT s, g FROM unnest(enum_range(NULL::state)) s, generate_series(1, 10) g;
            INSERT INTO by_number SELECT g FROM generate_series(1, 120) g;
            """);
        var root = Path.Combine(Path.GetTempPath(), "dbx-copy-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = Profile(Database);
            var provider = new PostgresProvider(profile);
            var snapshot = await new MetadataService(new MetadataCache(paths), new SchemaHistoryStore(paths), new VirtualForeignKeyStore(paths))
                .LoadAsync(profile, provider, forceRefresh: true);
            await using var session = new DatabaseSession(profile, null!, provider, "18", snapshot);
            var copier = new ObjectCopyService(new DefinitionService(), new QueryExecutionService());

            foreach (var name in new[] { "by_mail", "by_state", "by_number" })
            {
                var table = snapshot.Objects.Single(o => o.Schema == "public" && o.Name == name);
                var keys = snapshot.ColumnsOf(table.Database, "public", name).OrderBy(c => c.Ordinal).ToList();
                var plan = new CopyPlan
                {
                    Analysis = new CopyAnalysis { Source = table, TargetDatabase = Database, TargetSchema = "copy", TargetName = name },
                    Action = CopyAction.ReplaceData,
                    Options = new CopyOptions { PageSize = 7 },
                    TargetProviderKey = SqlDialect.PostgresKey,
                    Steps = [new CopyStep("rows", CopyStepKind.Insert, "", new StreamedCopy(table, keys, "copy", name, keys, keys.Select(k => k.Name).ToList(), null, 0))]
                };
                await copier.ExecuteAsync(session, session, plan);
                Assert.Equal(await Run(Database, $"SELECT count(*) FROM {name}"), await Run(Database, $"SELECT count(*) FROM copy.{name}"));
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await Run("postgres", $"DROP DATABASE IF EXISTS {Database} WITH (FORCE)");
            try { Directory.Delete(root, true); } catch { /* best effort */ }
        }
    }
}
