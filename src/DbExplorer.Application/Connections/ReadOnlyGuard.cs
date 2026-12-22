using System.Text.RegularExpressions;
using DbExplorer.Application.Export;
using DbExplorer.Application.Query;
using DbExplorer.Core.Connections;

namespace DbExplorer.Application.Connections;

/// <summary>
/// The app side of a read-only connection: what counts as a write, and the message shown when one is refused.
/// PostgreSQL connections are also opened read-only on the server; SQL Server has no such session setting.
/// </summary>
public static class ReadOnlyGuard
{
    // Not RegexOptions.Compiled: compiling runs inside the first match and counts against the timeout, so on a busy
    // machine the first script failed.
    private static readonly Regex WriteKeyword = new(
        @"\b(INSERT|UPDATE|DELETE|DROP|ALTER|TRUNCATE|CREATE|MERGE|EXEC|EXECUTE|CALL|GRANT|REVOKE|DENY|INTO|BACKUP|RESTORE|DBCC|KILL|VACUUM|REINDEX|CLUSTER|COPY|LOCK|REFRESH|COMMENT|SECURITY|LABEL|IMPORT|BULK|" +
        @"UPDATETEXT|WRITETEXT|SHUTDOWN|RECONFIGURE|SETUSER|SP_EXECUTESQL|" +
        // Runs its text on another server, whatever that text does.
        @"OPENQUERY|OPENROWSET)\b" +
        // Phrases whose words alone are ordinary names: ENABLE / DISABLE TRIGGER, MySQL's RENAME TABLE and SET GLOBAL.
        // Each SET is searched only up to the next one, or many of them without semicolons take quadratic time.
        @"|\b(ENABLE|DISABLE)\s+TRIGGER\b|\bRENAME\s+(TABLE|USER)\b|\bSET(?>\s+)((?:(?!\bSET\s)[^;])*?,\s*)?(@@)?(GLOBAL|PERSIST|PERSIST_ONLY|PASSWORD)\b",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    /// <summary>
    /// Words a statement that does not write may start with. Anything else at the start of a statement — a procedure name
    /// (SQL Server runs <c>sp_rename 'a', 'b'</c> or <c>dbo.usp_Purge</c> as the first statement of a batch without EXEC),
    /// MySQL's REPLACE / RENAME / LOAD, a statement the guard does not know — counts as a write.
    /// </summary>
    private static readonly HashSet<string> ReadingStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WITH", "VALUES", "TABLE", "SHOW", "EXPLAIN", "DESCRIBE", "DESC", "HELP", "CHECKSUM",
        "DECLARE", "SET", "PRINT", "USE", "RAISERROR", "THROW", "IF", "ELSE", "BEGIN", "END", "WHILE", "BREAK", "CONTINUE",
        "RETURN", "WAITFOR", "GOTO", "OPEN", "FETCH", "CLOSE", "DEALLOCATE", "MOVE", "READTEXT", "REVERT",
        "COMMIT", "ROLLBACK", "SAVE", "SAVEPOINT", "RELEASE", "START", "ABORT", "DISCARD", "RESET", "LISTEN", "UNLISTEN", "NOTIFY"
    };

