using System.Reflection;
using System.Text.RegularExpressions;
using DbExplorer.Application.Connections;

namespace DbExplorer.Tests;

public class RegexSetupTests
{
    /// <summary>The first match compiles such a pattern, and that time counts against its timeout: on a busy machine the first
    /// use then fails on even a tiny text.</summary>
    [Fact]
    public void No_pattern_with_a_timeout_is_compiled_on_first_use()
    {
        var patterns = typeof(ReadOnlyGuard).Assembly.GetTypes()
            .Where(t => !t.ContainsGenericParameters)
            .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(f => f.FieldType == typeof(Regex))
            .Select(f => (Name: $"{f.DeclaringType!.Name}.{f.Name}", Regex: (Regex)f.GetValue(null)!))
            .ToList();

        Assert.NotEmpty(patterns);
        Assert.Empty(patterns
            .Where(p => p.Regex.Options.HasFlag(RegexOptions.Compiled) && p.Regex.MatchTimeout != Regex.InfiniteMatchTimeout)
            .Select(p => p.Name));
    }
}
