using System.Text.RegularExpressions;

namespace UseCaseAgent;

public sealed record CoverageResult(IReadOnlyList<string> Covered, IReadOnlyList<string> Missing)
{
    public int Total => Covered.Count + Missing.Count;
}

/// <summary>
/// Links acceptance criteria (such as INV-AC-1) in a spec to the tests that name them.
/// It proves a test names the criterion, not that the test is correct or passes.
/// </summary>
public static partial class Coverage
{
    // INV-AC-1 in text; INV_AC_1 in a test name.
    [GeneratedRegex(@"(?<![A-Za-z0-9])([A-Z][A-Z0-9]{1,9})[-_]AC[-_]0*(\d+)(?!\d)")]
    private static partial Regex Id();

    [GeneratedRegex(@"(^|[/._-])(tests?|specs?|__tests__)([/._-]|$)|Tests?\.|\.Tests?/", RegexOptions.IgnoreCase)]
    private static partial Regex TestPath();

    public static SortedSet<string> Ids(string text) =>
        new(Id().Matches(text).Select(m => $"{m.Groups[1].Value}-AC-{m.Groups[2].Value}"),
            Comparer<string>.Create((a, b) =>
            {
                int Num(string s) => int.TryParse(s[(s.LastIndexOf('-') + 1)..], out var n) ? n : int.MaxValue;
                var c = string.CompareOrdinal(a[..a.LastIndexOf('-')], b[..b.LastIndexOf('-')]);
                if (c != 0) return c;
                c = Num(a).CompareTo(Num(b));
                return c != 0 ? c : string.CompareOrdinal(a, b);
            }));

    /// <summary>
    /// IDs tagged on Gherkin scenarios, as in "@INV-AC-1". Only a scenario that would run counts:
    /// it needs steps and must not be tagged @ignore, @skip or @wip.
    /// </summary>
    public static HashSet<string> ScenarioIds(string feature)
    {
        var found = new HashSet<string>();
        List<string> tags = [], scenarioTags = [];
        bool inScenario = false, counted = false, skipAll = false;
        string? quote = null;
        foreach (var raw in feature.Split('\n'))
        {
            var line = raw.Trim();
            if (quote is not null) { if (line.StartsWith(quote)) quote = null; continue; } // text block inside a step
            if (line.StartsWith("\"\"\"") || line.StartsWith("```")) { quote = line[..3]; continue; }
            if (line.StartsWith('@'))
            {
                var comment = line.IndexOf(" #", StringComparison.Ordinal);
                tags.AddRange((comment < 0 ? line : line[..comment]).Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
            }
            else if (Header().Match(line) is { Success: true } header)
            {
                var kind = header.Groups[1].Value;
                if (kind == "Feature") skipAll = tags.Any(Skipped);
                if (kind is not ("Examples" or "Scenarios"))
                {
                    inScenario = kind is "Scenario" or "Scenario Outline" or "Scenario Template" or "Example";
                    counted = false;
                    scenarioTags = tags;
                }
                tags = [];
            }
            else if (inScenario && !counted && Step().IsMatch(line))
            {
                counted = true;
                if (!skipAll && !scenarioTags.Any(Skipped)) found.UnionWith(Ids(string.Join(' ', scenarioTags)));
            }
        }
        return found;

        static bool Skipped(string tag) => tag.ToLowerInvariant() is "@ignore" or "@skip" or "@wip";
    }

    [GeneratedRegex(@"^(Feature|Rule|Background|Scenario Outline|Scenario Template|Scenarios|Scenario|Examples|Example)\s*:")]
    private static partial Regex Header();

    [GeneratedRegex(@"^(Given|When|Then|And|But|\*)\s")]
    private static partial Regex Step();

    /// <summary>With <paramref name="bdd"/>, only Gherkin scenarios count; otherwise any test does.</summary>
    public static CoverageResult Check(PathGuard guard, string specPath, bool bdd = false)
    {
        var wanted = Ids(File.ReadAllText(guard.Resolve(specPath)));
        var found = new HashSet<string>();
        foreach (var file in guard.Files(guard.Root))
        {
            var rel = guard.Relative(file);
            var feature = rel.EndsWith(".feature", StringComparison.OrdinalIgnoreCase);
            if (!feature && (bdd || rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || !TestPath().IsMatch(rel))) continue;
            if (new FileInfo(file).Length > 1_000_000) continue;
            try
            {
                var text = File.ReadAllText(file);
                found.UnionWith(feature ? ScenarioIds(text) : Ids(text));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return new(wanted.Where(found.Contains).ToList(), wanted.Where(w => !found.Contains(w)).ToList());
    }
}
