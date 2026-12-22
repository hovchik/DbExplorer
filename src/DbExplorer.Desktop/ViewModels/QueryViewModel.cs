using DbExplorer.Application.Connections;
using System.Collections.ObjectModel;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DbExplorer.Application;
using DbExplorer.Application.Assistant;
using DbExplorer.Application.Export;
using DbExplorer.Application.Metadata;
using DbExplorer.Application.Query;
using DbExplorer.Application.Sessions;
using DbExplorer.Core.Abstractions;
using DbExplorer.Core.Connections;
using DbExplorer.Core.Models;
using DbExplorer.Desktop.Services;

namespace DbExplorer.Desktop.ViewModels;

/// <summary>A database offered as a multi-database run target.</summary>
public sealed partial class DatabaseChoice(string name) : ObservableObject
{
    public string Name { get; } = name;
    [ObservableProperty] private bool _isSelected;
}

/// <summary>
/// One query tab of the Query workspace: its editor document (text + undo history), results and messages.
/// </summary>
public partial class QueryViewModel : ViewModelBase, ISessionAware
{
    /// <summary>For the tab's own helper statements (plans, lab probes); user scripts use <see cref="ScriptTimeoutSeconds"/>.</summary>
    private const int TimeoutSeconds = 60;

    /// <summary>User scripts run without a command timeout (0 = none in every provider): reports and migrations may take
    /// long, and Cancel stops them.</summary>
    private const int ScriptTimeoutSeconds = 0;
    private readonly QueryExecutionService queryService;
    private readonly MultiDatabaseQueryService multiQuery;
    private readonly ScriptStore scripts;
    private readonly IDialogService dialogs;
    private readonly DefinitionService definitions;
    private readonly SessionService sessions;
    private readonly SqlAssistant assistant;
    private DatabaseSession? _session;
    private SqlCompletionEngine? _completion;
    private CancellationTokenSource? _runCts;
    private bool _syncingDocument;

    public QueryViewModel(
        QueryExecutionService queryService, MultiDatabaseQueryService multiQuery, ScriptStore scripts, IDialogService dialogs,
        DefinitionService definitions, SessionService sessions, AppSettingsService settings, SnippetLibrary snippets,
        AssistantSettings assistantSettings, SqlAssistant assistant)
    {
        Settings = settings;
        // New tabs start with the defaults from Preferences; each tab can change its own afterwards.
        _maxRows = settings.DefaultRowLimit;
        _autoCommit = settings.DefaultAutoCommit;
        AssistantSettings = assistantSettings;
        this.assistant = assistant;
        Snippets = snippets;
        this.definitions = definitions;
        this.sessions = sessions;
        this.queryService = queryService;
        this.multiQuery = multiQuery;
        this.scripts = scripts;
        this.dialogs = dialogs;
        Document.TextChanged += (_, _) =>
        {
            if (_syncingDocument) return;
            _syncingDocument = true;
            Sql = Document.Text;
            IsDirty = true;
            _syncingDocument = false;
        };
    }

    /// <summary>The editor's text and undo history; kept here so switching tabs keeps each tab's state.</summary>
    public TextDocument Document { get; } = new();

    /// <summary>The tab's identity: keys its local history until it is saved to a file (kept across restarts).</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>A run (not auto refresh) is about to start: the workspace keeps the tab's text in its local history.</summary>
    public event Action<QueryViewModel>? RunStarting;

    [ObservableProperty] private string _title = "Query";

    /// <summary>Result tabs show their rows as aligned plain text instead of a grid (Ctrl+T), until toggled back.</summary>
    [ObservableProperty] private bool _resultsAsText;

    [RelayCommand]
    private void ToggleResultsAsText() => ResultsAsText = !ResultsAsText;

    [ObservableProperty] private string? _filePath;
    [ObservableProperty] private bool _isDirty;

    /// <summary>The tab is renamed after the main table of each query it runs. Off for tabs of a file or with a given name.</summary>
    public bool AutoTitle { get; set; }

