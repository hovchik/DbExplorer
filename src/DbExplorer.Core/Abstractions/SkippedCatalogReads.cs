using System.Collections.Concurrent;

namespace DbExplorer.Core.Abstractions;

/// <summary>A provider that reads the catalog of several databases and leaves out those it cannot read.</summary>
public interface IPartialCatalogProvider
{
    /// <summary>Databases whose latest catalog read failed at least in part, so their objects are missing or incomplete.</summary>
    IReadOnlyList<string> SkippedDatabases { get; }
}

/// <summary>Which databases each kind of catalog read (objects, columns…) last failed on; safe for parallel reads.</summary>
public sealed class SkippedCatalogReads
{
    private readonly ConcurrentDictionary<(Type Kind, string Database), byte> _failed = new();

    public IReadOnlyList<string> Databases =>
        _failed.Keys.Select(k => k.Database).Distinct().Order(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>A read of <typeparamref name="T"/> over all databases starts: its earlier failures no longer count.</summary>
    public void Restart<T>()
    {
        foreach (var key in _failed.Keys.Where(k => k.Kind == typeof(T)).ToList()) _failed.TryRemove(key, out _);
    }

    public void Add<T>(string database) => _failed[(typeof(T), database)] = 0;
}
