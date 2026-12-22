using System.Diagnostics;
using System.Text;
using Dapper;
using DbExplorer.Core.Abstractions;
using DbExplorer.Core.Backup;
using DbExplorer.Core.Connections;
using DbExplorer.Core.Debugging;
using DbExplorer.Core.Models;
using DbExplorer.Core.Search;
using Npgsql;
using NpgsqlTypes;

namespace DbExplorer.Providers.Postgres;

public sealed class PostgresProvider : IDatabaseProvider, IRoutineDebugProvider, IDatabaseBackupProvider, IPartialCatalogProvider
{
    private const int MetadataStatementTimeoutMs = 120_000;
    private const int MetadataLockTimeoutMs = 5000;
    private const int MaxValueLength = 400;
    /// <summary>Most catalog connections one provider opens at once, across all the parallel catalog reads
    /// (objects, columns, routines, keys, indexes × databases), so a whole-server load does not swamp the server.</summary>
    private const int MaxParallelDatabases = 8;

    private readonly SemaphoreSlim _catalogGate = new(MaxParallelDatabases, MaxParallelDatabases);
    private readonly SkippedCatalogReads _skipped = new();
    private readonly object _databasesLock = new();
    private Task<IReadOnlyList<string>>? _databases;

    private readonly ConnectionProfile _profile;
    private readonly NpgsqlDataSource _dataSource;

    /// <summary>True when no specific database was picked at connect time: every accessible database is read and merged.</summary>
    private readonly bool _allDatabases;

    public PostgresProvider(ConnectionProfile profile)
    {
        _profile = profile;
        _allDatabases = string.IsNullOrWhiteSpace(profile.Database);
        _dataSource = PostgresSql.CreateDataSource(profile);
    }

    public string ProviderKey => PostgresProviderFactory.ProviderKey;

    public Task<DebugSupport> GetDebugSupportAsync(string? database, CancellationToken ct = default) =>
        PostgresDebugger.GetSupportAsync(_profile, string.IsNullOrEmpty(database) ? null : database, ct);

    public Task<IReadOnlyList<DebugTarget>> GetDebugTargetsAsync(DbObject routine, CancellationToken ct = default) =>
        PostgresDebugger.GetTargetsAsync(_profile, routine, ct);

    public Task<IRoutineDebugSession> StartDebugAsync(
        DebugTarget target, IReadOnlyList<string?> arguments, IReadOnlyCollection<DebugBreakpoint> breakpoints,
        bool commit, CancellationToken ct = default) =>
        PostgresDebugSession.StartAsync(_profile, target, arguments, breakpoints, commit, ct);

    public string QuoteIdentifier(string identifier) => PostgresSql.Quote(identifier);

    private async Task<Version> ServerVersionAsync(CancellationToken ct) =>
        ClientTools.ParseVersion(await GetServerVersionAsync(ct))?.Version ?? new Version(0, 0);

    public async Task<BackupSupport> GetBackupSupportAsync(string? toolFolder, CancellationToken ct = default) =>
        await PostgresBackup.GetSupportAsync(_profile, await ServerVersionAsync(ct), toolFolder, ct);

    public async Task BackupAsync(BackupRequest request, string? toolFolder, IProgress<BackupProgress> progress, CancellationToken ct = default) =>
        await PostgresBackup.BackupAsync(_profile, await ServerVersionAsync(ct), request, toolFolder, progress, ct);

    public Task<BackupFileInfo> InspectBackupAsync(string path, string? toolFolder, CancellationToken ct = default) =>
        PostgresBackup.InspectAsync(path, toolFolder, ct);

    public async Task<string> DescribeRestoreAsync(RestoreRequest request, string? toolFolder, CancellationToken ct = default) =>
        await PostgresBackup.DescribeRestoreAsync(_profile, await ServerVersionAsync(ct), request, toolFolder, ct);

    public async Task RestoreAsync(RestoreRequest request, string? toolFolder, IProgress<BackupProgress> progress, CancellationToken ct = default) =>
        await PostgresBackup.RestoreAsync(_profile, await ServerVersionAsync(ct), request, toolFolder, progress, ct);

    public async Task<string> GetServerVersionAsync(CancellationToken ct = default) =>
        await ScalarAsync<string>(PostgresQueries.ServerVersion, null, ct) ?? "";

    public IReadOnlyList<string> SkippedDatabases => _skipped.Databases;

    public Task<IReadOnlyList<DbObject>> GetObjectsAsync(CancellationToken ct = default) =>
        QueryAcrossDatabasesAsync<DbObject>(PostgresQueries.Objects, (o, db) => o with { Database = db }, ct);

    public Task<IReadOnlyList<DbColumn>> GetColumnsAsync(CancellationToken ct = default) =>
        QueryAcrossDatabasesAsync<DbColumn>(PostgresQueries.Columns, (c, db) => c with { Database = db }, ct);

    public Task<IReadOnlyList<DbModule>> GetModulesAsync(CancellationToken ct = default) =>
        QueryAcrossDatabasesAsync<DbModule>(PostgresQueries.Modules, (m, db) => m with { Database = db }, ct);

    public async Task<string?> GetDefinitionAsync(DbObject obj, CancellationToken ct = default)
    {
        var args = new { schema = obj.Schema, name = obj.Name };
        var database = string.IsNullOrEmpty(obj.Database) ? _profile.Database : obj.Database;

        if (obj.Type == DbObjectType.Sequence)
            return await ScalarInDatabaseAsync<string?>(PostgresQueries.SequenceDefinition, args, database, ct);

        // Functions can be overloaded: return every overload.
        var defs = await QueryInDatabaseAsync<string?>(PostgresQueries.ModuleDefinition, args, database, ct);
        var nonEmpty = defs.Where(d => !string.IsNullOrEmpty(d)).ToList();
        return nonEmpty.Count == 0 ? null : string.Join("\n\n", nonEmpty);
    }

