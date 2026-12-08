using System.Globalization;
using System.Text.Json;

namespace PgDataHub.Features;

public sealed record ApiLink(string Href, string Rel, string Type, string? Title = null, string? Method = null);

public sealed class FeatureWriteOptions
{
    public bool SingleFeature { get; init; }
    public bool ForceGeoJson { get; init; }
    internal bool PlainJson { get; init; }
    public int? PageSize { get; init; }
    internal int Offset { get; init; }
    public Func<bool, IReadOnlyList<ApiLink>>? Links { get; init; }
    public ReferenceProfile ReferenceProfile { get; init; } = ReferenceProfile.Key;
    public IReadOnlyDictionary<string, string> References { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public string? BaseUrl { get; init; }
}

public enum ReferenceProfile { Key, Uri, Link }

public static class OgcSupport
{
    public const string RelAsKey = "http://www.opengis.net/def/profile/OGC/0/rel-as-key";
    public const string RelAsUri = "http://www.opengis.net/def/profile/OGC/0/rel-as-uri";
    public const string RelAsLink = "http://www.opengis.net/def/profile/OGC/0/rel-as-link";
    public const string Crs84 = "http://www.opengis.net/def/crs/OGC/1.3/CRS84";
    public const string Crs84h = "http://www.opengis.net/def/crs/OGC/0/CRS84h";
    public const string Epsg4326 = "http://www.opengis.net/def/crs/EPSG/0/4326";
    public static bool UsesEpsg4326AxisOrder(string? crs) =>
        crs is not null && (crs.Equals(Epsg4326, StringComparison.OrdinalIgnoreCase) ||
            crs.Equals("EPSG:4326", StringComparison.OrdinalIgnoreCase));
    public static bool HasHeight(PgDataHub.Metadata.CollectionMetadata collection) =>
        collection.Columns.FirstOrDefault(c => c.Name == collection.GeometryColumn)?.Type.Contains('Z', StringComparison.OrdinalIgnoreCase) == true;
    public static string CrsUri(int srid, bool height = false) => srid == 4326 ? height ? Crs84h : Crs84 : $"http://www.opengis.net/def/crs/EPSG/0/{srid}";
    public static string[] SupportedCrs(PgDataHub.Metadata.CollectionMetadata collection)
    {
        var defaultCrs = CrsUri(4326, HasHeight(collection));
        if (!collection.IsSpatial || collection.Srid is not > 0) return [defaultCrs];
        if (collection.Srid == 4326 && HasHeight(collection)) return [Crs84h];
        var storage = collection.Srid == 4326 ? "http://www.opengis.net/def/crs/EPSG/0/4326" :
            $"http://www.opengis.net/def/crs/EPSG/0/{collection.Srid}";
        return [defaultCrs, storage];
    }
    public static void ValidateCrs(PgDataHub.Metadata.CollectionMetadata collection, int? responseSrid, int? bboxSrid)
    {
        if (responseSrid is { } crs && crs != 4326 && crs != collection.Srid)
            throw new ArgumentException("crs is not advertised for this collection.");
        if (bboxSrid is { } bbox && bbox != 4326 && bbox != collection.Srid)
            throw new ArgumentException("bbox-crs is not advertised for this collection.");
    }
    public static void ValidateCrsReference(PgDataHub.Metadata.CollectionMetadata collection, string? raw, string name)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        if (UsesEpsg4326AxisOrder(raw) && (collection.Srid != 4326 || HasHeight(collection)))
            throw new ArgumentException($"{name} is not advertised for this collection.");
        if (raw.StartsWith("http:", StringComparison.OrdinalIgnoreCase) &&
            !SupportedCrs(collection).Contains(raw, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"{name} is not advertised for this collection.");
    }
    public static string BaseUrl(HttpRequest request) => $"{request.Scheme}://{request.Host}{request.PathBase}";
    public static ApiLink Link(HttpRequest request, string path, string rel, string type = "application/json")
        => new(BaseUrl(request) + path, rel, type);

