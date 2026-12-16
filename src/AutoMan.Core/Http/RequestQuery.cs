namespace AutoMan.Core.Http;

internal static class RequestQuery
{
    public static Uri Apply(Uri uri, params IReadOnlyDictionary<string, string>?[] parameterSets)
    {
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameters in parameterSets)
        {
            if (parameters is null) continue;
            foreach (var (key, value) in parameters)
                overrides[key] = $"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}";
        }
        if (overrides.Count == 0) return uri;

        var untouched = new List<string>();
        var matching = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var needsRewrite = false;
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Uri.UnescapeDataString(part.Split('=', 2)[0]);
            if (!overrides.TryGetValue(name, out var required))
                untouched.Add(part);
            else if (!part.Equals(required, StringComparison.Ordinal) || !matching.Add(name))
                needsRewrite = true;
        }
        if (!needsRewrite && matching.Count == overrides.Count) return uri;

        untouched.AddRange(overrides.Values);
        return new UriBuilder(uri) { Query = string.Join("&", untouched) }.Uri;
    }
}