    public Task<IReadOnlyList<DbIndex>> GetIndexesAsync(bool includePhysicalStats, CancellationToken ct = default, bool includeUsageStats = true) =>
        // Fragmentation would need the pgstattuple extension, which scans the index; not used.
        QueryAcrossDatabasesAsync<DbIndex>(PostgresQueries.Indexes, (i, db) => i with { Database = db }, ct);

    public Task<IReadOnlyList<DbLock>> GetLocksAsync(CancellationToken ct = default) =>
        QueryAsync<DbLock>(PostgresQueries.Locks, null, ct);

    public Task<IReadOnlyList<DbForeignKey>> GetForeignKeysAsync(CancellationToken ct = default) =>
        QueryAcrossDatabasesAsync<DbForeignKey>(PostgresQueries.ForeignKeys, (f, db) => f with { Database = db }, ct);

    public Task<IReadOnlyList<DbActiveRequest>> GetActiveRequestsAsync(CancellationToken ct = default) =>
        QueryAsync<DbActiveRequest>(PostgresDiagnostics.ActiveRequests, null, ct);

    public async Task<IReadOnlyList<DbQueryStat>> GetTopQueriesAsync(QueryStatOrder order, int top, CancellationToken ct = default)
    {
        var schema = await ScalarAsync<string?>(PostgresDiagnostics.FindStatStatements, null, ct)
            ?? throw new InvalidOperationException(
                "The pg_stat_statements extension is not installed in this database. Add it to shared_preload_libraries, " +
                "restart the server, then run CREATE EXTENSION pg_stat_statements;");
        var version = await ScalarAsync<int>("SELECT current_setting('server_version_num')::int;", null, ct);
        return await QueryAsync<DbQueryStat>(
            PostgresDiagnostics.TopQueries(schema, version, order), new { top = Math.Clamp(top, 1, 1000) }, ct);
    }

    public ColumnProfileLevel GetProfileLevel(DbColumn column) => PostgresDiagnostics.ProfileLevel(column);

