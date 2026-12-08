namespace PgDataHub.Config;

internal static class ExposureRules
{
    internal static bool Allows(string schema, string name, IReadOnlyList<string> include, IReadOnlyList<string> exclude)
    {
        var full = schema + "." + name;
        bool Matches(string pattern) => Glob.Match(pattern.Contains('.') ? full : name, pattern);
        return include.Any(Matches) && !exclude.Any(Matches);
    }

    internal static void ValidateDisjoint(IEnumerable<string> include, IEnumerable<string> exclude, string field)
    {
        var overlap = include.Select(p => p.Trim()).Intersect(exclude.Select(p => p.Trim()),
            StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (overlap is not null)
            throw new ArgumentException($"{field}: the same item cannot be included and excluded: {overlap}");
    }
}
