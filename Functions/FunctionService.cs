using Microsoft.AspNetCore.Http;
using Npgsql;
using PgDataHub.Config;
using PgDataHub.Metadata;
using System.Text.Json;
using NetTopologySuite.Geometries;
using PgDataHub.Features;
using System.Globalization;

namespace PgDataHub.Functions;

public sealed class FunctionService
{
    private readonly MetadataService _metadata;
    private readonly FunctionConfig _config;

    public FunctionService(
        MetadataService metadata,
        PgDataHubConfig config)
    {
        _metadata = metadata;
        _config = config.Function;
    }
    public async Task<IReadOnlyList<FunctionMetadata>> GetFunctionsAsync(CancellationToken ct)
        => await _metadata.GetFunctionsAsync(ct);

    public async Task<FunctionMetadata?> GetFunctionAsync(
        string schema,
        string name,
        CancellationToken ct)
        => await _metadata.GetFunctionAsync(schema, name, ct);

    public async Task<FunctionMetadata?> GetFunctionAsync(uint oid, CancellationToken ct)
        => await _metadata.GetFunctionAsync(oid, ct);

    public async Task ExecuteAsync(
        string schema,
        string name,
        IQueryCollection query,
        HttpResponse response,
        CancellationToken ct)
    {
        var function = await _metadata.GetFunctionAsync(schema, name, ct);

        if (function is null)
            throw new KeyNotFoundException(
                "Function not found or its name is ambiguous; use the function OID endpoint for overloads.");

        await ExecuteAsync(function, query, response, ct);
    }

    public async Task ExecuteAsync(
        uint oid,
        IQueryCollection query,
        HttpResponse response,
        CancellationToken ct)
    {
        var function = await _metadata.GetFunctionAsync(oid, ct)
            ?? throw new KeyNotFoundException("Function not found.");

        await ExecuteAsync(function, query, response, ct);
    }

    internal async Task ExecuteAsync(
        FunctionMetadata function,
        IQueryCollection query,
        HttpResponse response,
        CancellationToken ct,
        bool allowVolatile = false)
    {
        if (function.IsVolatile && !allowVolatile)
            throw new InvalidOperationException("VOLATILE functions require an explicitly authorized POST request.");

        var rowset = function.ReturnType == FunctionReturnType.Rowset;
        var geoJson = OgcSupport.UseGeoJson(response.HttpContext.Request, function.GeometryColumn is not null,
            allowGeoJson: rowset, useFormatParameter: !function.Parameters.Any(p => p.Name.Equals("f", StringComparison.OrdinalIgnoreCase)));
        response.Headers.Append("Vary", "Accept");
        await using var conn = await Db.OpenConnectionAsync(ct);
        // A cached STABLE function may have been replaced by VOLATILE DDL.
        // Enforce read-only execution in PostgreSQL as well as in cached metadata.
        await using var transaction = !allowVolatile ? await conn.BeginTransactionAsync(ct) : null;
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = _config.DefaultTimeout;

        var args = BuildArguments(function, query, cmd);
        var page = function.ReturnType == FunctionReturnType.Rowset ? FunctionPage.Parse(query, _config.MaxRows) : null;
        cmd.CommandText = (transaction is not null ? "set transaction read only; " : "") + BuildSql(function, args, page, cmd);

        await using var reader = await cmd.ExecuteReaderAsync(ct);

        if (geoJson)
        {
            response.ContentType = "application/geo+json; charset=utf-8";
        }
        else
        {
            response.ContentType = "application/json; charset=utf-8";
        }
        if (rowset && function.GeometryColumn is not null && function.Srid is { } srid)
            response.Headers["Content-Crs"] = $"<{OgcSupport.CrsUri(srid)}>";

        await using var writer = new Utf8JsonWriter(response.BodyWriter);

        switch (function.ReturnType)
        {
            case FunctionReturnType.Rowset:
                await WriteRowsetAsync(function, reader, writer, ct, page, response.HttpContext.Request, geoJson);
                break;

            case FunctionReturnType.Composite:
                await WriteSingleObjectAsync(reader, writer, ct);
                break;

            case FunctionReturnType.Scalar:
                await WriteScalarAsync(reader, writer, ct);
                break;

            case FunctionReturnType.Json:
            case FunctionReturnType.Array:
                await WriteRawJsonValueAsync(reader, writer, ct);
                break;

            default:
                throw new NotSupportedException(
                    $"Unsupported function return type: {function.ReturnType}");
        }

        await writer.FlushAsync(ct);
        await reader.DisposeAsync();
        if (transaction is not null) await transaction.CommitAsync(ct);
    }

