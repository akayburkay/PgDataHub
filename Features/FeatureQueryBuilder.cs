using System.Globalization;
using PgDataHub.Config;
using PgDataHub.Metadata;
using Npgsql;
using NpgsqlTypes;

namespace PgDataHub.Features;


public enum FilterOperator
{
    Eq, Neq, Gt, Gte, Lt, Lte,
    In, NotIn,
    IsNull, IsNotNull,
    Like, NotLike,
    ILike, NotILike,
    Between
}

public sealed class PropertyFilter
{
    public required string PropertyName { get; init; }
    public required FilterOperator Operator { get; init; }
    public required IReadOnlyList<string> Values { get; init; }
}


public sealed class FeatureQueryParameters
{
    public int? Precision { get; init; }
    public int? Limit { get; init; }
    public int? Offset { get; init; }
    public IReadOnlyList<string>? Select { get; init; }
    public bool Distinct { get; init; }
    public IReadOnlyList<string>? OrderBy { get; init; }
    public double[]? Bbox { get; init; }
    public int BboxCrsSrid { get; init; } = 4326;
    public bool BboxEpsg4326AxisOrder { get; init; }
    public string? BboxCrsReference { get; init; }

    public int? ResponseCrsSrid { get; init; }
    public bool ResponseEpsg4326AxisOrder { get; init; }
    public string? ResponseCrsReference { get; init; }

    public bool Count { get; init; }
    public TemporalInterval? DateTime { get; init; }
    public IReadOnlyList<PropertyFilter> Filters { get; init; } = [];
    public CqlNode? Cql { get; init; }
    public int FilterCrsSrid { get; init; } = 4326;
    public bool FilterEpsg4326AxisOrder { get; init; }
    public string? FilterCrsReference { get; init; }
    public string? Search { get; init; }
    public string? SearchColumn { get; init; }
    public IReadOnlyList<string>? SearchFields { get; init; }
    public string SearchLanguage { get; init; } = "simple";
}

public static class ReservedQueryKeys
{
    public static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "limit", "offset", "select", "properties", "distinct", "orderby", "sortby",
        "bbox", "bbox-crs", "crs", "datetime", "count", "f", "filter", "filter-lang", "filter-crs", "precision", "profile",
        "search", "search_column", "search_fields", "search_language"
    };
}


public sealed class FeatureQuery
{
    public required CollectionMetadata Collection { get; init; }
    public required string Sql { get; init; }
    public IReadOnlyList<NpgsqlParameter> Parameters { get; init; } = [];
    public int? PageSize { get; init; }
    public int Offset { get; init; }
    public IReadOnlySet<string> RawJsonColumns { get; init; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public const string TotalCountColumn = "__total_count";
}


public sealed class FeatureQueryBuilder
{
    private readonly PgDataHubConfig _config;

    public FeatureQueryBuilder(PgDataHubConfig config)
    {
        _config = config;
    }

    public FeatureQuery Build(
        CollectionMetadata collection,
        FeatureQueryParameters? parameters = null,
        bool includeNext = false,
        SpatialAnalysisSpec? analysis = null,
        bool plainJson = false)
    {
        parameters ??= new FeatureQueryParameters();
        OgcSupport.ValidateCrs(collection, parameters.ResponseCrsSrid,
            parameters.Bbox is null ? null : parameters.BboxCrsSrid);
        OgcSupport.ValidateCrsReference(collection, parameters.ResponseCrsReference, "crs");
        if (parameters.Bbox is not null)
            OgcSupport.ValidateCrsReference(collection, parameters.BboxCrsReference, "bbox-crs");
        if (parameters.Cql is not null)
        {
            OgcSupport.ValidateCrs(collection, null, parameters.FilterCrsSrid);
            OgcSupport.ValidateCrsReference(collection, parameters.FilterCrsReference, "filter-crs");
        }

        var sqlParameters = new List<NpgsqlParameter>();

        var analysisPlan = analysis is null ? null : SpatialAnalysis.Build(collection, analysis, parameters.ResponseCrsSrid, sqlParameters);
        var limit = ResolveLimit(parameters.Limit);
        var offset = ResolveOffset(parameters.Offset);
        var canProjectPage = offset > 0 && !parameters.Distinct && analysisPlan is null &&
            (collection.IsSpatial || plainJson) &&
            (!parameters.Count || !collection.Columns.Any(c => c.Name.Equals(FeatureQuery.TotalCountColumn, StringComparison.OrdinalIgnoreCase)));
        List<string>? orderColumns = canProjectPage ? [] : null;
        var orderByClause = BuildOrderByClause(collection, parameters, orderColumns);
        var optimizeBboxPage = parameters.Bbox is { Length: 4 } && limit is > 0 and <= 100 &&
            (long)limit + offset <= 110 && !parameters.Count && !parameters.Distinct && analysisPlan is null &&
            parameters.Cql is null && parameters.Search is null && parameters.DateTime is null && parameters.Filters.Count == 0 &&
            collection.EstimatedExtent is not null &&
            collection.RowFilters is { Count: > 0 } && collection.PrimaryKey is { } primaryKey &&
            (orderByClause == $"\norder by t.{QuoteIdentifier(primaryKey)} asc" ||
             orderByClause == $"\norder by t.{QuoteIdentifier(primaryKey)} desc");

        var whereClauses = new List<string>();
        var verticalWhere = new List<string>();
        var deferredVertical = collection.Columns.Any(c => c.Name.Equals("__pgdh_bbox_geom", StringComparison.OrdinalIgnoreCase))
            ? null : verticalWhere;
        var bboxJoin = AppendBboxFilter(collection, parameters.Bbox, parameters.BboxCrsSrid, whereClauses, sqlParameters,
            parameters.BboxEpsg4326AxisOrder, deferredVertical, optimizeBboxPage);

        List<string>? pageColumns = orderColumns is { Count: > 0 } ? [] : null;
        var columns = BuildColumnList(collection, parameters.Select, parameters.ResponseCrsSrid, analysisPlan,
            parameters.Precision, parameters.ResponseEpsg4326AxisOrder, plainJson, pageColumns);
        if (analysisPlan?.Value is { } value) columns.Add($"{(analysisPlan.Predicate is null ? value : "true")} as \"analysisValue\"");

        if (columns.Count == 0)
        {
            throw new InvalidOperationException(
                $"Collection '{collection.Schema}.{collection.Name}' has no visible/selectable columns.");
        }

        var distinct = parameters.Distinct ? "distinct " : "";
        var selectClause = string.Join(",\n    ", columns);

        AppendPropertyFilters(collection, parameters.Filters, whereClauses, sqlParameters);
        AppendFullTextSearch(collection, parameters, whereClauses, sqlParameters);
        if (parameters.Cql is not null)
            whereClauses.Add(CqlSql.Compile(parameters.Cql, collection, parameters.FilterCrsSrid, sqlParameters,
                parameters.FilterEpsg4326AxisOrder));
        AppendRowFilters(collection, whereClauses, sqlParameters);
        AppendTemporalFilter(collection, parameters.DateTime, whereClauses, sqlParameters);
        if (analysisPlan?.Predicate is { } predicate) whereClauses.Add(predicate);

        var whereClause = whereClauses.Count > 0
            ? $"\nwhere {string.Join(" and ", whereClauses)}"
            : string.Empty;

        var source = $"{QuoteIdentifier(collection.Schema)}.{QuoteIdentifier(collection.Name)} t{analysisPlan?.Join}{bboxJoin}";
        // A separate aggregate lets PostgreSQL count the table without ordering or buffering its projected rows.
        // Keep a single pass for filtered and computed sources, where repeating predicates can be costly.
        var separateCount = parameters.Count && limit > 0 && !parameters.Distinct && analysisPlan is null &&
            collection.Type == "BASE TABLE" && whereClauses.Count == 0 && bboxJoin is null;
        var countColumn = QuoteIdentifier(FeatureQuery.TotalCountColumn);
        var countExpression = separateCount ? $"(select count(*) from {source})" : "count(*) over()";
        var prefix = analysisPlan?.Prefix ?? "";
        if (verticalWhere.Count > 0)
        {
            var geom = $"c.{QuoteIdentifier(collection.GeometryColumn!)}";
            if (collection.IsGeography) geom = $"({geom})::geometry";
            prefix = (prefix.Length == 0 ? "with " : prefix.TrimEnd() + ", ") +
                $"candidates as materialized (select t.* from {source}{whereClause}), " +
                $"transformed as materialized (select c.*, ST_Transform({geom}, {parameters.BboxCrsSrid}) as \"__pgdh_bbox_geom\" from candidates c)\n";
            source = "transformed t";
            whereClause = "\nwhere " + string.Join(" and ", verticalWhere);
        }
        var pageClause = $"\nlimit {(includeNext && limit > 0 ? (long)limit + 1 : limit)}\noffset {offset}";
        if (pageColumns is not null && (bboxJoin is not null || !columns.SequenceEqual(pageColumns)))
        {
            // Project GeoJSON and response CRS after OFFSET has discarded the skipped rows.
            pageColumns.AddRange(orderColumns!.Except(pageColumns));
            if (parameters.Count && !separateCount)
            {
                pageColumns.Add($"{countExpression} as {countColumn}");
                countExpression = $"t.{countColumn}";
            }
            source = $"(select {string.Join(", ", pageColumns)} from {source}{whereClause}{orderByClause}{pageClause}) t";
            whereClause = string.Empty;
            pageClause = string.Empty;
        }
        if (parameters.Count)
            selectClause += $",\n    {countExpression} as {countColumn}";
        var sql =
$"""
{prefix}select
    {distinct}{selectClause}
from {source}{whereClause}{orderByClause}{pageClause}
""";

        return new FeatureQuery
        {
            Collection = collection,
            Sql = sql,
            Parameters = sqlParameters,
            PageSize = includeNext ? limit : null,
            Offset = offset
        };
    }