    /// <summary>
    /// Whether <paramref name="sql"/> may change anything. Comments, string literals and quoted names are ignored, so
    /// <c>WHERE note = 'delete me'</c> still reads; dynamic SQL (EXEC, sp_executesql) and MySQL's executable comments
    /// (<c>/*! … */</c>) and nested comments always count as a write.
    /// </summary>
    public static bool MayWrite(string sql, SqlDialect dialect)
    {
        var tokens = SqlLexer.Tokenize(sql);
        // MySQL runs /*! … */, and ends a comment at its first */ where the lexer (like the other engines) nests: what
        // follows the inner comment would run there unseen.
        if (tokens.Any(t => t.Kind == SqlTokenKind.Comment && t.Text.StartsWith("/*", StringComparison.Ordinal) &&
                            (t.Text.StartsWith("/*!", StringComparison.Ordinal) || t.Text.StartsWith("/*M!", StringComparison.Ordinal) ||
                             t.Text.IndexOf("/*", 2, StringComparison.Ordinal) >= 0)))
            return true;
        // Where the engine reads quotes or comments differently from the lexer, a ";" the lexer takes for text may end a
        // statement, and what follows it would run unseen.
        if (tokens.Any(t => MayMisread(t, dialect)) &&
            tokens.Any(t => t.Kind is SqlTokenKind.String or SqlTokenKind.QuotedIdentifier or SqlTokenKind.Comment && t.Text.Contains(';')))
            return true;
        // "# …", $$…$$ and DELIMITER lines are comments or strings in one engine and code in another (SELECT 1 AS # DELETE …
        // on SQL Server), so their text still counts.
        var code = string.Concat(tokens.Select(t => t.Kind switch
        {
            SqlTokenKind.Comment when t.Text[0] is '-' or '/' => " ",
            SqlTokenKind.String when t.Text[0] != '$' => " '' ",
            SqlTokenKind.QuotedIdentifier => " '' ",
            _ => t.Text
        }));
        return WriteKeyword.IsMatch(code) || StartsUnknownStatement(sql);
    }

    /// <summary>Whether <paramref name="token"/> may end elsewhere in the engine than it does for the lexer.</summary>
    private static bool MayMisread(SqlToken token, SqlDialect dialect) => (dialect, token.Kind) switch
    {
        // An array subscript, not a quoted name: it nests, and holds strings of its own.
        (SqlDialect.Postgres, SqlTokenKind.QuotedIdentifier) => token.Text[0] == '[' && token.Text[1..].TrimEnd(']').IndexOfAny(['[', ']', '\'', '"', '$']) >= 0,
        // "--" starts a comment only before a space, "#" starts one without.
        (SqlDialect.MySql, SqlTokenKind.Comment) => token.Text.StartsWith("--", StringComparison.Ordinal) && token.Text.Length > 2 && !char.IsWhiteSpace(token.Text[2]),
        (SqlDialect.MySql, SqlTokenKind.Word) => token.Text[0] == '#',
        (SqlDialect.MySql, SqlTokenKind.String or SqlTokenKind.QuotedIdentifier) => EscapesQuote(token.Text),
        _ => false
    };

    /// <summary>Whether a '…' or "…" holds its own quote after a backslash, which escapes it in MySQL.</summary>
    private static bool EscapesQuote(string text)
    {
        if (text[0] is '`' or '[') return false;
        var open = text.IndexOfAny(['\'', '"']);
        for (var i = open + 1; i < text.Length - 1; i++)
            if (text[i] == '\\' && text[++i] == text[open]) return true;
        return false;
    }

    /// <summary>Whether a statement starts with a name or a word not in <see cref="ReadingStarts"/>.</summary>
    private static bool StartsUnknownStatement(string sql)
    {
        foreach (var range in SqlScriptTools.SplitStatements(sql, splitOnBlankLines: false))
        {
            var tokens = SqlLexer.Tokenize(range.Of(sql)).Where(t => !t.IsTrivia).Take(2).ToList();
            if (tokens.Count == 0) continue;
            var first = tokens[0];
            if (first.Kind == SqlTokenKind.QuotedIdentifier) return true;
            if (first.Kind != SqlTokenKind.Word) continue;
            if (!ReadingStarts.Contains(first.Text) || tokens.Count > 1 && tokens[1].Kind == SqlTokenKind.Dot) return true;
        }
        return false;
    }

    /// <summary>"Nothing was run: Shop / prod is read-only. …" for the status line or a message box.</summary>
    public static string Refusal(ConnectionProfile profile, string what) =>
        $"{what} was not run: {profile.QualifiedName} is a read-only connection. Turn off \"Read-only\" in the connection's settings to change data or schema.";
}
