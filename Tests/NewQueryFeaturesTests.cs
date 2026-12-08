using PgDataHub.Config;
using PgDataHub.Features;

namespace PgDataHub.Tests;

public sealed class NewQueryFeaturesTests
{
    [Fact]
    public void Geojson_precision_is_validated_and_used_in_sql()
    {
        var collection = TestData.Collection("geom");
        collection.IsSpatial = true;
        collection.GeometryColumn = "geom";
        collection.Srid = 4326;
        var parsed = FeatureQueryParametersParser.Parse(TestData.Query(("precision", "6")));
        var sql = new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection, parsed).Sql;
        Assert.Contains("ST_AsGeoJSON(t.\"geom\", 6)", sql, StringComparison.Ordinal);
        Assert.Contains("ST_AsGeoJSON(t.\"geom\", 6) as", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("::jsonb", sql, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => FeatureQueryParametersParser.Parse(TestData.Query(("precision", "16"))));
    }

    [Theory]
    [InlineData("union")]
    [InlineData("extent")]
    public void Spatial_aggregation_declares_geojson_text_as_raw_json(string aggregate)
    {
        var collection = TestData.Collection("geom");
        collection.IsSpatial = true;
        collection.GeometryColumn = "geom";
        collection.Srid = 4326;
        collection.Columns[0].Type = "geometry(Geometry,4326)";

        var query = new FeatureQueryBuilder(new PgDataHubConfig())
            .BuildAggregation(collection, new(), [], aggregate, null);

        Assert.Contains("ST_AsGeoJSON", query.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("::jsonb", query.Sql, StringComparison.Ordinal);
        Assert.Contains("value", query.RawJsonColumns);
        if (aggregate == "extent")
        {
            Assert.Contains("ST_Extent(t.\"geom\")", query.Sql, StringComparison.Ordinal);
            Assert.Contains("ST_SetSRID(ST_Extent(t.\"geom\")::geometry, 4326)", query.Sql, StringComparison.Ordinal);
            Assert.DoesNotContain("ST_Collect", query.Sql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Extent_falls_back_when_geometry_dimensions_are_not_fixed_2d()
    {
        var collection = TestData.Collection("geom");
        collection.IsSpatial = true;
        collection.GeometryColumn = "geom";
        collection.Srid = 3857;
        collection.Columns[0].Type = "geometry(GeometryZ,3857)";

        var query = new FeatureQueryBuilder(new PgDataHubConfig())
            .BuildAggregation(collection, new(), [], "extent", null);

        Assert.Contains("ST_Collect(t.\"geom\")", query.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Extent", query.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Secondary_geometry_keeps_json_type_for_property_serialization()
    {
        var collection = TestData.Collection("geom", "secondary");
        collection.IsSpatial = true;
        collection.GeometryColumn = "geom";
        collection.Srid = 4326;
        collection.Columns[1].Type = "geometry";
        var sql = new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection).Sql;
        Assert.Contains("ST_AsGeoJSON(t.\"geom\", 9) as", sql);
        Assert.Contains("ST_AsGeoJSON(ST_Transform(t.\"secondary\", 4326), 9)::json as", sql);
        Assert.DoesNotContain("::jsonb", sql);
    }

    [Fact]
    public void Secondary_geometry_with_matching_metadata_srid_skips_transform()
    {
        var collection = TestData.Collection("geom", "secondary");
        collection.IsSpatial = true;
        collection.GeometryColumn = "geom";
        collection.Srid = 3857;
        collection.Columns[1].Type = "geometry(Point,4326)";
        var sql = new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection).Sql;
        Assert.Contains("ST_AsGeoJSON(t.\"secondary\", 9)::json", sql);
    }

    [Fact]
    public void Aggregation_uses_validated_columns_and_row_filters()
    {
        var collection = TestData.Collection("region", "amount");
        collection.Columns[1].Type = "integer";
        collection.RowFilters = [[new PropertyFilter
        {
            PropertyName = "region", Operator = FilterOperator.Eq, Values = ["tenant-a"]
        }]];
        var builder = new FeatureQueryBuilder(new PgDataHubConfig());
        var query = builder.BuildAggregation(collection, new(), ["region"], "sum", "amount");
        Assert.Contains("sum(t.\"amount\")", query.Sql, StringComparison.Ordinal);
        Assert.Contains("where", query.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant-a", query.Sql, StringComparison.Ordinal);
        Assert.Single(query.Parameters);
        Assert.Throws<ArgumentException>(() => builder.BuildAggregation(collection, new(), ["hidden"], "count", null));
    }
}
