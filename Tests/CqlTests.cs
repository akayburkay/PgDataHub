using PgDataHub.Features;

namespace PgDataHub.Tests;

public sealed class CqlTests
{
    [Fact]
    public void Text_and_json_use_same_sql_shape()
    {
        const string text = "age > 5 AND (name = 'O''Brien' OR name IS NULL)";
        const string json = """{"op":"and","args":[{"op":">","args":[{"property":"age"},5]},{"op":"or","args":[{"op":"=","args":[{"property":"name"},"O'Brien"]},{"op":"is null","args":[{"property":"name"}]}]}]}""";
        var collection = TestData.Collection("age", "name");
        collection.Columns[0].Type = "integer";
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        var a = builder.Build(collection, FeatureQueryParametersParser.Parse(TestData.Query(("filter", text))));
        var b = builder.Build(collection, FeatureQueryParametersParser.Parse(TestData.Query(("filter", json), ("filter-lang", "cql2-json"))));
        Assert.Equal(a.Sql, b.Sql);
        Assert.Equal(2, a.Parameters.Count);
        Assert.Equal(5L, a.Parameters[0].Value);
        Assert.DoesNotContain("O'Brien", a.Sql);
    }

    [Fact]
    public void Cql_cannot_reference_hidden_columns_or_inject_sql()
    {
        var collection = TestData.Collection("public_name");
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        Assert.Throws<ArgumentException>(() => builder.Build(collection, new() { Cql = CqlParser.ParseText("secret = 'x'") }));
        Assert.Throws<ArgumentException>(() => CqlParser.ParseText("public_name = 'x'; DROP TABLE roads"));
        Assert.Throws<ArgumentException>(() => CqlParser.ParseText("public_name = 'x' OR secret = 'y' --"));
    }

    [Fact]
    public void Legacy_and_cql_filters_are_conjoined()
    {
        var collection = TestData.Collection("status");
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        var query = builder.Build(collection, FeatureQueryParametersParser.Parse(TestData.Query(("status", "active"), ("filter", "status <> 'deleted'"))));
        Assert.Contains("t.\"status\" = @p0 and (t.\"status\" <> @cql1)", query.Sql);
    }

    [Fact]
    public void Spatial_text_and_json_share_compiler_and_transform_literal()
    {
        var collection = TestData.Collection("geom");
        collection.IsSpatial = true;
        collection.GeometryColumn = "geom";
        collection.Srid = 3857;
        collection.Columns[0].Type = "geometry(Point,3857)";
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        var text = builder.Build(collection, new() { Cql = CqlParser.ParseText("S_INTERSECTS(geom,POINT(29 41))") });
        var json = builder.Build(collection, new() { Cql = CqlParser.ParseJson("""{"op":"s_intersects","args":[{"property":"geom"},{"type":"Point","coordinates":[29,41]}]}""") });
        Assert.Contains("ST_Transform", text.Sql);
        Assert.Contains("ST_Transform(ST_GeomFromText(@cql0, 4326), 3857)", text.Sql);
        Assert.DoesNotContain("ST_SRID(t.\"geom\")", text.Sql);
        Assert.Contains("ST_Intersects", json.Sql);
        Assert.DoesNotContain("POINT(29", text.Sql);
        Assert.Single(text.Parameters);
        Assert.Single(json.Parameters);
    }

    [Fact]
    public void Spatial_literal_uses_the_referenced_columns_metadata_srid()
    {
        var collection = TestData.Collection("geom", "other_geom");
        collection.IsSpatial = true;
        collection.GeometryColumn = "geom";
        collection.Srid = 4326;
        collection.Columns[0].Type = "geometry(Point,4326)";
        collection.Columns[1].Type = "geometry(Point,3857)";
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());

        var nativeSrid = builder.Build(collection, new()
        {
            Cql = CqlParser.ParseText("S_INTERSECTS(geom,POINT(29 41))")
        });
        Assert.Contains("ST_GeomFromText(@cql0, 4326)", nativeSrid.Sql);
        Assert.DoesNotContain("ST_Transform(ST_GeomFromText", nativeSrid.Sql);

