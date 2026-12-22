# DB Explorer

A cross-platform desktop app (.NET 10 + Avalonia) for exploring databases without disturbing them.
SQL Server is the primary engine; PostgreSQL (12+) and MySQL / MariaDB (MySQL 8+, MariaDB 10.6+) are the other providers.
Connections can go through an **SSH tunnel** (password or private key; the server's host key is pinned on first use).
SQL Server / Azure SQL and Azure Database for PostgreSQL connections can sign in with **Microsoft Entra ID** (browser sign-in with MFA, `az login` / Visual Studio / managed identity, a service principal, or for SQL Server the Windows account of an Entra-joined machine).

## Features

| Tab | What it does |
|---|---|
| **Objects** | Tables, views, procedures, functions, triggers, sequences, synonyms. Filter by name and type; columns, indexes, foreign keys and source code of the selected object. **Profile** computes null %, distinct count, min/max per column over a sample (one read-only scan) and the most frequent values of a column. |
| **Search names & code** | Finds any object name, column name, or text inside procedure/function/view/trigger code (match case, whole word, regex, line numbers). Runs against a local metadata snapshot, so it puts **zero load** on the server. |
| **Search data** | Finds a value in every text column (LIKE / ILIKE), numeric column (exact) and GUID/UUID column across all tables, with the primary key of each matching row. Double-click a result to open the whole record, *Go to table* to jump to it in Objects. *Relations & combined data* draws the tables the value was found in (across databases), every table directly related to them and the tables linking them (up to 3 foreign-key hops); it loads each table's found rows, the rows of every related table that belong to them (parents they reference, children referencing them), and a combined result that LEFT JOINs it all along the foreign keys; every query can be opened in the Query tab. |
| **Query** | Ad-hoc scripts with a per-tab **Database** picker (statements run there and the editor suggests every table, view, function and column of that database only), context-aware completion (aliases, `db.schema.`, `schema.` and `alias.` qualifiers, Ctrl+Space), cancel, and **Run on multiple databases**: the same script on every selected database, results stacked with a `Database` column. A **row limit** (default 10,000, 0 = none) keeps huge tables cheap: a script that only reads stops each result set on the server one row past the limit (see *Large databases* below). **Several carets**: Ctrl+Alt+Click adds a caret, Alt+J selects the word and then adds its next occurrence, Ctrl+Alt+Shift+J takes every occurrence; typing, Backspace and Delete apply at all of them in one undo step, Esc goes back to one. Alt+drag or Alt+Shift+arrows select a box of text. |
| **Diagram** | ER diagram built from the cached foreign keys (no server round-trip): around one table (N hops) or a whole schema. Copy as Mermaid, save as PNG. |
| **Table designer** | Create a new table in any database of the server (type-to-filter picker), or change an existing one (Objects › right-click a table › *Change in Table designer…*, the script becomes ALTER TABLE): schema, name, columns (type, size, nullable, key, identity, default), foreign keys to existing tables and indexes, with the CREATE TABLE script for the engine updated as you type. **Suggestions** update live too: what would fail (name taken, duplicate columns, a foreign key to nothing), likely mistakes (no primary key, a column like `CustomerId` without its foreign key or with the wrong type, dates or ids kept as text, money in `float`, `varchar` without a length, `decimal` without decimals, unindexed foreign keys) and consistency with the rest of the database (snake_case or PascalCase, plural names, key naming, audit columns such as `CreatedAt`, `nvarchar`). Each one applies with a click, or *Apply all*. Nothing runs until **Execute**, which shows the exact script, asks (typing `PRODUCTION` on production) and runs it in one transaction; *Open in Query tab* hands the script over instead. |
| **ER model** | Draw tables and relationships on a canvas, or read the tables of a database (all schemas or one) to model changes to them. Drag a title to move a table; drag a column onto another table's column to make it a foreign key, or onto its title to reference its primary key; Shift-drag a title onto another table to add the key column too; double-click empty space for a new table. The selected table is edited with the Table designer's columns, keys, indexes and suggestions. **Generate DDL** compares the model with a chosen database and writes CREATE TABLE for new tables and ALTER TABLE for changed ones (renames included), dropping and adding foreign keys around them so the order always works; tables the model does not have are never dropped. **Run** shows the script, asks (typing `PRODUCTION` on production) and runs it in one transaction. Undo/redo, autosaved between sessions, and Save/Open as `.dbxmodel` files. Works without a connection. |
| **Query builder** | Build a SELECT without typing: drag tables and views from the list onto a canvas (or double-click them) and they join on their foreign keys (accepted inferred relationships too; failing that, a column named like the other table's key). Drag a column onto another table's column to join by hand, click a join's label to select it, change it to Left/Right/Full in the joins list. Click columns to tick them into a grid of aliases, aggregates (any aggregate groups by the other output columns), sorts and filters (`> 100`, `LIKE 'A%'`, `IS NULL`, `IN (1, 2)` or a bare value; aggregated filters go to HAVING), plus DISTINCT and TOP/LIMIT. The SQL for the engine updates live; *Open in Query tab* hands it over. One way: the builder writes SQL, it does not read it back. |
| **Indexes** | Key and included columns, filters, size, rows, usage (seeks/scans/updates), fragmentation (SQL Server, optional). |
| **Locks** | Current locks, waiting sessions, the blocker's SQL, auto-refresh, and a **blocking tree** (head blocker → blocked sessions, cycle-safe). |
| **Activity** | **Running now**: executing requests (and SQL Server sessions sleeping inside an open transaction) with elapsed/CPU/reads/waits/blocker. **Top queries**: most expensive cached statements by CPU, duration, reads or executions (plan cache on SQL Server, `pg_stat_statements` on PostgreSQL). |
| **Comparer** | Two connections side by side (environment badges, swap sides, cancel with Esc). **Overview** compares every table, view, routine and trigger of both databases from the cached metadata (instant, no server load) and lists what differs or exists on one side only; double-click for details. **Schema** diffs definitions line by line or by content, optionally ignoring case/whitespace, with *only changes* folding, F8 / Shift+F8 change navigation and a similarity score. **Structure** compares a table's columns (type, nullability, key, position), indexes and foreign keys, recognising renamed indexes. **Data** matches rows by primary key with filters per status and key, per-column difference counts (click to filter), ignored columns, case/padding-insensitive text, value-based numeric and binary equality, and warnings for duplicate keys, row-limit truncation and columns missing on one side. Schema and data results export as a self-contained HTML or Markdown report. |
| **Lab** *(experimental)* | **Change recorder**: press Start, do something in your application, press Stop — lists every table whose insert/update/delete counters moved (`sys.dm_db_index_operational_stats` / `pg_stat_user_tables`) and the rows involved: an exact before/after diff for tables snapshotted at Start (tables up to 2,000 rows by default), otherwise the rows written since Start (PostgreSQL `xmin`, SQL Server `rowversion` columns), otherwise counts only. **Schema history**: every catalog read from the server is stored locally as a version when something changed (definitions de-duplicated by hash), so you can compare any two versions or see one object's revisions — no DDL triggers or audit on the server. **Inferred relationships**: foreign keys the schema does not declare, proposed from column names and types (`Orders.CustomerId → Customers.Id`, `order_lines.product_id → products.id`), checked against 2,000 sampled values, and — once accepted — used by the Diagram (dashed), Relations and JOIN suggestions. Accepted ones live in a local file, never in the database. |
| **Security** | Logins, users and roles of the server or database (PostgreSQL and SQL Server): their memberships and permissions, granted and revoked with a click and kept as pending changes until **Apply**, which shows the script (passwords masked; PostgreSQL passwords are sent as SCRAM verifiers), asks (typing `PRODUCTION` on production) and runs it in one transaction. MySQL / MariaDB accounts are not covered yet; the tab says so. |
| **Jobs** | Scheduled jobs of the server: SQL Server Agent jobs (steps, schedules, run history), pg_cron jobs (with `cron.job_run_details` runs) or MySQL / MariaDB events. Each shows its schedule in words, last outcome and next run; **Run now** / **Stop** (Agent), **Enable** / **Disable**, **Edit…**, **Delete…**, **Script job** and **Open in Query tab**. New jobs pick a schedule (every N minutes or hours, daily, weekly, monthly, once, or a cron expression on pg_cron). Every change shows the engine's own script and asks first (typing `PRODUCTION` on production). When the scheduler is missing or stopped the tab says how to set it up. |

**AI assistant in the Query tab** (*✨ AI ▾*, shown once an Anthropic API key is set under *Tools ▾ › Set up the AI assistant*): **Write SQL** from a sentence, **Explain** the selection / statement at the caret, and **Fix error** for the tab's last failed run, using Claude with your own key. The assistant knows the tab's database: the names and types of its tables, views, columns, keys and routines go with each question (tables named in the question first, about 120 KB at most). Row data, row counts and routine bodies are never sent. Proposed SQL appears in the panel and goes into the editor only when you press *Insert*; it is never run automatically.

**Lab tools in the Query tab** (*Lab ▾*):

- **Why isn't my row here?** — give the row you expected as a condition (`o.OrderId = 1001`); the statement at the caret is replayed with read-only COUNT probes: does the row exist, which join drops it (and which part of its ON condition, with the values it looked for), which WHERE condition excludes it (with the row's actual values and a hint when a NULL is involved), whether HAVING removes its group, or whether TOP / LIMIT cut it (and its position).
- **Dry run** — runs the selection / script in a transaction that is always rolled back and shows what it would change: per UPDATE the old and new value of every changed column, per DELETE the rows, per INSERT the new rows (RETURNING / OUTPUT). Probes run under savepoints, so a shape it cannot preview (OUTPUT on a table with triggers, an unreadable type) only loses its detail. Locks are held until the rollback (5 s lock timeout); triggers fire and sequences / identities still advance.
- **Lock impact** — before running a script: the estimated plan (nothing is executed) gives the tables it writes and how many rows; engine rules turn that into the locks it will take (SQL Server lock escalation past 5,000 rows, Sch-M / ACCESS EXCLUSIVE for most DDL, SHARE for a non-concurrent CREATE INDEX…), and the live lock list and running requests name the sessions in the way right now.
- **What changed since the last run** — re-running the same query (by hand or with auto refresh) adds a *Δ* tab per result set listing the rows that are new, gone or changed, with each changed cell as `old → new`. Rows are matched on the table's primary key, else an id-like or first column that is unique; without one, whole rows are compared. *Pin these results as the baseline* compares later runs with a fixed point instead of the run before. Results over 100,000 rows are not kept for comparing.
- **Expectations** — a comment like `-- expect: rows = 0` right above a query is checked against its result after every run (`rows = | != | < | > … N`, `empty`, `not empty`, `<column> not null`, `<column> unique`, `value > 0` for the first cell, joined with `and`). Results land in a *✓/✗ Expectations* tab and the status line, so a script of checks becomes a data test, and with auto refresh a watchdog.
- **Cost lens** — when typing pauses, the query at the caret shows what the planner expects of it under the editor (≈ rows, cost, full scans; green / orange / red). Only a single read-only query without parameters is estimated, by asking for its estimated plan: it is never run.
- Each of these three can be switched off under *Lab ▾ › Experimental features*; the choice is saved in `settings.json`.
- **Value suggestions** — after `column =`, `<>`, `LIKE` or inside `IN (`, the editor suggests the values the column actually holds, most frequent first (sampled once per column and connection from the first 10,000 rows, like profiling).

**Locks → Flight recorder**: every refresh (auto-refresh: every 5 s) is kept for the last hour; periods with blocking become incidents that can be replayed afterwards with a slider (who blocked whom at each moment) and copied as a text report.

Everywhere:

- **Result grids** — refine fetched rows without re-running the query: search across all columns; per-column filters from each header's funnel (conditions such as contains / starts with / = / > / ≤ / is NULL, comparing numbers and dates as values, plus an Excel-style value list with counts), shown as removable chips; *Filter by / Exclude this value* from a cell's context menu; typed multi-column sort (click a header, Shift+click to add; numbers, dates and NULLs order correctly); a *Columns* chooser to hide, find and jump to columns; freeze columns; drag to reorder; row numbers; IDE-style colouring by value type (numbers, dates / times, booleans, GUIDs, binary, NULL — in light and dark themes), zebra rows and right-aligned numbers; and a *Row details* pane that lists the selected row as column / value pairs for wide results. Filters and sort are kept per result tab. Ctrl+C / context menu copy (cell, rows, rows with header, rows as INSERT) and export to CSV, Excel (.xlsx), JSON, Markdown or an INSERT script use the rows and columns in view. CSV neutralizes spreadsheet formulas in text values. When a Query tab result is cut off at the row limit, a bar above the grid offers *Fetch next N* / *Fetch all* (the query runs again with a higher limit; the tab's limit stays) and *Export full result* to CSV, Excel, JSON or an INSERT script: the query runs again and every row goes straight from the database into the file, with progress and Cancel, the grid's filters and hidden columns applied, and Excel continuing on further sheets past 1,048,575 rows. Both are offered only for scripts that read, and run inside the tab's open transaction when there is one.
- **Rows as JSON and pictures** — *View row as JSON…* opens the record as a JSON object and *Copy selected rows as JSON* copies one object or an array. A binary cell holding a PNG, JPEG, GIF, BMP, WebP or ICO opens as the picture (actual size or fit to window), with *Save…* and *Copy as hex*.
- **Copy, edit and follow values in results** — Ctrl+C copies the current cell's value (with several rows selected, the rows; Ctrl+Shift+C adds the header); F2 opens the cell's text so part of it can be selected and copied. When a Query-tab result (or a table's *Get data* window) comes from plain table columns — `SELECT * FROM t`, joins with aliases, `t.*`, `col AS alias` — and includes the table's primary key (or a unique key), its values can be edited in place: double-click or F2, Enter keeps the value (checked against the column's type), *Set to NULL* / *Revert* from the context menu. Edited cells are tinted until **Commit** (Ctrl+S) writes them as one transaction of `UPDATE … WHERE <key> = <value as read> AND <edited column> = <value as read>` statements — a row that was deleted, or whose edited columns someone else changed meanwhile, cancels the whole commit (floating point, XML, JSON and other types that do not compare exactly are matched by the key only) — or **Revert all** discards them; with auto-commit off they run in the tab's open transaction. Production connections show the statements and ask for `PRODUCTION` first. Foreign key values are underlined: clicking one opens the referenced row (in a new query tab, or a filtered data window). Results the catalog cannot trace (expressions, GROUP BY / DISTINCT, UNION, derived tables, procedure calls) stay read-only; the toolbar says why.
- **Routine debugger** — right-click a function or procedure in the Objects tab › *Debug…*. PostgreSQL PL/pgSQL only: type the parameter values (or tick NULL / Default), set breakpoints by clicking the margin (F9), then Start (F5) pauses on the first statement. Step over (F10), step into (F11, into PL/pgSQL routines the line calls), step out (Shift+F11), continue (F5) and stop (Shift+F5); the call stack lists every frame and selecting one shows its body and variables (double-click a value of the paused routine to change it). `RAISE NOTICE` output appears as it happens and the routine's results when it finishes. The call runs in one transaction that is **rolled back** at the end unless *Commit when finished* is ticked; it is refused on read-only connections and asks for `PRODUCTION` on production ones (a paused routine holds its locks). It uses the server's pldebugger extension, the one pgAdmin uses; when that is missing the window says exactly what to install. SQL Server has no supported debugger API (Microsoft removed the T-SQL debugger in SSMS 18) and neither do MySQL or MariaDB, so there the window explains the alternatives instead.
- **Preferences** — Ctrl+, (or the toolbar's theme button › *Preferences…*, or *Preferences* in the palette): theme, software rendering, editor font size, word wrap and SQL warnings, the row limit and auto-commit new Query tabs start with, when a long run notifies (or never), reopening the last connection at start, the experimental Query tab features, the AI assistant's key, and where the settings file is. Changes apply at once; *Reset to defaults* puts them all back without touching connections, queries or the key.
- **Command palette** — Ctrl+K (or Ctrl+P): fuzzy-jump to any table/view/routine, tab or command. Enter opens the object, Shift+Enter shows a table in the diagram, Ctrl+Enter gets data / executes.
- **Long queries** — when a query that ran 10 seconds or more ends while another app or another tab is in front, a notification says how it went and how long it took (click it to open the tab); on Windows the taskbar button flashes until the window is back.
- **Connection folders** — give a connection a folder (`Shop`, `Clients/Acme`) in its dialog; the list is grouped by folder, then by name, with each connection's environment colour, and the folder travels with exported connections.
- **Team sharing** — the 👥 Team button shares connections, queries and snippets with teammates through a folder the team already syncs (OneDrive, Dropbox, Google Drive, a network share or a git checkout); no server. Connections are `.dbxconnections` files without passwords or with passwords encrypted by a team password; queries and snippets are plain `.sql` files. The folder is watched, the button counts what is new, team snippets appear in every Snippets menu and Ctrl+Space, and a file a teammate changed since you last saw it is never overwritten: both versions are kept.
- **Environment tags** — mark a connection as Development, Test, Staging or Production. The window shows a colored banner and title tag; on Production, write scripts and stored procedures require typing `PRODUCTION` to confirm.
- **Read-only connections** — tick *Read-only (block writes)* in a connection's settings and nothing that changes data or schema runs on it: write scripts (INSERT, UPDATE, DELETE, DDL, EXEC, SELECT INTO…; words inside comments, strings and quoted names don't count; OPENQUERY and MySQL's `/*! … */` do), result-grid commits, table creation, Comparer copies and stored procedures are refused with a message saying why. PostgreSQL connections are also opened read-only on the server (`default_transaction_read_only`); SQL Server has no such session setting, so there the check is the app's. Dry runs and measured plans still work on SQL Server, since they always roll back.

## Build and run

Requires the .NET 10 SDK.

```bash
dotnet restore
dotnet run --project src/DbExplorer.Desktop
dotnet test
```

Integration tests run against real servers when these are set (otherwise they are skipped); each creates and drops its own test database:

```bash
DBEXPLORER_TEST_PG="localhost;5432;postgres;<password>" \
DBEXPLORER_TEST_MSSQL="localhost;1433;sa;<password>" \
DBEXPLORER_TEST_MYSQL="localhost;3306;root;<password>" \
DBEXPLORER_TEST_MARIADB="localhost;3307;root;<password>" dotnet test
```

The SSH tunnel tests also need `DBEXPLORER_TEST_SSH="host;port;user;password;keyFile;keyPassphrase"` of an SSH server that allows
TCP forwarding (with `DBEXPLORER_TEST_PG` as that server reaches PostgreSQL). The *Tests* workflow runs all but the SSH, pg_cron and
pldebugger ones against servers in containers.

Open `DbExplorer.sln` in Visual Studio 2022 / Rider, set `DbExplorer.Desktop` as the startup project.

### Distributing to other people

**Windows installer:** `installer/build-installer.ps1 -Version 1.2.0` builds **DbExplorer-Setup-1.2.0.exe**, one file
that installs the app per user (no administrator needed) or for all users, with no .NET to install. GitHub Actions
builds it too (*Windows installer* workflow, on pull requests and `v*` tags). See [installer/README.md](installer/README.md).

Or publish a folder to zip:

```bash
# Windows (the FolderProfile publish profile): self-contained, ReadyToRun, no .NET install needed on the target machine
dotnet publish src/DbExplorer.Desktop -p:PublishProfile=FolderProfile
# → src/DbExplorer.Desktop/bin/Release/net10.0/publish/  (zip the folder; run DbExplorer.exe)

# Linux / macOS
dotnet publish src/DbExplorer.Desktop -c Release -r linux-x64 --self-contained -o publish/linux-x64
dotnet publish src/DbExplorer.Desktop -c Release -r osx-arm64 --self-contained -o publish/osx-arm64
```

Each user's data lives in their own app data folder: `%LOCALAPPDATA%\DbExplorer` on Windows,
`~/.local/share/DbExplorer` on Linux, `~/Library/Application Support/DbExplorer` on macOS. Neither upgrades nor uninstalling
touch it; delete the folder to reset the app or remove everything it saved.

| File | What it holds |
|---|---|
| `connections.json` | Saved connections (passwords only when *Save password* is ticked, DPAPI-encrypted, Windows only) |
| `ssh-known-hosts.json` | Pinned SSH host keys |
| `settings.json` | Everything in Preferences (theme, editor, new tab defaults, notifications, start-up, experiments), plus navigator width and recent palette commands |
| `assistant.json` | AI assistant key (DPAPI-encrypted) and model |
| `query-tabs.json`, `scripts.json`, `script-history.json`, `snippets.json` | Open Query tabs (of the first window only; a second one starts empty and warns before it closes with unsaved text), saved scripts, run history, snippets |
| `team-sync.json` | The team folder and what you have already seen from it |
| `er-model.dbxmodel` | The ER model tab's autosave |
| `cache/` | Metadata snapshots (SQLite), schema history and accepted inferred relationships per connection |
| `logs/errors.log` | Errors that nothing else handled (instead of closing the app); ask for it when someone reports a problem |

Windows is the supported platform for this release. The Linux and macOS builds above run, but they are unsigned folders (no
`.app` bundle) and don't save passwords or the AI assistant key between runs.

## Keyboard shortcuts

| Where | Keys |
|---|---|
| Anywhere | Ctrl+K or Ctrl+P command palette, Ctrl+, preferences |
| Query tabs | Ctrl+N new, Ctrl+O open, Ctrl+S save (Ctrl+Shift+S save as), Ctrl+W close, Ctrl+PgUp / Ctrl+PgDn switch, Ctrl+Shift+PgUp / PgDn move |
| Running | F5 or Ctrl+E run the script (or the selection), Ctrl+Enter run the statement at the caret, Ctrl+L estimated plan, Ctrl+Shift+L actual plan |
| Editing | Ctrl+Space completion, Ctrl+Shift+F format (Ctrl+Alt+F the statement at the caret, Ctrl+Alt+Shift+F join into one line; style in Preferences › SQL formatting), Ctrl+/ comment, Ctrl+D duplicate line, Alt+Up / Alt+Down move lines, Ctrl+Shift+U / Ctrl+Alt+U upper / lower case, Ctrl+G go to line, Ctrl+H replace, F12 go to definition, Alt+Enter quick fixes, F8 next warning |
| Several carets | Ctrl+Alt+Click add a caret, Alt+J next occurrence, Ctrl+Alt+Shift+J all occurrences, Alt+drag or Alt+Shift+arrows box selection, Esc back to one |
| View | Ctrl+wheel or Ctrl+= / Ctrl+- / Ctrl+0 zoom, Alt+Z word wrap, Ctrl+Shift+Up / Down resize editor and results |
| Result grids | Ctrl+C copy (Ctrl+Shift+C with header), F2 edit or open the cell's text, Ctrl+S commit edits, Alt+Insert add row, Ctrl+Delete delete rows |
| Routine debugger | F9 breakpoint, F5 start / continue, F10 step over, F11 step into, Shift+F11 step out, Shift+F5 stop |

## Architecture

```
src/
  DbExplorer.Core                  Models + IDatabaseProvider / IDatabaseProviderFactory (no dependencies)
  DbExplorer.Application           Use cases: sessions, metadata cache (SQLite), name/code search, data search, saved connections
  DbExplorer.Providers.SqlServer   Dapper + Microsoft.Data.SqlClient
  DbExplorer.Providers.Postgres    Dapper + Npgsql
  DbExplorer.Providers.MySql       Dapper + MySqlConnector (MySQL 8+, MariaDB 10.6+)
  DbExplorer.Desktop               Avalonia UI, MVVM (CommunityToolkit.Mvvm), DI composition root
tests/
  DbExplorer.Tests                 xUnit tests: logic without a database, plus integration tests against real servers
```

Dependencies point inward: providers and the UI depend on Core; the UI depends on Application; Application never references a concrete provider.

**Metadata cache.** On connect, the catalog (objects, columns, module source) is read once — three short queries in parallel — and stored in `%LocalAppData%/DbExplorer/cache/<hash>.db` (SQLite; `~/.local/share` on Linux, `~/Library/Application Support` on macOS). Later connections load it from disk; *Refresh metadata* re-reads the server. All name and code searches run in memory against this snapshot.

## How "no locking" works

**SQL Server**
- Every batch starts with `SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; SET LOCK_TIMEOUT n; SET DEADLOCK_PRIORITY LOW`. No shared locks are taken on data, a blocked query fails in `n` ms instead of queueing, and the app always loses a deadlock.
- Metadata and data search use separate connection pools (different `Application Name`), and every batch re-applies its settings.
- `ApplicationIntent=ReadOnly` is on by default, so Availability Group listeners route the app to a readable secondary.
- Column profiling reads only the first *N* rows (default 10,000) of one table in a single statement, on the data-search connection pool with the same session prefix and a statement timeout.
- Activity and top queries read DMVs only (`sys.dm_exec_requests`, `sys.dm_exec_query_stats`); top queries resolve `sql_text` only for the rows returned.
- Data search: one query per table (`WHERE col1 LIKE @p OR col2 LIKE @p OR …`, `TOP (@n)`), a command timeout, bounded parallelism (default 3), smallest tables first. A table that hits the lock timeout (error 1222) or the query timeout is listed under *Skipped tables* and the search moves on.
- Fragmentation uses `sys.dm_db_index_physical_stats` in `LIMITED` mode.

**PostgreSQL**
- MVCC readers never block writers. Each query runs in its own transaction with `SET TRANSACTION READ ONLY; SET LOCAL statement_timeout; SET LOCAL lock_timeout`, then rolls back. Column profiling uses the same read-only transaction.

**MySQL / MariaDB**
- A MySQL schema is a database, so each one shows as a database with a single schema of the same name.
- Catalog reads, search and profiling run in `START TRANSACTION READ ONLY` with session lock and statement timeouts (`lock_wait_timeout`, `innodb_lock_wait_timeout`, `max_execution_time` on MySQL or `max_statement_time` on MariaDB), then roll back. InnoDB readers take no row locks.
- Read-only connections run `SET SESSION TRANSACTION READ ONLY`, so the server refuses writes too. Limited read-only scripts use `sql_select_limit`.
- Top queries, change counters and index usage come from `performance_schema`, which MariaDB leaves off by default; the app says how to turn it on. Locks come from `performance_schema.data_locks` (MySQL) or `information_schema.INNODB_LOCKS` (MariaDB).
- Plans: `EXPLAIN FORMAT=TREE` / `EXPLAIN ANALYZE` on MySQL, `EXPLAIN FORMAT=JSON` / `ANALYZE FORMAT=JSON` on MariaDB.
- MySQL commits DDL as it runs: the Table designer's script is not all-or-nothing there, and a dry run stops before a DDL statement instead of running it.

**Large databases**
- The metadata snapshot makes browsing, name/code search, diagrams and the schema overview independent of data size.
- Query tab (also inside a manual transaction and *Run on multiple databases*): when the script only reads — `SELECT` / `WITH` / `VALUES` / `TABLE` queries plus `DECLARE`, `SET`, `PRINT`, `USE`, `SHOW`, and nothing that writes, calls procedures, uses `SELECT … INTO`, cursors, control flow or transaction control — each result set stops on the server one row past the row limit, and the grid shows "first N of more than N". SQL Server uses `SET ROWCOUNT` for the run (reset afterwards; functions and subqueries are not affected); PostgreSQL runs each query through a cursor and `FETCH`es limit + 1 rows, so the planner also optimises for the first rows. Any other script runs unchanged: rows past the limit are read and discarded so every statement still runs, and the total is exact.
- Functions called in the select list of a limited query run only for the rows fetched.

**Lab features**
- Change recorder, why-not debugger and relationship verification read through the data-search path (SQL Server: dirty reads, lock timeout; PostgreSQL: read-only transaction with statement and lock timeouts). The change counters need `VIEW DATABASE STATE` on SQL Server and are read from the primary.
- PostgreSQL publishes other sessions' table counters when their transaction ends, at most about once a second and up to ~10 s later for busy sessions: if a change is missing, press *Check again*.
- Lock impact only asks for the estimated plan; dry run is the one Lab tool that executes statements (always rolled back, after a confirmation — typing `PRODUCTION` on production connections).

**Caveats**
- READ UNCOMMITTED can return uncommitted or duplicated rows. For finding where a value lives that is acceptable; do not use the results as exact counts.
- A data search still reads every row of the searched tables (LIKE '%x%' cannot use an index). Use the schema / table filters, *Skip tables above N rows*, and low parallelism on busy production servers — or point the app at a readable secondary or a restored copy.

## Required permissions

SQL Server: `CONNECT`, `VIEW DEFINITION` (to see code), `SELECT` on the tables to search or profile, `VIEW DATABASE STATE` (index usage and fragmentation) and `VIEW SERVER STATE` (locks, activity, top queries). Without the last two, the Indexes tab falls back to catalog-only data and the Locks/Activity tabs show the permission error.

PostgreSQL (12 or later): `CONNECT` and `SELECT`; `pg_read_all_stats` or superuser to see other users' queries in the Locks and Activity tabs. *Top queries* needs the `pg_stat_statements` extension (`shared_preload_libraries = 'pg_stat_statements'`, then `CREATE EXTENSION pg_stat_statements;`). The routine debugger needs pldebugger on the server (`postgresql-NN-pldebugger` on Debian/Ubuntu, StackBuilder on Windows), `shared_preload_libraries = 'plugin_debugger'` and `CREATE EXTENSION pldbgapi;` in the database.

MySQL / MariaDB: `SELECT` on the schemas to browse and search, `SHOW VIEW` (and `SHOW_ROUTINE` on MySQL 8.0.20+) to see code, `PROCESS` to see other sessions in Locks and Activity, and `SELECT` on `performance_schema` for top queries, change counters and index usage (MariaDB needs `performance_schema = ON` in its configuration).

## Adding another engine (e.g. Oracle, SQLite)

1. Create `src/DbExplorer.Providers.Oracle` referencing `DbExplorer.Core` (the MySQL provider is the most recent example to copy).
2. Implement `IDatabaseProviderFactory` (key, display name, default port, `ListDatabasesAsync`) and `IDatabaseProvider` (catalog queries, `IsSearchable`, `SearchTableAsync`, activity/top-query DMVs, `ProfileTableAsync`/`GetTopValuesAsync`). Follow the rules in the interface comment: read-only, lock timeouts, statement timeouts.
3. Add an `AddOracleProvider()` extension and call it in `App.axaml.cs` next to `AddSqlServerProvider()`.

Nothing else changes: the connection dialog, tabs, caches and searches pick the new engine up through DI.

## Security

Connections are stored in `connections.json` in the app data folder (including their environment tag). Passwords are saved only when *Save password* is checked, and only on Windows, encrypted with DPAPI for the current user. On macOS/Linux the app asks for the password on connect. SSH passwords and key passphrases are handled the same way. A damaged `connections.json`, tab list, script, history or snippet file is moved aside (`connections.json.corrupt-<time>`) rather than overwritten.

The AI assistant's API key is kept in `assistant.json`, encrypted with DPAPI for the current Windows user; on macOS/Linux it lasts until the app closes. It is sent only to `api.anthropic.com`.

*Encrypt (TLS)* with *Trust certificate* off validates the server certificate and host name on every engine (PostgreSQL `SslMode=VerifyFull`); with *Trust certificate* on, the connection is encrypted but any certificate is accepted (`TrustServerCertificate=True` / `SslMode=Require`). For servers reached over untrusted networks, turn *Encrypt* on and *Trust certificate* off.

## Known limitations

- Fragmentation is not reported for PostgreSQL (would require `pgstattuple`, which scans the index).
- XML, JSON, binary and spatial columns are not included in data search. Profiling reports only null counts for xml/text/image/spatial columns on SQL Server.
- The Query tab's *Run on multiple databases* confirms once for the whole batch; each database runs independently and a failure on one does not stop the others.
- The routine debugger steps through PL/pgSQL only (SQL and C functions run without stopping) and stops on entry to the routine it starts. pldebugger gives up a wait when a server signal interrupts it (for example a `DROP DATABASE` elsewhere on the server); the window then reports a lost link, stops the call and rolls it back.
- Table scripts in the Objects tab are generated from catalog metadata (columns + primary key), not full DDL.

## License

MIT, see [LICENSE](LICENSE). The libraries the app ships with are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