    private static string BuildArguments(
        FunctionMetadata function,
        IQueryCollection query,
        NpgsqlCommand cmd)
    {
        var args = new List<string>();

        for (var i = 0; i < function.Parameters.Count; i++)
        {
            var parameter = function.Parameters[i];

            if (!query.TryGetValue(parameter.Name, out var value) ||
                string.IsNullOrWhiteSpace(value))
            {
                if (parameter.HasDefault) continue;
                throw new ArgumentException(
                    $"Missing parameter: {parameter.Name}");
            }

            var npgsqlName = $"p{i}";
            if (parameter.Name.Equals("bbox", StringComparison.OrdinalIgnoreCase) &&
                (parameter.Type.StartsWith("geometry", StringComparison.OrdinalIgnoreCase) ||
                 parameter.Type.StartsWith("geography", StringComparison.OrdinalIgnoreCase)))
            {
                double[] box;
                try { box = value.ToString().Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray(); }
                catch (FormatException ex) { throw new ArgumentException("Invalid bbox argument.", ex); }
                if (box.Length != 4 || box.Any(x => !double.IsFinite(x)) || box[0] > box[2] || box[1] > box[3])
                    throw new ArgumentException("bbox requires minx,miny,maxx,maxy.");
                for (var j = 0; j < 4; j++) cmd.Parameters.AddWithValue($"p{i}_{j}", box[j]);
                args.Add($"{QuoteIdentifier(parameter.Name)} => ST_MakeEnvelope(@p{i}_0,@p{i}_1,@p{i}_2,@p{i}_3,4326)::{parameter.Type}");
                continue;
            }
            cmd.Parameters.AddWithValue(npgsqlName, value.ToString());

            args.Add(
                $"{QuoteIdentifier(parameter.Name)} => @{npgsqlName}::{parameter.Type}");
        }

        return string.Join(", ", args);
    }

    private string BuildSql(FunctionMetadata function, string args, FunctionPage? page, NpgsqlCommand cmd)
    {
        var fn =
            $"{QuoteIdentifier(function.Schema)}.{QuoteIdentifier(function.Name)}";

        return function.ReturnType switch
        {
            FunctionReturnType.Rowset => BuildRowsetSql(function, fn, args, page!, cmd),

            FunctionReturnType.Composite =>
                $"select * from {fn}({args})",

            FunctionReturnType.Json =>
                $"select {fn}({args})::text as value",

            FunctionReturnType.Array =>
                $"select to_json({fn}({args}))::text as value",

            FunctionReturnType.Scalar =>
                $"select {fn}({args}) as value",

            _ => throw new NotSupportedException()
        };
    }

    private static string BuildRowsetSql(FunctionMetadata function, string fn, string args,
        FunctionPage page, NpgsqlCommand cmd)
    {
        var columns = function.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var where = new List<string>();
        if (page.Bbox is { } bbox)
        {
            if (function.GeometryColumn is null)
                throw new ArgumentException("bbox requires a geometry result column.");
            var geom = $"t.{QuoteIdentifier(function.GeometryColumn)}";
            if (function.IsGeography) geom = $"({geom})::geometry";
            var srid = function.Srid ?? 4326;
            var envelope = "ST_MakeEnvelope(@fb0,@fb1,@fb2,@fb3,4326)";
            if (srid != 4326) envelope = $"ST_Transform({envelope},{srid})";
            for (var i = 0; i < 4; i++) cmd.Parameters.AddWithValue($"fb{i}", bbox[i]);
            where.Add($"ST_Intersects({geom},{envelope})");
        }
        if (page.Cql is not null)
        {
            var pseudo = new CollectionMetadata { GeometryColumn = function.GeometryColumn,
                IsSpatial = function.GeometryColumn is not null, IsGeography = function.IsGeography,
                Srid = function.Srid, Columns = function.Columns.Select(c => new ColumnMetadata
                    { Name = c.Name, Type = c.Type }).ToList() };
            var parameters = new List<NpgsqlParameter>();
            where.Add(CqlSql.Compile(page.Cql, pseudo, page.FilterSrid, parameters));
            cmd.Parameters.AddRange(parameters.ToArray());
        }
        var order = new List<string>();
        foreach (var raw in page.SortBy)
        {
            var name = raw.TrimStart('+', '-');
            if (!columns.TryGetValue(name, out var column))
                throw new ArgumentException($"Unknown function result property '{name}'.");
            order.Add($"t.{QuoteIdentifier(column.Name)} {(raw.StartsWith('-') ? "desc" : "asc")}");
        }
        if (order.Count == 0 && function.Columns.Count > 0)
            order.Add($"t.{QuoteIdentifier(function.Columns[0].Name)} asc");
        return $"select * from {fn}({args}) t" +
               (where.Count > 0 ? " where " + string.Join(" and ", where) : "") +
               (order.Count > 0 ? " order by " + string.Join(", ", order) : "") +
               $" limit {(long)page.Limit + 1} offset {page.Offset}";
    }

