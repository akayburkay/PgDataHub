using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PgDataHub.Auth;
using PgDataHub.Metadata;
using PgDataHub.Config;
using Npgsql;

namespace PgDataHub.Features;

[ApiController]
public sealed class OgcController(CollectionAccessService access) : ControllerBase
{
    [AllowAnonymous]
    [HttpGet("/")]
    public IActionResult Landing()
    {
        OgcSupport.ValidateFormat(Request);
        return Ok(new { title = "PgDataHub", description = "OGC API – Features and PostgreSQL spatial analysis",
            links = new[] {
                OgcSupport.Link(Request, "/", "self"),
                OgcSupport.Link(Request, "/conformance", "conformance"),
                OgcSupport.Link(Request, "/collections", "data"),
                OgcSupport.Link(Request, "/api", "service-desc", "application/vnd.oai.openapi+json;version=3.0"),
                OgcSupport.Link(Request, "/swagger/index.html", "service-doc", "text/html") } });
    }

    [AllowAnonymous]
    [HttpGet("/conformance")]
    public IActionResult Conformance()
    {
        OgcSupport.ValidateFormat(Request);
        return Ok(new { conformsTo = new[] {
            "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/core",
            "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/geojson",
            "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/oas30",
            "http://www.opengis.net/spec/ogcapi-features-2/1.0/conf/crs",
            "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/queryables",
            "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/queryables-query-parameters",
            "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/filter",
            "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/features-filter",
            "http://www.opengis.net/spec/cql2/1.0/conf/basic-cql2",
            "http://www.opengis.net/spec/cql2/1.0/conf/advanced-comparison-operators",
            "http://www.opengis.net/spec/cql2/1.0/conf/basic-spatial-functions",
            "http://www.opengis.net/spec/cql2/1.0/conf/basic-spatial-functions-plus",
            "http://www.opengis.net/spec/cql2/1.0/conf/spatial-functions",
            "http://www.opengis.net/spec/cql2/1.0/conf/temporal-functions",
            "http://www.opengis.net/spec/cql2/1.0/conf/array-functions",
            "http://www.opengis.net/spec/cql2/1.0/conf/property-property",
            "http://www.opengis.net/spec/cql2/1.0/conf/arithmetic",
            "http://www.opengis.net/spec/cql2/1.0/conf/cql2-text",
            "http://www.opengis.net/spec/cql2/1.0/conf/cql2-json",
            "http://www.opengis.net/spec/ogcapi-common-3/1.0/conf/schemas",
            "http://www.opengis.net/spec/ogcapi-common-3/1.0/conf/advanced-property-roles",
            "http://www.opengis.net/spec/ogcapi-common-3/1.0/conf/references",
            "http://www.opengis.net/spec/ogcapi-common-3/1.0/conf/returnables-and-receivables",
            "http://www.opengis.net/spec/ogcapi-common-3/1.0/conf/queryables",
            "http://www.opengis.net/spec/ogcapi-common-3/1.0/conf/sortables",
            "http://www.opengis.net/spec/ogcapi-common-3/1.0/conf/profile-parameter",
            "http://www.opengis.net/spec/ogcapi-common-3/1.0/conf/profile-references",
            "http://www.opengis.net/spec/ogcapi-features-6/1.0/conf/properties",
            "http://www.opengis.net/spec/ogcapi-features-6/1.0/conf/properties-features" } });
    }

    [HttpGet("/collections")]
    public async Task<IActionResult> Collections(CancellationToken ct)
    {
        OgcSupport.ValidateFormat(Request);
        var descriptions = new List<object>();
        var hasSpatialExtent = false;
        foreach (var collection in await access.ListAsync(User, ct))
        {
            var bounds = await GetExtentBoundsAsync(collection, ct);
            hasSpatialExtent |= bounds is not null;
            descriptions.Add(Describe(collection, Request, bounds));
        }
        if (hasSpatialExtent)
            Response.Headers["Content-Crs"] = $"<{OgcSupport.Crs84}>";
        return Ok(new { links = new[] { OgcSupport.Link(Request, "/collections", "self") },
            collections = descriptions });
    }

