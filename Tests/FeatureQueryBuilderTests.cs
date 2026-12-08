using PgDataHub.Config;
using PgDataHub.Features;

namespace PgDataHub.Tests;

public sealed class FeatureQueryBuilderTests
{
    [Fact]
    public void Quoted_identifiers_are_escaped_in_projection_filters_and_ordering()
    {
        var collection = TestData.Collection("a\"b");
        collection.Schema = "sch\"ema";
        collection.Name = "ta\"ble";
        var query = new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection, new() {
            Filters = [new() { PropertyName = "a\"b", Operator = FilterOperator.Eq, Values = ["value"] }] });
        Assert.Contains("from \"sch\"\"ema\".\"ta\"\"ble\"", query.Sql);
        Assert.Contains("t.\"a\"\"b\" = @p0", query.Sql);
        Assert.Contains("order by t.\"a\"\"b\" asc", query.Sql);
    }

    [Fact]
    public void Pagination_uses_primary_key_and_breaks_explicit_order_ties()
    {
        var builder = new FeatureQueryBuilder(new PgDataHubConfig());
        var collection = TestData.Collection("id", "name");
        Assert.Contains("order by t.\"id\" asc", builder.Build(collection).Sql);
        Assert.Contains("order by t.\"name\" desc, t.\"id\" asc",
            builder.Build(collection, new() { OrderBy = ["-name"], Offset = 10 }).Sql);
        Assert.Contains("order by t.\"id\" desc\n", builder.Build(collection, new() { OrderBy = ["-id"] }).Sql.Replace("\r\n", "\n"));
        Assert.Contains("order by t.\"id\" asc", builder.Build(collection, new() { Select = ["name"] }).Sql);
    }

    [Fact]
    public void Distinct_projection_does_not_add_unselected_primary_key()
    {
        var query = new FeatureQueryBuilder(new PgDataHubConfig()).Build(TestData.Collection("id", "name"),
            new() { Distinct = true, Select = ["name"] });
        Assert.DoesNotContain("t.\"id\"", query.Sql);
    }

    [Fact]
    public void Hidden_or_missing_primary_key_is_not_used_for_ordering()
    {
        var collection = TestData.Collection("name");
        collection.PrimaryKey = null;
        Assert.DoesNotContain("order by", new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection).Sql);
    }

    [Fact]
    public void Build_caps_requested_limit_at_configured_maximum()
    {
        var config = new PgDataHubConfig { Feature = new FeatureConfig { DefaultLimit = 50, MaxLimit = 7 } };
        var query = new FeatureQueryBuilder(config).Build(
            TestData.Collection("id"), new FeatureQueryParameters { Limit = 99 });

        Assert.Contains("limit 7", query.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_uses_default_limit_when_request_omits_it()
    {
        var config = new PgDataHubConfig { Feature = new FeatureConfig { DefaultLimit = 12, MaxLimit = 50 } };
        var query = new FeatureQueryBuilder(config).Build(TestData.Collection("id"));
        Assert.Contains("limit 12", query.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("integer", "x")]
    [InlineData("numeric", "x")]
    [InlineData("boolean", "yes")]
    [InlineData("uuid", "x")]
    [InlineData("date", "not-a-date")]
    [InlineData("timestamp with time zone", "not-a-date")]
    public void Build_rejects_invalid_typed_filter_values(string type, string value)
    {
        var collection = TestData.Collection("id");
        collection.Columns[0].Type = type;
        var parameters = new FeatureQueryParameters
        {
            Filters = [new PropertyFilter { PropertyName = "id", Operator = FilterOperator.Eq, Values = [value] }]
        };

        Assert.Throws<ArgumentException>(() => new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection, parameters));
    }

    [Fact]
    public void Build_parameterizes_filter_values()
    {
        var collection = TestData.Collection("name");
        var parameters = new FeatureQueryParameters
        {
            Filters = [new PropertyFilter { PropertyName = "name", Operator = FilterOperator.Eq, Values = ["Robert'); drop table roads;--"] }]
        };

        var query = new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection, parameters);

        Assert.DoesNotContain("drop table", query.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Single(query.Parameters);
        Assert.Equal("Robert'); drop table roads;--", query.Parameters[0].Value);
    }

    [Fact]
    public void Build_rejects_unknown_selected_column()
    {
        var parameters = new FeatureQueryParameters { Select = ["missing"] };
        Assert.Throws<InvalidOperationException>(() =>
            new FeatureQueryBuilder(new PgDataHubConfig()).Build(TestData.Collection("id"), parameters));
    }

    [Fact]
    public void Build_rejects_negative_offset()
    {
        var parameters = new FeatureQueryParameters { Offset = -1 };
        Assert.Throws<ArgumentException>(() =>
            new FeatureQueryBuilder(new PgDataHubConfig()).Build(TestData.Collection("id"), parameters));
    }

    [Fact]
    public void Build_converts_user_wildcard_to_parameterized_sql_wildcard()
    {
        var collection = TestData.Collection("name");
        var parameters = new FeatureQueryParameters
        {
            Filters = [new PropertyFilter { PropertyName = "name", Operator = FilterOperator.Like, Values = ["Ali*"] }]
        };

        var query = new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection, parameters);

        Assert.Single(query.Parameters);
        Assert.Equal("Ali%", query.Parameters[0].Value);
    }

    [Fact]
    public void Unfiltered_table_count_is_independent_of_paging()
    {
        var collection = TestData.Collection("id", "label");
        collection.Type = "BASE TABLE";
        var builder = new FeatureQueryBuilder(new PgDataHubConfig());
        var page = builder.Build(collection, new() { Count = true, Limit = 10, Offset = 100 });
        Assert.Contains("(select count(*) from \"public\".\"roads\" t) as \"__total_count\"", page.Sql);
        Assert.DoesNotContain("count(*) over()", page.Sql);
        var filtered = builder.Build(collection, new()
        {
            Count = true, Filters = [new() { PropertyName = "label", Operator = FilterOperator.Eq, Values = ["one"] }]
        });
        Assert.Contains("count(*) over()", filtered.Sql);
    }

    [Fact]
    public void Bbox_uses_lateral_matching_for_wide_pages_with_spatial_statistics()
    {
        var collection = TestData.Collection("id", "geom", "tenant");
        collection.IsSpatial = true;
        collection.GeometryColumn = "geom";
        collection.Srid = 4326;
        collection.EstimatedExtent = (20, 30, 40, 50);
        collection.RowFilters = [[new() { PropertyName = "tenant", Operator = FilterOperator.Eq, Values = ["one"] }]];
        var builder = new FeatureQueryBuilder(new PgDataHubConfig());
        var wide = builder.Build(collection, new() { Limit = 10, Bbox = [21, 31, 39, 49] }, includeNext: true);
        Assert.Contains("cross join lateral (select 1 where ST_Intersects", wide.Sql);
        Assert.Contains("ST_Intersects", wide.Sql);
        Assert.Contains("t.\"tenant\" = ", wide.Sql);
        Assert.Contains("limit 11", wide.Sql);

        var narrow = builder.Build(collection, new() { Limit = 10, Bbox = [21, 31, 22, 32] });
        var next = builder.Build(collection, new()
        {
            Limit = 10, Offset = 100, Select = ["geom"], Bbox = [21, 31, 39, 49]
        }, includeNext: true);
        Assert.Contains("from (select t.\"geom\", t.\"id\" from", next.Sql);
        Assert.Contains("offset 100) t\norder by t.\"id\" asc", next.Sql.Replace("\r\n", "\n"));
        Assert.Contains("cross join lateral", next.Sql);
        Assert.DoesNotContain("cross join lateral", narrow.Sql);
        var deep = builder.Build(collection, new() { Limit = 10, Offset = 101, Bbox = [21, 31, 39, 49] });
        Assert.DoesNotContain("cross join lateral", deep.Sql);
    }

    [Fact]
    public void Geography_projection_and_bbox_use_geometry_cast()
    {
        var collection = TestData.Collection("location");
        collection.IsSpatial = true; collection.IsGeography = true;
        collection.GeometryColumn = "location"; collection.Srid = 4326;
        var query = new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection,
            new() { Bbox = [28, 40, 30, 42], BboxCrsSrid = 4326 });
        Assert.Contains("(t.\"location\")::geometry", query.Sql, StringComparison.Ordinal);
        Assert.Contains("ST_AsGeoJSON", query.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("interval", "01:30:00", typeof(TimeSpan))]
    [InlineData("time without time zone", "12:30:00", typeof(TimeOnly))]
    [InlineData("inet", "127.0.0.1", typeof(System.Net.IPAddress))]
    public void Special_postgresql_filter_types_are_typed(string type, string value, Type expected)
    {
        var parameter = FeatureQueryBuilder.CreateParameter("p", new() { Name = "value", Type = type }, value);
        Assert.IsType(expected, parameter.Value);
    }

    [Fact]
    public void Analysis_pagination_reads_one_lookahead_row()
    {
        var collection = TestData.Collection("geom");
        collection.IsSpatial = true; collection.GeometryColumn = "geom"; collection.Srid = 4326;
        var query = new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection,
            new() { Limit = 5, Offset = 10 }, includeNext: true,
            analysis: new("centroid", new SpatialAnalysisRequest()));
        Assert.Equal(5, query.PageSize);
        Assert.Equal(10, query.Offset);
        Assert.Contains("limit 6", query.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("intersects")]
    [InlineData("dwithin")]
    public void Boolean_analysis_projects_true_after_predicate_filter(string operation)
    {
        var collection = TestData.Collection("geom");
        collection.IsSpatial = true; collection.GeometryColumn = "geom"; collection.Srid = 4326;
        using var json = System.Text.Json.JsonDocument.Parse("""{"type":"Point","coordinates":[1,2]}""");
        var query = new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection,
            analysis: new(operation, new SpatialAnalysisRequest { Geometry = json.RootElement, Distance = 10 }));
        Assert.Contains("true as \"analysisValue\"", query.Sql);
        Assert.Contains(operation == "intersects" ? "where ST_Intersects" : "where ST_DWithin", query.Sql);
    }

    [Fact]
    public void Three_dimensional_bbox_materializes_authorized_2d_candidates_before_transform()
    {
        var collection = TestData.Collection("geom", "tenant_id");
        collection.IsSpatial = true; collection.GeometryColumn = "geom"; collection.Srid = 3857;
        collection.Columns[0].Type = "geometry(PointZ,3857)";
        collection.RowFilters = [[new PropertyFilter { PropertyName = "tenant_id", Operator = FilterOperator.Eq, Values = ["a"] }]];
        var query = new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection,
            new() { Bbox = [0, 0, 0, 1, 1, 1], BboxCrsSrid = 4326 });
        Assert.Contains("with candidates as materialized", query.Sql);
        Assert.Contains("ST_Intersects", query.Sql);
        Assert.Contains("t.\"tenant_id\" = @", query.Sql);
        Assert.Contains("transformed as materialized", query.Sql);
        Assert.Contains("ST_ZMax(t.\"__pgdh_bbox_geom\")", query.Sql);
        Assert.Equal(1, query.Sql.Split("ST_Transform(c.\"geom\", 4326)").Length - 1);
    }

    [Fact]
    public void Prepared_search_uses_indexable_tsvector_and_parameterized_web_query()
    {
        var collection = TestData.Collection("id", "fts");
        collection.Columns[1].Type = "tsvector";
        var input = "Ankara'); drop table roads;--";

        var query = new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection,
            new() { Search = input, SearchColumn = "fts", SearchLanguage = "turkish", Limit = 5 }, includeNext: true);

        Assert.Contains("t.\"fts\" @@ websearch_to_tsquery(cast(@search_language as regconfig), @search_query)", query.Sql);
        Assert.DoesNotContain("to_tsvector", query.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("drop table", query.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(input, query.Parameters.Single(p => p.ParameterName.TrimStart('@') == "search_query").Value);
        Assert.Equal("turkish", query.Parameters.Single(p => p.ParameterName.TrimStart('@') == "search_language").Value);
        Assert.Contains("limit 6", query.Sql);
    }

    [Fact]
    public void Dynamic_search_uses_only_visible_text_fields_and_combines_filters_with_and()
    {
        var collection = TestData.Collection("id", "ad", "adres", "tenant_id");
        collection.Columns[0].Type = "integer";
        collection.Columns[3].Type = "integer";
        collection.RowFilters = [[new PropertyFilter { PropertyName = "tenant_id", Operator = FilterOperator.Eq, Values = ["7"] }]];
        collection.PolicyColumns = collection.Columns;

        var query = new FeatureQueryBuilder(new PgDataHubConfig()).Build(collection, new()
        {
            Search = "Ankara",
            SearchFields = ["ad", "adres"],
            Filters = [new PropertyFilter { PropertyName = "id", Operator = FilterOperator.Gt, Values = ["1"] }]
        });

        Assert.Contains("to_tsvector(cast(@search_language as regconfig), concat_ws(' ', coalesce(t.\"ad\"::text, ''), coalesce(t.\"adres\"::text, '')))", query.Sql);
        Assert.Contains("t.\"id\" > @p0 and to_tsvector", query.Sql);
        Assert.Contains("and ((t.\"tenant_id\" = @p3))", query.Sql);
    }

    [Fact]
    public void Search_rejects_hidden_fields_and_unverifiable_prepared_vectors()
    {
        var all = TestData.Collection("id", "public_text", "secret", "fts");
        all.Columns[3].Type = "tsvector";
        var visible = TestData.Collection("id", "public_text", "fts");
        visible.Columns[2].Type = "tsvector";
        visible.PolicyColumns = all.Columns;

        var builder = new FeatureQueryBuilder(new PgDataHubConfig());
        Assert.Throws<ArgumentException>(() => builder.Build(visible,
            new() { Search = "classified", SearchFields = ["secret"] }));
        Assert.Throws<ArgumentException>(() => builder.Build(visible,
            new() { Search = "classified", SearchColumn = "fts" }));
    }

    [Fact]
    public void Generated_vector_is_allowed_only_when_all_its_sources_are_visible()
    {
        var all = TestData.Collection("id", "title", "secret", "fts");
        all.Columns[3].Type = "tsvector";
        var visible = TestData.Collection("id", "title", "fts");
        visible.Columns[2].Type = "tsvector";
        visible.Columns[2].GeneratedFromColumns = ["title"];
        visible.PolicyColumns = all.Columns;

        var query = new FeatureQueryBuilder(new PgDataHubConfig()).Build(visible,
            new() { Search = "Ankara", SearchColumn = "fts" });
        Assert.Contains("t.\"fts\" @@", query.Sql);

        visible.Columns[2].GeneratedFromColumns = ["title", "secret"];
        Assert.Throws<ArgumentException>(() => new FeatureQueryBuilder(new PgDataHubConfig()).Build(visible,
            new() { Search = "classified", SearchColumn = "fts" }));
    }

    [Fact]
    public void Search_rejects_non_text_dynamic_fields_and_non_vector_search_columns()
    {
        var collection = TestData.Collection("id", "name");
        collection.Columns[0].Type = "integer";
        var builder = new FeatureQueryBuilder(new PgDataHubConfig());

        Assert.Throws<ArgumentException>(() => builder.Build(collection,
            new() { Search = "1", SearchFields = ["id"] }));
        Assert.Throws<ArgumentException>(() => builder.Build(collection,
            new() { Search = "Ankara", SearchColumn = "name" }));
    }
}