    private sealed record FunctionPage(int Limit, int Offset, IReadOnlyList<string> SortBy,
        double[]? Bbox, CqlNode? Cql, int FilterSrid)
    {
        public static FunctionPage Parse(IQueryCollection query, int maxRows)
        {
            static int Number(IQueryCollection q, string name, int fallback)
            {
                if (!q.TryGetValue(name, out var raw)) return fallback;
                if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
                    throw new ArgumentException($"Invalid {name}.");
                return value;
            }
            var limit = Math.Min(Number(query, "limit", Math.Min(1000, maxRows)), maxRows);
            var offset = Number(query, "offset", 0);
            var sort = query.TryGetValue("sortby", out var rawSort) ? rawSort.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
            double[]? bbox = null;
            if (query.TryGetValue("bbox", out var rawBox))
            {
                try { bbox = rawBox.ToString().Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray(); }
                catch (FormatException ex) { throw new ArgumentException("Invalid bbox.", ex); }
                if (bbox.Length != 4 || bbox.Any(x => !double.IsFinite(x)) || bbox[0] > bbox[2] || bbox[1] > bbox[3])
                    throw new ArgumentException("bbox requires minx,miny,maxx,maxy.");
            }
            CqlNode? cql = null;
            if (query.TryGetValue("filter", out var filter))
                cql = query.TryGetValue("filter-lang", out var lang) && lang.ToString() == "cql2-json"
                    ? CqlParser.ParseJson(filter.ToString()) : CqlParser.ParseText(filter.ToString());
            var filterSrid = query.TryGetValue("filter-crs", out var crs)
                ? FeatureQueryParametersParser.ParseCrs(crs.ToString(), "filter-crs") : 4326;
            return new(limit, offset, sort, bbox, cql, filterSrid);
        }
    }

    private static async Task WriteRowsetAsync(
        FunctionMetadata function,
        NpgsqlDataReader reader,
        Utf8JsonWriter writer,
        CancellationToken ct, FunctionPage? page, HttpRequest request, bool geoJson)
    {
        var geometryColumn = function.GeometryColumn is null ? null :
            function.Columns.FirstOrDefault(c => c.Name.Equals(function.GeometryColumn, StringComparison.OrdinalIgnoreCase));
        var returned = 0;
        var hasNext = false;
        var geometryOrdinal = geometryColumn is null ? -1 : reader.GetOrdinal(geometryColumn.Name);

        if (geoJson)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "FeatureCollection");
            writer.WritePropertyName("features");
            writer.WriteStartArray();

            while (await reader.ReadAsync(ct))
            {
                if (page is not null && returned >= page.Limit) { hasNext = page.Limit > 0; break; }
                writer.WriteStartObject();
                writer.WriteString("type", "Feature");

                writer.WritePropertyName("geometry");
                if (geometryOrdinal < 0) writer.WriteNullValue();
                else WriteValue(writer, reader.GetValue(geometryOrdinal));

                writer.WritePropertyName("properties");
                writer.WriteStartObject();

                for (var i = 0; i < reader.FieldCount; i++)
                {
                    if (i == geometryOrdinal) continue;
                    writer.WritePropertyName(reader.GetName(i));
                    WriteValue(writer, reader.GetValue(i));
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
                returned++;
            }

            writer.WriteEndArray();
        }
        else
        {
            if (page is not null) OgcSupport.SetJsonPageHeaders(request.HttpContext.Response, page.Limit, page.Offset);
            writer.WriteStartArray();

            while (await reader.ReadAsync(ct))
            {
                if (page is not null && returned >= page.Limit) break;
                WriteCurrentRowObject(writer, reader);
                returned++;
                if (writer.BytesPending >= 64 * 1024)
                {
                    writer.Flush();
                    await request.HttpContext.Response.BodyWriter.FlushAsync(ct);
                }
            }

            writer.WriteEndArray();
        }