    public FeatureQuery BuildAggregation(CollectionMetadata collection, FeatureQueryParameters parameters,
        IReadOnlyList<string> groupBy, string aggregate, string? valueColumn)
    {
        var columns = collection.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        if (groupBy.Count > 8 || groupBy.Distinct(StringComparer.OrdinalIgnoreCase).Count() != groupBy.Count)
            throw new ArgumentException("groupby requires at most eight distinct properties.");
        var groups = groupBy.Select(name => columns.TryGetValue(name, out var col) &&
                !name.Equals(collection.GeometryColumn, StringComparison.OrdinalIgnoreCase)
                ? col : throw new ArgumentException($"Unknown or spatial group property '{name}'."))
            .Select(col => $"t.{QuoteIdentifier(col.Name)}").ToList();
        var op = aggregate.ToLowerInvariant();
        string expression;
        if (op == "count") expression = "count(*)";
        else if (op is "union" or "extent")
        {
            if (!collection.IsSpatial || collection.GeometryColumn is null)
                throw new ArgumentException("Spatial aggregation requires a visible geometry column.");
            var geom = $"t.{QuoteIdentifier(collection.GeometryColumn)}";
            if (collection.IsGeography) geom = $"({geom})::geometry";
            if (op == "union")
                expression = $"ST_AsGeoJSON(ST_Union({geom}), {parameters.Precision ?? 9})";
            else
            {
                var geometryColumn = columns[collection.GeometryColumn];
                var spatial = SpatialColumnMetadata.Resolve(collection, geometryColumn);
                expression = spatial is { Srid: > 0, Dimensions: 2 }
                    ? $"ST_AsGeoJSON(ST_Envelope(ST_SetSRID(ST_Extent({geom})::geometry, {spatial.Srid})), {parameters.Precision ?? 9})"
                    : $"ST_AsGeoJSON(ST_Envelope(ST_Collect({geom})), {parameters.Precision ?? 9})";
            }
        }
        else if (op is "sum" or "avg" or "min" or "max")
        {
            if (valueColumn is null || !columns.TryGetValue(valueColumn, out var value) ||
                value.Name.Equals(collection.GeometryColumn, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("A visible numeric value property is required.");
            if (op is "sum" or "avg" && value.Type is not ("smallint" or "integer" or "bigint" or "real" or "double precision") &&
                !value.Type.StartsWith("numeric", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("sum/avg require a numeric property.");
            expression = $"{op}(t.{QuoteIdentifier(value.Name)})";
        }
        else throw new ArgumentException("Supported aggregations: count, sum, avg, min, max, union, extent.");

        var sqlParameters = new List<NpgsqlParameter>();
        var where = new List<string>();
        var verticalWhere = new List<string>();
        var deferredVertical = collection.Columns.Any(c => c.Name.Equals("__pgdh_bbox_geom", StringComparison.OrdinalIgnoreCase))
            ? null : verticalWhere;
        AppendBboxFilter(collection, parameters.Bbox, parameters.BboxCrsSrid, where, sqlParameters,
            deferredVertical: deferredVertical);
        AppendPropertyFilters(collection, parameters.Filters, where, sqlParameters);
        AppendFullTextSearch(collection, parameters, where, sqlParameters);
        if (parameters.Cql is not null)
            where.Add(CqlSql.Compile(parameters.Cql, collection, parameters.FilterCrsSrid, sqlParameters));
        AppendRowFilters(collection, where, sqlParameters);
        AppendTemporalFilter(collection, parameters.DateTime, where, sqlParameters);
        var select = groups.Select((g, i) => $"{g} as {QuoteIdentifier(groupBy[i])}").ToList();
        select.Add($"{expression} as \"value\"");
        var source = $"{QuoteIdentifier(collection.Schema)}.{QuoteIdentifier(collection.Name)} t";
        var prefix = "";
        if (verticalWhere.Count > 0)
        {
            var geom = $"c.{QuoteIdentifier(collection.GeometryColumn!)}";
            if (collection.IsGeography) geom = $"({geom})::geometry";
            prefix = $"with candidates as materialized (select t.* from {source}" +
                (where.Count == 0 ? "" : " where " + string.Join(" and ", where)) +
                $"), transformed as materialized (select c.*, ST_Transform({geom}, {parameters.BboxCrsSrid}) as \"__pgdh_bbox_geom\" from candidates c) ";
            source = "transformed t";
            where = verticalWhere;
        }
        var sql = $"{prefix}select {string.Join(", ", select)} from {source}" +
            (where.Count == 0 ? "" : " where " + string.Join(" and ", where)) +
            (groups.Count == 0 ? "" : " group by " + string.Join(", ", groups)) +
            (groups.Count == 0 ? "" : " order by " + string.Join(", ", groups)) +
            $" limit {_config.Feature.MaxLimit}";
        var rawJsonColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (op is "union" or "extent") rawJsonColumns.Add("value");
        return new FeatureQuery
        {
            Collection = collection,
            Sql = sql,
            Parameters = sqlParameters,
            RawJsonColumns = rawJsonColumns
        };
    }

    public FeatureQuery BuildFeatureById(
    CollectionMetadata collection,
    string id,
    int? responseCrsSrid = null,
    bool epsg4326AxisOrder = false,
    IReadOnlyList<string>? select = null,
    int? precision = null,
    bool plainJson = false)
    {
        var columns = BuildColumnList(
            collection,
            select,
            responseCrsSrid,
            precision: precision,
            epsg4326AxisOrder: epsg4326AxisOrder,
            plainJson: plainJson);

        if (columns.Count == 0)
        {
            throw new InvalidOperationException(
                $"Collection '{collection.Schema}.{collection.Name}' has no visible columns.");
        }

        var primaryKeyColumn =
            collection.Columns
                .First(c => c.Name.Equals(
                    collection.PrimaryKey,
                    StringComparison.OrdinalIgnoreCase));

        var parameter = CreateParameter(
            "@id",
            primaryKeyColumn,
            id);
        var sqlParameters = new List<NpgsqlParameter> { parameter };
        var whereClauses = new List<string> { $"t.{QuoteIdentifier(collection.PrimaryKey)} = @id" };
        AppendRowFilters(collection, whereClauses, sqlParameters);

        var sql =
    $"""
select
    {string.Join(",\n    ", columns)}
from {QuoteIdentifier(collection.Schema)}.{QuoteIdentifier(collection.Name)} t
where {string.Join(" and ", whereClauses)}
limit 1
""";

        return new FeatureQuery
        {
            Collection = collection,
            Sql = sql,
            Parameters = sqlParameters
        };
    }


    private static List<string> BuildColumnList(
        CollectionMetadata collection,
        IReadOnlyList<string>? select,
        int? responseCrsSrid,
        AnalysisPlan? analysis = null,
        int? precision = null,
        bool epsg4326AxisOrder = false,
        bool plainJson = false,
        List<string>? pageColumns = null)
    {
        var columns = new List<string>();

        IEnumerable<ColumnMetadata> source;

        if (select is { Count: > 0 })
        {
            var byName = collection.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
            var ordered = new List<ColumnMetadata>();

            foreach (var name in select)
            {
                if (!byName.TryGetValue(name, out var col))
                    throw new InvalidOperationException($"Unknown or unauthorized property '{name}'.");
                if (ordered.Any(existing => existing.Name.Equals(col.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException($"Property '{name}' was selected more than once.");
                ordered.Add(col);
            }

            source = ordered;
        }
        else
        {
            source = collection.Columns;
        }

        var geomSrid = analysis?.GeometrySrid ?? collection.Srid ?? 4326;
        var targetSrid = analysis?.OutputSrid ?? responseCrsSrid ?? 4326;

        foreach (var column in source)
        {
            var columnReference = $"t.{QuoteIdentifier(column.Name)}";
            pageColumns?.Add(columnReference);
            var primary = column.Name.Equals(collection.GeometryColumn, StringComparison.OrdinalIgnoreCase);
            var spatialColumn = primary || column.Type.StartsWith("geometry", StringComparison.OrdinalIgnoreCase) ||
                column.Type.StartsWith("geography", StringComparison.OrdinalIgnoreCase);
            if ((collection.IsSpatial || plainJson) && spatialColumn)
            {
                var geomExpr = primary && analysis is not null ? analysis.Geometry : columnReference;
                if (column.Type.StartsWith("geography", StringComparison.OrdinalIgnoreCase) || primary && collection.IsGeography)
                    geomExpr = $"({geomExpr})::geometry";

                if (primary && (targetSrid != geomSrid || collection.Srid is null))
                {
                    geomExpr = $"ST_Transform({geomExpr}, {targetSrid})";
                }
                else if (!primary && SpatialColumnMetadata.Resolve(collection, column).Srid != targetSrid)
                    geomExpr = $"ST_Transform({geomExpr}, {targetSrid})";
                if (targetSrid == 4326 && epsg4326AxisOrder)
                    geomExpr = $"ST_FlipCoordinates({geomExpr})";

                // The primary geometry is written as raw GeoJSON by JsonWriter.
                // Secondary geometries retain a JSON type for the generic property writer.
                var jsonType = primary ? "" : "::json";
                columns.Add($"ST_AsGeoJSON({geomExpr}, {precision ?? 9}){jsonType} as {QuoteIdentifier(column.Name)}");
                continue;
            }

            columns.Add(columnReference);
        }

        return columns;
    }

    
    private string? AppendBboxFilter(
        CollectionMetadata collection,
        double[]? bbox,
        int crsSrid,
        List<string> whereClauses,
        List<NpgsqlParameter> sqlParameters,
        bool epsg4326AxisOrder = false,
        List<string>? deferredVertical = null,
        bool optimizePage = false)
    {
        if (bbox is null)
            return null;

        if (!collection.IsSpatial || collection.GeometryColumn is null) return null;

        if (bbox.Length is not (4 or 6))
        {
            throw new ArgumentException("bbox must contain 4 or 6 coordinate values.");
        }
        if (crsSrid == 4326 && epsg4326AxisOrder)
        {
            bbox = (double[])bbox.Clone();
            var dims = bbox.Length / 2;
            (bbox[0], bbox[1]) = (bbox[1], bbox[0]);
            (bbox[dims], bbox[dims + 1]) = (bbox[dims + 1], bbox[dims]);
        }

        var p = "@bbox";

        // bbox geldiği CRS'te envelope oluştur, gerekirse geometri SRID'ine transform et
        var dimensions = bbox.Length / 2;
        string Envelope(string minX, string maxX) => $"ST_MakeEnvelope({minX}, {p}1, {maxX}, {p}{dimensions + 1}, {crsSrid})";

        var geomSrid = collection.Srid ?? 4326;

        var rawSpatial = $"t.{QuoteIdentifier(collection.GeometryColumn)}";
        var geometry = collection.IsGeography ? $"({rawSpatial})::geometry" : rawSpatial;
        string Intersects(string envelope) => collection.Srid is null
            ? $"ST_Intersects(ST_Transform({geometry}, {crsSrid}), {envelope})"
            : $"ST_Intersects({geometry}, {(geomSrid == crsSrid ? envelope : $"ST_Transform({envelope}, {geomSrid})")})";
        var wrapsAntimeridian = crsSrid == 4326 && bbox[0] > bbox[dimensions];
        var predicate = wrapsAntimeridian
            ? $"({Intersects(Envelope(p + "0", "180"))} or {Intersects(Envelope("-180", p + dimensions))})"
            : Intersects(Envelope(p + "0", p + dimensions));
        if (dimensions == 3)
        {
            var needsTransform = collection.Srid is null || geomSrid != crsSrid;
            var vertical = needsTransform
                ? $"ST_Transform({geometry}, {crsSrid})" : geometry;
            if (needsTransform && deferredVertical is not null)
                vertical = "t.\"__pgdh_bbox_geom\"";
            string Volume(string minX, string maxX)
            {
                var volume = $"ST_SetSRID(ST_3DMakeBox(ST_MakePoint({minX}, {p}1, {p}2), ST_MakePoint({maxX}, {p}4, {p}5))::geometry, {crsSrid})";
                // Intersection with a solid box means crossing a face or having a vertex inside.
                return $"(ST_3DIntersects({vertical}, {volume}) or exists (select 1 from ST_DumpPoints({vertical}) vertex " +
                    $"where ST_X(vertex.geom) between {minX} and {maxX} and ST_Y(vertex.geom) between {p}1 and {p}4 and ST_Z(vertex.geom) between {p}2 and {p}5))";
            }
            var volumeMatch = crsSrid == 4326 && bbox[0] > bbox[3]
                ? $"({Volume(p + "0", "180")} or {Volume("-180", p + "3")})" : Volume(p + "0", p + "3");
            var heightPredicate = $"(ST_NDims({geometry}) < 3 or (ST_ZMax({vertical}) >= {p}2 and ST_ZMin({vertical}) <= {p}5 and {volumeMatch}))";
            if (needsTransform && deferredVertical is not null)
                deferredVertical.Add(heightPredicate);
            else
                predicate = $"({predicate} and {heightPredicate})";
        }
        for (var i = 0; i < bbox.Length; i++)
        {
            sqlParameters.Add(new NpgsqlParameter($"{p}{i}", NpgsqlDbType.Double) { Value = bbox[i] });
        }

        // Keep the exact spatial check separate so the outer scan can stop in PK order.
        if (optimizePage && dimensions == 2 && !wrapsAntimeridian && collection.Srid == crsSrid &&
            collection.EstimatedExtent is { } extent && CoversMostOfExtent(bbox, extent))
            return $" cross join lateral (select 1 where {predicate} offset 0) as bbox_match";

        whereClauses.Add(predicate);
        return null;
    }

    private static bool CoversMostOfExtent(double[] bbox, (double MinX, double MinY, double MaxX, double MaxY) extent)
    {
        var width = extent.MaxX - extent.MinX;
        var height = extent.MaxY - extent.MinY;
        if (width <= 0 || height <= 0)
            return false;

        var overlapWidth = Math.Max(0, Math.Min(bbox[2], extent.MaxX) - Math.Max(bbox[0], extent.MinX));
        var overlapHeight = Math.Max(0, Math.Min(bbox[3], extent.MaxY) - Math.Max(bbox[1], extent.MinY));
        return (overlapWidth / width) * (overlapHeight / height) >= 0.5;
    }

    private static void AppendTemporalFilter(CollectionMetadata collection, TemporalInterval? interval,
        List<string> where, List<NpgsqlParameter> parameters)
    {
        if (interval is null) return;
        var column = collection.Columns.FirstOrDefault(c => c.Type == "date" || c.Type.StartsWith("timestamp", StringComparison.OrdinalIgnoreCase));
        if (column is null) return; // Features without a temporal property match datetime filters.
        var conditions = new List<string>();
        void Bound(DateTimeOffset? bound, string name, string comparison)
        {
            if (bound is null) return;
            var type = column.Type == "date" ? NpgsqlDbType.Date :
                column.Type.Contains("with time zone", StringComparison.OrdinalIgnoreCase) ? NpgsqlDbType.TimestampTz : NpgsqlDbType.Timestamp;
            var value = type == NpgsqlDbType.Date ? bound.Value.UtcDateTime.Date : bound.Value.UtcDateTime;
            if (type != NpgsqlDbType.TimestampTz) value = System.DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
            parameters.Add(new NpgsqlParameter(name, type) { Value = value });
            conditions.Add($"t.{QuoteIdentifier(column.Name)} {comparison} @{name}");
        }
        Bound(interval.Start, "datetime_start", ">=");
        Bound(interval.End, "datetime_end", "<=");
        where.Add($"(t.{QuoteIdentifier(column.Name)} is null or ({string.Join(" and ", conditions)}))");
    }

    private static void AppendFullTextSearch(
        CollectionMetadata collection,
        FeatureQueryParameters query,
        List<string> where,
        List<NpgsqlParameter> parameters)
    {
        if (query.Search is null) return;

        var visible = collection.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var searchParameter = UniqueParameterName(parameters, "search_query");
        var languageParameter = UniqueParameterName(parameters, "search_language");
        parameters.Add(new NpgsqlParameter(searchParameter, NpgsqlDbType.Text) { Value = query.Search });
        parameters.Add(new NpgsqlParameter(languageParameter, NpgsqlDbType.Text) { Value = query.SearchLanguage });
        var tsQuery = $"websearch_to_tsquery(cast({languageParameter} as regconfig), {searchParameter})";

        if (query.SearchColumn is not null)
        {
            if (!visible.TryGetValue(query.SearchColumn, out var column))
                throw new ArgumentException($"Unknown or unauthorized search_column '{query.SearchColumn}'.");
            if (!column.Type.Equals("tsvector", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("search_column must identify a visible tsvector column.");
            EnsureSearchVectorDoesNotExposeHiddenColumns(collection, column, visible.Keys);
            where.Add($"t.{QuoteIdentifier(column.Name)} @@ {tsQuery}");
            return;
        }

        var fields = query.SearchFields ?? throw new ArgumentException("search requires search_column or search_fields.");
        var expressions = new List<string>(fields.Count);
        foreach (var field in fields)
        {
            if (!visible.TryGetValue(field, out var column))
                throw new ArgumentException($"Unknown or unauthorized search field '{field}'.");
            if (!IsTextSearchSource(column.Type))
                throw new ArgumentException($"search field '{field}' must be a text, varchar, char, name, or citext column.");
            expressions.Add($"coalesce(t.{QuoteIdentifier(column.Name)}::text, '')");
        }
        var document = $"concat_ws(' ', {string.Join(", ", expressions)})";
        where.Add($"to_tsvector(cast({languageParameter} as regconfig), {document}) @@ {tsQuery}");
    }

    private static void EnsureSearchVectorDoesNotExposeHiddenColumns(
        CollectionMetadata collection,
        ColumnMetadata vector,
        IEnumerable<string> visibleColumnNames)
    {
        var visible = new HashSet<string>(visibleColumnNames, StringComparer.OrdinalIgnoreCase);
        var all = collection.PolicyColumns ?? collection.Columns;
        var hasHiddenColumns = all.Any(column => !visible.Contains(column.Name));
        if (!hasHiddenColumns) return;

        // Generated-column dependencies are authoritative. Trigger-maintained
        // vectors have no catalog provenance, so fail closed when a role hides
        // any column: the vector may contain that hidden content.
        if (vector.GeneratedFromColumns.Count == 0 ||
            vector.GeneratedFromColumns.Any(source => !visible.Contains(source)))
            throw new ArgumentException(
                $"search_column '{vector.Name}' cannot be used because its source columns are hidden or cannot be verified.");
    }

    private static bool IsTextSearchSource(string type)
    {
        var normalized = type.ToLowerInvariant();
        return normalized is "text" or "name" or "citext" or "character" or "character varying" ||
               normalized.StartsWith("character(", StringComparison.Ordinal) ||
               normalized.StartsWith("character varying(", StringComparison.Ordinal) ||
               normalized.StartsWith("varchar(", StringComparison.Ordinal) ||
               normalized.StartsWith("char(", StringComparison.Ordinal);
    }

    private static string UniqueParameterName(IReadOnlyCollection<NpgsqlParameter> parameters, string baseName)
    {
        var name = "@" + baseName;
        var suffix = 0;
        while (parameters.Any(parameter => parameter.ParameterName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                                           parameter.ParameterName.Equals(name[1..], StringComparison.OrdinalIgnoreCase)))
            name = $"@{baseName}_{++suffix}";
        return name;
    }

   

    private void AppendPropertyFilters(
        CollectionMetadata collection,
        IReadOnlyList<PropertyFilter> filters,
        List<string> whereClauses,
        List<NpgsqlParameter> sqlParameters)
    {
        if (filters.Count == 0)
            return;

        var columnsByName = collection.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var filter in filters)
        {
            if (!columnsByName.TryGetValue(filter.PropertyName, out var column))
            {
                throw new ArgumentException(
                    $"Unknown property '{filter.PropertyName}' for collection '{collection.Schema}.{collection.Name}'.");
            }

            if (collection.IsSpatial &&
                collection.GeometryColumn is not null &&
                column.Name.Equals(collection.GeometryColumn, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Geometry column '{column.Name}' cannot be filtered directly.");
            }

            var c = $"t.{QuoteIdentifier(column.Name)}";
            var idx = sqlParameters.Count;

            switch (filter.Operator)
            {
                case FilterOperator.Eq:
                    whereClauses.Add($"{c} = {Add(c, 0)}");
                    break;

                case FilterOperator.Neq:
                    whereClauses.Add($"{c} != {Add(c, 0)}");
                    break;

                case FilterOperator.Gt:
                    whereClauses.Add($"{c} > {Add(c, 0)}");
                    break;

                case FilterOperator.Gte:
                    whereClauses.Add($"{c} >= {Add(c, 0)}");
                    break;

                case FilterOperator.Lt:
                    whereClauses.Add($"{c} < {Add(c, 0)}");
                    break;

                case FilterOperator.Lte:
                    whereClauses.Add($"{c} <= {Add(c, 0)}");
                    break;

                case FilterOperator.In:
                case FilterOperator.NotIn:
                    {
                        if (filter.Values.Count == 0)
                            throw new ArgumentException($"'in'/'not in' for '{filter.PropertyName}' requires values.");

                        var placeholders = new List<string>(filter.Values.Count);

                        for (var i = 0; i < filter.Values.Count; i++)
                        {
                            var p = $"@p{idx}_{i}";
                            placeholders.Add(p);
                            sqlParameters.Add(CreateParameter(p, column, filter.Values[i]));
                        }

                        var op = filter.Operator == FilterOperator.In ? "in" : "not in";
                        whereClauses.Add($"{c} {op} ({string.Join(", ", placeholders)})");
                        break;
                    }

                case FilterOperator.IsNull:
                    whereClauses.Add($"{c} is null");
                    break;

                case FilterOperator.IsNotNull:
                    whereClauses.Add($"{c} is not null");
                    break;

                case FilterOperator.Like:
                case FilterOperator.NotLike:
                    {
                        var raw = Single(filter);

                        var pattern = raw
                            .Replace("%", "\\%")
                            .Replace("_", "\\_")
                            .Replace('*', '%')
                            .Replace('?', '_');

                        var p = $"@p{idx}";
                        sqlParameters.Add(new NpgsqlParameter(p, NpgsqlDbType.Text) { Value = pattern });

                        var op = filter.Operator == FilterOperator.Like ? "ilike" : "not ilike";
                        whereClauses.Add($"{c} {op} {p}");
                        break;
                    }

                case FilterOperator.ILike:
                case FilterOperator.NotILike:
                    {
                        var raw = Single(filter).Replace('*', '%').Replace('?', '_');

                        var p = $"@p{idx}";
                        sqlParameters.Add(new NpgsqlParameter(p, NpgsqlDbType.Text) { Value = raw });

                        var op = filter.Operator == FilterOperator.ILike ? "ilike" : "not ilike";
                        whereClauses.Add($"{c} {op} {p}");
                        break;
                    }

                case FilterOperator.Between:
                    {
                        if (filter.Values.Count != 2)
                            throw new ArgumentException($"'between' for '{filter.PropertyName}' requires 2 values.");

                        var pLow = $"@p{idx}_lo";
                        var pHigh = $"@p{idx}_hi";

                        sqlParameters.Add(CreateParameter(pLow, column, filter.Values[0]));
                        sqlParameters.Add(CreateParameter(pHigh, column, filter.Values[1]));

                        whereClauses.Add($"{c} between {pLow} and {pHigh}");
                        break;
                    }

                default:
                    throw new NotSupportedException($"Operator '{filter.Operator}' not supported.");
            }

            continue;

            string Add(string _, int valueIndex)
            {
                var p = $"@p{idx}";
                sqlParameters.Add(CreateParameter(p, column, filter.Values[valueIndex]));
                return p;
            }
        }
    }

    internal void AppendRowFilters(CollectionMetadata collection, List<string> where, List<NpgsqlParameter> parameters)
    {
        if (collection.RowFilters is null) return;
        var policyCollection = collection.Copy();
        policyCollection.Columns = (collection.PolicyColumns ?? collection.Columns).ToList();
        var branches = new List<string>();
        foreach (var group in collection.RowFilters)
        {
            var conditions = new List<string>();
            try { AppendPropertyFilters(policyCollection, group, conditions, parameters); }
            catch (ArgumentException) { continue; } // Invalid policy types fail closed.
            branches.Add(conditions.Count == 0 ? "true" : $"({string.Join(" and ", conditions)})");
        }
        where.Add(branches.Count == 0 ? "false" : $"({string.Join(" or ", branches)})");
    }

    private static string Single(PropertyFilter f)
    {
        if (f.Values.Count != 1)
            throw new ArgumentException($"'{f.Operator}' for '{f.PropertyName}' requires exactly 1 value.");
        return f.Values[0];
    }


    internal static NpgsqlParameter CreateParameter(
        string name,
        ColumnMetadata column,
        string raw)
    {
        var type =
            column.Type
                .ToLowerInvariant();

        try
        {
            if (type is "smallint" or "integer" or "bigint" or
                "smallserial" or "serial" or "bigserial")
            {
                return new NpgsqlParameter(
                    name,
                    long.Parse(
                        raw,
                        CultureInfo.InvariantCulture));
            }

            if (type.StartsWith("numeric") ||
                type.StartsWith("decimal"))
            {
                return new NpgsqlParameter(
                    name,
                    decimal.Parse(
                        raw,
                        CultureInfo.InvariantCulture));
            }

            if (type == "real")
            {
                var value = float.Parse(raw, CultureInfo.InvariantCulture);
                if (!float.IsFinite(value)) throw new FormatException();
                return new NpgsqlParameter(
                    name,
                    value);
            }

            if (type == "double precision")
            {
                var value = double.Parse(raw, CultureInfo.InvariantCulture);
                if (!double.IsFinite(value)) throw new FormatException();
                return new NpgsqlParameter(
                    name,
                    value);
            }

            if (type == "boolean")
            {
                return new NpgsqlParameter(
                    name,
                    bool.Parse(raw));
            }

           

            if (type == "uuid")
            {
                return new NpgsqlParameter(
                    name,
                    Guid.Parse(raw));
            }
            if (type == "date")
            {
                if (!DateTime.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
                    throw new FormatException();
                return new NpgsqlParameter(
                    name,
                    date.Date);
            }

            if (type.Contains("timestamp"))
            {
                return new NpgsqlParameter(
                    name,
                    DateTimeOffset.Parse(
                        raw,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal |
                        DateTimeStyles.AdjustToUniversal));
            }

            if (type is "time" or "time without time zone")
                return new NpgsqlParameter(name, TimeOnly.Parse(raw, CultureInfo.InvariantCulture));

            if (type.StartsWith("interval", StringComparison.Ordinal))
                return new NpgsqlParameter(name, TimeSpan.Parse(raw, CultureInfo.InvariantCulture));

            if (type is "inet" or "cidr")
                return new NpgsqlParameter(name, System.Net.IPAddress.Parse(raw));

            if (type == "bytea")
            {
                var bytes = raw.StartsWith("\\x", StringComparison.OrdinalIgnoreCase)
                    ? Convert.FromHexString(raw[2..])
                    : Convert.FromBase64String(raw);
                return new NpgsqlParameter(name, NpgsqlDbType.Bytea) { Value = bytes };
            }

            if (type is "json" or "jsonb")
            {
                using var _ = System.Text.Json.JsonDocument.Parse(raw);
                return new NpgsqlParameter(name, type == "json" ? NpgsqlDbType.Json : NpgsqlDbType.Jsonb)
                    { Value = raw };
            }
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new ArgumentException(
                $"Invalid value '{raw}' for column '{column.Name}' of type '{column.Type}'.", ex);
        }

        return new NpgsqlParameter(
            name,
            raw);
    }


    private static string BuildOrderByClause(CollectionMetadata collection, FeatureQueryParameters parameters,
        List<string>? orderColumns = null)
    {
        var orderBy = parameters.OrderBy ?? [];
        var byName = collection.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        var ordered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in orderBy)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var desc = raw.StartsWith('-');
            var name = desc ? raw[1..] : raw;

            if (name.StartsWith('+'))
                name = name[1..];

            if (!byName.TryGetValue(name, out var column))
                throw new ArgumentException($"Unknown property '{name}' in 'orderby'.");
            if (!SchemaSupport.IsSortable(collection, column))
                throw new ArgumentException($"Property '{name}' is not sortable.");

            var reference = $"t.{QuoteIdentifier(column.Name)}";
            parts.Add($"{reference} {(desc ? "desc" : "asc")}");
            orderColumns?.Add(reference);
            ordered.Add(column.Name);
        }

        // A selected subset with DISTINCT must keep its deduplication semantics:
        // adding an unselected PK to SELECT would change the result set.
        if (collection.PrimaryKey is { } pk && byName.TryGetValue(pk, out var key) &&
            !ordered.Contains(key.Name) &&
            (!parameters.Distinct || parameters.Select is not { Count: > 0 } ||
             parameters.Select.Contains(key.Name, StringComparer.OrdinalIgnoreCase)))
        {
            var reference = $"t.{QuoteIdentifier(key.Name)}";
            parts.Add($"{reference} asc");
            orderColumns?.Add(reference);
        }

        if (parts.Count == 0 && parameters.Distinct)
        {
            var count = parameters.Select is { Count: > 0 }
                ? parameters.Select.Count(byName.ContainsKey) : collection.Columns.Count;
            parts.AddRange(Enumerable.Range(1, count).Select(i => i.ToString(CultureInfo.InvariantCulture)));
        }

        return parts.Count == 0 ? string.Empty : $"\norder by {string.Join(", ", parts)}";
    }


    private static string QuoteIdentifier(string? value) => "\"" + (value ?? "").Replace("\"", "\"\"") + "\"";

    private static int ResolveOffset(int? requested)
    {
        if (requested is null)
            return 0;

        if (requested.Value < 0)
            throw new ArgumentException("'offset' must be >= 0.");

        return requested.Value;
    }
    private int ResolveLimit(int? requested)
    {
        var maxLimit = _config.Feature.MaxLimit;
        if (maxLimit < 0)
            throw new InvalidOperationException("Feature.MaxLimit must be >= 0.");

        var defaultLimit = Math.Min(_config.Feature.DefaultLimit, maxLimit);

        if (requested is null)
            return defaultLimit;

        if (requested.Value < 0)
            throw new ArgumentException("'limit' must be >= 0.");

        return Math.Min(requested.Value, maxLimit);
    }
}


public static class FeatureQueryParametersParser
{
    private const int MaxSearchLength = 4096;
    private const int MaxSearchFields = 32;

    public static FeatureQueryParameters Parse(IDictionary<string, string?> query)
    {
        int? limit = ParseInt(query, "limit");
        int? offset = ParseInt(query, "offset");
        int? precision = ParseInt(query, "precision");
        if (precision is < 0 or > 15) throw new ArgumentException("'precision' must be between 0 and 15.");

        var select = ParseAliasedList(query, "properties", "select");

        if (select is { Count: 1 } && select[0] == "*")
        {
            select = null;
        }
        var orderBy = ParseAliasedList(query, "sortby", "orderby");

        var distinct = ParseBool(query, "distinct");
        var count = ParseBool(query, "count");
        
        double[]? bbox = null;
        if (query.TryGetValue("bbox", out var bboxRaw) && !string.IsNullOrWhiteSpace(bboxRaw))
        {
            try
            {
                bbox = bboxRaw.Split(',')
                    .Select(v => double.Parse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture))
                    .ToArray();
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw new ArgumentException($"Invalid 'bbox' value: '{bboxRaw}'.", ex);
            }

            if (bbox.Length is not (4 or 6) || bbox.Any(v => !double.IsFinite(v)))
                throw new ArgumentException("bbox must contain 4 or 6 finite coordinate values.");
        }

        var bboxCrs = 4326;
        if (query.TryGetValue("bbox-crs", out var bboxCrsRaw) && !string.IsNullOrWhiteSpace(bboxCrsRaw))
        {
            bboxCrs = ParseCrs(bboxCrsRaw, "bbox-crs");
        }
        if (bbox is not null)
        {
            var dimensions = bbox.Length / 2;
            var epsgAxisOrder = OgcSupport.UsesEpsg4326AxisOrder(bboxCrsRaw);
            var minX = bbox[epsgAxisOrder ? 1 : 0];
            var minY = bbox[epsgAxisOrder ? 0 : 1];
            var maxX = bbox[dimensions + (epsgAxisOrder ? 1 : 0)];
            var maxY = bbox[dimensions + (epsgAxisOrder ? 0 : 1)];
            if (minY > maxY || dimensions == 3 && bbox[2] > bbox[5] ||
                bboxCrs != 4326 && minX > maxX)
                throw new ArgumentException("bbox minimum values must not exceed maximum values (longitude may wrap across the antimeridian).");
            if (bboxCrs == 4326 && (Math.Abs(minX) > 180 || Math.Abs(maxX) > 180 ||
                Math.Abs(minY) > 90 || Math.Abs(maxY) > 90))
                throw new ArgumentException("CRS84 bbox longitude/latitude values are outside their valid ranges.");
        }

        int? responseCrs = null;
        if (query.TryGetValue("crs", out var crsRaw) && !string.IsNullOrWhiteSpace(crsRaw))
        {
            responseCrs = ParseCrs(crsRaw, "crs");
        }

       

        var filters = new List<PropertyFilter>();
        CqlNode? cql = null;
        var filterCrs = query.TryGetValue("filter-crs", out var rawFilterCrs) && !string.IsNullOrWhiteSpace(rawFilterCrs) ? ParseCrs(rawFilterCrs, "filter-crs") : 4326;
        if (query.TryGetValue("filter", out var filter))
        {
            if (string.IsNullOrWhiteSpace(filter) || filter.Length > 8192)
                throw new ArgumentException("filter must contain 1 to 8192 characters.");
            var language = query.TryGetValue("filter-lang", out var lang) ? lang : "cql2-text";
            cql = language?.ToLowerInvariant() switch
            {
                "cql2-text" => CqlParser.ParseText(filter),
                "cql2-json" => CqlParser.ParseJson(filter),
                _ => throw new ArgumentException("Unsupported filter-lang; use cql2-text or cql2-json.")
            };
        }
        else if (query.ContainsKey("filter-lang") || query.ContainsKey("filter-crs"))
            throw new ArgumentException("filter-lang and filter-crs require filter.");

        var search = ParseFullTextSearch(query);

        foreach (var (rawKey, rawValue) in query)
        {
            if (rawValue is null)
                continue;

            if (ReservedQueryKeys.Names.Contains(rawKey))
                continue;

            var key = rawKey;

            if (rawKey.EndsWith("!"))
                key += "=";

            else if (rawKey.EndsWith(">"))
                key += "=";

            else if (rawKey.EndsWith("<"))
                key += "=";

            else if (rawKey.EndsWith("~"))
                key += "=";

            var (property, op, inlineValue) = SplitOperator(key);

            var value = string.IsNullOrEmpty(inlineValue)
                ? rawValue
                : inlineValue;

            filters.Add(ParsePropertyFilter(property, op, value ?? "", inlineValue is not null));
        }

        return new FeatureQueryParameters
        {
            Limit = limit,
            Precision = precision,
            Offset = offset,
            Select = select,
            Distinct = distinct,
            OrderBy = orderBy,
            Bbox = bbox,
            BboxCrsSrid = bboxCrs,
            BboxCrsReference = bboxCrsRaw,
            BboxEpsg4326AxisOrder = OgcSupport.UsesEpsg4326AxisOrder(bboxCrsRaw),
            ResponseCrsSrid = responseCrs,
            ResponseCrsReference = crsRaw,
            ResponseEpsg4326AxisOrder = OgcSupport.UsesEpsg4326AxisOrder(crsRaw),
            Count = count,
            DateTime = query.TryGetValue("datetime", out var datetime) ? TemporalInterval.Parse(datetime ?? "") : null,
            Filters = filters,
            Cql = cql,
            FilterCrsSrid = filterCrs,
            FilterCrsReference = rawFilterCrs,
            FilterEpsg4326AxisOrder = OgcSupport.UsesEpsg4326AxisOrder(rawFilterCrs),
            Search = search.Query,
            SearchColumn = search.Column,
            SearchFields = search.Fields,
            SearchLanguage = search.Language
        };
    }

    private static (string? Query, string? Column, IReadOnlyList<string>? Fields, string Language) ParseFullTextSearch(
        IDictionary<string, string?> query)
    {
        var hasSearch = query.TryGetValue("search", out var rawSearch);
        var hasColumn = query.TryGetValue("search_column", out var rawColumn);
        var hasFields = query.TryGetValue("search_fields", out var rawFields);
        var hasLanguage = query.TryGetValue("search_language", out var rawLanguage);

        if (!hasSearch)
        {
            if (hasColumn || hasFields || hasLanguage)
                throw new ArgumentException("search_column, search_fields, and search_language require search.");
            return (null, null, null, "simple");
        }
        if (string.IsNullOrWhiteSpace(rawSearch) || rawSearch.Length > MaxSearchLength)
            throw new ArgumentException($"search must contain 1 to {MaxSearchLength} characters.");
        if (hasColumn == hasFields)
            throw new ArgumentException("search requires exactly one of search_column or search_fields.");

        var language = string.IsNullOrWhiteSpace(rawLanguage) ? "simple" : rawLanguage.Trim();
        if (language.Length > 63 || !language.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
            throw new ArgumentException("search_language must be a valid PostgreSQL text search configuration name.");

        if (hasColumn)
        {
            var column = rawColumn?.Trim();
            if (string.IsNullOrWhiteSpace(column) || column.Contains(','))
                throw new ArgumentException("search_column must contain exactly one column name.");
            return (rawSearch, column, null, language);
        }

        var fields = (rawFields ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length == 0 || fields.Length > MaxSearchFields ||
            fields.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Length)
            throw new ArgumentException($"search_fields must contain 1 to {MaxSearchFields} distinct column names.");
        return (rawSearch, null, fields, language);
    }

    private static (string Property, string Op, string? Value) SplitOperator(string key)
    {
        string[] ops =
        [
            "!~=",
        "~=",
        ">=",
        "<=",
        "!=",
        "==",
        ">",
        "<",
        "="
        ];

        foreach (var op in ops)
        {
            var idx = key.IndexOf(op, StringComparison.Ordinal);

            if (idx <= 0)
                continue;

            return (
                key[..idx],
                op,
                key[(idx + op.Length)..]
            );
        }

        return (key, "=", null);
    }

    private static PropertyFilter ParsePropertyFilter(string property, string op, string rawValue, bool allowLegacyShorthand)
    {
        if (allowLegacyShorthand && rawValue.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            var isNot = op is "!=" or "<>";

            return new PropertyFilter
            {
                PropertyName = property,
                Operator = isNot ? FilterOperator.IsNotNull : FilterOperator.IsNull,
                Values = []
            };
        }

        switch (op)
        {
            case "=":
            case "==":
                if (allowLegacyShorthand && rawValue.Contains(".."))
                    return BetweenFilter(property, rawValue);

                if (allowLegacyShorthand && rawValue.Contains(','))
                    return new PropertyFilter
                    {
                        PropertyName = property,
                        Operator = FilterOperator.In,
                        Values = SplitValues(rawValue)
                    };

                if (allowLegacyShorthand && (rawValue.Contains('*') || rawValue.Contains('?')))
                    return new PropertyFilter
                    {
                        PropertyName = property,
                        Operator = FilterOperator.Like,
                        Values = [rawValue]
                    };

                return new PropertyFilter
                {
                    PropertyName = property,
                    Operator = FilterOperator.Eq,
                    Values = [rawValue]
                };

            case "!=":
            case "<>":
                if (rawValue.Contains(','))
                    return new PropertyFilter
                    {
                        PropertyName = property,
                        Operator = FilterOperator.NotIn,
                        Values = SplitValues(rawValue)
                    };

                if (rawValue.Contains('*') || rawValue.Contains('?'))
                    return new PropertyFilter
                    {
                        PropertyName = property,
                        Operator = FilterOperator.NotLike,
                        Values = [rawValue]
                    };

                return new PropertyFilter
                {
                    PropertyName = property,
                    Operator = FilterOperator.Neq,
                    Values = [rawValue]
                };

            case ">":
                return new PropertyFilter { PropertyName = property, Operator = FilterOperator.Gt, Values = [rawValue] };

            case ">=":
                return new PropertyFilter { PropertyName = property, Operator = FilterOperator.Gte, Values = [rawValue] };

            case "<":
                return new PropertyFilter { PropertyName = property, Operator = FilterOperator.Lt, Values = [rawValue] };

            case "<=":
                return new PropertyFilter { PropertyName = property, Operator = FilterOperator.Lte, Values = [rawValue] };

            case "~=":
                return new PropertyFilter { PropertyName = property, Operator = FilterOperator.ILike, Values = [rawValue] };

            case "!~=":
                return new PropertyFilter { PropertyName = property, Operator = FilterOperator.NotILike, Values = [rawValue] };

            default:
                throw new ArgumentException($"Unsupported operator '{op}' for property '{property}'.");
        }
    }

    private static PropertyFilter BetweenFilter(string property, string rawValue)
    {
        var parts = rawValue.Split("..", 2);

        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            throw new ArgumentException(
                $"Invalid 'between' value '{rawValue}' for property '{property}'. Expected 'min..max'.");
        }

        return new PropertyFilter
        {
            PropertyName = property,
            Operator = FilterOperator.Between,
            Values = [parts[0].Trim(), parts[1].Trim()]
        };
    }

    public static int ParseCrs(string raw, string paramName)
    {
        if (raw.Equals(OgcSupport.Crs84, StringComparison.OrdinalIgnoreCase) || raw.Equals("CRS84", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals(OgcSupport.Crs84h, StringComparison.OrdinalIgnoreCase) || raw.Equals("CRS84h", StringComparison.OrdinalIgnoreCase))
            return 4326;
        // Legacy EPSG abbreviations remain available; official URI values must be exact.
        var match = System.Text.RegularExpressions.Regex.Match(raw,
            @"^(?:EPSG:|https?://www\.opengis\.net/def/crs/EPSG/0/)?(?<srid>[0-9]+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (match.Success && int.TryParse(match.Groups["srid"].Value, out var srid) && srid > 0)
            return srid;

        throw new ArgumentException($"Invalid '{paramName}' value: '{raw}'.");
    }

    private static bool ParseBool(IDictionary<string, string?> query, string key)
    {
        if (!query.TryGetValue(key, out var raw))
            return false;
        if (bool.TryParse(raw, out var value))
            return value;
        throw new ArgumentException($"Invalid '{key}' value: '{raw}'. Expected true or false.");
    }

    private static int? ParseInt(IDictionary<string, string?> query, string key)
    {
        if (!query.TryGetValue(key, out var raw))
            return null;
        if (!string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return value;
        throw new ArgumentException($"Invalid '{key}' value: '{raw}'. Expected an integer.");
    }

    private static IReadOnlyList<string>? ParseList(IDictionary<string, string?> query, string key)
    {
        if (!query.TryGetValue(key, out var raw))
            return null;

        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException($"'{key}' must contain at least one property name.");

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    private static IReadOnlyList<string>? ParseAliasedList(
        IDictionary<string, string?> query, string standardName, string legacyName)
    {
        var standard = ParseList(query, standardName);
        var legacy = ParseList(query, legacyName);
        if (standard is not null && legacy is not null)
            throw new ArgumentException($"Use either '{standardName}' or '{legacyName}', not both.");
        return standard ?? legacy;
    }

    private static List<string> SplitValues(string raw)
    {
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }
}
