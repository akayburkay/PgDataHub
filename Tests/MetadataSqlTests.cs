using PgDataHub.Metadata;

namespace PgDataHub.Tests;

public sealed class MetadataSqlTests
{
    [Fact]
    public void Function_metadata_query_includes_oid_and_signature_data()
    {
        Assert.Contains("p.oid", MetadataSql.Functions, StringComparison.Ordinal);
        Assert.Contains("pg_get_function_identity_arguments", MetadataSql.Functions, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Function_parameter_query_supports_ordinary_in_arguments()
        => Assert.Contains("coalesce(p.proallargtypes, p.proargtypes::oid[])",
            MetadataSql.FunctionParameters, StringComparison.Ordinal);

    [Fact]
    public void Collection_query_prevents_duplicate_rows_from_indexes_and_geometry_columns()
    {
        Assert.Contains("SELECT DISTINCT ON (n.nspname, c.relname)", MetadataSql.Collections, StringComparison.Ordinal);
        Assert.Contains("LEFT JOIN LATERAL", MetadataSql.Collections, StringComparison.Ordinal);
    }

    [Fact]
    public void Collection_metadata_supports_partitioned_tables_and_geography()
    {
        Assert.Contains("'r','p','v','m'", MetadataSql.Columns, StringComparison.Ordinal);
        Assert.Contains("FROM geography_columns", MetadataSql.Collections, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("f_geography_column", MetadataSql.Collections, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("geometry(Point,4326)", "Point", 4326, false)]
    [InlineData("geography(Polygon,4326)", "Polygon", 4326, true)]
    [InlineData("geography", null, 4326, true)]
    public void Function_spatial_metadata_exposes_geometry_type_and_srid(
        string type, string? geometryType, int srid, bool geography)
    {
        var function = new FunctionMetadata
        {
            Columns = [new FunctionColumnMetadata { Name = "shape", Type = type }]
        };
        MetadataService.ApplyFunctionSpatialMetadata(function);
        Assert.Equal("shape", function.GeometryColumn);
        Assert.Equal(geometryType, function.GeometryType);
        Assert.Equal(srid, function.Srid);
        Assert.Equal(geography, function.IsGeography);
    }
}