        if (geoJson && page is not null)
        {
            var format = function.GeometryColumn is null &&
                !function.Parameters.Any(p => p.Name.Equals("f", StringComparison.OrdinalIgnoreCase)) ? "geojson" : null;
            var next = hasNext ? OgcSupport.PageLinks(request, page.Limit, page.Offset, true,
                format: format).FirstOrDefault(link => link.Rel == "next")?.Href : null;
            writer.WriteNumber("numberReturned", returned);
            writer.WriteStartArray("links");
            if (next is not null)
            {
                writer.WriteStartObject();
                writer.WriteString("rel", "next");
                writer.WriteString("href", next);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        if (geoJson) writer.WriteEndObject();
    }

    private static async Task WriteSingleObjectAsync(
        NpgsqlDataReader reader,
        Utf8JsonWriter writer,
        CancellationToken ct)
    {
        if (!await reader.ReadAsync(ct))
        {
            writer.WriteNullValue();
            return;
        }

        WriteCurrentRowObject(writer, reader);
    }

    private static async Task WriteScalarAsync(
        NpgsqlDataReader reader,
        Utf8JsonWriter writer,
        CancellationToken ct)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("value");

        if (await reader.ReadAsync(ct))
            WriteValue(writer, reader.GetValue(0));
        else
            writer.WriteNullValue();

        writer.WriteEndObject();
    }

    private static async Task WriteRawJsonValueAsync(
        NpgsqlDataReader reader,
        Utf8JsonWriter writer,
        CancellationToken ct)
    {
        if (!await reader.ReadAsync(ct) || reader.IsDBNull(0))
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteRawValue(reader.GetString(0));
    }

    private static void WriteCurrentRowObject(
        Utf8JsonWriter writer,
        NpgsqlDataReader reader)
    {
        writer.WriteStartObject();

        for (var i = 0; i < reader.FieldCount; i++)
        {
            writer.WritePropertyName(reader.GetName(i));
            WriteValue(writer, reader.GetValue(i));
        }

        writer.WriteEndObject();
    }

    private static void WriteValue(
    Utf8JsonWriter writer,
    object value)
    {
        if (value is null or DBNull)
        {
            writer.WriteNullValue();
            return;
        }

        if (value is Geometry geometry)
        {
            WriteGeometry(writer, geometry);
            return;
        }

        JsonSerializer.Serialize(writer, value);
    }
    private static void WriteGeometry(
    Utf8JsonWriter writer,
    Geometry geometry)
    {
        writer.WriteStartObject();

        writer.WriteString(
            "type",
            geometry.GeometryType);

        writer.WritePropertyName("coordinates");

        WriteCoordinates(
            writer,
            geometry);

        writer.WriteEndObject();
    }
    private static void WriteCoordinates(
    Utf8JsonWriter writer,
    Geometry geometry)
    {
        switch (geometry)
        {
            case Point point:
                writer.WriteStartArray();
                writer.WriteNumberValue(point.X);
                writer.WriteNumberValue(point.Y);
                writer.WriteEndArray();
                break;

            case MultiPoint multiPoint:
                writer.WriteStartArray();

                foreach (Point p in multiPoint.Geometries)
                {
                    writer.WriteStartArray();
                    writer.WriteNumberValue(p.X);
                    writer.WriteNumberValue(p.Y);
                    writer.WriteEndArray();
                }

                writer.WriteEndArray();
                break;

            case LineString line:
                WriteLineString(writer, line);
                break;

            case MultiLineString multiLine:
                writer.WriteStartArray();

                foreach (LineString l in multiLine.Geometries)
                {
                    WriteLineString(writer, l);
                }

                writer.WriteEndArray();
                break;

            case Polygon polygon:
                WritePolygon(writer, polygon);
                break;

            case MultiPolygon multiPolygon:
                writer.WriteStartArray();

                foreach (Polygon p in multiPolygon.Geometries)
                {
                    WritePolygon(writer, p);
                }

                writer.WriteEndArray();
                break;

            default:
                throw new NotSupportedException(
                    $"Geometry type {geometry.GeometryType} is not supported.");
        }
    }
    private static void WritePolygon(
    Utf8JsonWriter writer,
    Polygon polygon)
    {
        writer.WriteStartArray();

        WriteLineString(
            writer,
            polygon.ExteriorRing);

        foreach (var ring in polygon.InteriorRings)
        {
            WriteLineString(
                writer,
                ring);
        }

        writer.WriteEndArray();
    }
    private static void WriteLineString(
    Utf8JsonWriter writer,
    LineString line)
    {
        writer.WriteStartArray();

        foreach (var c in line.Coordinates)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(c.X);
            writer.WriteNumberValue(c.Y);
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
    }
    private static string QuoteIdentifier(string value)
        => "\"" + value.Replace("\"", "\"\"") + "\"";
}
