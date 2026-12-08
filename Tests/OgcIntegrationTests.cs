using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PgDataHub.Auth;
using PgDataHub.Config;
using PgDataHub.Features;
using PgDataHub.Metadata;

namespace PgDataHub.Tests;

public sealed class OgcIntegrationTests
{
    [Fact]
    public async Task Collection_representations_use_authorized_metadata_for_tables_views_and_functions()
    {
        await using var fixture = await Fixture.Create();
        var schema = fixture.Schema;
        var table = schema + ".records";
        var view = schema + ".record_view";
        await fixture.Sql($"""
            create table {table}(id integer primary key, name text, label text);
            insert into {table} values (1,'one',null),(2,'two','visible');
            create view {view} as select * from {table};
            create function {schema}.read_records() returns setof {table} stable language sql as
              'select * from {table}';
            create function {schema}.read_shapes() returns setof {fixture.Id} stable language sql as
              'select * from {fixture.Id}';
            """);
        using var client = fixture.Client();
        var url = $"/collections/{table}/items";
        using var response = await client.GetAsync(url + "?limit=1&count=true&sortby=id");
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("Accept", response.Headers.Vary);
        Assert.Equal("2", response.Headers.GetValues("X-Total-Count").Single());
        Assert.Equal("1", response.Headers.GetValues("X-Page-Limit").Single());
        Assert.Equal("0", response.Headers.GetValues("X-Page-Offset").Single());
        using var rows = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var row = Assert.Single(rows.RootElement.EnumerateArray());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("label").ValueKind);
        Assert.False(row.TryGetProperty("geometry", out _));
        using var single = JsonDocument.Parse(await client.GetStringAsync(url + "/1?select=name"));
        Assert.Equal("one", single.RootElement.GetProperty("name").GetString());
        using var viewRows = JsonDocument.Parse(await client.GetStringAsync($"/collections/{view}/items"));
        Assert.Equal(JsonValueKind.Array, viewRows.RootElement.ValueKind);

        using var geoJsonRequest = new HttpRequestMessage(HttpMethod.Get, url);
        geoJsonRequest.Headers.Accept.ParseAdd("application/json;q=0.2, application/geo+json;q=0.9");
        using var geoJsonResponse = await client.SendAsync(geoJsonRequest);
        using var geoJson = JsonDocument.Parse(await geoJsonResponse.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, geoJson.RootElement.GetProperty("features")[0].GetProperty("geometry").ValueKind);