        var fixedSrid = builder.Build(collection, new()
        {
            Cql = CqlParser.ParseText("S_INTERSECTS(other_geom,POINT(29 41))")
        });
        Assert.Contains("ST_Transform(ST_GeomFromText(@cql0, 4326), 3857)", fixedSrid.Sql);
        Assert.DoesNotContain("ST_SRID(t.\"other_geom\")", fixedSrid.Sql);

        collection.Columns[1].Type = "geometry";
        var dynamicSrid = builder.Build(collection, new()
        {
            Cql = CqlParser.ParseText("S_INTERSECTS(other_geom,POINT(29 41))")
        });
        Assert.Contains("ST_Transform(ST_GeomFromText(@cql0, 4326), ST_SRID(t.\"other_geom\"))", dynamicSrid.Sql);
    }

    [Fact]
    public void Arithmetic_and_temporal_literals_compile()
    {
        var collection = TestData.Collection("height", "clearance", "observed_at");
        collection.Columns[0].Type = "integer";
        collection.Columns[1].Type = "integer";
        collection.Columns[2].Type = "timestamp with time zone";
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        var query = builder.Build(collection, new() { Cql = CqlParser.ParseText("height > clearance - 1 AND T_AFTER(observed_at,TIMESTAMP('2026-01-01T00:00:00Z'))") });
        Assert.Contains("t.\"clearance\" - @cql", query.Sql);
        Assert.Contains("t.\"observed_at\" > @cql", query.Sql);
    }

    [Fact]
    public void Arithmetic_text_and_json_have_equivalent_ast_and_sql()
    {
        var collection = TestData.Collection("height", "clearance");
        foreach (var col in collection.Columns) col.Type = "integer";
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        var text = builder.Build(collection, new() { Cql = CqlParser.ParseText("height > clearance - 1") });
        var json = builder.Build(collection, new() { Cql = CqlParser.ParseJson("""{"op":">","args":[{"property":"height"},{"op":"-","args":[{"property":"clearance"},1]}]}""") });
        Assert.Equal(text.Sql, json.Sql);
        Assert.Equal(text.Parameters[0].Value, json.Parameters[0].Value);
    }

    [Fact]
    public void Json_isNull_matches_text_and_malformed_bbox_is_rejected()
    {
        var collection = TestData.Collection("label");
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        var text = builder.Build(collection, new() { Cql = CqlParser.ParseText("label IS NULL") });
        var json = builder.Build(collection, new() { Cql = CqlParser.ParseJson("""{"op":"isNull","args":[{"property":"label"}]}""") });
        Assert.Equal(text.Sql, json.Sql);
        Assert.Throws<ArgumentException>(() => CqlParser.ParseJson("""{"op":"s_intersects","args":[{"property":"geom"},{"bbox":["bad",1,2,3]}]}"""));
    }

    [Fact]
    public void Negative_spatial_coordinates_parse_in_text_and_json()
    {
        var collection = TestData.Collection("geom");
        collection.IsSpatial = true; collection.GeometryColumn = "geom"; collection.Srid = 4326;
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        var wkt = builder.Build(collection, new() { Cql = CqlParser.ParseText("S_INTERSECTS(geom,POINT(-29 -41))") });
        Assert.Contains("-29", wkt.Parameters[0].Value!.ToString());
        var bbox = builder.Build(collection, new() { Cql = CqlParser.ParseText("S_INTERSECTS(geom,BBOX(-30,-42,-28,-40))") });
        Assert.Equal(-30d, bbox.Parameters[0].Value);
    }

    [Fact]
    public void Ilike_not_ilike_and_dwithin_compile()
    {
        var collection = TestData.Collection("geom", "name");
        collection.IsSpatial = true; collection.GeometryColumn = "geom"; collection.Srid = 4326;
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        var query = builder.Build(collection, new()
        {
            Cql = CqlParser.ParseText(
                "name ILIKE 'road%' AND name NOT ILIKE 'old%' AND DWITHIN(geom,POINT(29 41),100)")
        });
        Assert.Contains(" ILIKE ", query.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not (t.\"name\" ILIKE", query.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ST_DWithin", query.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Geography_spatial_cql_casts_to_geometry()
    {
        var collection = TestData.Collection("location");
        collection.IsSpatial = true; collection.IsGeography = true;
        collection.GeometryColumn = "location"; collection.Srid = 4326;
        var query = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig()).Build(
            collection, new() { Cql = CqlParser.ParseText("S_INTERSECTS(location,POINT(29 41))") });
        Assert.Contains("(t.\"location\")::geometry", query.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Case_accent_and_json_in_are_equivalent()
    {
        var collection = TestData.Collection("name");
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        var text = builder.Build(collection, new() { Cql = CqlParser.ParseText(
            "ACCENTI(CASEI(name)) IN (ACCENTI(CASEI('Chișinău')),ACCENTI(CASEI('Kiev')))") });
        var json = builder.Build(collection, new() { Cql = CqlParser.ParseJson(
            """{"op":"in","args":[{"op":"accenti","args":[{"op":"casei","args":[{"property":"name"}]}]},[{"op":"accenti","args":[{"op":"casei","args":["Chișinău"]}]},{"op":"accenti","args":[{"op":"casei","args":["Kiev"]}]}]]}""") });
        Assert.Equal(text.Sql, json.Sql);
        Assert.Contains("translate(lower(t.\"name\")", text.Sql);
        Assert.Equal(text.Parameters.Select(p => p.Value), json.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void Array_predicates_text_and_json_are_equivalent()
    {
        var collection = TestData.Collection("tags");
        collection.Columns[0].Type = "text[]";
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        var text = builder.Build(collection, new() { Cql = CqlParser.ParseText("A_CONTAINS(tags,('road','bridge'))") });
        var json = builder.Build(collection, new() { Cql = CqlParser.ParseJson(
            """{"op":"a_contains","args":[{"property":"tags"},["road","bridge"]]}""") });
        Assert.Equal(text.Sql, json.Sql);
        Assert.Contains("@> ARRAY[", text.Sql);
        Assert.Equal(text.Parameters.Select(p => p.Value), json.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void Property_comparisons_work_in_both_directions_and_with_quoted_names()
    {
        var collection = TestData.Collection("min value", "max_value");
        foreach (var column in collection.Columns) column.Type = "integer";
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        var query = builder.Build(collection, new() { Cql = CqlParser.ParseText("5 < max_value AND \"min value\" <= max_value") });
        Assert.Contains("@cql0 < t.\"max_value\"", query.Sql);
        Assert.Contains("t.\"min value\" <= t.\"max_value\"", query.Sql);
        Assert.Equal(5L, query.Parameters[0].Value);
    }

    [Fact]
    public void Full_temporal_relation_set_compiles_for_intervals()
    {
        var collection = TestData.Collection("observed_at");
        collection.Columns[0].Type = "timestamp with time zone";
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        string[] operations = ["T_AFTER", "T_BEFORE", "T_CONTAINS", "T_DISJOINT", "T_DURING",
            "T_EQUALS", "T_FINISHEDBY", "T_FINISHES", "T_INTERSECTS", "T_MEETS", "T_METBY",
            "T_OVERLAPPEDBY", "T_OVERLAPS", "T_STARTEDBY", "T_STARTS"];
        foreach (var operation in operations)
        {
            var filter = $"{operation}(observed_at,INTERVAL(TIMESTAMP('2026-01-01T00:00:00Z'),TIMESTAMP('2026-12-31T00:00:00Z')))";
            var query = builder.Build(collection, new() { Cql = CqlParser.ParseText(filter) });
            Assert.Contains("t.\"observed_at\"", query.Sql);
        }
    }

    [Fact]
    public void Power_division_and_spatial_property_comparison_compile()
    {
        var collection = TestData.Collection("value", "other", "geom", "other_geom");
        collection.Columns[0].Type = collection.Columns[1].Type = "integer";
        collection.Columns[2].Type = collection.Columns[3].Type = "geometry(Point,4326)";
        collection.IsSpatial = true; collection.GeometryColumn = "geom"; collection.Srid = 4326;
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());
        var arithmetic = builder.Build(collection, new() { Cql = CqlParser.ParseText("value ^ 2 > other DIV 2") });
        Assert.Contains("power(", arithmetic.Sql);
        Assert.Contains("trunc(", arithmetic.Sql);
        Assert.Contains("t.\"value\" + @cql", builder.Build(collection, new() {
            Cql = CqlParser.ParseText("(value + 1) * 2 > other") }).Sql);
        var spatial = builder.Build(collection, new() { Cql = CqlParser.ParseText("S_INTERSECTS(geom,other_geom)") });
        Assert.Contains("ST_Intersects(t.\"geom\", t.\"other_geom\")", spatial.Sql);
        Assert.DoesNotContain("ST_Transform(t.\"other_geom\"", spatial.Sql);
        collection.Columns[3].Type = "geometry(Point,3857)";
        var different = builder.Build(collection, new() { Cql = CqlParser.ParseText("S_INTERSECTS(geom,other_geom)") });
        Assert.Contains("ST_Transform(t.\"other_geom\", 4326)", different.Sql);
        collection.Srid = null;
        collection.Columns[2].Type = "geometry";
        var dynamic = builder.Build(collection, new() { Cql = CqlParser.ParseText("S_INTERSECTS(geom,other_geom)") });
        Assert.Contains("ST_Transform(t.\"other_geom\", ST_SRID(t.\"geom\"))", dynamic.Sql);
    }

    [Fact]
    public void Standard_boolean_open_interval_geometry_collection_and_array_brackets_compile()
    {
        var collection = TestData.Collection("start", "finish", "geom", "tags");
        collection.Columns[0].Type = collection.Columns[1].Type = "timestamp with time zone";
        collection.Columns[2].Type = "geometry(Geometry,4326)";
        collection.Columns[3].Type = "text[]";
        collection.IsSpatial = true; collection.GeometryColumn = "geom"; collection.Srid = 4326;
        var builder = new FeatureQueryBuilder(new PgDataHub.Config.PgDataHubConfig());

        Assert.Contains("@cql", builder.Build(collection, new() { Cql = CqlParser.ParseText("TRUE") }).Sql);
        var temporal = builder.Build(collection, new() { Cql = CqlParser.ParseText(
            "T_INTERSECTS(INTERVAL(start,finish),INTERVAL('..','2026-12-31T23:59:59Z'))") });
        Assert.Contains("'-infinity'::timestamptz", temporal.Sql);
        var wkt = builder.Build(collection, new() { Cql = CqlParser.ParseText(
            "S_INTERSECTS(GEOMETRYCOLLECTION(POINT(1 1),LINESTRING(0 0,2 2)),geom)") });
        Assert.Contains("ST_GeomFromText", wkt.Sql);
        var geoJson = builder.Build(collection, new() { Cql = CqlParser.ParseJson(
            """{"op":"s_intersects","args":[{"type":"GeometryCollection","geometries":[{"type":"Point","coordinates":[1,1]},{"type":"LineString","coordinates":[[0,0],[2,2]]}]},{"property":"geom"}]}""") });
        Assert.Contains("ST_GeomFromGeoJSON", geoJson.Sql);
        Assert.Contains("@>", builder.Build(collection, new() { Cql = CqlParser.ParseText(
            "A_CONTAINS(tags,['road'])") }).Sql);
        var escaped = builder.Build(collection, new() { Cql = CqlParser.ParseText("'line\\n2' = 'line\\n2'") });
        Assert.Equal("line\n2", escaped.Parameters[0].Value);
        var pointZ = builder.Build(collection, new() { Cql = CqlParser.ParseText("S_INTERSECTS(geom,POINT Z(1 1 2))") });
        Assert.Contains("POINT Z", pointZ.Parameters[0].Value!.ToString());
    }
}
