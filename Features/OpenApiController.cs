using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;
using PgDataHub.Auth;
using PgDataHub.Config;
using PgDataHub.Metadata;
using Swashbuckle.AspNetCore.Swagger;

namespace PgDataHub.Features;

[ApiController, AllowAnonymous]
public sealed class OpenApiController(ISwaggerProvider swagger, CollectionAccessService access,
    PgDataHubConfig config, AdminSessionService sessions, MetadataService metadata, AuthService auth) : ControllerBase
{
    [HttpGet("/api")]
    [HttpGet("/openapi.json")]
    [HttpGet("/swagger/v1/swagger.json")]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        OgcSupport.ValidateFormat(Request, alternativeMediaType: "application/vnd.oai.openapi+json");
        var principal = User;
        if (config.Auth.Enabled && User.Identity?.IsAuthenticated != true)
        {
            if (!sessions.Validate(HttpContext, requireCsrf: false)) return Unauthorized();
            principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(AuthClaims.Role, config.Auth.AdminRole)],
                "AdminSession", ClaimTypes.Name, AuthClaims.Role));
        }
        Response.Headers.CacheControl = "private, no-store";
        var document = JsonNode.Parse(await swagger.GetSwagger("v1").SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_0, ct))!.AsObject();
        document["servers"] = Node(new[] { new { url = OgcSupport.BaseUrl(Request) } });
        document["info"] = Node(new { title = "PgDataHub", version = "1.0", description = "OGC API Features, authorized collections and spatial analysis. Row policies apply to collection and analysis queries, but are not injected into PostgreSQL function execution." });
        var components = document["components"]!.AsObject();
        var schemas = components["schemas"]!.AsObject();
        var paths = document["paths"]!.AsObject();
        var mutationPaths = paths.DeepClone().AsObject();
        components["securitySchemes"] = Node(new {
            ApiKey = new { type = "apiKey", name = config.Auth.ApiKey.Header, @in = "header" },
            Bearer = new { type = "http", scheme = "bearer", bearerFormat = "JWT" } });
        if (config.Auth.Enabled) document["security"] = Node(new object[] { new { ApiKey = Array.Empty<string>() }, new { Bearer = Array.Empty<string>() } });

        // The standard paths must describe query parameters even when no collection
        // specific OpenAPI path is selected by a client or by the OGC ETS.
        schemas["OgcGenericFeature"] = Node(new { type = "object", required = new[] { "type", "geometry", "properties" },
            properties = new Dictionary<string, object> {
                ["type"] = new { type = "string", @enum = new[] { "Feature" } },
                ["geometry"] = new { type = "object", nullable = true, additionalProperties = true },
                ["properties"] = new { type = "object", additionalProperties = true } } });
        schemas["OgcGenericPage"] = Node(new { type = "object", required = new[] { "type", "features", "links" },
            properties = new Dictionary<string, object> {
                ["type"] = new { type = "string", @enum = new[] { "FeatureCollection" } },
                ["features"] = new { type = "array", items = new Dictionary<string, string> { ["$ref"] = "#/components/schemas/OgcGenericFeature" } },
                ["links"] = new { type = "array", items = new { type = "object", additionalProperties = true } } } });
        var genericCollection = new CollectionMetadata { IsSpatial = true, GeometryColumn = "geometry", Srid = 4326 };
        var genericParameters = Parameters(genericCollection, config);
        genericParameters.Insert(0, Node(new { name = "collectionId", @in = "path", required = true,
            schema = new { type = "string" } }));
        paths["/collections/{collectionId}/items"] = new JsonObject {
            ["get"] = Operation("Features", genericParameters, "OgcGenericPage") };
        paths["/collections/{collectionId}/items/{id}"] = new JsonObject {
            ["get"] = Operation("Feature", Node(new object[] {
                new { name = "collectionId", @in = "path", required = true, schema = new { type = "string" } },
                new { name = "id", @in = "path", required = true, schema = new { type = "string" } },
                new { name = "crs", @in = "query", required = false, schema = new { type = "string" } },
                PropertyParameter(null), ProfileParameter(), FormatParameter()
            })!.AsArray(), "OgcGenericFeature") };
        AddPlainRows(paths["/collections/{collectionId}/items"]!["get"]!.AsObject(), list: true);
        AddPlainRows(paths["/collections/{collectionId}/items/{id}"]!["get"]!.AsObject(), list: false);

        foreach (var route in new[] { "/collections/{collectionId}/items", "/collections/{collectionId}/items/{id}" })
        foreach (var verb in new[] { "post", "patch", "delete" })
        {
            if (mutationPaths[route]?[verb] is not JsonObject source) continue;
            var operation = source.DeepClone().AsObject();
            var args = operation["parameters"] as JsonArray ?? new JsonArray();
            operation["parameters"] = args;
            args.Add(Node(new { name = "Prefer", @in = "header", required = false, schema = new { type = "string" },
                description = "return=minimal or return=representation; POST also accepts resolution=merge-duplicates (requires insert and update grants on a writing role)." }));
            if (verb == "post") args.Add(Node(new { name = "on_conflict", @in = "query", required = false, schema = new { type = "string" },
                description = "Comma-separated visible columns identifying a unique constraint; defaults to the primary key. Requires resolution=merge-duplicates." }));
            else if (route.EndsWith("/{id}")) args.Add(Node(new { name = "If-Match", @in = "header", required = false, schema = new { type = "string" },
                description = "Exact quoted ETag obtained from GET items/{id}/version. A stale token returns 412 without changing data." }));
            else
            {
                args.Add(Node(new { name = "filter", @in = "query", required = false, schema = new { type = "string" }, description = "CQL2 filter. At least one property/BBOX/datetime/CQL filter is mandatory. All matching rows are changed atomically, up to min(1000, feature.maxLimit-1); exceeding the limit returns 400 and changes nothing." }));
                args.Add(Node(new { name = "filter-lang", @in = "query", required = false, schema = new { type = "string", @enum = new[] { "cql2-text", "cql2-json" } } }));
            }
            operation["responses"] = Node(new Dictionary<string, object> {
                ["200"] = new { description = "Authorized row representations" }, ["201"] = new { description = "Insert/upsert committed" },
                ["204"] = new { description = "Update/delete committed; X-Affected-Rows contains the count" },
                ["400"] = new { description = "Invalid body, filter, version syntax, conflict target or excessive bulk size" },
                ["401"] = new { description = "Authentication required" }, ["403"] = new { description = "Write grant or row policy denied" },
                ["404"] = new { description = "Row absent or not visible" }, ["409"] = new { description = "Constraint or lock conflict; transaction rolled back" },
                ["412"] = new { description = "Stale row version; transaction rolled back" }, ["504"] = new { description = "Statement timed out" } });
            paths[route]![verb] = operation;
        }

        foreach (var collection in await access.ListAsync(principal, ct))
        {
            var id = $"{collection.Schema}.{collection.Name}";
            var path = "/collections/" + Uri.EscapeDataString(id);
            var key = "Collection_" + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(id));
            var properties = new JsonObject();
            foreach (var column in collection.Columns.Where(c => c.Name != collection.GeometryColumn))
                properties[column.Name] = ColumnSchema(column);
            schemas[key + "Properties"] = new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
            schemas[key + "Feature"] = Node(new {
                type = "object", required = new[] { "type", "geometry", "properties" },
                properties = new Dictionary<string, object> {
                    ["type"] = new { type = "string", @enum = new[] { "Feature" } },
                    ["id"] = new { oneOf = new object[] { new { type = "string" }, new { type = "integer" } } },
                    ["geometry"] = new { type = "object", nullable = true, additionalProperties = true },
                    ["properties"] = new Dictionary<string, string> { ["$ref"] = "#/components/schemas/" + key + "Properties" },
                    ["links"] = new { type = "array", items = new { type = "object", additionalProperties = true } } } });
            schemas[key + "Page"] = Node(new {
                type = "object", required = new[] { "type", "features", "numberReturned", "links" },
                properties = new Dictionary<string, object> {
                    ["type"] = new { type = "string", @enum = new[] { "FeatureCollection" } },
                    ["features"] = new { type = "array", items = new Dictionary<string, string> { ["$ref"] = "#/components/schemas/" + key + "Feature" } },
                    ["numberReturned"] = new { type = "integer", minimum = 0 },
                    ["numberMatched"] = new { type = "integer", minimum = 0 },
                    ["links"] = new { type = "array", items = new { type = "object", additionalProperties = true } } } });
            var parameters = Parameters(collection, config);
            paths[path + "/items"] = new JsonObject { ["get"] = Operation("Items " + id, parameters, key + "Page") };
            AddPlainRows(paths[path + "/items"]!["get"]!.AsObject(), list: true);
            paths[path] = new JsonObject { ["get"] = Operation("Collection " + id, new JsonArray(), null) };
            paths[path + "/queryables"] = new JsonObject { ["get"] = Operation("Queryables " + id, new JsonArray(), null, "application/schema+json") };
            paths[path + "/schema"] = new JsonObject { ["get"] = Operation("Schema " + id, new JsonArray(), null, "application/schema+json") };
            paths[path + "/sortables"] = new JsonObject { ["get"] = Operation("Sortables " + id, new JsonArray(), null, "application/schema+json") };
            paths[path + "/extent"] = new JsonObject { ["get"] = Operation("Extent " + id, new JsonArray(), null) };
            var aggregateParameters = parameters.DeepClone().AsArray();
            aggregateParameters.Add(Node(new { name = "groupby", @in = "query", required = false, schema = new { type = "string" } }));
            aggregateParameters.Add(Node(new { name = "aggregate", @in = "query", required = true, schema = new { type = "string", @enum = new[] { "count", "sum", "avg", "min", "max", "union", "extent" } } }));
            aggregateParameters.Add(Node(new { name = "value", @in = "query", required = false, schema = new { type = "string" } }));
            paths[path + "/aggregate"] = new JsonObject { ["get"] = Operation("Aggregate " + id, aggregateParameters, null) };
            if (collection.PrimaryKey is not null)
            {
                paths[path + "/items/{id}"] = new JsonObject { ["get"] = Operation("Feature " + id,
                    Node(new object[] { new { name = "id", @in = "path", required = true, schema = new { type = "string" } },
                        new { name = "crs", @in = "query", required = false, schema = new { type = "string" } },
                        new { name = "f", @in = "query", required = false, schema = new { type = "string", @enum = new[] { "json", "geojson" } } },
                        PropertyParameter(collection.Columns.Select(column => column.Name).ToArray()), ProfileParameter() })!.AsArray(), key + "Feature") };
                AddPlainRows(paths[path + "/items/{id}"]!["get"]!.AsObject(), list: false);
            }
            if (collection.IsSpatial)
            {
                var analysisProperties = properties.DeepClone().AsObject();
                analysisProperties["analysisValue"] = Node(new { oneOf = new object[] { new { type = "number" }, new { type = "boolean" } }, nullable = true });
                schemas[key + "AnalysisProperties"] = new JsonObject { ["type"] = "object", ["properties"] = analysisProperties, ["additionalProperties"] = false };
                var analysisFeature = schemas[key + "Feature"]!.DeepClone().AsObject();
                analysisFeature["properties"]!["properties"]!["$ref"] = "#/components/schemas/" + key + "AnalysisProperties";
                schemas[key + "AnalysisFeature"] = analysisFeature;
                var analysisPage = schemas[key + "Page"]!.DeepClone().AsObject();
                analysisPage["required"] = Node(new[] { "type", "features", "numberReturned" });
                analysisPage["properties"]!["features"]!["items"]!["$ref"] = "#/components/schemas/" + key + "AnalysisFeature";
                schemas[key + "AnalysisPage"] = analysisPage;
                foreach (var operation in SpatialAnalysis.Operations)
                {
                    var definition = Operation(operation.Name + " " + id, parameters.DeepClone().AsArray(), key + "AnalysisPage");
                    definition["description"] = operation.Description;
                    definition["requestBody"] = Node(new { required = true, content = new Dictionary<string, object> {
                        ["application/json"] = new { schema = new Dictionary<string, string> { ["$ref"] = "#/components/schemas/SpatialAnalysisRequest" } } } });
                    paths[path + "/analysis/" + operation.Name] = new JsonObject { ["post"] = definition };
                }
            }
        }
        foreach (var function in await metadata.GetFunctionsAsync(ct))
        {
            if (config.Auth.Enabled && !await auth.CanAccessFunctionAsync(principal.RoleNames(), function.Schema, function.Name, ct)) continue;
            var path = "/functions/" + function.Oid;
            paths[path] = new JsonObject { ["get"] = Operation("Metadata " + function.Signature, new JsonArray(), null) };
            if (function.IsVolatile && (!config.Auth.Enabled ||
                !await auth.CanExecuteVolatileFunctionAsync(principal.RoleNames(), function.Schema, function.Name, ct))) continue;
            var parameters = new JsonArray();
            foreach (var parameter in function.Parameters)
                parameters.Add(Node(new { name = parameter.Name, @in = "query", required = !parameter.HasDefault,
                    schema = ColumnSchema(new() { Name = parameter.Name, Type = parameter.Type }) }));
            var execution = Operation("Execute " + function.Signature, parameters, null);
            if (function.ReturnType == FunctionReturnType.Rowset)
            {
                if (!function.Parameters.Any(p => p.Name.Equals("f", StringComparison.OrdinalIgnoreCase)))
                    parameters.Add(Node(FormatParameter()));
                execution["responses"]!["200"]!["content"]!["application/geo+json"] =
                    Node(new { schema = new Dictionary<string, string> { ["$ref"] = "#/components/schemas/OgcGenericPage" } });
                AddPlainRows(execution, list: true);
            }
            execution["tags"] = Node(new[] { "Functions" });
            execution["description"] = "Security warning: collection row rules are not applied inside PostgreSQL functions. Grant function permission only when the function enforces its own tenant/row isolation or is safe for every permitted caller.";
            paths[path + "/items"] = new JsonObject { [function.IsVolatile ? "post" : "get"] = execution };
        }
        return new JsonResult(document) { ContentType = "application/vnd.oai.openapi+json;version=3.0" };
    }

    private static JsonObject Operation(string title, JsonArray parameters, string? schema, string? responseMediaType = null)
    {
        var media = responseMediaType ?? (schema is null ? "application/json" : "application/geo+json");
        return new JsonObject {
            ["summary"] = title, ["tags"] = Node(new[] { "Collections" }), ["parameters"] = parameters,
            ["responses"] = Node(new Dictionary<string, object> {
                ["200"] = new { description = "Successful response", content = new Dictionary<string, object> {
                    [media] = new { schema = schema is null ? new Dictionary<string, string> { ["type"] = "object" } :
                        new Dictionary<string, string> { ["$ref"] = "#/components/schemas/" + schema } } } },
                ["400"] = new { description = "Invalid query or analysis parameters" },
                ["401"] = new { description = "Authentication required" },
                ["403"] = new { description = "Access denied" },
                ["404"] = new { description = "Collection or authorized feature not found" },
                ["406"] = new { description = "Unsupported representation" },
                ["429"] = new { description = "Request limit exceeded" } }) };
    }

    private static object FormatParameter() => new { name = "f", @in = "query", required = false,
        schema = new { type = "string", @enum = new[] { "json", "geojson" } } };

    private static void AddPlainRows(JsonObject operation, bool list)
    {
        var row = new { type = "object", additionalProperties = true };
        operation["responses"]!["200"]!["content"]!["application/json"] =
            Node(new { schema = list ? (object)new { type = "array", items = row } : row });
    }

    private static JsonArray Parameters(CollectionMetadata collection, PgDataHubConfig config)
    {
        var parameters = new JsonArray();
        void Add(string name, object schema, string description) => parameters.Add(Node(new { name, @in = "query", required = false, schema, description, style = "form", explode = false }));
        Add("limit", new { type = "integer", minimum = 0, maximum = config.Feature.MaxLimit, @default = config.Feature.DefaultLimit }, "Page size; next links preserve all filters.");
        Add("precision", new { type = "integer", minimum = 0, maximum = 15, @default = 9 }, "GeoJSON coordinate decimal places.");
        Add("offset", new { type = "integer", minimum = 0 }, "Rows to skip after authorization and filtering.");
        Add("f", new { type = "string", @enum = new[] { "json", "geojson" } }, "Response representation.");
        parameters.Add(Node(PropertyParameter(collection.Columns.Select(column => column.Name).ToArray())));
        parameters.Add(Node(ProfileParameter()));
        Add("sortby", new { type = "string" }, "OGC comma-separated properties; prefix - for descending (legacy alias: orderby).");
        Add("count", new { type = "boolean", @default = false }, "Include authorized numberMatched; may scan all matching rows.");
        Add("distinct", new { type = "boolean", @default = false }, "Deduplicate projected values.");
        Add("datetime", new { type = "string" }, "RFC3339 instant or start/end interval; first visible date/timestamp property is used. Missing temporal values match.");
        Add("filter", new { type = "string" }, "CQL2 Text or JSON filter expression.");
        Add("filter-lang", new { type = "string", @enum = new[] { "cql2-text", "cql2-json" }, @default = "cql2-text" }, "Encoding of filter.");
        Add("filter-crs", new { type = "string", format = "uri-reference", @default = OgcSupport.Crs84 }, "CRS of CQL2 spatial literals; defaults to CRS84.");
        Add("search", new { type = "string", minLength = 1, maxLength = 4096 }, "Full-text query parsed with PostgreSQL websearch_to_tsquery. Requires exactly one of search_column or search_fields.");
        Add("search_column", new { type = "string", @enum = collection.Columns.Where(c => c.Type.Equals("tsvector", StringComparison.OrdinalIgnoreCase)).Select(c => c.Name).ToArray() }, "Visible prepared tsvector column. Existing GIN indexes can be used; hidden or unverifiable source columns are rejected.");
        Add("search_fields", new { type = "string" }, "Comma-separated visible text columns used to build a tsvector at query time.");
        Add("search_language", new { type = "string", @default = "simple" }, "PostgreSQL text search configuration, for example simple, english, or turkish.");
        if (collection.IsSpatial)
        {
            Add("bbox", new { type = "array", minItems = 4, maxItems = 6, items = new { type = "number" }, oneOf = new[] {
                new { minItems = 4, maxItems = 4 }, new { minItems = 6, maxItems = 6 } } }, "4/6-value bounding box; CRS84/CRS84h by default. Antimeridian wrapping is supported.");
            Add("bbox-crs", new { type = "string" }, "Bounding box CRS URI or EPSG code.");
            Add("crs", new { type = "string", @default = OgcSupport.CrsUri(4326, OgcSupport.HasHeight(collection)) }, "Output CRS; defaults to longitude/latitude WGS84.");
        }
        foreach (var column in collection.Columns.Where(c => c.Name != collection.GeometryColumn &&
                     !ReservedQueryKeys.Names.Contains(c.Name) && IsSimpleQueryable(c)))
            Add(column.Name, ColumnSchema(column), "Property filter; comparison operators and value lists are supported.");
        return parameters;
    }

    private static object PropertyParameter(string[]? names) => new {
        name = "properties", @in = "query", required = false, style = "form", explode = false,
        schema = names is null ? (object)new { type = "array", items = (object)new { type = "string" } } :
            new { type = "array", items = (object)new { type = "string", @enum = names } },
        description = "Comma-separated returnable properties. Unknown or unauthorized names return 400 (legacy alias: select)."
    };

    private static object ProfileParameter() => new {
        name = "profile", @in = "query", required = false, style = "form", explode = false,
        schema = new { type = "array", items = new { type = "string", @enum = new[] {
            "rel-as-key", "rel-as-uri", "rel-as-link" } }, @default = new[] { "rel-as-key" } },
        description = "Reference representation profile. Full OGC profile URIs are also accepted."
    };

    private static bool IsSimpleQueryable(ColumnMetadata column)
    {
        var type = column.Type.ToLowerInvariant();
        return !type.EndsWith("[]", StringComparison.Ordinal) && type is not "json" and not "jsonb" &&
            !type.StartsWith("geometry", StringComparison.Ordinal) && !type.StartsWith("geography", StringComparison.Ordinal);
    }

    internal static JsonObject ColumnSchema(ColumnMetadata column)
    {
        var type = column.Type.ToLowerInvariant();
        if (type is "json" or "jsonb") return new JsonObject();
        if (type.EndsWith("[]", StringComparison.Ordinal)) return new JsonObject { ["type"] = "array",
            ["items"] = ColumnSchema(new() { Type = type[..^2] }), ["nullable"] = column.Nullable };
        var schema = new JsonObject { ["type"] = type is "smallint" or "integer" or "bigint" or "smallserial" or "serial" or "bigserial" ? "integer" : type == "boolean" ? "boolean" :
            type.StartsWith("numeric") || type.StartsWith("decimal") || type is "real" or "double precision" ? "number" : "string",
            ["nullable"] = column.Nullable };
        if (type.Contains("timestamp")) schema["format"] = "date-time";
        else if (type == "date") schema["format"] = "date";
        else if (type is "time" or "time without time zone") schema["format"] = "time";
        else if (type == "uuid") schema["format"] = "uuid";
        else if (type is "inet" or "cidr") schema["format"] = "ip";
        else if (type == "bytea") schema["format"] = "byte";
        else if (type.StartsWith("interval")) schema["format"] = "duration";
        return schema;
    }

    private static JsonNode? Node<T>(T value) => JsonSerializer.SerializeToNode(value);
}
