using Microsoft.AspNetCore.Mvc;
using PgDataHub.Auth;
using PgDataHub.Config;
using PgDataHub.Metadata;
using System.Diagnostics;

namespace PgDataHub.Features;

[ApiController]
[Route("collections")]
public sealed class FeatureController : ControllerBase
{
    private static readonly IReadOnlyDictionary<string, string> NoReferences =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly FeatureService _featureService;
    private readonly FeatureQueryBuilder _queryBuilder;
    private readonly AuthService _auth;
    private readonly PgDataHubConfig _config;
    private readonly CollectionAccessService _access;
    private readonly MetadataService _metadata;

    public FeatureController(
        FeatureService featureService,
        FeatureQueryBuilder queryBuilder,
        AuthService auth,
        PgDataHubConfig config,
        CollectionAccessService access,
        MetadataService metadata)
    {
        _featureService = featureService;
        _queryBuilder = queryBuilder;
        _auth = auth;
        _config = config;
        _access = access;
        _metadata = metadata;
    }

    /// <summary>
    /// Enforce collection access for the caller and return a column-narrowed
    /// view of the collection. <c>collection</c> is set to null and a 403 result
    /// is returned via <c>forbidden</c> when access is denied.
    /// </summary>
    private async Task<(CollectionMetadata? collection, IActionResult? forbidden)>
        AuthorizeCollectionAsync(CollectionMetadata collection, CancellationToken ct)
    {
        if (!_config.Auth.Enabled)
            return (collection, null);

        var roles = User.RoleNames();

        if (!await _auth.CanAccessCollectionAsync(roles, collection.Schema, collection.Name, ct))
        {
            return (null, StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "Forbidden", collectionId = $"{collection.Schema}.{collection.Name}" }));
        }

        return (await _access.ApplyAsync(collection, User, ct), null);
    }

    [HttpGet("{collectionId}/items")]
    public async Task<IActionResult> GetItemsAsync(
        string collectionId,
        CancellationToken cancellationToken)
    {
        var stage = Stopwatch.StartNew();
        var collection = await _featureService.GetCollectionAsync(collectionId, cancellationToken);
        RequestTiming.Add(HttpContext, "metadata", stage.Elapsed);

        if (collection is null)
        {
            return NotFound(new { error = "Collection not found", collectionId });
        }

        stage.Restart();
        var (authorized, forbidden) = await AuthorizeCollectionAsync(collection, cancellationToken);
        RequestTiming.Add(HttpContext, "authorize", stage.Elapsed);
        if (forbidden is not null) return forbidden;
        collection = authorized!;
        var geoJson = OgcSupport.UseGeoJson(Request, collection.IsSpatial);
        Response.Headers.Append("Vary", "Accept");

        var queryDict = Request.Query.ToDictionary(kv => kv.Key, kv => (string?)kv.Value.ToString());

        stage.Restart();
        FeatureQueryParameters parameters;
        try
        {
            parameters = FeatureQueryParametersParser.Parse(queryDict);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        (ReferenceProfile Profile, string Uri) selectedProfile;
        IReadOnlyDictionary<string, string> references;
        try
        {
            selectedProfile = OgcSupport.ParseReferenceProfile(Request.Query["profile"].ToString());
            references = selectedProfile.Profile == ReferenceProfile.Key
                ? NoReferences
                : await GetVisibleReferencesAsync(collection, cancellationToken);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        FeatureQuery query;
        try
        {
            query = _queryBuilder.Build(collection, parameters, includeNext: true, plainJson: !geoJson);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { error = ex.Message });
        }
        RequestTiming.Add(HttpContext, "query_build", stage.Elapsed);

        try
        {
            stage.Restart();
            var result = await _featureService.ExecuteAsync(
                query,
                cancellationToken);
            RequestTiming.Add(HttpContext, "db", stage.Elapsed);

            await using (result)
            {
                if (collection.IsSpatial)
                    Response.Headers["Content-Crs"] = $"<{(parameters.ResponseEpsg4326AxisOrder
                        ? OgcSupport.Epsg4326 : OgcSupport.CrsUri(parameters.ResponseCrsSrid ?? 4326, OgcSupport.HasHeight(collection)))}>";
                Response.Headers.Append("Link", $"<{selectedProfile.Uri}>; rel=\"profile\"");
                await JsonWriter.WriteAsync(
                    Response,
                    result,
                    cancellationToken,
                    new FeatureWriteOptions { ForceGeoJson = geoJson, PlainJson = !geoJson, PageSize = query.PageSize, Offset = query.Offset,
                        ReferenceProfile = selectedProfile.Profile, References = references,
                        BaseUrl = OgcSupport.BaseUrl(Request),
                        Links = !geoJson ? null : next => OgcSupport.WithProfile(
                            OgcSupport.PageLinks(Request, query.PageSize, query.Offset, next,
                                format: collection.IsSpatial ? null : "geojson",
                                includeJsonAlternate: true), selectedProfile.Uri) });
            }

            return new EmptyResult();
        }
        catch (Exception ex)
            when (ex is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
    [HttpGet("{collectionId}/queryables")]
    public async Task<IActionResult> GetQueryablesAsync(
    string collectionId,
    CancellationToken cancellationToken)
    {
        OgcSupport.ValidateFormat(Request, alternativeMediaType: "application/schema+json");
        var collection = await _featureService.GetCollectionAsync(collectionId, cancellationToken);

        if (collection is null)
        {
            return NotFound(new { error = "Collection not found", collectionId });
        }

        var (authorized, forbidden) = await AuthorizeCollectionAsync(collection, cancellationToken);
        if (forbidden is not null) return forbidden;
        collection = authorized!;

        return SchemaResult(collection, OgcSchemaKind.Queryables);
    }

    [HttpGet("{collectionId}/schema")]
    public async Task<IActionResult> GetSchemaAsync(string collectionId, CancellationToken ct)
    {
        OgcSupport.ValidateFormat(Request, alternativeMediaType: "application/schema+json");
        var collection = await _featureService.GetCollectionAsync(collectionId, ct);
        if (collection is null) return NotFound(new { error = "Collection not found", collectionId });
        var (authorized, forbidden) = await AuthorizeCollectionAsync(collection, ct);
        if (forbidden is not null) return forbidden;
        collection = authorized!;

        var references = await GetVisibleReferencesAsync(collection, ct);
        return SchemaResult(collection, OgcSchemaKind.Returnables, references);
    }

    [HttpGet("{collectionId}/sortables")]
    public async Task<IActionResult> GetSortablesAsync(string collectionId, CancellationToken ct)
    {
        OgcSupport.ValidateFormat(Request, alternativeMediaType: "application/schema+json");
        var collection = await _featureService.GetCollectionAsync(collectionId, ct);
        if (collection is null) return NotFound(new { error = "Collection not found", collectionId });
        var (authorized, forbidden) = await AuthorizeCollectionAsync(collection, ct);
        if (forbidden is not null) return forbidden;
        return SchemaResult(authorized!, OgcSchemaKind.Sortables);
    }

    private JsonResult SchemaResult(CollectionMetadata collection, OgcSchemaKind kind,
        IReadOnlyDictionary<string, string>? references = null) =>
        new(SchemaSupport.Build(collection, OgcSupport.BaseUrl(Request) + Request.Path, kind, references))
            { ContentType = "application/schema+json" };

    private async Task<IReadOnlyDictionary<string, string>> GetVisibleReferencesAsync(
        CollectionMetadata collection, CancellationToken ct)
    {
        var references = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var foreignKey in await _metadata.GetForeignKeysAsync(ct))
        {
            if (!foreignKey.SourceSchema.Equals(collection.Schema, StringComparison.OrdinalIgnoreCase) ||
                !foreignKey.SourceTable.Equals(collection.Name, StringComparison.OrdinalIgnoreCase) ||
                foreignKey.SourceColumns.Length != 1 || foreignKey.TargetColumns.Length != 1 ||
                !collection.Columns.Any(column => column.Name.Equals(foreignKey.SourceColumns[0], StringComparison.OrdinalIgnoreCase))) continue;
            CollectionMetadata? target;
            try { target = await _access.GetAsync($"{foreignKey.TargetSchema}.{foreignKey.TargetTable}", User, ct); }
            catch (CollectionAccessDeniedException) { continue; }
            if (target?.PrimaryKey is null ||
                !target.PrimaryKey.Equals(foreignKey.TargetColumns[0], StringComparison.OrdinalIgnoreCase)) continue;
            references[foreignKey.SourceColumns[0]] = $"{foreignKey.TargetSchema}.{foreignKey.TargetTable}";
        }
        return references;
    }

    [HttpGet("{collectionId}/items/{id}")]
    public async Task<IActionResult> GetFeatureByIdAsync(
    string collectionId,
    string id,
    CancellationToken ct)
    {
        var collection = await _featureService.GetCollectionAsync(collectionId, ct);

        if (collection is null)
        {
            return NotFound(new
            {
                error = "Collection not found",
                collectionId
            });
        }

        var (authorized, forbidden) = await AuthorizeCollectionAsync(collection, ct);
        if (forbidden is not null) return forbidden;
        collection = authorized!;
        var geoJson = OgcSupport.UseGeoJson(Request, collection.IsSpatial);
        Response.Headers.Append("Vary", "Accept");

        FeatureResult result;
        (ReferenceProfile Profile, string Uri) selectedProfile;
        IReadOnlyDictionary<string, string> references;
        try
        {
            var queryDict = Request.Query.ToDictionary(kv => kv.Key, kv => (string?)kv.Value.ToString());
            var parameters = FeatureQueryParametersParser.Parse(queryDict);
            var srid = parameters.ResponseCrsSrid ?? 4326;
            var crs = Request.Query["crs"];
            OgcSupport.ValidateCrs(collection, srid, null);
            OgcSupport.ValidateCrsReference(collection, crs.ToString(), "crs");
            if (string.IsNullOrEmpty(collection.PrimaryKey))
                throw new InvalidOperationException("The collection does not have a visible single-column feature identifier.");
            var epsgAxisOrder = OgcSupport.UsesEpsg4326AxisOrder(crs.ToString());
            selectedProfile = OgcSupport.ParseReferenceProfile(Request.Query["profile"].ToString());
            references = selectedProfile.Profile == ReferenceProfile.Key
                ? NoReferences
                : await GetVisibleReferencesAsync(collection, ct);
            result = await _featureService.ExecuteAsync(_queryBuilder.BuildFeatureById(
                collection, id, srid, epsgAxisOrder, parameters.Select, parameters.Precision, plainJson: !geoJson), ct);
            if (collection.IsSpatial) Response.Headers["Content-Crs"] = $"<{(epsgAxisOrder ? OgcSupport.Epsg4326 : OgcSupport.CrsUri(srid, OgcSupport.HasHeight(collection)))}>";
            Response.Headers.Append("Link", $"<{selectedProfile.Uri}>; rel=\"profile\"");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { error = ex.Message });
        }

        await using (result)
        {
            if (!result.Reader.HasRows)
            {
                return NotFound(new
                {
                    error = "Feature not found",
                    id
                });
            }

            await JsonWriter.WriteAsync(
                Response,
                result,
                ct, new FeatureWriteOptions { SingleFeature = true, PlainJson = !geoJson,
                    ReferenceProfile = selectedProfile.Profile, References = references,
                    BaseUrl = OgcSupport.BaseUrl(Request),
                    Links = _ => OgcSupport.WithProfile(
                        OgcSupport.PageLinks(Request, null, 0, false,
                            format: collection.IsSpatial ? null : "geojson", includeJsonAlternate: true), selectedProfile.Uri) });
        }

        return new EmptyResult();
    }
}