    [HttpGet("/collections/{collectionId}")]
    public async Task<IActionResult> Collection(string collectionId, CancellationToken ct)
    {
        OgcSupport.ValidateFormat(Request);
        var collection = await access.GetAsync(collectionId, User, ct);
        if (collection is null) return NotFound();
        var bounds = await GetExtentBoundsAsync(collection, ct);
        if (bounds is not null) Response.Headers["Content-Crs"] = $"<{OgcSupport.Crs84}>";
        return Ok(Describe(collection, Request, bounds));
    }

    internal static object Describe(CollectionMetadata collection, HttpRequest request, double[]? bbox = null)
    {
        var id = $"{collection.Schema}.{collection.Name}";
        var path = "/collections/" + Uri.EscapeDataString(id);
        var description = new Dictionary<string, object?> {
            ["id"] = id, ["title"] = id, ["description"] = collection.Type,
            ["itemType"] = "feature", ["crs"] = OgcSupport.SupportedCrs(collection),
            ["links"] = new[] { OgcSupport.Link(request, path, "self"),
                OgcSupport.Link(request, path + "/items" + (collection.IsSpatial ? "" : "?f=geojson"), "items", "application/geo+json"),
                OgcSupport.Link(request, path + "/schema", "http://www.opengis.net/def/rel/ogc/1.0/schema", "application/schema+json"),
                OgcSupport.Link(request, path + "/queryables", "http://www.opengis.net/def/rel/ogc/1.0/queryables", "application/schema+json"),
                OgcSupport.Link(request, path + "/sortables", "http://www.opengis.net/def/rel/ogc/1.0/sortables", "application/schema+json"),
                OgcSupport.Link(request, path + "/extent", "extent") } };
        if (collection.IsSpatial && collection.Srid is > 0)
            description["storageCrs"] = collection.Srid == 4326 && OgcSupport.HasHeight(collection)
                ? OgcSupport.Crs84h : $"http://www.opengis.net/def/crs/EPSG/0/{collection.Srid}";
        if (bbox is not null)
        {
            // CITE and clients commonly round extent coordinates before reusing
            // them as bbox. Keep the published box conservatively enclosing data.
            const double padding = 0.000001;
            var envelope = new[] { Math.Max(-180, bbox[0] - padding), Math.Max(-90, bbox[1] - padding),
                Math.Min(180, bbox[2] + padding), Math.Min(90, bbox[3] + padding) };
            description["extent"] = new { spatial = new { bbox = new[] { envelope }, crs = OgcSupport.Crs84 } };
        }
        return description;
    }

    [HttpGet("/collections/{collectionId}/extent")]
    public async Task<IActionResult> Extent(string collectionId, CancellationToken ct)
    {
        var collection = await access.GetAsync(collectionId, User, ct);
        if (collection is null) return NotFound();
        if (!collection.IsSpatial || collection.GeometryColumn is null) return BadRequest(new { error = "Collection is not spatial." });
        if (collection.RowFilters is not null)
            return StatusCode(403, new { error = "Extent is unavailable for row-restricted collections." });
        var bbox = await GetExtentBoundsAsync(collection, ct);
        Response.Headers["Content-Crs"] = $"<{OgcSupport.Crs84}>";
        return Ok(new { bbox, crs = OgcSupport.Crs84 });
    }

    private static async Task<double[]?> GetExtentBoundsAsync(CollectionMetadata collection, CancellationToken ct)
    {
        if (!collection.IsSpatial || collection.GeometryColumn is null || collection.RowFilters is not null)
            return null;
        static string Q(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
        var geom = $"t.{Q(collection.GeometryColumn)}";
        if (collection.IsGeography) geom = $"({geom})::geometry";
        if (collection.Srid is not 4326) geom = $"ST_Transform({geom},4326)";
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand(
            $"select ST_XMin(box),ST_YMin(box),ST_XMax(box),ST_YMax(box) from (select ST_Extent({geom})::box2d box from {Q(collection.Schema)}.{Q(collection.Name)} t) e", connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        if (reader.IsDBNull(0)) return null;
        return [reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3)];
    }
}