    public async Task<TableProfile> ProfileTableAsync(
        DbObject table, IReadOnlyList<DbColumn> columns, int sampleRows, DataSearchOptions options, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        await using var scope = await OpenReadOnlyAsync(table.Database, options, ct);
        await using var cmd = new NpgsqlCommand(
            PostgresDiagnostics.ProfileTable(table.Schema, table.Name, columns), scope.Connection, scope.Transaction)
        {
            CommandTimeout = options.QueryTimeoutSeconds + 5
        };
        cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Integer) { Value = Math.Max(1, sampleRows) });

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new TableProfile { SampleLimit = sampleRows };

        var total = reader.GetInt64(0);
        var profiles = columns.Select((c, i) =>
        {
            var o = 1 + i * 4;
            var nonNull = reader.GetInt64(o);
            return new ColumnProfile
            {
                Column = c.Name,
                DataType = c.DataType,
                NonNullCount = nonNull,
                NullCount = total - nonNull,
                DistinctCount = reader.GetInt64(o + 1),
                MinValue = reader.IsDBNull(o + 2) ? null : reader.GetString(o + 2),
                MaxValue = reader.IsDBNull(o + 3) ? null : reader.GetString(o + 3)
            };
        }).ToList();

        return new TableProfile { SampledRows = total, SampleLimit = sampleRows, Columns = profiles, Elapsed = sw.Elapsed };
    }

    public async Task<IReadOnlyList<ValueFrequency>> GetTopValuesAsync(
        DbObject table, DbColumn column, int sampleRows, int top, DataSearchOptions options, CancellationToken ct = default)
    {
        await using var scope = await OpenReadOnlyAsync(table.Database, options, ct);
        var rows = await scope.Connection.QueryAsync<ValueFrequency>(new CommandDefinition(
            PostgresDiagnostics.TopValues(table.Schema, table.Name, column),
            new { n = Math.Max(1, sampleRows), top = Math.Clamp(top, 1, 1000) },
            scope.Transaction, commandTimeout: options.QueryTimeoutSeconds + 5, cancellationToken: ct));
        return rows.AsList();
    }

    /// <summary>A connection to the table's database inside a read-only transaction with the given timeouts; disposing rolls back.</summary>
    /// <param name="anyDatabase">Open <paramref name="database"/> even on a single-database connection (profiling only
    /// switches on a server-level one, where the table's database is known to be readable).</param>
    private async Task<ReadOnlyScope> OpenReadOnlyAsync(string? database, DataSearchOptions options, CancellationToken ct, bool anyDatabase = false)
    {
        var useOwnDataSource = (_allDatabases || anyDatabase) && !string.IsNullOrEmpty(database) && database != _profile.Database;
        var scoped = useOwnDataSource ? PostgresSql.CreateDataSource(_profile, database) : null;
        NpgsqlConnection? cn = null;
        try
        {
            cn = await (scoped ?? _dataSource).OpenConnectionAsync(ct);
            var tx = await cn.BeginTransactionAsync(ct);
            await ApplySettingsAsync(cn, tx, options.QueryTimeoutSeconds * 1000, options.LockTimeoutMs, ct);
            return new ReadOnlyScope(scoped, cn, tx);
        }
        catch
        {
            if (cn is not null) await cn.DisposeAsync();
            if (scoped is not null) await scoped.DisposeAsync();
            throw;
        }
    }

    private sealed class ReadOnlyScope(NpgsqlDataSource? dataSource, NpgsqlConnection connection, NpgsqlTransaction transaction)
        : IAsyncDisposable
    {
        public NpgsqlConnection Connection { get; } = connection;
        public NpgsqlTransaction Transaction { get; } = transaction;

        public async ValueTask DisposeAsync()
        {
            try { await Transaction.RollbackAsync(); } catch { /* connection may already be broken */ }
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
            if (dataSource is not null) await dataSource.DisposeAsync();
        }
    }

    public bool IsSearchable(DbColumn column, SearchTerm term)
    {
        var type = column.BaseType;
        if (PostgresSql.TextTypes.Contains(type)) return term.HasText;
        if (PostgresSql.NumericTypes.Contains(type)) return term.Number is not null;
        if (string.Equals(type, "uuid", StringComparison.OrdinalIgnoreCase)) return term.Uuid is not null;
        return false;
    }

    public async Task<IReadOnlyList<DataMatch>> SearchTableAsync(
        DbTableTarget table, SearchTerm term, DataSearchOptions options, CancellationToken ct = default)
    {
        var searchable = table.Columns.Where(c => IsSearchable(c, term)).OrderBy(c => c.Ordinal).ToList();
        if (searchable.Count == 0) return [];

        var keys = table.Columns.Where(c => c.IsPrimaryKey).OrderBy(c => c.Ordinal).ToList();

        var select = new List<string>();
        var conditions = new List<string>();
        bool usesText = false, usesNumber = false, usesGuid = false;

        for (var i = 0; i < searchable.Count; i++)
        {
            var col = searchable[i];
            var q = PostgresSql.Quote(col.Name);
            string condition;

            // ILIKE: case-insensitive, like the default SQL Server collations.
            if (PostgresSql.TextTypes.Contains(col.BaseType)) { condition = $"{q} ILIKE @p"; usesText = true; }
            else if (PostgresSql.NumericTypes.Contains(col.BaseType)) { condition = $"{q} = @n"; usesNumber = true; }
            else { condition = $"{q} = @g"; usesGuid = true; }

            conditions.Add(condition);
            select.Add($"({condition}) AS m{i}");
            select.Add($"left({q}::text, {MaxValueLength}) AS v{i}");
        }

        for (var k = 0; k < keys.Count; k++)
            select.Add($"{PostgresSql.Quote(keys[k].Name)}::text AS k{k}");

        var sql = new StringBuilder()
            .Append("SELECT ").AppendJoin(", ", select)
            .Append(" FROM ").Append(PostgresSql.QuoteFullName(table.Schema, table.Name))
            .Append(" WHERE ").AppendJoin(" OR ", conditions)
            .Append(" LIMIT @top")
            .ToString();

        var useOwnDataSource = _allDatabases && !string.IsNullOrEmpty(table.Database) && table.Database != _profile.Database;
        await using var scopedDataSource = useOwnDataSource
            ? PostgresSql.CreateDataSource(_profile, table.Database)
            : null;
        var dataSource = scopedDataSource ?? _dataSource;

        await using var cn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await cn.BeginTransactionAsync(ct);
        await ApplySettingsAsync(cn, tx, options.QueryTimeoutSeconds * 1000, options.LockTimeoutMs, ct);

        await using var cmd = new NpgsqlCommand(sql, cn, tx) { CommandTimeout = options.QueryTimeoutSeconds + 5 };
        cmd.Parameters.Add(new NpgsqlParameter("top", NpgsqlDbType.Integer) { Value = options.MaxMatchesPerTable });
        if (usesText)
            cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Text) { Value = PostgresSql.BuildPattern(term.Text, term.Mode) });
        if (usesNumber)
            cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Numeric) { Value = term.Number!.Value });
        if (usesGuid)
            cmd.Parameters.Add(new NpgsqlParameter("g", NpgsqlDbType.Uuid) { Value = term.Uuid!.Value });

        var results = new List<DataMatch>();
        var keyOffset = searchable.Count * 2;

        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var keyValues = keys.Select((key, k) => new KeyValuePair<string, string?>(
                    key.Name, reader.IsDBNull(keyOffset + k) ? null : reader.GetString(keyOffset + k))).ToList();
                string? rowKey = keys.Count == 0
                    ? null
                    : string.Join(", ", keyValues.Select(kv => $"{kv.Key}={kv.Value ?? "NULL"}"));

                for (var i = 0; i < searchable.Count; i++)
                {
                    if (reader.IsDBNull(i * 2) || !reader.GetBoolean(i * 2)) continue;
                    results.Add(new DataMatch
                    {
                        Database = table.Database,
                        Schema = table.Schema,
                        Table = table.Name,
                        Column = searchable[i].Name,
                        Value = reader.IsDBNull(i * 2 + 1) ? null : reader.GetString(i * 2 + 1),
                        RowKey = rowKey,
                        KeyValues = keyValues
                    });
                }
            }
        }

        await tx.RollbackAsync(ct);
        return results;
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    public async Task<IReadOnlyList<DbRoutineParameter>> GetRoutineParametersAsync(DbObject routine, CancellationToken ct = default)
    {
        var database = string.IsNullOrEmpty(routine.Database) ? _profile.Database : routine.Database;
        var args = new { schema = routine.Schema, name = routine.Name };
        var rows = string.IsNullOrEmpty(database) || database == _profile.Database
            ? await QueryAsync<DbRoutineParameter>(PostgresQueries.RoutineParameters, args, ct)
            : await QueryInDatabaseAsync<DbRoutineParameter>(PostgresQueries.RoutineParameters, args, database, ct);
        return rows.Select(p => p with { Database = database ?? "" }).ToList();
    }

    public async Task<QueryExecutionResult> ExecuteScriptAsync(
        string sql, string? database, int timeoutSeconds, CancellationToken ct = default, int maxRows = int.MaxValue,
        ReadOnlyScript? readOnly = null)
    {
        var sw = Stopwatch.StartNew();
        var targetDatabase = database ?? _profile.Database;
        var useOwnDataSource = !string.IsNullOrEmpty(targetDatabase) && targetDatabase != _profile.Database;

        await using var scopedDataSource = useOwnDataSource
            ? PostgresSql.CreateDataSource(_profile, targetDatabase)
            : null;
        var dataSource = scopedDataSource ?? _dataSource;

        await using var cn = await dataSource.OpenConnectionAsync(ct);
        var result = await RunAsync(cn, null, sql, timeoutSeconds, maxRows, readOnly, ct);
        return result with { Elapsed = sw.Elapsed };
    }

    public async Task<long> StreamScriptAsync(string sql, string? database, ResultSetStream stream, CancellationToken ct = default)
    {
        var targetDatabase = database ?? _profile.Database;
        var useOwnDataSource = !string.IsNullOrEmpty(targetDatabase) && targetDatabase != _profile.Database;

        await using var scopedDataSource = useOwnDataSource
            ? PostgresSql.CreateDataSource(_profile, targetDatabase)
            : null;
        await using var cn = await (scopedDataSource ?? _dataSource).OpenConnectionAsync(ct);
        // No timeout (a large export takes as long as it takes; Cancel stops it) and no rows kept from other result sets.
        await RunAsync(cn, null, sql, timeoutSeconds: 0, maxRows: 0, ct, stream);
        return stream.RowCount;
    }

    private static Task<QueryExecutionResult> RunAsync(
        NpgsqlConnection cn, NpgsqlTransaction? tx, string sql, int timeoutSeconds, int maxRows, ReadOnlyScript? readOnly, CancellationToken ct) =>
        readOnly is not null && maxRows is > 0 and < int.MaxValue
            ? RunLimitedAsync(cn, tx, sql, readOnly, timeoutSeconds, maxRows, ct)
            : RunAsync(cn, tx, sql, timeoutSeconds, maxRows, ct);

    private const string LimitCursor = "dbexplorer_rows";

    /// <summary>
    /// Runs a read-only script statement by statement, each query through a cursor that fetches one row more than the
    /// limit: the server plans for the first rows (cursor_tuple_fraction) and never produces the rest, however large
    /// the table. Cursors need a transaction, so one is opened (and committed) when the caller has none.
    /// </summary>
    private static async Task<QueryExecutionResult> RunLimitedAsync(
        NpgsqlConnection cn, NpgsqlTransaction? tx, string sql, ReadOnlyScript script, int timeoutSeconds, int maxRows, CancellationToken ct)
    {
        var resultSets = new List<QueryResultSet>();
        var messages = new List<string>();
        void OnNotice(object? _, NpgsqlNoticeEventArgs e) => messages.Add(e.Notice.MessageText);
        cn.Notice += OnNotice;

        await using var ownTx = tx is null ? await cn.BeginTransactionAsync(ct) : null;
        var transaction = tx ?? ownTx;
        var deadline = Stopwatch.StartNew();
        int Remaining() => timeoutSeconds <= 0 ? 0 : Math.Max(1, timeoutSeconds - (int)deadline.Elapsed.TotalSeconds);

        try
        {
            foreach (var statement in script.Statements)
            {
                var text = statement.Text.TrimEnd().TrimEnd(';').TrimEnd();
                if (!statement.ReturnsRows)
                {
                    try
                    {
                        await using var plain = new NpgsqlCommand(text, cn, transaction) { CommandTimeout = Remaining() };
                        await ReadResultSetsAsync(plain, int.MaxValue, stoppedOnServer: false, resultSets, ct);
                    }
                    catch (PostgresException ex)
                    {
                        throw ToExecutionException(ex, sql, statement.Offset, 0);
                    }
                    continue;
                }

                var declare = $"DECLARE {LimitCursor} NO SCROLL CURSOR FOR\n";
                try
                {
                    await using (var cmd = new NpgsqlCommand(declare + text, cn, transaction) { CommandTimeout = Remaining() })
                        await cmd.ExecuteNonQueryAsync(ct);
                }
                catch (PostgresException ex)
                {
                    throw ToExecutionException(ex, sql, statement.Offset, declare.Length);
                }

                try
                {
                    await using (var fetch = new NpgsqlCommand($"FETCH FORWARD {(long)maxRows + 1} FROM {LimitCursor}", cn, transaction) { CommandTimeout = Remaining() })
                        await ReadResultSetsAsync(fetch, maxRows, stoppedOnServer: true, resultSets, ct);
                    await using (var close = new NpgsqlCommand($"CLOSE {LimitCursor}", cn, transaction) { CommandTimeout = Remaining() })
                        await close.ExecuteNonQueryAsync(ct);
                }
                catch (PostgresException ex)
                {
                    // Raised while producing rows (division by zero, a bad cast, …): no position inside the statement.
                    throw ToExecutionException(ex, sql, statement.Offset, int.MaxValue);
                }
            }

            if (ownTx is not null) await ownTx.CommitAsync(ct);
        }
        finally
        {
            cn.Notice -= OnNotice;
        }

        return new QueryExecutionResult { ResultSets = resultSets, Messages = messages };
    }

    /// <summary>Reads every result set of the command, keeping at most <paramref name="maxRows"/> rows of each.</summary>
    private static async Task<int> ReadResultSetsAsync(
        NpgsqlCommand cmd, int maxRows, bool stoppedOnServer, List<QueryResultSet> resultSets, CancellationToken ct,
        ResultSetStream? stream = null)
    {
        var rowsAffected = 0;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        do
        {
            if (reader.FieldCount > 0)
            {
                var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                if (stream?.Takes(resultSets.Count) == true)
                {
                    stream.Begin(columns);
                    while (await reader.ReadAsync(ct))
                    {
                        var values = new object?[reader.FieldCount];
                        for (var i = 0; i < values.Length; i++)
                            values[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                        stream.Write(values);
                    }
                    resultSets.Add(new QueryResultSet { Columns = columns, TotalRowCount = stream.RowCount });
                    continue;
                }
                var rows = new List<IReadOnlyList<object?>>();
                long total = 0;
                while (await reader.ReadAsync(ct))
                {
                    if (++total > maxRows) continue;
                    var row = new object?[reader.FieldCount];
                    for (var i = 0; i < row.Length; i++)
                        row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    rows.Add(row);
                }
                var truncated = total > maxRows;
                resultSets.Add(new QueryResultSet
                {
                    Columns = columns, Rows = rows, TotalRowCount = total, IsTruncated = truncated,
                    TotalRowCountIsExact = !(truncated && stoppedOnServer)
                });
            }
            else
            {
                rowsAffected += reader.RecordsAffected > 0 ? reader.RecordsAffected : 0;
            }
        } while (await reader.NextResultAsync(ct));
        return rowsAffected;
    }

    /// <summary>
    /// Runs a (multi-statement) script, keeping at most <paramref name="maxRows"/> rows per result set (the rest is read
    /// and discarded so later statements still run). Server errors become <see cref="SqlExecutionException"/> with the
    /// line/column in the script, located through the failing statement of the batch.
    /// </summary>
    private static async Task<QueryExecutionResult> RunAsync(
        NpgsqlConnection cn, NpgsqlTransaction? tx, string sql, int timeoutSeconds, int maxRows, CancellationToken ct,
        ResultSetStream? stream = null)
    {
        var resultSets = new List<QueryResultSet>();
        var messages = new List<string>();
        var rowsAffected = 0;

        void OnNotice(object? _, NpgsqlNoticeEventArgs e) => messages.Add(e.Notice.MessageText);
        cn.Notice += OnNotice;

        try
        {
            await using var cmd = new NpgsqlCommand(sql, cn, tx) { CommandTimeout = timeoutSeconds };
            rowsAffected = await ReadResultSetsAsync(cmd, maxRows, stoppedOnServer: false, resultSets, ct, stream);
        }
        catch (PostgresException ex)
        {
            throw ToExecutionException(ex, sql);
        }
        finally
        {
            cn.Notice -= OnNotice;
        }

        return new QueryExecutionResult { ResultSets = resultSets, RowsAffected = rowsAffected, Messages = messages };
    }

    /// <summary>
    /// An error from a statement run on its own: <paramref name="statementOffset"/> is where it starts in the script and
    /// <paramref name="prefixLength"/> the text put in front of it (a cursor declaration). A position inside that prefix,
    /// or past it when the error came from a later command, is not reported.
    /// </summary>
    private static SqlExecutionException ToExecutionException(PostgresException ex, string sql, int statementOffset, int prefixLength)
    {
        var message = ex.MessageText + (string.IsNullOrEmpty(ex.Detail) ? "" : $" ({ex.Detail})") +
                      (string.IsNullOrEmpty(ex.Hint) ? "" : $" Hint: {ex.Hint}");
        var inStatement = ex.Position - 1 - prefixLength;
        if (ex.Position <= 0 || prefixLength == int.MaxValue || inStatement < 0)
            return new SqlExecutionException($"{ex.SqlState}: {message}", null, null, ex);

        var (line, column) = SqlExecutionException.LocationOf(sql, Math.Min(sql.Length, statementOffset + inStatement));
        return new SqlExecutionException($"Line {line}, column {column}: {ex.SqlState}: {message}", line, column, ex);
    }

    /// <summary>Position is 1-based inside the failing statement; find that statement in the script to get a script offset.</summary>
    private static SqlExecutionException ToExecutionException(PostgresException ex, string sql)
    {
        var message = ex.MessageText + (string.IsNullOrEmpty(ex.Detail) ? "" : $" ({ex.Detail})") +
                      (string.IsNullOrEmpty(ex.Hint) ? "" : $" Hint: {ex.Hint}");
        if (ex.Position <= 0) return new SqlExecutionException($"{ex.SqlState}: {message}", null, null, ex);

        var statement = ex.BatchCommand?.CommandText;
        var statementStart = string.IsNullOrEmpty(statement) ? 0 : Math.Max(0, sql.IndexOf(statement, StringComparison.Ordinal));
        var (line, column) = SqlExecutionException.LocationOf(sql, statementStart + ex.Position - 1);
        return new SqlExecutionException($"Line {line}, column {column}: {ex.SqlState}: {message}", line, column, ex);
    }

    public async Task<QueryExecutionResult> ExecuteRoutineAsync(
        DbObject routine, IReadOnlyList<DbRoutineParameter> parameters, IReadOnlyDictionary<string, object?> arguments,
        int timeoutSeconds, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var database = string.IsNullOrEmpty(routine.Database) ? _profile.Database : routine.Database;
        var useOwnDataSource = !string.IsNullOrEmpty(database) && database != _profile.Database;

        await using var scopedDataSource = useOwnDataSource
            ? PostgresSql.CreateDataSource(_profile, database)
            : null;
        var dataSource = scopedDataSource ?? _dataSource;

        var (sql, values) = BuildRoutineCall(routine, parameters, arguments);

        await using var cn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, cn) { CommandTimeout = timeoutSeconds };
        foreach (var value in values) cmd.Parameters.Add(value);

        var resultSets = new List<QueryResultSet>();
        var rowsAffected = 0;

        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            do
            {
                if (reader.FieldCount > 0)
                {
                    var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                    var rows = new List<IReadOnlyList<object?>>();
                    while (await reader.ReadAsync(ct))
                    {
                        var row = new object?[reader.FieldCount];
                        for (var i = 0; i < row.Length; i++)
                            row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                        rows.Add(row);
                    }
                    resultSets.Add(new QueryResultSet { Columns = columns, Rows = rows });
                }
                else
                {
                    rowsAffected += reader.RecordsAffected > 0 ? reader.RecordsAffected : 0;
                }
            } while (await reader.NextResultAsync(ct));
        }

        return new QueryExecutionResult
        {
            ResultSets = resultSets,
            RowsAffected = rowsAffected,
            Messages = [],
            Elapsed = sw.Elapsed
        };
    }

    /// <summary>
    /// The statement that runs a routine from the Run dialog, like <see cref="PostgresDebugger.BuildCall"/>: each argument
    /// is a positional placeholder cast to the declared type (text from the dialog goes as an untyped literal, so anything
    /// psql would accept works), so the call resolves to that routine and not to a missing f(text). OUT parameters of a
    /// procedure are passed as typed NULLs (PostgreSQL 14+ lists them in CALL); a function returns them instead.
    /// </summary>
    private static (string Sql, IReadOnlyList<NpgsqlParameter> Values) BuildRoutineCall(
        DbObject routine, IReadOnlyList<DbRoutineParameter> parameters, IReadOnlyDictionary<string, object?> arguments)
    {
        var isProcedure = routine.Type == DbObjectType.Procedure;
        var values = new List<NpgsqlParameter>();
        var parts = new List<string>();
        foreach (var p in parameters.Where(p => p.Direction != DbParameterDirection.ReturnValue).OrderBy(p => p.Ordinal))
        {
            var variadic = p.DataType.StartsWith("VARIADIC ", StringComparison.OrdinalIgnoreCase);
            var type = variadic ? p.DataType["VARIADIC ".Length..] : p.DataType;
            string expression;
            if (p.Direction == DbParameterDirection.Output)
            {
                if (!isProcedure) continue;
                expression = $"NULL::{type}";
            }
            else if (arguments.GetValueOrDefault(p.Name) is not { } value)
            {
                expression = $"NULL::{type}";
            }
            else
            {
                values.Add(value is string text
                    ? new NpgsqlParameter { Value = text, NpgsqlDbType = NpgsqlDbType.Unknown }
                    : new NpgsqlParameter { Value = value });
                expression = $"${values.Count}::{type}";
            }
            parts.Add(variadic ? "VARIADIC " + expression : expression);
        }

        var name = PostgresSql.QuoteFullName(routine.Schema, routine.Name);
        var sql = isProcedure
            ? $"CALL {name}({string.Join(", ", parts)});"
            : $"SELECT * FROM {name}({string.Join(", ", parts)});";
        return (sql, values);
    }

    public async Task<IScriptSession> BeginScriptSessionAsync(string? database, bool transactional, CancellationToken ct = default)
    {
        var targetDatabase = database ?? _profile.Database;
        var scoped = !string.IsNullOrEmpty(targetDatabase) && targetDatabase != _profile.Database
            ? PostgresSql.CreateDataSource(_profile, targetDatabase)
            : null;
        NpgsqlConnection? cn = null;
        try
        {
            cn = await (scoped ?? _dataSource).OpenConnectionAsync(ct);
            var tx = transactional ? await cn.BeginTransactionAsync(ct) : null;
            return new ScriptSession(cn, tx, scoped);
        }
        catch
        {
            if (cn is not null) await cn.DisposeAsync();
            if (scoped is not null) await scoped.DisposeAsync();
            throw;
        }
    }

    public async Task<DbTableConstraints> GetTableConstraintsAsync(DbObject table, CancellationToken ct = default)
    {
        var database = string.IsNullOrEmpty(table.Database) ? _profile.Database : table.Database;
        var args = new { name = PostgresSql.QuoteFullName(table.Schema, table.Name) };
        var defaults = await QueryInDatabaseAsync<NameDefinition>(PostgresQueries.ColumnDefaults, args, database, ct);
        var checks = await QueryInDatabaseAsync<NameDefinition>(PostgresQueries.CheckConstraints, args, database, ct);
        return new DbTableConstraints
        {
            Defaults = defaults.Where(d => d.Definition is not null)
                .ToDictionary(d => d.Name, d => d.Definition!, StringComparer.OrdinalIgnoreCase),
            Checks = checks.Where(c => c.Definition is not null).Select(c => new DbCheckConstraint(c.Name, c.Definition!)).ToList()
        };
    }

    public async Task<QueryResultSet> QueryReadOnlyAsync(
        string sql, string? database, DataSearchOptions options, int maxRows = 1000, CancellationToken ct = default)
    {
        await using var scope = await OpenReadOnlyAsync(database, options, ct, anyDatabase: true);
        await using var cmd = new NpgsqlCommand(sql, scope.Connection, scope.Transaction) { CommandTimeout = options.QueryTimeoutSeconds + 5 };
        var reader = await cmd.ExecuteReaderAsync(ct);
        QueryResultSet? result = null;
        try
        {
            result = await ReadFirstResultSetAsync(reader, maxRows, ct);
            // Closing the reader would otherwise read (and drop) every remaining row: cancel the rest on the server.
            if (result.IsTruncated) cmd.Cancel();
        }
        finally
        {
            try
            {
                await reader.DisposeAsync();
            }
            catch (PostgresException ex) when (result is { IsTruncated: true } && ex.SqlState == PostgresErrorCodes.QueryCanceled)
            {
                // The cancellation just sent; the scope's rollback ends the aborted transaction.
            }
        }
        return result;
    }

    /// <summary>The first result set with at most <paramref name="maxRows"/> rows; stops reading there.</summary>
    private static async Task<QueryResultSet> ReadFirstResultSetAsync(NpgsqlDataReader reader, int maxRows, CancellationToken ct)
    {
        while (reader.FieldCount == 0 && await reader.NextResultAsync(ct)) { }
        if (reader.FieldCount == 0) return new QueryResultSet();
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var rows = new List<IReadOnlyList<object?>>();
        var truncated = false;
        while (await reader.ReadAsync(ct))
        {
            if (rows.Count >= maxRows) { truncated = true; break; }
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return new QueryResultSet
        {
            Columns = columns, Rows = rows, IsTruncated = truncated,
            TotalRowCount = rows.Count + (truncated ? 1 : 0), TotalRowCountIsExact = !truncated
        };
    }

    public async Task<IReadOnlyList<TableChangeCounter>> GetTableChangeCountersAsync(string? database, CancellationToken ct = default)
    {
        var db = string.IsNullOrEmpty(database) ? _profile.Database : database;
        var rows = string.IsNullOrEmpty(db) || db == _profile.Database
            ? await QueryAsync<TableChangeCounter>(PostgresDiagnostics.ChangeCounters, null, ct)
            : await QueryInDatabaseAsync<TableChangeCounter>(PostgresDiagnostics.ChangeCounters, null, db, ct);
        return rows.Select(r => r with { Database = db ?? "" }).ToList();
    }

    public async Task<string?> GetChangeMarkerAsync(string? database, CancellationToken ct = default)
    {
        var db = string.IsNullOrEmpty(database) ? _profile.Database : database;
        return string.IsNullOrEmpty(db) || db == _profile.Database
            ? await ScalarAsync<string?>(PostgresDiagnostics.ChangeMarker, null, ct)
            : await ScalarInDatabaseAsync<string?>(PostgresDiagnostics.ChangeMarker, null, db, ct);
    }

    public string? ChangedSincePredicate(IReadOnlyList<DbColumn> columns, string marker) =>
        PostgresDiagnostics.ChangedSincePredicate(marker);

    private sealed class NameDefinition
    {
        public string Name { get; set; } = "";
        public string? Definition { get; set; }
    }

    private sealed class ScriptSession(NpgsqlConnection connection, NpgsqlTransaction? transaction, NpgsqlDataSource? scoped)
        : IScriptSession, IBulkCopySession
    {
        private bool _committed;

        /// <summary>COPY … FROM STDIN in CSV form: NULL is an empty unquoted field, every value is quoted (so empty text
        /// stays empty text). A refused row ends the COPY; the server names the line, which is the row's position.</summary>
        public async Task<long> CopyRowsAsync(
            string table, IReadOnlyList<string> columns, IEnumerable<IReadOnlyList<string?>> rows, CancellationToken ct = default)
        {
            var sql = $"COPY {table} ({string.Join(", ", columns)}) FROM STDIN (FORMAT csv)";
            long written = 0;
            var line = new StringBuilder();
            try
            {
                var writer = await connection.BeginTextImportAsync(sql, ct);
                try
                {
                    foreach (var row in rows)
                    {
                        ct.ThrowIfCancellationRequested();
                        line.Clear();
                        for (var i = 0; i < row.Count; i++)
                        {
                            if (i > 0) line.Append(',');
                            if (row[i] is { } value) line.Append('"').Append(value.Replace("\"", "\"\"")).Append('"');
                        }
                        line.Append('\n');
                        await writer.WriteAsync(line.ToString().AsMemory(), ct);
                        written++;
                    }
                }
                catch
                {
                    // Ends the COPY without loading what was sent; the transaction is rolled back by the caller.
                    try { await ((NpgsqlCopyTextWriter)writer).CancelAsync(); } catch (Exception) { /* the server already ended it */ }
                    try { await writer.DisposeAsync(); } catch (Exception) { /* already ended by the cancel */ }
                    throw;
                }
                await writer.DisposeAsync(); // completes the COPY; the server checks the rows here
                return written;
            }
            catch (PostgresException ex)
            {
                var message = ex.MessageText + (string.IsNullOrEmpty(ex.Detail) ? "" : $" ({ex.Detail})");
                var where = ex.Where is { } w ? System.Text.RegularExpressions.Regex.Match(w, @"line (\d+)") : null;
                long? row = where is { Success: true } && long.TryParse(where.Groups[1].Value, out var n) ? n : null;
                if (ex.Where is { } context && context.Length > 0) message += $" [{context}]";
                throw new BulkCopyException($"{ex.SqlState}: {message}", row, ex);
            }
        }

        public async Task<int> ExecuteAsync(string sql, int timeoutSeconds, CancellationToken ct = default)
        {
            await using var cmd = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = timeoutSeconds };
            try
            {
                var rows = await cmd.ExecuteNonQueryAsync(ct);
                return Math.Max(rows, 0);
            }
            catch (PostgresException ex)
            {
                throw ToExecutionException(ex, sql);
            }
        }

        public async Task<QueryExecutionResult> QueryAsync(
            string sql, int timeoutSeconds, int maxRows = int.MaxValue, CancellationToken ct = default, ReadOnlyScript? readOnly = null)
        {
            var sw = Stopwatch.StartNew();
            var result = await RunAsync(connection, transaction, sql, timeoutSeconds, maxRows, readOnly, ct);
            return result with { Elapsed = sw.Elapsed };
        }

        public async Task<long> StreamAsync(string sql, ResultSetStream stream, CancellationToken ct = default)
        {
            await RunAsync(connection, transaction, sql, timeoutSeconds: 0, maxRows: 0, ct, stream);
            return stream.RowCount;
        }

        public async Task RollbackAsync(CancellationToken ct = default)
        {
            if (transaction is not null) await transaction.RollbackAsync(ct);
            _committed = true; // nothing left to roll back on dispose
        }

        public async Task CommitAsync(CancellationToken ct = default)
        {
            if (transaction is not null) await transaction.CommitAsync(ct);
            _committed = true;
        }

        public async ValueTask DisposeAsync()
        {
            if (transaction is not null)
            {
                if (!_committed)
                {
                    try { await transaction.RollbackAsync(); }
                    catch (Exception) { /* connection already broken: the server discards the transaction */ }
                }
                await transaction.DisposeAsync();
            }
            await connection.DisposeAsync();
            if (scoped is not null) await scoped.DisposeAsync();
        }
    }

    private static async Task ApplySettingsAsync(
        NpgsqlConnection cn, NpgsqlTransaction tx, int statementTimeoutMs, int lockTimeoutMs, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            PostgresSql.TransactionSettings(statementTimeoutMs, lockTimeoutMs), cn, tx);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<IReadOnlyList<T>> QueryAsync<T>(string sql, object? param, CancellationToken ct)
    {
        await using var cn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await cn.BeginTransactionAsync(ct);
        await ApplySettingsAsync(cn, tx, MetadataStatementTimeoutMs, MetadataLockTimeoutMs, ct);
        var rows = await cn.QueryAsync<T>(new CommandDefinition(
            sql, param, tx, commandTimeout: MetadataStatementTimeoutMs / 1000 + 5, cancellationToken: ct));
        var list = rows.AsList();
        await tx.RollbackAsync(ct);
        return list;
    }

    private async Task<T?> ScalarAsync<T>(string sql, object? param, CancellationToken ct)
    {
        await using var cn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await cn.BeginTransactionAsync(ct);
        await ApplySettingsAsync(cn, tx, MetadataStatementTimeoutMs, MetadataLockTimeoutMs, ct);
        var value = await cn.ExecuteScalarAsync<T>(new CommandDefinition(
            sql, param, tx, commandTimeout: MetadataStatementTimeoutMs / 1000 + 5, cancellationToken: ct));
        await tx.RollbackAsync(ct);
        return value;
    }

    private async Task<IReadOnlyList<T>> QueryInDatabaseAsync<T>(string sql, object? param, string database, CancellationToken ct)
    {
        await using var dataSource = PostgresSql.CreateDataSource(_profile, database);
        await using var cn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await cn.BeginTransactionAsync(ct);
        await ApplySettingsAsync(cn, tx, MetadataStatementTimeoutMs, MetadataLockTimeoutMs, ct);
        var rows = await cn.QueryAsync<T>(new CommandDefinition(
            sql, param, tx, commandTimeout: MetadataStatementTimeoutMs / 1000 + 5, cancellationToken: ct));
        var list = rows.AsList();
        await tx.RollbackAsync(ct);
        return list;
    }

    private async Task<T?> ScalarInDatabaseAsync<T>(string sql, object? param, string database, CancellationToken ct)
    {
        await using var dataSource = PostgresSql.CreateDataSource(_profile, database);
        await using var cn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await cn.BeginTransactionAsync(ct);
        await ApplySettingsAsync(cn, tx, MetadataStatementTimeoutMs, MetadataLockTimeoutMs, ct);
        var value = await cn.ExecuteScalarAsync<T>(new CommandDefinition(
            sql, param, tx, commandTimeout: MetadataStatementTimeoutMs / 1000 + 5, cancellationToken: ct));
        await tx.RollbackAsync(ct);
        return value;
    }

    /// <summary>Lists every database the current login can access, used only when no database was selected at connect time.</summary>
    private async Task<IReadOnlyList<string>> GetAccessibleDatabasesAsync(CancellationToken ct)
    {
        return await QueryInDatabaseAsync<string>(PostgresQueries.Databases, null, _profile.Database, ct);
    }

    /// <summary>Runs one catalog read once a slot in <see cref="_catalogGate"/> is free.</summary>
    private async Task<T> GatedAsync<T>(Func<Task<T>> read, CancellationToken ct)
    {
        await _catalogGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await read().ConfigureAwait(false);
        }
        finally
        {
            _catalogGate.Release();
        }
    }

    /// <summary>The accessible databases, read once for the parallel catalog reads of one load rather than once each:
    /// a read still in flight is shared, a finished one never is, so the next load (a refresh) sees new databases.
    /// The shared read runs without any caller's token (one caller giving up must not fail the others); each caller
    /// stops waiting on its own token.</summary>
    private Task<IReadOnlyList<string>> GetDatabasesForCatalogAsync(CancellationToken ct)
    {
        lock (_databasesLock)
        {
            if (_databases is not { IsCompleted: false })
                _databases = GatedAsync(() => GetAccessibleDatabasesAsync(CancellationToken.None), CancellationToken.None);
            return _databases.WaitAsync(ct);
        }
    }

    /// <summary>
    /// Runs a catalog query against the selected database, or against every accessible database when
    /// none was selected, tagging each row with the database it came from.
    /// </summary>
    private async Task<IReadOnlyList<T>> QueryAcrossDatabasesAsync<T>(
        string sql, Func<T, string, T> tag, CancellationToken ct)
    {
        if (!_allDatabases)
        {
            var rows = await GatedAsync(() => QueryAsync<T>(sql, null, ct), ct).ConfigureAwait(false);
            return rows.Select(r => tag(r, _profile.Database)).ToList();
        }

        var databases = await GetDatabasesForCatalogAsync(ct).ConfigureAwait(false);
        var results = new System.Collections.Concurrent.ConcurrentBag<T>();
        _skipped.Restart<T>();

        await Parallel.ForEachAsync(databases, new ParallelOptions
        {
            MaxDegreeOfParallelism = MaxParallelDatabases,
            CancellationToken = ct
        }, async (db, token) =>
        {
            try
            {
                var rows = await GatedAsync(() => QueryInDatabaseAsync<T>(sql, null, db, token), token).ConfigureAwait(false);
                foreach (var row in rows) results.Add(tag(row, db));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Inaccessible or unreadable database (permissions, offline, etc.): skip it, and say so.
                _skipped.Add<T>(db);
            }
        }).ConfigureAwait(false);

        return results.ToList();
    }
}