    public static (ReferenceProfile Profile, string Uri) ParseReferenceProfile(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (ReferenceProfile.Key, RelAsKey);
        var values = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.Length == 0) throw new ArgumentException("profile must contain at least one profile identifier.");
        var selected = new List<(ReferenceProfile Profile, string Uri)>();
        foreach (var value in values)
        {
            if (value.Equals("rel-as-key", StringComparison.OrdinalIgnoreCase) || value.Equals(RelAsKey, StringComparison.OrdinalIgnoreCase))
                selected.Add((ReferenceProfile.Key, RelAsKey));
            else if (value.Equals("rel-as-uri", StringComparison.OrdinalIgnoreCase) || value.Equals(RelAsUri, StringComparison.OrdinalIgnoreCase))
                selected.Add((ReferenceProfile.Uri, RelAsUri));
            else if (value.Equals("rel-as-link", StringComparison.OrdinalIgnoreCase) || value.Equals(RelAsLink, StringComparison.OrdinalIgnoreCase))
                selected.Add((ReferenceProfile.Link, RelAsLink));
            else throw new ArgumentException("Unsupported profile; use rel-as-key, rel-as-uri, or rel-as-link.");
        }
        return selected[0];
    }

    public static IReadOnlyList<ApiLink> WithProfile(IReadOnlyList<ApiLink> links, string profileUri)
    {
        var result = links.ToList();
        result.Add(new(profileUri, "profile", "text/html", "Profile used in the response"));
        return result;
    }

    public static void ValidateFormat(HttpRequest request, bool features = false, string? alternativeMediaType = null)
    {
        var format = request.Query["f"].ToString();
        if (format.Length > 0 && !format.Equals("json", StringComparison.OrdinalIgnoreCase) &&
            !(features && format.Equals("geojson", StringComparison.OrdinalIgnoreCase)))
            throw new UnsupportedRepresentationException("Supported formats are json" + (features ? " and geojson." : "."));
        if (format.Length > 0) return;
        var accepted = request.GetTypedHeaders().Accept;
        if (accepted is { Count: > 0 } && !accepted.Any(a => a.Quality != 0 &&
            (a.MediaType.Value is "*/*" or "application/*" or "application/json" ||
             features && a.MediaType.Value == "application/geo+json" ||
             alternativeMediaType is not null && a.MediaType.Value == alternativeMediaType)))
            throw new UnsupportedRepresentationException("This resource supports JSON representations.");
    }

    internal static bool UseGeoJson(HttpRequest request, bool spatial, bool allowGeoJson = true, bool useFormatParameter = true)
    {
        var format = useFormatParameter ? request.Query["f"].ToString() : "";
        if (format.Equals("json", StringComparison.OrdinalIgnoreCase)) return false;
        if (allowGeoJson && format.Equals("geojson", StringComparison.OrdinalIgnoreCase)) return true;
        if (format.Length > 0) throw new UnsupportedRepresentationException("Unsupported output format.");

        var accepted = request.GetTypedHeaders().Accept;
        if (accepted is not { Count: > 0 }) return spatial && allowGeoJson;

        (double Quality, int Specificity) Preference(string mediaType)
        {
            var best = (Quality: 0d, Specificity: -1);
            foreach (var entry in accepted)
            {
                var media = entry.MediaType.Value;
                var specificity = string.Equals(media, mediaType, StringComparison.OrdinalIgnoreCase) ? 2
                    : string.Equals(media, "application/*", StringComparison.OrdinalIgnoreCase) ? 1
                    : media == "*/*" ? 0 : -1;
                if (specificity < 0) continue;
                var quality = entry.Quality ?? 1;
                if (specificity > best.Specificity || specificity == best.Specificity && quality > best.Quality)
                    best = (quality, specificity);
            }
            return best;
        }

        var json = Preference("application/json");
        var geoJson = allowGeoJson ? Preference("application/geo+json") : (0d, -1);
        if (json.Quality == 0 && geoJson.Item1 == 0)
            throw new UnsupportedRepresentationException("No acceptable output format.");
        var comparison = geoJson.CompareTo(json);
        return comparison > 0 || comparison == 0 && spatial;
    }