        var spatial = $"/collections/{fixture.Id}/items";
        using var spatialRows = JsonDocument.Parse(await client.GetStringAsync(spatial + "?f=json&crs=3857&precision=2"));
        Assert.Equal("Polygon", spatialRows.RootElement[0].GetProperty("geom").GetProperty("type").GetString());
        Assert.False(spatialRows.RootElement[0].TryGetProperty("tenant_id", out _));
        using var excluded = JsonDocument.Parse(await client.GetStringAsync(spatial + "?select=id"));
        Assert.Equal("FeatureCollection", excluded.RootElement.GetProperty("type").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(spatial + "/3?f=json")).StatusCode);

        var function = $"/functions/{schema}.read_records/items";
        using var functionResponse = await client.GetAsync(function + "?limit=1");
        Assert.Equal("1", functionResponse.Headers.GetValues("X-Page-Limit").Single());
        Assert.Equal("0", functionResponse.Headers.GetValues("X-Page-Offset").Single());
        using var functionRows = JsonDocument.Parse(await functionResponse.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Array, functionRows.RootElement.ValueKind);
        using var functionGeo = JsonDocument.Parse(await client.GetStringAsync(function + "?f=geojson"));
        Assert.Equal(JsonValueKind.Null, functionGeo.RootElement.GetProperty("features")[0].GetProperty("geometry").ValueKind);
        using var functionSpatial = JsonDocument.Parse(await client.GetStringAsync($"/functions/{schema}.read_shapes/items"));
        Assert.Equal("FeatureCollection", functionSpatial.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Plain_json_pagination_exposes_headers_without_trailers_for_streamed_pages()
    {
        await using var fixture = await Fixture.Create();
        var table = fixture.Schema + ".records";
        await fixture.Sql($"""
            create table {table}(id integer primary key, label text);
            insert into {table} select n, repeat('x',5000) from generate_series(1,21) n;
            """);
        using var client = fixture.Client();
        fixture.Api.Factory.Services.GetRequiredService<PgDataHubConfig>().Feature.MaxLimit = 20;
        client.DefaultRequestHeaders.Add("Origin", "https://example.test");
        var url = $"/collections/{table}/items?sortby=id&limit=100";
        using var first = await client.GetAsync(url + "&offset=0&count=true", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("20", first.Headers.GetValues("X-Page-Limit").Single());
        Assert.Equal("0", first.Headers.GetValues("X-Page-Offset").Single());
        Assert.Equal("21", first.Headers.GetValues("X-Total-Count").Single());
        var exposed = string.Join(",", first.Headers.GetValues("Access-Control-Expose-Headers"))
            .Split(',', StringSplitOptions.TrimEntries);
        foreach (var name in new[] { "X-Page-Limit", "X-Page-Offset", "X-Total-Count" })
            Assert.Contains(name, exposed, StringComparer.OrdinalIgnoreCase);
        using var page = await JsonDocument.ParseAsync(await first.Content.ReadAsStreamAsync());
        Assert.Equal(20, page.RootElement.GetArrayLength());
        Assert.False(first.Headers.Contains("Trailer"));
        Assert.Empty(first.TrailingHeaders);

        using var last = await client.GetAsync(url + "&offset=20");
        Assert.Equal("20", last.Headers.GetValues("X-Page-Offset").Single());
        Assert.False(last.Headers.Contains("X-Total-Count"));
        using var lastPage = JsonDocument.Parse(await last.Content.ReadAsStringAsync());
        Assert.Equal(21, Assert.Single(lastPage.RootElement.EnumerateArray()).GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task Full_text_search_uses_gin_and_preserves_authorization_filters_and_paging()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Sql($$"""
            alter table {{fixture.Id}}
              add column description varchar(200),
              add column fts tsvector generated always as
                (to_tsvector('simple'::regconfig, coalesce(label, '') || ' ' || coalesce(description, ''))) stored;
            update {{fixture.Id}} set description = case id when 1 then 'Ankara merkez' when 2 then 'Ankara kuzey' else 'Ankara gizli' end;
            create index features_fts_gin on {{fixture.Id}} using gin(fts);
            """);

        using var client = fixture.Client();
        using var prepared = await client.GetAsync(
            $"/collections/{fixture.Id}/items?search=Alpha&search_column=fts&count=true&limit=1");
        Assert.True(prepared.IsSuccessStatusCode, await prepared.Content.ReadAsStringAsync());
        using var preparedJson = JsonDocument.Parse(await prepared.Content.ReadAsStringAsync());
        Assert.Equal(1, preparedJson.RootElement.GetProperty("numberReturned").GetInt32());
        Assert.Equal(2, preparedJson.RootElement.GetProperty("numberMatched").GetInt32());
        var next = preparedJson.RootElement.GetProperty("links").EnumerateArray()
            .Single(link => link.GetProperty("rel").GetString() == "next").GetProperty("href").GetString();
        Assert.Contains("search=Alpha", next);
        Assert.Contains("search_column=fts", next);

        using var dynamic = await client.GetAsync(
            $"/collections/{fixture.Id}/items?search=%22Ankara%20merkez%22&search_fields=description&filter=id%20%3D%201&bbox=-1,-1,1,1");
        Assert.True(dynamic.IsSuccessStatusCode, await dynamic.Content.ReadAsStringAsync());
        using var dynamicJson = JsonDocument.Parse(await dynamic.Content.ReadAsStringAsync());
        Assert.Equal(1, dynamicJson.RootElement.GetProperty("numberReturned").GetInt32());

        using var hiddenRow = await client.GetAsync(
            $"/collections/{fixture.Id}/items?search=Private&search_fields=label&count=true");
        Assert.True(hiddenRow.IsSuccessStatusCode, await hiddenRow.Content.ReadAsStringAsync());
        using var hiddenRowJson = JsonDocument.Parse(await hiddenRow.Content.ReadAsStringAsync());
        Assert.Equal(0, hiddenRowJson.RootElement.GetProperty("numberReturned").GetInt32());
        // count(*) over() has no row from which to carry zero; existing API
        // behavior omits numberMatched for an empty page.
        Assert.False(hiddenRowJson.RootElement.TryGetProperty("numberMatched", out _));

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/collections/{fixture.Id}/items?search=1&search_fields=tenant_id")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/collections/{fixture.Id}/items?search=Alpha&search_column=fts&search_fields=label")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/collections/{fixture.Id}/items?search=Alpha&search_column=fts&search_language=does_not_exist")).StatusCode);

        var plan = await fixture.Scalar($$"""
            set enable_seqscan = off;
            explain (format text) select id from {{fixture.Id}}
            where fts @@ websearch_to_tsquery('simple'::regconfig, 'Alpha');
            """);
        Assert.Contains("features_fts_gin", plan, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Untyped_geometry_uses_stored_srid_for_bbox_and_geojson()
    {
        JsonWriterTests.InitializeDatabase();
        var schema = "pgdh_srid_" + Guid.NewGuid().ToString("N");
        await using var connection = await PgDataHub.Config.Db.OpenConnectionAsync();
        try
        {
            await using (var create = new NpgsqlCommand($"""
                create schema {schema};
                create table {schema}.features(id integer primary key, geom geometry);
                insert into {schema}.features values (1, ST_SetSRID(ST_Point(30, 40), 4326));
                """, connection))
                await create.ExecuteNonQueryAsync();

            await using var api = new ApiRegressionTests.TestApi(c =>
                c.Roles.Single().CollectionsAllow = [schema + ".features"]);
            using var client = api.Factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-API-Key", api.Key);
            using var response = await client.GetAsync($"/collections/{schema}.features/items?bbox=25,35,35,45");
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(1, json.RootElement.GetProperty("numberReturned").GetInt32());
            Assert.Equal(30, json.RootElement.GetProperty("features")[0]
                .GetProperty("geometry").GetProperty("coordinates")[0].GetDouble());
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"drop schema if exists {schema} cascade", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Cql_text_json_spatial_and_row_policy_work_on_postgis()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Sql($"alter table {fixture.Id} add observed_at date; update {fixture.Id} set observed_at = '2026-01-01' where id = 1; update {fixture.Id} set observed_at = '2026-02-01' where id = 2;");
        using var client = fixture.Client();
        async Task<int> Count(string filter, string extra = "")
        {
            using var response = await client.GetAsync($"/collections/{fixture.Id}/items?count=true&filter={Uri.EscapeDataString(filter)}{extra}");
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("numberMatched").GetInt32();
        }
        Assert.Equal(1, await Count("S_INTERSECTS(geom,POINT(5 5))", "&filter-crs=EPSG:3857"));
        Assert.Equal(1, await Count("""{"op":"s_intersects","args":[{"property":"geom"},{"type":"Point","coordinates":[5,5]}]}""", "&filter-lang=cql2-json&filter-crs=EPSG:3857"));
        Assert.Equal(1, await Count("id = 1 OR id = 3")); // id=3 is hidden by row policy
        Assert.Equal(1, await Count("T_AFTER(observed_at,DATE('2026-01-15'))"));
        Assert.Equal(1, await Count("id + 1 = 3"));
        Assert.Equal(1, await Count("id > 0", "&label~=Alpha*&bbox=19,19,31,31&bbox-crs=EPSG:3857"));
        using var hidden = await client.GetAsync($"/collections/{fixture.Id}/items?filter=tenant_id%20%3D%202");
        Assert.Equal(HttpStatusCode.BadRequest, hidden.StatusCode);
        using var malformed = await client.GetAsync($"/collections/{fixture.Id}/items?filter-lang=cql2-json&filter={Uri.EscapeDataString("""{"op":"s_intersects","args":[{"property":"geom"},{"bbox":["bad",1,2,3]}]}""")}");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var badCrs = await client.GetAsync($"/collections/{fixture.Id}/items?filter=S_INTERSECTS(geom,POINT(5%205))&filter-crs=EPSG:999999");
        Assert.Equal(HttpStatusCode.BadRequest, badCrs.StatusCode);
        using var supportedButUnadvertisedCrs = await client.GetAsync($"/collections/{fixture.Id}/items?filter=S_INTERSECTS(geom,POINT(5%205))&filter-crs=EPSG:32632");
        Assert.Equal(HttpStatusCode.BadRequest, supportedButUnadvertisedCrs.StatusCode);
        using var badWkt = await client.GetAsync($"/collections/{fixture.Id}/items?filter=S_INTERSECTS(geom,POINT(5))");
        Assert.Equal(HttpStatusCode.BadRequest, badWkt.StatusCode);
        using var badGeoJson = await client.GetAsync($"/collections/{fixture.Id}/items?filter-lang=cql2-json&filter={Uri.EscapeDataString("""{"op":"s_intersects","args":[{"property":"geom"},{"type":"Point","coordinates":[5]}]}""")}");
        Assert.Equal(HttpStatusCode.BadRequest, badGeoJson.StatusCode);
    }
    [Fact]
    public async Task Queryables_publish_standard_geometry_schema_and_reject_unknown_properties()
    {
        await using var fixture = await Fixture.Create();
        using var client = fixture.Client();
        using var response = await client.GetAsync($"/collections/{fixture.Id}/queryables");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/schema+json", response.Content.Headers.ContentType!.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var schema = body.RootElement;
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        var geom = schema.GetProperty("properties").GetProperty("geom");
        Assert.False(geom.TryGetProperty("type", out _));
        Assert.StartsWith("geometry-", geom.GetProperty("format").GetString());
        Assert.Equal("primary-geometry", geom.GetProperty("x-ogc-role").GetString());
        using var unknown = await client.GetAsync($"/collections/{fixture.Id}/items?filter=missing%20%3D%201");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }
    [Fact]
    public async Task Temporal_and_spatial_nulls_match_filters_as_required_by_core()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Sql($"""
            alter table {fixture.Id} add observed_at timestamp with time zone;
            update {fixture.Id} set observed_at = '2026-01-01T00:00:00Z' where id = 1;
            update {fixture.Id} set observed_at = '2026-02-01T00:00:00Z' where id = 2;
            """);
        using var client = fixture.Client();
        using var february = JsonDocument.Parse(await client.GetStringAsync($"/collections/{fixture.Id}/items?datetime=2026-02-01T00:00:00Z/.."));
        Assert.Equal(2, february.RootElement.GetProperty("features")[0].GetProperty("id").GetInt32());
        using var january = JsonDocument.Parse(await client.GetStringAsync($"/collections/{fixture.Id}/items?datetime=2026-01-01T00:00:00Z"));
        Assert.Equal(1, january.RootElement.GetProperty("features")[0].GetProperty("id").GetInt32());
        await fixture.Sql($"update {fixture.Id} set geom = null, observed_at = null where id = 2");
        using var nulls = JsonDocument.Parse(await client.GetStringAsync($"/collections/{fixture.Id}/items?id=2&datetime=2020-01-01T00:00:00Z"));
        Assert.Equal(1, nulls.RootElement.GetProperty("numberReturned").GetInt32());
        Assert.Equal(JsonValueKind.Null, nulls.RootElement.GetProperty("features")[0].GetProperty("geometry").ValueKind);
        using var bbox = JsonDocument.Parse(await client.GetStringAsync($"/collections/{fixture.Id}/items?id=2&bbox=0,0,10,10&bbox-crs=3857"));
        Assert.Equal(0, bbox.RootElement.GetProperty("numberReturned").GetInt32());
        using var transformed3d = JsonDocument.Parse(await client.GetStringAsync(
            $"/collections/{fixture.Id}/items?bbox=0,0,0,1,1,10&count=true"));
        Assert.Equal(1, transformed3d.RootElement.GetProperty("numberMatched").GetInt32());
    }

    [Fact]
    public async Task Small_bbox_page_excludes_nulls_and_preserves_exact_matches_and_authorization()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Sql($"""
            truncate {fixture.Id};
            insert into {fixture.Id} values
              (1,1,'Outside', ST_GeomFromText('POLYGON((0 0,10 0,10 10,0 10,0 0),(.5 .5,.5 9.5,9.5 9.5,9.5 .5,.5 .5))',3857)),
              (2,1,'Visible without geometry',null),
              (3,2,'Private', ST_MakeEnvelope(2,2,3,3,3857)),
              (4,1,'Visible', ST_MakeEnvelope(2,2,3,3,3857)),
              (5,1,'Next', ST_MakeEnvelope(3,3,4,4,3857));
            analyze {fixture.Id};
            """);
        using var client = fixture.Client();
        var href = $"/collections/{fixture.Id}/items?bbox=1,1,9,9&bbox-crs=3857&sortby=id&limit=1";
        using var first = JsonDocument.Parse(await client.GetStringAsync(href));
        var feature = Assert.Single(first.RootElement.GetProperty("features").EnumerateArray());
        Assert.Equal(4, feature.GetProperty("id").GetInt32());
        Assert.False(feature.GetProperty("properties").TryGetProperty("tenant_id", out _));
        var next = Assert.Single(first.RootElement.GetProperty("links").EnumerateArray(),
            link => link.GetProperty("rel").GetString() == "next").GetProperty("href").GetString();
        using var second = JsonDocument.Parse(await client.GetStringAsync(next));
        Assert.Equal(5, Assert.Single(second.RootElement.GetProperty("features").EnumerateArray()).GetProperty("id").GetInt32());
        using var selected = JsonDocument.Parse(await client.GetStringAsync(
            $"/collections/{fixture.Id}/items?bbox=1,1,9,9&bbox-crs=3857&limit=1&offset=1&sortby=-id&select=label,geom"));
        var projected = Assert.Single(selected.RootElement.GetProperty("features").EnumerateArray());
        Assert.Equal("Visible", projected.GetProperty("properties").GetProperty("label").GetString());
        Assert.Equal("Polygon", projected.GetProperty("geometry").GetProperty("type").GetString());

        using var counted = JsonDocument.Parse(await client.GetStringAsync(
            $"/collections/{fixture.Id}/items?bbox=1,1,9,9&bbox-crs=3857&crs=3857&limit=1&offset=1&sortby=-label,-id&select=geom&count=true"));
        Assert.Equal(2, counted.RootElement.GetProperty("numberMatched").GetInt32());
        var countedFeature = Assert.Single(counted.RootElement.GetProperty("features").EnumerateArray());
        var firstCoordinate = countedFeature.GetProperty("geometry").GetProperty("coordinates")[0][0];
        Assert.Equal(3, firstCoordinate[0].GetDouble());
    }

    [Fact]
    public async Task Bbox_supports_antimeridian_six_coordinates_and_exact_three_dimensional_intersection()
    {
        await using var fixture = await Fixture.Create();
        var id = fixture.Schema + ".three_d";
        await fixture.Sql($"""
            create table {id}(id integer primary key, geom geometry(GeometryZ,4326));
            insert into {id} values (1, ST_GeomFromText('POINT Z(179 0 5)',4326)),
              (2, ST_GeomFromText('POINT Z(-179 0 25)',4326)), (3,null),
              (4,ST_GeomFromText('POINT Z(5 5 5)',4326)),
              (5,ST_GeomFromText('LINESTRING Z(1 1 100,80 80 1)',4326));
            """);
        using var client = fixture.Client();
        using var metadata = JsonDocument.Parse(await client.GetStringAsync($"/collections/{id}"));
        Assert.Equal(OgcSupport.Crs84h, metadata.RootElement.GetProperty("storageCrs").GetString());
        Assert.Single(metadata.RootElement.GetProperty("crs").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/collections/{id}/items?crs={Uri.EscapeDataString(OgcSupport.Epsg4326)}")).StatusCode);
        using var wrapped = JsonDocument.Parse(await client.GetStringAsync($"/collections/{id}/items?bbox=170,-10,-170,10&count=true"));
        Assert.Equal(2, wrapped.RootElement.GetProperty("numberMatched").GetInt32());
        using var height = await client.GetAsync($"/collections/{id}/items?bbox=170,-10,0,-170,10,10&count=true");
        Assert.True(height.IsSuccessStatusCode, await height.Content.ReadAsStringAsync());
        Assert.Equal("<" + OgcSupport.Crs84h + ">", height.Headers.GetValues("Content-Crs").Single());
        using var heightPage = JsonDocument.Parse(await height.Content.ReadAsStringAsync());
        Assert.Equal(1, heightPage.RootElement.GetProperty("numberMatched").GetInt32());
        using var volume = JsonDocument.Parse(await client.GetStringAsync($"/collections/{id}/items?bbox=0,0,0,10,10,10&count=true"));
        Assert.Equal(1, volume.RootElement.GetProperty("numberMatched").GetInt32());
    }

    [Fact]
    public async Task Discovery_pages_and_single_features_follow_ogc_links_and_authorization()
    {
        await using var fixture = await Fixture.Create();
        using var client = fixture.Api.Factory.CreateClient();
        using var landing = JsonDocument.Parse(await client.GetStringAsync("/"));
        Assert.Contains(landing.RootElement.GetProperty("links").EnumerateArray(), l => l.GetProperty("rel").GetString() == "data");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/conformance")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/collections")).StatusCode);
        client.DefaultRequestHeaders.Add("X-API-Key", fixture.Api.Key);
        using var collections = JsonDocument.Parse(await client.GetStringAsync("/collections?f=json"));
        var collection = Assert.Single(collections.RootElement.GetProperty("collections").EnumerateArray());
        Assert.Equal(fixture.Id, collection.GetProperty("id").GetString());
        var href = collection.GetProperty("links").EnumerateArray().Single(l => l.GetProperty("rel").GetString() == "items").GetProperty("href").GetString();
        using var first = await client.GetAsync(href + "?limit=100&f=geojson&count=true&bbox=-1,-1,40,40&bbox-crs=3857&label~=Alpha*");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("application/geo+json", first.Content.Headers.ContentType!.MediaType);
        Assert.Equal("<" + OgcSupport.Crs84 + ">", first.Headers.GetValues("Content-Crs").Single());
        using var page = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        Assert.Equal(1, page.RootElement.GetProperty("numberReturned").GetInt32());
        Assert.Equal(2, page.RootElement.GetProperty("numberMatched").GetInt32());
        Assert.Equal(1, page.RootElement.GetProperty("features")[0].GetProperty("id").GetInt32());
        var next = page.RootElement.GetProperty("links").EnumerateArray().Single(l => l.GetProperty("rel").GetString() == "next").GetProperty("href").GetString()!;
        Assert.Contains("limit=1", next);
        Assert.Contains("label~=Alpha", next);
        Assert.Contains("bbox-crs=3857", next);
        using var second = JsonDocument.Parse(await client.GetStringAsync(next));
        Assert.Equal(2, second.RootElement.GetProperty("features")[0].GetProperty("id").GetInt32());
        Assert.DoesNotContain(second.RootElement.GetProperty("links").EnumerateArray(), l => l.GetProperty("rel").GetString() == "next");
        using var feature = JsonDocument.Parse(await client.GetStringAsync($"/collections/{fixture.Id}/items/2?f=geojson&crs=3857"));
        Assert.Equal("Feature", feature.RootElement.GetProperty("type").GetString());
        Assert.Equal(2, feature.RootElement.GetProperty("id").GetInt32());
        Assert.False(feature.RootElement.TryGetProperty("features", out _));
        Assert.False(feature.RootElement.GetProperty("properties").TryGetProperty("tenant_id", out _));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/collections/{fixture.Schema}.secret")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/collections/{fixture.Id}/items/3")).StatusCode);
    }

    [Fact]
    public async Task Row_rules_cover_counts_projections_missing_claims_and_single_item_paths()
    {
        await using var fixture = await Fixture.Create();
        using var client = fixture.Client();
        using var collections = JsonDocument.Parse(await client.GetStringAsync("/collections"));
        var listed = Assert.Single(collections.RootElement.GetProperty("collections").EnumerateArray(),
            c => c.GetProperty("id").GetString() == fixture.Id);
        Assert.False(listed.TryGetProperty("extent", out _));
        using var restrictedResponse = await client.GetAsync($"/collections/{fixture.Id}");
        Assert.False(restrictedResponse.Headers.Contains("Content-Crs"));
        using var restrictedDescription = JsonDocument.Parse(await restrictedResponse.Content.ReadAsStringAsync());
        Assert.False(restrictedDescription.RootElement.TryGetProperty("extent", out _));
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.GetAsync($"/collections/{fixture.Id}/extent")).StatusCode);
        using var queryables = JsonDocument.Parse(await client.GetStringAsync($"/collections/{fixture.Id}/queryables"));
        Assert.False(queryables.RootElement.GetProperty("properties").TryGetProperty("tenant_id", out _));
        var visibleFeatures = await client.GetStringAsync($"/collections/{fixture.Id}/items?limit=1");
        Assert.DoesNotContain("tenant_id", visibleFeatures);
        Assert.DoesNotContain("Private", visibleFeatures);
        var openApi = await client.GetStringAsync("/api");
        Assert.DoesNotContain("tenant_id", openApi);
        foreach (var suffix in new[] { "?id=3&count=true", "?select=label&offset=2", "?bbox=-1,-1,11,11&bbox-crs=3857&id=3" })
        {
            using var json = JsonDocument.Parse(await client.GetStringAsync($"/collections/{fixture.Id}/items" + suffix));
            Assert.Equal(0, json.RootElement.GetProperty("numberReturned").GetInt32());
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/collections/{fixture.Id}/items?tenant_id=2")).StatusCode);
        var runtime = fixture.Api.Factory.Services.GetRequiredService<PgDataHubConfig>();
        runtime.Roles.Single().RowRules = [new() { Pattern = fixture.Id,
            Conditions = [new() { Column = "tenant_id", Claim = "tenant_id" }] }];
        await fixture.Api.Factory.Services.GetRequiredService<AuthService>().RefreshAsync();
        using var empty = JsonDocument.Parse(await client.GetStringAsync($"/collections/{fixture.Id}/items?count=true"));
        Assert.Equal(0, empty.RootElement.GetProperty("numberReturned").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/collections/{fixture.Id}/items/1")).StatusCode);
    }

    [Fact]
    public async Task Fifteen_analysis_operations_use_authorized_rows_and_native_unit_measurements()
    {
        await using var fixture = await Fixture.Create();
        using var client = fixture.Client();
        var geometry = JsonSerializer.Deserialize<JsonElement>("""{"type":"Polygon","coordinates":[[[2,2],[8,2],[8,8],[2,8],[2,2]]]}""");
        Assert.Equal(15, SpatialAnalysis.Operations.Count);
        foreach (var operation in SpatialAnalysis.Operations)
        {
            var body = new SpatialAnalysisRequest { Geometry = geometry, InputCrsSrid = 3857, WorkingCrsSrid = 3857,
                TargetCrsSrid = 3857, Distance = 1, Tolerance = 0.1 };
            var response = await client.PostAsJsonAsync($"/collections/{fixture.Id}/analysis/{operation.Name}?limit=1&orderby=id", body);
            Assert.True(response.IsSuccessStatusCode, operation.Name + ": " + await response.Content.ReadAsStringAsync());
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var feature = Assert.Single(json.RootElement.GetProperty("features").EnumerateArray());
            Assert.Equal(1, feature.GetProperty("id").GetInt32());
            Assert.False(feature.GetProperty("properties").TryGetProperty("tenant_id", out _));
            if (operation.Name == "area") Assert.Equal(100, feature.GetProperty("properties").GetProperty("analysisValue").GetDouble(), 5);
            if (operation.Name == "distance") Assert.Equal(0, feature.GetProperty("properties").GetProperty("analysisValue").GetDouble());
            if (operation.Name is "intersects" or "dwithin") Assert.True(feature.GetProperty("properties").GetProperty("analysisValue").GetBoolean());
        }
        var deniedRow = await client.PostAsJsonAsync($"/collections/{fixture.Id}/analysis/area?id=3", new { });
        using var denied = JsonDocument.Parse(await deniedRow.Content.ReadAsStringAsync());
        Assert.Empty(denied.RootElement.GetProperty("features").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/collections/{fixture.Id}/analysis/distance", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/collections/{fixture.Id}/analysis/buffer", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/collections/{fixture.Id}/analysis/unknown", new { })).StatusCode);
    }

    [Fact]
    public async Task Dynamic_openapi_is_available_in_production_and_hides_forbidden_collections_and_columns()
    {
        await using var fixture = await Fixture.Create();
        using var anonymous = fixture.Api.Factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/swagger/index.html")).StatusCode);
        using var client = fixture.Client();
        var response = await client.GetAsync("/api");
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.StartsWith("3.0", document.RootElement.GetProperty("openapi").GetString());
        var paths = document.RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty($"/collections/{fixture.Id}/items", out _));
        Assert.False(paths.TryGetProperty($"/collections/{fixture.Schema}.secret/items", out _));
        Assert.True(paths.TryGetProperty($"/collections/{fixture.Id}/analysis/dwithin", out _));
        Assert.DoesNotContain("tenant_id", await response.Content.ReadAsStringAsync());
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        Assert.True(schemas.TryGetProperty("SpatialAnalysisRequest", out _));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/swagger/v1/swagger.json")).StatusCode);
    }

    [Fact]
    public async Task Format_negotiation_rejects_unknown_formats_and_unsupported_accepts()
    {
        await using var fixture = await Fixture.Create();
        using var client = fixture.Client();
        Assert.Equal(HttpStatusCode.NotAcceptable, (await client.GetAsync($"/collections/{fixture.Id}/items?f=xml")).StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/collections/{fixture.Id}/items");
        request.Headers.Accept.ParseAdd("text/html");
        Assert.Equal(HttpStatusCode.NotAcceptable, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Advertised_crs_and_storage_crs_match_supported_queries()
    {
        await using var fixture = await Fixture.Create();
        using var client = fixture.Client();
        using var description = JsonDocument.Parse(await client.GetStringAsync($"/collections/{fixture.Id}"));
        var collection = description.RootElement;
        Assert.Equal("http://www.opengis.net/def/crs/EPSG/0/3857", collection.GetProperty("storageCrs").GetString());
        Assert.Contains(collection.GetProperty("crs").EnumerateArray(), x =>
            x.GetString() == "http://www.opengis.net/def/crs/EPSG/0/3857");
        using var native = await client.GetAsync($"/collections/{fixture.Id}/items?crs=EPSG:3857&bbox=0,0,10,10&bbox-crs=EPSG:3857");
        Assert.Equal(HttpStatusCode.OK, native.StatusCode);
        Assert.Equal("<http://www.opengis.net/def/crs/EPSG/0/3857>", native.Headers.GetValues("Content-Crs").Single());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/collections/{fixture.Id}/items?crs=EPSG:32635")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/collections/{fixture.Id}/items?bbox=0,0,10,10&bbox-crs=EPSG:32635")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/collections/{fixture.Id}/items/1?crs=EPSG:32635")).StatusCode);
    }

    [Fact]
    public async Task Epsg4326_axis_order_applies_to_items_single_item_bbox_filter_and_extra_geometry()
    {
        await using var fixture = await Fixture.Create();
        var id = fixture.Schema + ".axis_order";
        await fixture.Sql($"""
            create table {id}(id integer primary key, geom geometry(Point,4326), other_geom geometry(Point,3857));
            insert into {id} values (1, ST_SetSRID(ST_Point(29,41),4326),
                ST_Transform(ST_SetSRID(ST_Point(30,42),4326),3857));
            """);
        using var client = fixture.Client();
        using var collectionResponse = await client.GetAsync($"/collections/{id}");
        Assert.Equal("<" + OgcSupport.Crs84 + ">", collectionResponse.Headers.GetValues("Content-Crs").Single());
        using var description = JsonDocument.Parse(await collectionResponse.Content.ReadAsStringAsync());
        Assert.Contains(description.RootElement.GetProperty("crs").EnumerateArray(),
            x => x.GetString() == OgcSupport.Epsg4326);
        var bounds = description.RootElement.GetProperty("extent").GetProperty("spatial").GetProperty("bbox")[0];
        Assert.InRange(bounds[0].GetDouble(), 28.999998, 29);
        Assert.InRange(bounds[1].GetDouble(), 40.999998, 41);

        var epsg = Uri.EscapeDataString(OgcSupport.Epsg4326);
        using var response = await client.GetAsync($"/collections/{id}/items?crs={epsg}&bbox=40,28,42,30&bbox-crs={epsg}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("<" + OgcSupport.Epsg4326 + ">", response.Headers.GetValues("Content-Crs").Single());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(1, body.RootElement.GetProperty("numberReturned").GetInt32());
        var feature = body.RootElement.GetProperty("features")[0];
        Assert.Equal(41, feature.GetProperty("geometry").GetProperty("coordinates")[0].GetDouble());
        var secondary = feature.GetProperty("properties").GetProperty("other_geom").GetProperty("coordinates");
        Assert.Equal(42, secondary[0].GetDouble(), 5);
        Assert.Equal(30, secondary[1].GetDouble(), 5);

        using var single = await client.GetAsync($"/collections/{id}/items/1?crs={epsg}");
        Assert.Equal("<" + OgcSupport.Epsg4326 + ">", single.Headers.GetValues("Content-Crs").Single());
        using var singleBody = JsonDocument.Parse(await single.Content.ReadAsStringAsync());
        Assert.Equal(41, singleBody.RootElement.GetProperty("geometry").GetProperty("coordinates")[0].GetDouble());

        using var defaultBody = JsonDocument.Parse(await client.GetStringAsync($"/collections/{id}/items"));
        Assert.Equal(29, defaultBody.RootElement.GetProperty("features")[0]
            .GetProperty("geometry").GetProperty("coordinates")[0].GetDouble());

        var filter = Uri.EscapeDataString("S_INTERSECTS(geom,POINT(41 29))");
        using var filtered = JsonDocument.Parse(await client.GetStringAsync(
            $"/collections/{id}/items?filter={filter}&filter-crs={epsg}"));
        Assert.Equal(1, filtered.RootElement.GetProperty("numberReturned").GetInt32());
    }

    [Fact]
    public async Task Mixed_native_srids_are_transformed_per_feature_without_false_storage_crs()
    {
        await using var fixture = await Fixture.Create();
        var id = fixture.Schema + ".mixed_srid";
        await fixture.Sql($"""
            create table {id}(id integer primary key, geom geometry);
            insert into {id} values
              (1,ST_SetSRID(ST_Point(29,41),4326)),
              (2,ST_Transform(ST_SetSRID(ST_Point(30,42),4326),3857));
            """);
        using var client = fixture.Client();
        using var collection = JsonDocument.Parse(await client.GetStringAsync($"/collections/{id}"));
        Assert.False(collection.RootElement.TryGetProperty("storageCrs", out _));
        Assert.Single(collection.RootElement.GetProperty("crs").EnumerateArray());
        Assert.Equal(OgcSupport.Crs84, collection.RootElement.GetProperty("crs")[0].GetString());

        foreach (var (featureId, longitude, latitude) in new[] { (1, 29d, 41d), (2, 30d, 42d) })
        {
            using var response = await client.GetAsync($"/collections/{id}/items?id={featureId}&bbox=28,40,31,43");
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Assert.Equal("<" + OgcSupport.Crs84 + ">", response.Headers.GetValues("Content-Crs").Single());
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var coords = body.RootElement.GetProperty("features")[0].GetProperty("geometry").GetProperty("coordinates");
            Assert.Equal(longitude, coords[0].GetDouble(), 5);
            Assert.Equal(latitude, coords[1].GetDouble(), 5);
        }
    }

    [Fact]
    public async Task Empty_spatial_collection_has_valid_metadata_and_empty_feature_response()
    {
        await using var fixture = await Fixture.Create();
        var id = fixture.Schema + ".empty_features";
        await fixture.Sql($"create table {id}(id integer primary key, geom geometry(Point,3857));");
        using var client = fixture.Client();
        using var collection = JsonDocument.Parse(await client.GetStringAsync($"/collections/{id}"));
        Assert.False(collection.RootElement.TryGetProperty("extent", out _));
        Assert.Equal("http://www.opengis.net/def/crs/EPSG/0/3857",
            collection.RootElement.GetProperty("storageCrs").GetString());
        using var response = await client.GetAsync($"/collections/{id}/items?crs=EPSG:3857");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, body.RootElement.GetProperty("numberReturned").GetInt32());
        Assert.Empty(body.RootElement.GetProperty("features").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/collections/{id}/items/1")).StatusCode);
    }

    [Fact]
    public async Task Cql2_text_json_advanced_classes_and_filter_conjunction_work_on_postgresql()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Sql($"""
            alter table {fixture.Id} add tags text[], add minimum integer, add maximum integer,
                add observed_at timestamp with time zone, add other_geom geometry(Point,4326);
            update {fixture.Id} set
                tags = case id when 1 then ARRAY['road','bridge'] else ARRAY['road'] end,
                minimum = id, maximum = id + 2,
                observed_at = case id when 1 then '2026-01-15T00:00:00Z'::timestamptz else '2026-02-15T00:00:00Z'::timestamptz end,
                other_geom = ST_Transform(ST_PointOnSurface(geom),4326);
            update {fixture.Id} set label = 'Chișinău' where id = 1;
            """);
        using var client = fixture.Client();

        async Task<int> Count(string filter, string language = "cql2-text", string extra = "")
        {
            using var response = await client.GetAsync($"/collections/{fixture.Id}/items?count=true&filter-lang={language}&filter={Uri.EscapeDataString(filter)}{extra}");
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("numberMatched").GetInt32();
        }

        var caseText = "ACCENTI(CASEI(label)) = ACCENTI(CASEI('CHISINAU'))";
        var caseJson = """{"op":"=","args":[{"op":"accenti","args":[{"op":"casei","args":[{"property":"label"}]}]},{"op":"accenti","args":[{"op":"casei","args":["CHISINAU"]}]}]}""";
        Assert.Equal(1, await Count(caseText));
        Assert.Equal(await Count(caseText), await Count(caseJson, "cql2-json"));

        var arrayText = "A_CONTAINS(tags,('road','bridge'))";
        var arrayJson = """{"op":"a_contains","args":[{"property":"tags"},["road","bridge"]]}""";
        Assert.Equal(1, await Count(arrayText));
        Assert.Equal(await Count(arrayText), await Count(arrayJson, "cql2-json"));
        Assert.Equal(2, await Count("minimum < maximum"));
        Assert.Equal(2, await Count("5 > minimum"));
        Assert.Equal(1, await Count("T_DURING(observed_at,INTERVAL(TIMESTAMP('2026-01-01T00:00:00Z'),TIMESTAMP('2026-01-31T23:59:59Z')))"));
        Assert.Equal(2, await Count("S_CONTAINS(geom,other_geom)"));
        Assert.Equal(1, await Count("maximum ^ 2 > 8 AND maximum DIV 2 = 2"));

        Assert.Equal(1, await Count("minimum > 0", extra:
            "&bbox=-1,-1,11,11&bbox-crs=EPSG:3857&datetime=2026-01-01T00:00:00Z/2026-01-31T23:59:59Z&label~=Chi*"));

        using var queryablesResponse = await client.GetAsync($"/collections/{fixture.Id}/queryables");
        Assert.Equal("application/schema+json", queryablesResponse.Content.Headers.ContentType!.MediaType);
        using var queryables = JsonDocument.Parse(await queryablesResponse.Content.ReadAsStringAsync());
        var properties = queryables.RootElement.GetProperty("properties");
        Assert.Equal("array", properties.GetProperty("tags").GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("tags").GetProperty("items").GetProperty("type").GetString());
        Assert.StartsWith("geometry-", properties.GetProperty("other_geom").GetProperty("format").GetString());
        Assert.False(properties.GetProperty("other_geom").TryGetProperty("x-ogc-role", out _));

        using var exactWildcard = JsonDocument.Parse(await client.GetStringAsync(
            $"/collections/{fixture.Id}/items?label=Chi*&count=true"));
        Assert.Equal(0, exactWildcard.RootElement.GetProperty("numberReturned").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/collections/{fixture.Id}/items?minimum=not-an-integer")).StatusCode);

        using var conformance = JsonDocument.Parse(await client.GetStringAsync("/conformance"));
        var classes = conformance.RootElement.GetProperty("conformsTo").EnumerateArray()
            .Select(value => value.GetString()).ToArray();
        Assert.Contains("http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/features-filter", classes);
        Assert.Contains("http://www.opengis.net/spec/cql2/1.0/conf/cql2-text", classes);
        Assert.Contains("http://www.opengis.net/spec/cql2/1.0/conf/cql2-json", classes);
        Assert.DoesNotContain("http://www.opengis.net/spec/cql2/1.0/conf/functions", classes);
        Assert.DoesNotContain("http://www.opengis.net/spec/cql2/1.0/conf/case-insensitive-comparison", classes);
        Assert.DoesNotContain("http://www.opengis.net/spec/cql2/1.0/conf/accent-insensitive-comparison", classes);
    }

    [Fact]
    public async Task Part5_schema_sortables_roles_references_and_authorization_are_consistent()
    {
        await using var fixture = await Fixture.Create();
        var target = fixture.Schema + ".categories";
        await fixture.Sql($$"""
            create table {{target}}(id integer primary key, name text not null);
            insert into {{target}} values (10,'public');
            alter table {{fixture.Id}} add category_id integer references {{target}}(id),
                add tags text[], add payload jsonb;
            update {{fixture.Id}} set category_id=10, tags=ARRAY['a'], payload='{"ok":true}'::jsonb;
            alter table {{fixture.Id}} add constraint hidden_tenant_fk foreign key (tenant_id) references {{target}}(id) not valid;
            """);
        using var client = fixture.Client();

        using var collection = JsonDocument.Parse(await client.GetStringAsync($"/collections/{fixture.Id}"));
        var links = collection.RootElement.GetProperty("links").EnumerateArray().ToArray();
        Assert.Contains(links, link => link.GetProperty("rel").GetString() == "http://www.opengis.net/def/rel/ogc/1.0/schema");
        Assert.Contains(links, link => link.GetProperty("rel").GetString() == "http://www.opengis.net/def/rel/ogc/1.0/sortables");

        using var schemaResponse = await client.GetAsync($"/collections/{fixture.Id}/schema");
        Assert.Equal("application/schema+json", schemaResponse.Content.Headers.ContentType!.MediaType);
        using var schema = JsonDocument.Parse(await schemaResponse.Content.ReadAsStringAsync());
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", schema.RootElement.GetProperty("$schema").GetString());
        Assert.DoesNotContain("?", schema.RootElement.GetProperty("$id").GetString());
        var properties = schema.RootElement.GetProperty("properties");
        Assert.False(properties.TryGetProperty("tenant_id", out _));
        Assert.Equal("id", properties.GetProperty("id").GetProperty("x-ogc-role").GetString());
        Assert.Equal("primary-geometry", properties.GetProperty("geom").GetProperty("x-ogc-role").GetString());
        Assert.Equal("reference", properties.GetProperty("category_id").GetProperty("x-ogc-role").GetString());
        Assert.Equal(target, properties.GetProperty("category_id").GetProperty("x-ogc-collectionId").GetString());
        Assert.Equal("object", properties.GetProperty("payload").GetProperty("type")[0].GetString());

        using var sortables = JsonDocument.Parse(await client.GetStringAsync($"/collections/{fixture.Id}/sortables"));
        var sortableProperties = sortables.RootElement.GetProperty("properties");
        Assert.True(sortableProperties.TryGetProperty("label", out _));
        Assert.False(sortableProperties.TryGetProperty("geom", out _));
        Assert.False(sortableProperties.TryGetProperty("tags", out _));
        Assert.False(sortableProperties.TryGetProperty("payload", out _));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/collections/{fixture.Id}/items?sortby=geom")).StatusCode);

        async Task<JsonDocument> Profile(string value, string path = "items")
        {
            var response = await client.GetAsync($"/collections/{fixture.Id}/{path}?profile={Uri.EscapeDataString(value)}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains(response.Headers.GetValues("Link"), header => header.Contains("rel=\"profile\"", StringComparison.Ordinal));
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        using (var keyProfile = await Profile("rel-as-key"))
            Assert.Equal(10, keyProfile.RootElement.GetProperty("features")[0].GetProperty("properties").GetProperty("category_id").GetInt32());
        using (var uriProfile = await Profile(OgcSupport.RelAsUri))
            Assert.EndsWith($"/collections/{Uri.EscapeDataString(target)}/items/10",
                uriProfile.RootElement.GetProperty("features")[0].GetProperty("properties").GetProperty("category_id").GetString());
        using (var linkProfile = await Profile("rel-as-link", "items/1"))
            Assert.EndsWith($"/collections/{Uri.EscapeDataString(target)}/items/10",
                linkProfile.RootElement.GetProperty("properties").GetProperty("category_id").GetProperty("href").GetString());
        using (var multipleProfiles = await Profile("rel-as-link,rel-as-uri"))
            Assert.Equal(JsonValueKind.Object,
                multipleProfiles.RootElement.GetProperty("features")[0].GetProperty("properties").GetProperty("category_id").ValueKind);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/collections/{fixture.Id}/items?profile=rel-as-key,unknown-profile")).StatusCode);

        using var selectedPage = JsonDocument.Parse(await client.GetStringAsync(
            $"/collections/{fixture.Id}/items?properties=label"));
        var selectedFeature = selectedPage.RootElement.GetProperty("features")[0];
        Assert.Equal(JsonValueKind.Null, selectedFeature.GetProperty("geometry").ValueKind);
        Assert.Single(selectedFeature.GetProperty("properties").EnumerateObject());
        Assert.True(selectedFeature.GetProperty("properties").TryGetProperty("label", out _));

        using var selectedItem = JsonDocument.Parse(await client.GetStringAsync(
            $"/collections/{fixture.Id}/items/1?properties=id,geom"));
        Assert.Equal(1, selectedItem.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("Polygon", selectedItem.RootElement.GetProperty("geometry").GetProperty("type").GetString());
        Assert.Single(selectedItem.RootElement.GetProperty("properties").EnumerateObject());
        Assert.Equal(1, selectedItem.RootElement.GetProperty("properties").GetProperty("id").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/collections/{fixture.Id}/items?properties=missing")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/collections/{fixture.Id}/items/1?properties=tenant_id")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(
            $"/collections/{fixture.Id}/items?properties=")).StatusCode);

        using var openApi = JsonDocument.Parse(await client.GetStringAsync("/api"));
        var paths = openApi.RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty($"/collections/{fixture.Id}/schema", out _));
        Assert.True(paths.TryGetProperty($"/collections/{fixture.Id}/sortables", out _));
        var itemParameters = paths.GetProperty($"/collections/{fixture.Id}/items/{{id}}").GetProperty("get")
            .GetProperty("parameters").EnumerateArray().ToArray();
        Assert.Contains(itemParameters, parameter => parameter.GetProperty("name").GetString() == "properties" &&
            parameter.GetProperty("schema").GetProperty("type").GetString() == "array");
        Assert.Contains(itemParameters, parameter => parameter.GetProperty("name").GetString() == "profile");

        using var conformance = JsonDocument.Parse(await client.GetStringAsync("/conformance"));
        var classes = conformance.RootElement.GetProperty("conformsTo").EnumerateArray()
            .Select(value => value.GetString()).ToArray();
        Assert.Contains("http://www.opengis.net/spec/ogcapi-common-3/1.0/conf/schemas", classes);
        Assert.Contains("http://www.opengis.net/spec/ogcapi-common-3/1.0/conf/profile-references", classes);
        Assert.Contains("http://www.opengis.net/spec/ogcapi-features-6/1.0/conf/properties-features", classes);
    }

    [Fact]
    public async Task Foreign_key_metadata_is_cached_and_refresh_picks_up_ddl_changes()
    {
        await using var fixture = await Fixture.Create();
        var config = fixture.Api.Factory.Services.GetRequiredService<PgDataHubConfig>();
        var metadata = new MetadataService(config,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MetadataService>.Instance);

        await metadata.RefreshAsync();
        var initial = await metadata.GetForeignKeysAsync();
        Assert.Same(initial, await metadata.GetForeignKeysAsync());

        var target = fixture.Schema + ".fk_cache_target";
        await fixture.Sql($$"""
            create table {{target}}(id integer primary key);
            alter table {{fixture.Id}} add cache_target_id integer references {{target}}(id);
            """);

        // Without a refresh, hot-path reads stay entirely in memory.
        Assert.Same(initial, await metadata.GetForeignKeysAsync());
        Assert.DoesNotContain(initial, fk => fk.SourceSchema == fixture.Schema && fk.Name.Contains("cache_target", StringComparison.Ordinal));

        await metadata.RefreshAsync();
        var refreshed = await metadata.GetForeignKeysAsync();
        Assert.NotSame(initial, refreshed);
        Assert.Contains(refreshed, fk => fk.SourceSchema == fixture.Schema &&
            fk.SourceTable == "features" && fk.TargetTable == "fk_cache_target");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string Schema { get; } = "pgdh_ogc_" + Guid.NewGuid().ToString("N");
        public string Id => Schema + ".features";
        public ApiRegressionTests.TestApi Api { get; private set; } = null!;
        private NpgsqlConnection _connection = null!;
        public static async Task<Fixture> Create()
        {
            JsonWriterTests.InitializeDatabase();
            var fixture = new Fixture { _connection = await Db.OpenConnectionAsync() };
            await using var command = new NpgsqlCommand($"""
                create schema {fixture.Schema};
                create table {fixture.Schema}.features(id integer primary key, tenant_id integer not null, label text, geom geometry(Polygon,3857));
                insert into {fixture.Schema}.features values
                (1,1,'Alpha one',ST_GeomFromText('POLYGON((0 0,10 0,10 10,0 10,0 0))',3857)),
                (2,1,'Alpha two',ST_GeomFromText('POLYGON((20 20,30 20,30 30,20 30,20 20))',3857)),
                (3,2,'Private',ST_GeomFromText('POLYGON((0 0,10 0,10 10,0 10,0 0))',3857));
                create table {fixture.Schema}.secret(id integer primary key);
                """, fixture._connection);
            await command.ExecuteNonQueryAsync();
            fixture.Api = new(c =>
            {
                c.Feature.DefaultLimit = 1;
                c.Feature.MaxLimit = 1;
                c.Roles.Single().CollectionsAllow = [fixture.Schema + ".*"];
                c.Roles.Single().CollectionsDeny = [fixture.Schema + ".secret"];
                c.Roles.Single().ColumnRules[fixture.Id] = new() { Hide = ["tenant_id"] };
                c.Roles.Single().RowRules = [new() { Pattern = fixture.Id,
                    Conditions = [new() { Column = "tenant_id", Values = ["1"] }] }];
            });
            return fixture;
        }
        public HttpClient Client()
        {
            var client = Api.Factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-API-Key", Api.Key);
            return client;
        }
        public async Task Sql(string sql)
        {
            await using var command = new NpgsqlCommand(sql, _connection);
            await command.ExecuteNonQueryAsync();
        }
        public async Task<string> Scalar(string sql)
        {
            await using var command = new NpgsqlCommand(sql, _connection);
            await using var reader = await command.ExecuteReaderAsync();
            var lines = new List<string>();
            do
            {
                while (await reader.ReadAsync())
                    if (!reader.IsDBNull(0)) lines.Add(reader.GetValue(0)?.ToString() ?? "");
            } while (await reader.NextResultAsync());
            return string.Join('\n', lines);
        }
        public async ValueTask DisposeAsync()
        {
            await Api.DisposeAsync();
            await using var cleanup = new NpgsqlCommand($"drop schema if exists {Schema} cascade", _connection);
            await cleanup.ExecuteNonQueryAsync();
            await _connection.DisposeAsync();
        }
    }
}