    public string Header => (IsDirty && FilePath is not null ? "● " : "") + Title;

    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(Header));
    partial void OnIsDirtyChanged(bool value) => OnPropertyChanged(nameof(Header));
    partial void OnFilePathChanged(string? value) => OnPropertyChanged(nameof(FileToolTip));

    // ----- The tab's file on disk: its encoding, and whether another program changed it -----

    /// <summary>The encoding the file was read in and is saved back in (<see cref="SqlFileEncodings"/>); null for UTF-8.</summary>
    public string? FileEncoding
    {
        get => _fileEncoding;
        set
        {
            if (_fileEncoding == value) return;
            _fileEncoding = value;
            OnPropertyChanged(nameof(FileToolTip));
        }
    }
    private string? _fileEncoding;

    /// <summary>The file's stamp when it was last read or written here; a different one on disk means another program changed it.</summary>
    public FileStamp? FileStamp { get; set; }

    /// <summary>"C:\scripts\orders.sql · UTF-16 LE", the tab header's tooltip.</summary>
    public string FileToolTip => FilePath is null ? Title : $"{FilePath} · {SqlFileEncodings.Label(FileEncoding)}";

    /// <summary>The bar above the editor when the file changed on disk while the tab has edits, or was deleted; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiskNotice))]
    private string _diskNotice = "";

    /// <summary>The notice offers Reload (the file changed); a deleted file only needs a Save.</summary>
    [ObservableProperty] private bool _canReloadFromDisk;

    public bool HasDiskNotice => DiskNotice.Length > 0;

    /// <summary>Compares the file on disk with what this tab last read or wrote. A tab without edits takes the new text
    /// (as one undoable edit); a tab with edits shows the notice and keeps them. True when the text was reloaded.</summary>
    public async Task<bool> CheckDiskAsync()
    {
        if (FilePath is not { } path || FileStamp is not { } known) return false;
        var now = DbExplorer.Application.Query.FileStamp.Of(path);
        if (now is null)
        {
            if (File.Exists(path)) return false; // there but unreadable for a moment (being written): next time
            DiskNotice = $"{Path.GetFileName(path)} was deleted or moved. Save writes it again.";
            CanReloadFromDisk = false;
            return false;
        }
        if (now == known)
        {
            if (!CanReloadFromDisk) DiskNotice = "";
            return false;
        }
        if (IsDirty)
        {
            DiskNotice = $"{Path.GetFileName(path)} was changed by another program. Reload it and lose your edits, or keep yours (Save then overwrites it).";
            CanReloadFromDisk = true;
            return false;
        }
        return await ReloadAsync();
    }

    [RelayCommand]
    private Task ReloadFromDiskAsync() => ReloadAsync();

    /// <summary>Keeps the tab's edits; the change on disk is not mentioned again until the file changes once more.</summary>
    [RelayCommand]
    private void KeepMine()
    {
        if (FilePath is { } path) FileStamp = DbExplorer.Application.Query.FileStamp.Of(path) ?? FileStamp;
        DiskNotice = "";
        CanReloadFromDisk = false;
    }

    private async Task<bool> ReloadAsync()
    {
        if (FilePath is not { } path) return false;
        try
        {
            var file = await SqlFile.ReadAsync(path);
            if (file.Text != Sql) SetText(file.Text, markClean: true);
            IsDirty = false;
            FileEncoding = file.Encoding;
            FileStamp = file.Stamp;
            DiskNotice = "";
            CanReloadFromDisk = false;
            Status = $"Reloaded {Path.GetFileName(path)}: it was changed by another program (Ctrl+Z brings the previous text back).";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqlFileException)
        {
            Status = $"Could not reload {Path.GetFileName(path)}: {ex.Message}";
            return false;
        }
    }

    /// <summary>Provider of the connected session ("SqlServer"/"Postgres"), for dialect-aware editor features.</summary>
    public string? ProviderKey => _session?.Provider.ProviderKey ?? _offline?.ProviderKey;

    /// <summary>False while nothing is connected: the tab still opens, edits and saves scripts, but cannot run them.</summary>
    public bool IsConnected => _session is not null;

    private OfflineCatalog? _offline;

    /// <summary>The window's Connect command and "Connect to Shop", for the bar shown above the editor while offline.</summary>
    public System.Windows.Input.ICommand? ConnectCommand { get; set; }
    [ObservableProperty] private string _connectLabel = "";

    /// <summary>What the editor suggests while nothing is connected (see <see cref="OfflineCatalog"/>); ignored while connected.</summary>
    public void SetOfflineCatalog(OfflineCatalog? catalog)
    {
        if (ReferenceEquals(catalog, _offline)) return;
        _offline = catalog;
        if (_session is null) RebuildCompletion();
    }

    /// <summary>Run, Explain or the Lab was asked for while nothing is connected: say why nothing happens.</summary>
    public void ExplainNotConnected(string what) =>
        Status = $"Not connected: {what} needs a connection. Connect (toolbar, navigator or the bar above the editor), then run it again.";

    [ObservableProperty] private string _sql = "";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private IReadOnlyList<ResultSetView> _resultSets = [];

    [ObservableProperty] private bool _runOnMultipleDatabases;
    [ObservableProperty] private string _databaseFilter = "";
    [ObservableProperty] private IReadOnlyList<DatabaseChoice> _visibleDatabases = [];
    [ObservableProperty] private string _databaseListStatus = "";
    [ObservableProperty] private decimal _parallelism = 4;
    private IReadOnlyList<DatabaseChoice> _allDatabases = [];

    public ObservableCollection<string> Messages { get; } = [];

    public ObservableCollection<CompletionItem> Suggestions { get; } = [];

    public string TargetSummary
    {
        get
        {
            var n = _allDatabases.Count(d => d.IsSelected);
            return n == 0 ? "Pick databases…" : n == 1 ? "1 database" : $"{n} databases";
        }
    }

    /// <summary>Connects the tab to <paramref name="session"/>. It starts in the database it last used on that connection
    /// (see <see cref="Databases"/>), otherwise in the connection's database. Detached, it keeps showing its database; not
    /// attached yet (restored at start, moved to a closed connection), it shows the one it will start in.</summary>
    public void Attach(DatabaseSession? session)
    {
        var remembered = false;
        var preferredDatabase = session is null ? null : Databases.Resolve(session.Profile.Id, out remembered);
        // Closing the tab's own connection (disconnect, shutdown) keeps the database on screen as it is.
        var closingOwnConnection = session is null && _session is { } previous && previous.Profile.Id == ConnectionId;
        if (!ReferenceEquals(session, _session))
        {
            // A statement still running belongs to the old connection: stop it (its results are discarded, see EnsureCurrent).
            _runCts?.Cancel();
            // An open manual transaction belongs to the old connection: roll it back rather than leave it hanging.
            if (_transaction is not null) _ = EndTransactionAsync(commit: false, reason: "connection changed");
        }
        if (session is null) ReleaseValueCache();
        if (_session is not null)
        {
            _session.SnapshotChanged -= OnSnapshotChanged;
            _session.DatabaseSnapshotChanged -= OnDatabaseSnapshotChanged;
            _session.DatabasesChanged -= OnDatabasesChanged;
        }
        _session = session;
        if (_session is not null)
        {
            _session.SnapshotChanged += OnSnapshotChanged;
            _session.DatabaseSnapshotChanged += OnDatabaseSnapshotChanged;
            _session.DatabasesChanged += OnDatabasesChanged;
        }
        ResultSets = []; // pinned results stay: they are snapshots, and say which connection they came from
        _resultsQuery = null;
        Messages.Clear();
        Status = "";
        AutoRefresh = false;
        _lastRun = null;
        _inlineRun = null;
        ClearInlineResults();
        ResetExperiments();
        RunOnMultipleDatabases = false;
        SetDatabases([]);
        ExecuteCommand.NotifyCanExecuteChanged();
        NotifyLabCommands();
        OnPropertyChanged(nameof(IsConnected));

        _attaching = true;
        DatabaseWarning = "";
        if (session is null)
        {
            // Disconnected (or the app is closing): the tab still shows, and saves, the database it was in. Restored at
            // start, or moved to a connection that is not open, it shows the one it will use there once that connection
            // opens, instead of "(connection default)" until then.
            if (!closingOwnConnection) CurrentDatabase = NullIfEmpty(Databases.Peek(ConnectionId));
            AvailableDatabases = MergeNames([CurrentDatabase]);
        }
        else
        {
            AvailableDatabases = MergeNames(session.Snapshot.Databases, [session.Profile.Database, preferredDatabase]);
            CurrentDatabase = NullIfEmpty(preferredDatabase) ?? NullIfEmpty(session.Profile.Database);
            OnAvailableDatabasesChanged(AvailableDatabases);
            if (preferredDatabase is not null) Databases.Remember(session.Profile.Id, CurrentDatabase);
        }
        _attaching = false;
        OnPropertyChanged(nameof(CanChangeDatabase));
        RebuildCompletion();
        if (session is not null) _ = LoadServerDatabasesAsync(session, preferredDatabase, remembered);
    }

    private void OnSnapshotChanged(object? sender, EventArgs e)
    {
        if (_session is { } session) AvailableDatabases = MergeNames(AvailableDatabases, session.Snapshot.Databases, [CurrentDatabase]);
        RebuildCompletion();
    }

    /// <summary>The catalog of a database outside the connection's own snapshot was read again: the suggestions
    /// follow when it is the one this tab runs in.</summary>
    private void OnDatabaseSnapshotChanged(object? sender, string database)
    {
        if (string.Equals(database, TargetDatabase, StringComparison.OrdinalIgnoreCase)) RebuildCompletion();
    }

    // ----- Current database: where runs go and what the editor suggests -----

    private bool _attaching;
    private int _completionVersion;

    /// <summary>The database this tab's statements run in; the editor suggests only its tables, views, routines and
    /// columns. Null runs in the connection's default database with suggestions from everything loaded.</summary>
    [ObservableProperty] private string? _currentDatabase;

    /// <summary>Databases on the server, for the database picker.</summary>
    [ObservableProperty] private IReadOnlyList<string> _availableDatabases = [];

    /// <summary>What the suggestions are based on ("Suggestions: 1,234 objects in Sales"), shown next to the picker.</summary>
    [ObservableProperty] private string _completionInfo = "";

    /// <summary>The database picked on each connection, saved with the tab and applied when that connection is attached.</summary>
    public TabDatabaseMemory Databases { get; set; } = new();

    /// <summary>Shown next to the picker when the database the tab remembers is not on the server any more.</summary>
    [ObservableProperty] private string _databaseWarning = "";

    public bool CanChangeDatabase => _session is not null && !HasOpenTransaction && !RunOnMultipleDatabases;

    /// <summary>The database runs target: the picked one, or the connection's default.</summary>
    private string? TargetDatabase => NullIfEmpty(CurrentDatabase);

    partial void OnCurrentDatabaseChanged(string? oldValue, string? newValue)
    {
        if (_attaching) return;
        if (HasOpenTransaction && !string.Equals(oldValue, newValue, StringComparison.OrdinalIgnoreCase))
        {
            // The transaction's connection is bound to the old database; switching would run the next statement elsewhere.
            Status = "Commit or Rollback the open transaction before switching the database.";
            Avalonia.Threading.Dispatcher.UIThread.Post(() => CurrentDatabase = oldValue);
            return;
        }
        if (_session is { } session)
        {
            Databases.Remember(session.Profile.Id, newValue);
            DatabaseWarning = "";
        }
        RebuildCompletion();
    }

    /// <summary>The server's database list changed (Refresh metadata, CREATE / DROP DATABASE): re-read it. The tab stays
    /// in its database; one that is gone stays selected with the "not found" warning.</summary>
    private void OnDatabasesChanged(object? sender, EventArgs e)
    {
        if (_session is not { } session) return;
        _ = LoadServerDatabasesAsync(session, CurrentDatabase, remembered: true);
        if (_allDatabases.Count > 0) _ = LoadDatabasesAsync();
    }

    /// <summary>The picker matches its selection exactly, so the current name takes the list's spelling ("sales" → "Sales").</summary>
    partial void OnAvailableDatabasesChanged(IReadOnlyList<string> value)
    {
        if (CurrentDatabase is { } current && !value.Contains(current, StringComparer.Ordinal) &&
            value.FirstOrDefault(n => string.Equals(n, current, StringComparison.OrdinalIgnoreCase)) is { } listed)
            CurrentDatabase = listed;
    }

    /// <param name="remembered">Whether <paramref name="preferredDatabase"/> was picked on this connection before.</param>
    private async Task LoadServerDatabasesAsync(DatabaseSession session, string? preferredDatabase, bool remembered)
    {
        try
        {
            var names = await session.GetServerDatabasesAsync();
            if (!ReferenceEquals(session, _session)) return;
            var missing = preferredDatabase is { Length: > 0 } && string.Equals(CurrentDatabase, preferredDatabase, StringComparison.OrdinalIgnoreCase) &&
                          !names.Contains(preferredDatabase, StringComparer.OrdinalIgnoreCase);
            if (missing && remembered)
            {
                // Picked on this connection before but gone now (dropped, renamed, no access): keep it and say so,
                // rather than quietly running the tab somewhere else.
                AvailableDatabases = MergeNames(names, session.Snapshot.Databases, [session.Profile.Database, CurrentDatabase]);
                DatabaseWarning = $"Database \"{preferredDatabase}\" was not found on this server. Pick another database to run this tab.";
                return;
            }
            AvailableDatabases = MergeNames(names, session.Snapshot.Databases, [session.Profile.Database]);
            if (missing)
            {
                // A database carried over from another tab or an older tabs file, not from this connection:
                // start in the connection's database instead.
                _attaching = true;
                CurrentDatabase = NullIfEmpty(session.Profile.Database);
                _attaching = false;
                Databases.Remember(session.Profile.Id, null);
                RebuildCompletion();
            }
        }
        catch
        {
            // Without the server list the picker still offers the databases already in the catalog.
        }
    }

    private static IReadOnlyList<string> MergeNames(params IEnumerable<string?>[] lists) =>
        lists.SelectMany(l => l).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>
    /// Builds the completion engine over the current database's catalog. Until a database is picked, a server-level
    /// connection suggests from every database; once it is, only that database's objects are offered, loading its
    /// catalog first when the connection did not read it.
    /// </summary>
    private async void RebuildCompletion()
    {
        OnPropertyChanged(nameof(ProviderKey));
        var version = ++_completionVersion;
        if (_session is not { } session)
        {
            _completionSnapshot = null;
            _symbols = null;
            // No warnings offline: a saved catalog can be out of date, and without one every name would be "unknown".
            SetInspector(null);
            if (_offline is not { } offline)
            {
                _completion = null;
                CompletionInfo = "";
                return;
            }
            var shown = offline.SnapshotFor(TargetDatabase);
            var offlineEngine = await Task.Run(() => new SqlCompletionEngine(shown, offline.Quote, offline.ProviderKey)
            {
                UserSnippets = () => [.. Snippets.Items, .. Snippets.TeamItems()]
            });
            if (version != _completionVersion) return;
            _completion = offlineEngine;
            CompletionInfo = offline.Describe(shown);
            return;
        }

        var database = TargetDatabase;
        if (database is null)
        {
            var whole = session.Snapshot;
            await SetCompletionAsync(whole, session, () => whole.Databases.Count > 1 ? "every database (pick one to narrow)" : null, version);
            return;
        }

        CompletionInfo = $"Loading the objects of {database}…";
        try
        {
            var snapshot = await sessions.GetDatabaseSnapshotAsync(session, database);
            if (version != _completionVersion) return;
            await SetCompletionAsync(snapshot, session, () => database, version);
        }
        catch (Exception ex)
        {
            if (version != _completionVersion) return;
            await SetCompletionAsync(session.Snapshot, session, () => null, version);
            if (version != _completionVersion) return;
            CompletionInfo = $"Could not read the objects of {database}: {ex.Message}";
        }
    }

    /// <summary>Indexes the catalog for suggestions on the thread pool (sorting every column name of a large server
    /// is too slow for the UI thread), then swaps it in unless a newer rebuild started meanwhile.</summary>
    private async Task SetCompletionAsync(MetadataSnapshot snapshot, DatabaseSession session, Func<string?> scope, int version)
    {
        var values = ValueCacheFor(session);
        var (engine, inspector, symbols, objects, scopeText) = await Task.Run(() =>
        {
            var built = new SqlCompletionEngine(snapshot, session.Provider.QuoteIdentifier, session.Provider.ProviderKey)
            {
                ValueSource = values is null ? null : values.TryGet,
                UserSnippets = () => [.. Snippets.Items, .. Snippets.TeamItems()]
            };
            var checks = new SqlInspector(snapshot, session.Provider.QuoteIdentifier, session.Provider.ProviderKey);
            var symbols = new SqlSymbolFinder(snapshot, session.Provider.QuoteIdentifier, session.Provider.ProviderKey);
            return (built, checks, symbols, snapshot.Objects.Count(o => o.Type is not DbObjectType.Trigger), scope());
        });
        if (version != _completionVersion) return;
        _completionSnapshot = snapshot;
        _completion = engine;
        _symbols = symbols;
        SetInspector(inspector);
        CompletionInfo = $"Suggestions: {objects:N0} objects" + (scopeText is null ? "" : $" in {scopeText}");
    }

    /// <summary>Completion for the caret position; see <see cref="SqlCompletionEngine"/>. The list is not capped
    /// tightly: it filters itself as typing continues, so anything left out here could never be found.</summary>
    public CompletionResult GetCompletions(string text, int caret, bool explicitRequest) =>
        _completion?.Complete(text, caret, explicitRequest, max: 5000) ?? CompletionResult.Empty;

    private SqlInspector? _inspector;

    /// <summary>Checks the editor's SQL against the current catalog; null until a catalog is loaded.</summary>
    public SqlInspector? Inspector => _inspector;

    /// <summary>Raised when the catalog behind <see cref="Inspector"/> changed, so the warnings are recomputed.</summary>
    public event Action? InspectorChanged;

    private void SetInspector(SqlInspector? inspector)
    {
        if (ReferenceEquals(_inspector, inspector)) return;
        _inspector = inspector;
        InspectorChanged?.Invoke();
    }

    /// <summary>Hover text for the identifier at <paramref name="offset"/>.</summary>
    public string? Describe(string text, int offset) => _completion?.Describe(text, offset);

    /// <summary>Replaces the whole text (open file, history) as one undoable edit.</summary>
    public void SetText(string text, bool markClean)
    {
        Document.Text = text;
        IsDirty = !markClean;
    }

    private bool CanExecute => _session is not null && !IsRunning && !string.IsNullOrWhiteSpace(Sql) &&
                               (!RunOnMultipleDatabases || _allDatabases.Any(d => d.IsSelected));

    partial void OnSqlChanged(string value)
    {
        if (!_syncingDocument && Document.Text != value)
        {
            _syncingDocument = true;
            Document.Text = value;
            _syncingDocument = false;
        }
        ExecuteCommand.NotifyCanExecuteChanged();
        ExplainCommand.NotifyCanExecuteChanged();
        ExplainAnalyzeCommand.NotifyCanExecuteChanged();
        NotifyLabCommands();
    }

    /// <summary>Pending while <see cref="IsRunning"/>: what <see cref="StopRunAsync"/> waits for.</summary>
    private TaskCompletionSource? _runStopped;

    partial void OnIsRunningChanged(bool value)
    {
        if (value) _runStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        else
        {
            _runStopped?.TrySetResult();
            _runStopped = null;
        }
        OnPropertyChanged(nameof(CanChangeConnection));
        ExecuteCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        ExplainCommand.NotifyCanExecuteChanged();
        ExplainAnalyzeCommand.NotifyCanExecuteChanged();
        CommitCommand.NotifyCanExecuteChanged();
        RollbackCommand.NotifyCanExecuteChanged();
        NotifyLabCommands();
        OnPropertyChanged(nameof(AutoRefreshInfo));
    }

    partial void OnRunOnMultipleDatabasesChanged(bool value)
    {
        OnPropertyChanged(nameof(CanChangeDatabase));
        ExecuteCommand.NotifyCanExecuteChanged();
        if (value && _allDatabases.Count == 0) _ = LoadDatabasesAsync();
    }

    partial void OnDatabaseFilterChanged(string value) => ApplyDatabaseFilter();

    [RelayCommand]
    private async Task LoadDatabasesAsync()
    {
        if (_session is not { } session) return;
        DatabaseListStatus = "Loading databases…";
        try
        {
            var names = await session.GetServerDatabasesAsync();
            if (!ReferenceEquals(session, _session)) return;
            var current = TargetDatabase ?? session.Profile.Database;
            // A re-read (after Refresh metadata or CREATE DATABASE) keeps the ticks already made.
            var ticked = _allDatabases.Where(d => d.IsSelected).Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            SetDatabases(names.Select(n => new DatabaseChoice(n)
            {
                IsSelected = _allDatabases.Count > 0 ? ticked.Contains(n) : string.Equals(n, current, StringComparison.OrdinalIgnoreCase)
            }).ToList());
            DatabaseListStatus = $"{names.Count:N0} database(s) on the server";
        }
        catch (Exception ex)
        {
            DatabaseListStatus = "Could not list databases: " + ex.Message;
        }
    }

    [RelayCommand]
    private void SelectAllDatabases(bool select)
    {
        foreach (var d in VisibleDatabases) d.IsSelected = select;
    }

    private void SetDatabases(IReadOnlyList<DatabaseChoice> databases)
    {
        foreach (var d in _allDatabases) d.PropertyChanged -= OnChoiceChanged;
        _allDatabases = databases;
        foreach (var d in _allDatabases) d.PropertyChanged += OnChoiceChanged;
        ApplyDatabaseFilter();
        OnPropertyChanged(nameof(TargetSummary));
        ExecuteCommand.NotifyCanExecuteChanged();
    }

    private void OnChoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(TargetSummary));
        ExecuteCommand.NotifyCanExecuteChanged();
    }

    private void ApplyDatabaseFilter()
    {
        var f = DatabaseFilter.Trim();
        VisibleDatabases = f.Length == 0
            ? _allDatabases
            : _allDatabases.Where(d => d.Name.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Cancel() => _runCts?.Cancel();

    /// <summary>Cancels the running statement and waits for it to stop (at most <paramref name="wait"/>, 10 s by default),
    /// so the connection or transaction it runs on is not rolled back or closed under it.</summary>
    public async Task StopRunAsync(TimeSpan? wait = null)
    {
        if (_runStopped is not { } stopped) return;
        _runCts?.Cancel();
        await Task.WhenAny(stopped.Task, Task.Delay(wait ?? TimeSpan.FromSeconds(10)));
    }

    /// <summary>True from the start of <see cref="ExecuteAsync"/> to its end, also while it waits on the parameter and
    /// confirmation dialogs, before <see cref="IsRunning"/> is set: auto refresh and a second run wait for it.</summary>
    private bool _executing;

    /// <summary>
    /// Runs <paramref name="run"/> (a selection or the statement at the caret, with its offset in the editor) or, when
    /// null, the whole script: asks for undeclared parameters, warns about UPDATE/DELETE without WHERE and other
    /// destructive statements, then runs in auto-commit or inside the tab's manual transaction.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanExecute))]
    private async Task ExecuteAsync(QueryRun? run)
    {
        if (_session is not { } session || _executing || IsRunning) return;
        _executing = true;
        try
        {
            var targets = RunOnMultipleDatabases ? _allDatabases.Where(d => d.IsSelected).Select(d => d.Name).ToList() : [];
            var sql = run is { Sql: { Length: > 0 } part } && !string.IsNullOrWhiteSpace(part) ? part : Sql;
            var startOffset = run is { Sql.Length: > 0 } ? run.StartOffset : 0;
            if (string.IsNullOrWhiteSpace(sql)) return;
            if (!await ConfirmDiscardEditsAsync()) return;
            ErrorCleared?.Invoke();

            var editorText = sql;
            sql = await FillParametersAsync(sql, session.Provider.ProviderKey);
            if (sql is null) { Status = "Not run (parameters were not given)."; return; }

            if (session.Profile.ReadOnly && ReadOnlyGuard.MayWrite(sql, ResultExporter.DialectFor(session.Provider.ProviderKey)))
            {
                Status = ReadOnlyGuard.Refusal(session.Profile, "The script");
                return;
            }
            if (!await ConfirmRiskyAsync(session.Profile, sql, Math.Max(1, targets.Count))) return;
            // The connection changed while a dialog was open: what was confirmed was meant for the old one.
            if (!ReferenceEquals(session, _session)) return;

            _lastRun = new RepeatableRun(sql, startOffset, targets);
            if (targets.Count == 0) PrepareInline(sql, editorText, startOffset);
            else _inlineRun = null;
            RunStarting?.Invoke(this);
            await RunAsync(session, sql, startOffset, targets);
        }
        finally
        {
            _executing = false;
        }
    }

    /// <summary>Runs <paramref name="sql"/> with nothing left to ask; false when it failed or was cancelled.</summary>
    private async Task<bool> RunAsync(DatabaseSession session, string sql, int startOffset, IReadOnlyList<string> targets)
    {
        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;
        IsRunning = true;
        StartElapsedClock();
        Messages.Clear();
        _resultsQuery = sql;
        var outcome = RunOutcome.Failed;
        var inTransaction = targets.Count == 0 && !AutoCommit;
        try
        {
            var succeeded = true;
            if (targets.Count > 0)
                succeeded = await RunOnDatabasesAsync(session, sql, targets, ct);
            else if (!AutoCommit)
                await RunInTransactionAsync(session, sql, ct);
            else
                await RunOnceAsync(session, sql, ct);
            if (AutoTitle && QueryTabNamer.Suggest(sql) is { } name) Title = name;
            if (succeeded) AfterRun(session, sql);
            if (succeeded) outcome = RunOutcome.Succeeded;
            RememberError(sql, succeeded ? null : NullIfEmpty(string.Join("\n", Messages.Where(m => m.StartsWith('✗')))));
            return succeeded;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = RunOutcome.Cancelled;
            if (!ReferenceEquals(session, _session)) return false; // the tab was closed or moved to another connection
            DropInline(sql);
            Status = "Cancelled." + (HasOpenTransaction ? " The transaction is still open: Commit or Rollback." : "");
            return false;
        }
        catch (Exception) when (!ReferenceEquals(session, _session))
        {
            // The old connection's statement failed while it was being stopped: nothing to show on this tab any more.
            return false;
        }
        catch (Exception ex)
        {
            Status = "Error: " + ex.Message + (HasOpenTransaction ? " · transaction still open" : "");
            Messages.Add(ex.Message);
            DropInline(sql);
            RememberError(sql, ex.Message);
            if (ex is SqlExecutionException { Line: { } line } located) ErrorLocated?.Invoke(startOffset, line, located.Column);
            await SafeAppendHistoryAsync(sql, succeeded: false, error: ex.Message);
            return false;
        }
        finally
        {
            IsRunning = false;
            var elapsed = _runClock.Elapsed;
            StopElapsedClock();
            // Even a script that failed later (or was cancelled) may already have created or dropped a database.
            if (DatabaseListChanges.Affects(sql, session.Provider.ProviderKey)) session.InvalidateDatabases();
            // A failed or cancelled script may also have run its first statements.
            if (!_isRefreshRun && SchemaChanges.Affects(sql)) AfterSchemaChange(session, targets, inTransaction);
            if (!_isRefreshRun && ReferenceEquals(session, _session)) RunFinished?.Invoke(this, elapsed, outcome);
        }
    }

    /// <summary>A run of this tab ended (not auto refresh): the workspace may tell the user if they looked away.</summary>
    public event Action<QueryViewModel, TimeSpan, RunOutcome>? RunFinished;

    private int RowLimit => _rowLimitOverride ?? TabRowLimit;

    /// <summary>The row limit set on the tab; <see cref="RowLimit"/> differs only during a Fetch more run.</summary>
    private int TabRowLimit => MaxRows <= 0 ? int.MaxValue : (int)Math.Min(MaxRows, int.MaxValue);

    private async Task RunOnceAsync(DatabaseSession session, string sql, CancellationToken ct)
    {
        Status = "Running…";
        var result = await queryService.ExecuteScriptAsync(session, sql, TargetDatabase, ScriptTimeoutSeconds, ct, RowLimit);
        EnsureCurrent(session, ct);
        ShowResult(session, sql, result);
        await SafeAppendHistoryAsync(sql, succeeded: true, error: null);
    }

    /// <summary>Results that arrive after the tab was closed or moved to another connection are dropped as a cancelled
    /// run (<see cref="Attach"/> cancels the run), never shown under the new connection.</summary>
    private void EnsureCurrent(DatabaseSession session, CancellationToken ct)
    {
        if (!ReferenceEquals(session, _session)) throw new OperationCanceledException(ct);
    }

    private void ShowResult(DatabaseSession session, string sql, QueryExecutionResult result, string prefix = "")
    {
        var sources = ResolveSources(session, sql, result);
        ResultSets = result.ResultSets
            .Select((rs, i) => WithSource(session, ResultSetView.From($"Result {i + 1}", rs, session), sources[i]))
            .Select((v, i) => WithRerun(session, sql, v, i))
            .Select(v => v.IsTruncated ? v with { Title = $"{v.Title} (first {v.Rows.Count:N0} of {v.TotalRowsText})" } : v)
            .ToList();
        PlaceInline(sql, ResultSets);

        foreach (var m in result.Messages) Messages.Add(m);
        var truncated = result.ResultSets.Where(r => r.IsTruncated).ToList();
        Status = prefix + $"Completed in {result.Elapsed.TotalMilliseconds:N0} ms" +
                 (result.RowsAffected > 0 ? $" · {result.RowsAffected:N0} row(s) affected" : "") +
                 (result.ResultSets.Count > 0 ? $" · {result.ResultSets.Count} result set(s)" : "") +
                 (truncated.Count == 0 ? "" :
                  truncated.All(r => !r.TotalRowCountIsExact)
                      ? $" · stopped at the row limit ({RowLimit:N0}) without reading the rest" + MoreHint(sql)
                      : $" · showing the first {RowLimit:N0} rows" + MoreHint(sql));
    }

    private async Task<bool> RunOnDatabasesAsync(DatabaseSession session, string sql, IReadOnlyList<string> databases, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        Status = $"Running on {databases.Count} database(s)…";
        var progress = new Progress<int>(n => Status = $"Running… {n}/{databases.Count} database(s) done");

        var results = await multiQuery.RunAsync(session, sql, databases, ScriptTimeoutSeconds, (int)Math.Clamp(Parallelism, 1, 16), progress, ct, RowLimit);
        EnsureCurrent(session, ct);

        var merged = MultiDatabaseQueryService.Merge(results, RowLimit);
        ResultSets = merged
            .Select(m => new ResultSetView(m.Title, m.Columns, m.Rows.Select(r => new ResultRow(r)).ToList())
            {
                IsTruncated = m.IsTruncated,
                TotalRowCount = m.TotalRowCount,
                TotalRowCountIsExact = m.TotalRowCountIsExact,
                Connection = ResultSetView.DescribeConnection(session),
                Dialect = ResultExporter.DialectFor(session.Provider.ProviderKey),
                Quote = session.Provider.QuoteIdentifier,
                RerunUnavailable = m.IsTruncated
                    ? "Results merged from several databases are not run again from here. Raise the row limit and run again to see more."
                    : null
            })
            .Select(v => v.IsTruncated ? v with { Title = $"{v.Title} (first {v.Rows.Count:N0} of {v.TotalRowsText})" } : v)
            .ToList();

        var failed = results.Where(r => !r.Succeeded).ToList();
        foreach (var r in results)
        {
            if (r.Error is not null) Messages.Add($"✗ {r.Database}: {r.Error}");
            else
            {
                var rows = r.Result!.ResultSets.Sum(s => s.Rows.Count);
                Messages.Add($"✓ {r.Database}: {rows:N0} row(s)" +
                             (r.Result.ResultSets.Any(s => s.IsTruncated) ? $" (row limit {RowLimit:N0} reached)" : "") +
                             (r.Result.RowsAffected > 0 ? $", {r.Result.RowsAffected:N0} affected" : "") +
                             $" in {r.Result.Elapsed.TotalMilliseconds:N0} ms");
                foreach (var m in r.Result.Messages) Messages.Add($"    {r.Database}: {m}");
            }
        }

        Status = $"Ran on {results.Count - failed.Count} of {databases.Count} database(s) in {(DateTime.UtcNow - started).TotalMilliseconds:N0} ms" +
                 (failed.Count > 0 ? $" · {failed.Count} failed (see messages)" : "") +
                 $" · {merged.Count} merged result set(s)" +
                 (merged.Any(m => m.IsTruncated) ? $" · showing the first {RowLimit:N0} rows of each (raise the row limit to see more)" : "");

        await SafeAppendHistoryAsync(sql, succeeded: failed.Count == 0,
            error: failed.Count == 0 ? null : string.Join("; ", failed.Select(f => $"{f.Database}: {f.Error}")));
        return failed.Count == 0;
    }

    private async Task SafeAppendHistoryAsync(string sql, bool succeeded, string? error)
    {
        if (_isRefreshRun) return; // a timer run repeats the entry already there
        try
        {
            await scripts.AppendHistoryAsync(new ScriptHistoryEntry
            {
                RanAt = DateTimeOffset.Now,
                Sql = sql,
                Succeeded = succeeded,
                Error = error
            });
        }
        catch
        {
            // History persistence is best-effort; failures here should not surface to the user.
        }
    }

    /// <summary>Asks before scripts that change data or schema; lists statements that touch every row or drop objects.</summary>
    private Task<bool> ConfirmRiskyAsync(ConnectionProfile profile, string sql, int databaseCount)
    {
        var unsafeStatements = SqlEditorAnalysis.FindUnsafeStatements(sql);
        if (!queryService.IsPotentiallyDestructive(sql) && unsafeStatements.Count == 0) return Task.FromResult(true);
        if (!AutoCommit && !profile.IsProduction && unsafeStatements.Count == 0) return Task.FromResult(true); // reversible: Rollback

        var scope = databaseCount > 1 ? $" on {databaseCount} databases" : "";
        var what = unsafeStatements.Count > 0
            ? "Careful:\n" + string.Join("\n", unsafeStatements.Take(8).Select(u => $"  • line {u.Line}: {u.Description}")) + "\n"
            : "This script may modify data or schema (INSERT/UPDATE/DELETE/DROP/ALTER/EXEC/...).";
        var tx = AutoCommit ? "" : "\nIt runs inside the open transaction, so you can still Rollback.";
        return profile.IsProduction
            ? dialogs.ConfirmAsync(
                $"{what} You are connected to a PRODUCTION environment. Run it{scope} anyway?{tx}",
                "Run on production", requiredText: "PRODUCTION", banner: $"PRODUCTION · {profile.DisplayName}")
            : dialogs.ConfirmAsync($"{what} Run it{scope} anyway?{tx}", "Run anyway");
    }
}