    internal static void SetJsonPageHeaders(HttpResponse response, int limit, int offset)
    {
        response.Headers["X-Page-Limit"] = limit.ToString(CultureInfo.InvariantCulture);
        response.Headers["X-Page-Offset"] = offset.ToString(CultureInfo.InvariantCulture);
    }

    public static IReadOnlyList<ApiLink> PageLinks(HttpRequest request, int? pageSize, int offset, bool hasNext,
        string? format = null, bool includeJsonAlternate = false)
    {
        const string type = "application/geo+json";
        var path = request.Path.Value ?? "";
        var itemIndex = path.LastIndexOf("/items", StringComparison.Ordinal);
        var query = request.Query.Where(kv => format is null || !kv.Key.Equals("f", StringComparison.OrdinalIgnoreCase))
            .SelectMany(kv => kv.Value.Select(v => new KeyValuePair<string, string?>(kv.Key, v))).ToList();
        if (format is not null) query.Add(new("f", format));
        var links = new List<ApiLink>
        {
            new(BaseUrl(request) + request.Path + (format is null ? request.QueryString : QueryString.Create(query)), "self", type),
            Link(request, itemIndex >= 0 ? path[..itemIndex] : path, "collection")
        };
        if (includeJsonAlternate)
        {
            var alternate = query.Where(kv => !kv.Key.Equals("f", StringComparison.OrdinalIgnoreCase)).ToList();
            alternate.Add(new("f", "json"));
            links.Add(new(BaseUrl(request) + request.Path + QueryString.Create(alternate), "alternate", "application/json"));
        }
        if (hasNext && pageSize is > 0)
        {
            var values = query.Where(kv => !kv.Key.Equals("offset", StringComparison.OrdinalIgnoreCase) &&
                !kv.Key.Equals("limit", StringComparison.OrdinalIgnoreCase)).ToList();
            values.Add(new("limit", pageSize.Value.ToString(CultureInfo.InvariantCulture)));
            values.Add(new("offset", ((long)offset + pageSize.Value).ToString(CultureInfo.InvariantCulture)));
            links.Add(new(BaseUrl(request) + request.Path + QueryString.Create(values), "next", type));
        }
        return links;
    }

    public static IReadOnlyList<ApiLink> AnalysisPageLinks(
        HttpRequest request, string collectionId, int? pageSize, int offset, bool hasNext)
    {
        var type = "application/geo+json";
        var links = new List<ApiLink>
        {
            new(BaseUrl(request) + request.Path + request.QueryString, "self", type,
                "Repeat this POST with the same JSON body.", "POST"),
            Link(request, "/collections/" + Uri.EscapeDataString(collectionId), "collection")
        };
        if (hasNext && pageSize is > 0)
        {
            var values = request.Query.Where(kv =>
                    !kv.Key.Equals("offset", StringComparison.OrdinalIgnoreCase) &&
                    !kv.Key.Equals("limit", StringComparison.OrdinalIgnoreCase))
                .SelectMany(kv => kv.Value.Select(v => new KeyValuePair<string, string?>(kv.Key, v)))
                .ToList();
            values.Add(new("limit", pageSize.Value.ToString(CultureInfo.InvariantCulture)));
            values.Add(new("offset", ((long)offset + pageSize.Value).ToString(CultureInfo.InvariantCulture)));
            links.Add(new(BaseUrl(request) + request.Path + QueryString.Create(values), "next", type,
                "POST the same analysis JSON body to this URL.", "POST"));
        }
        return links;
    }

    internal static void WriteLinks(Utf8JsonWriter writer, IReadOnlyList<ApiLink>? links)
    {
        if (links is null) return;
        writer.WriteStartArray("links");
        foreach (var link in links)
        {
            writer.WriteStartObject();
            writer.WriteString("href", link.Href);
            writer.WriteString("rel", link.Rel);
            writer.WriteString("type", link.Type);
            if (link.Title is not null) writer.WriteString("title", link.Title);
            if (link.Method is not null) writer.WriteString("method", link.Method);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }
}

public sealed class UnsupportedRepresentationException(string message) : Exception(message);
