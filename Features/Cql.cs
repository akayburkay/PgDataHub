using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using PgDataHub.Metadata;
using NetTopologySuite.IO;

namespace PgDataHub.Features;

public abstract record CqlNode;
public sealed record CqlProperty(string Name) : CqlNode;
public sealed record CqlLiteral(object? Value) : CqlNode;
public sealed record CqlArray(IReadOnlyList<CqlNode> Values) : CqlNode;
public sealed record CqlGeometry(string GeoJson) : CqlNode;
public sealed record CqlWkt(string Wkt) : CqlNode;
public sealed record CqlBbox(double[] Coordinates) : CqlNode;
public sealed record CqlCall(string Op, IReadOnlyList<CqlNode> Args) : CqlNode;

public static class CqlParser
{
    private static readonly Regex Tokens = new(@"\G\s*(?:(?<string>'(?:''|\\.|[^'\\])*')|(?<quoted>""(?:""""|[^""])*"")|(?<number>\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)|(?<name>[\p{L}_:][\p{L}\p{N}_:.\u0300-\u036F]*)|(?<op><=|>=|<>|!=|[=<>()[\],+*/%^-]))", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    public static CqlNode ParseText(string input)
    {
        if (input.Length > 8192) throw new ArgumentException("CQL2 filter is too long.");
        var tokens = new List<string>();
        for (int pos = 0; pos < input.Length;)
        {
            var m = Tokens.Match(input, pos);
            if (!m.Success) { if (string.IsNullOrWhiteSpace(input[pos..])) break; throw new ArgumentException($"Invalid CQL2 token at position {pos}."); }
            tokens.Add(m.Value.TrimStart()); pos += m.Length;
            if (tokens.Count > 512) throw new ArgumentException("CQL2 filter is too complex.");
        }
        return new TextParser(tokens).Parse();
    }
    public static CqlNode ParseJson(string input)
    {
        if (input.Length > 8192) throw new ArgumentException("CQL2 filter is too long.");
        try { using var doc = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 32 }); return Read(doc.RootElement, 0); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException) { throw new ArgumentException("Invalid CQL2 JSON.", ex); }
    }
    private static CqlNode Read(JsonElement e, int depth)
    {
        if (depth > 24) throw new ArgumentException("CQL2 filter is too deep.");
        if (e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty("property", out var p) && p.ValueKind == JsonValueKind.String && e.EnumerateObject().Count() == 1)
                return new CqlProperty(p.GetString()!);
            if (e.TryGetProperty("bbox", out var box) && e.EnumerateObject().Count() == 1 && box.ValueKind == JsonValueKind.Array)
                return new CqlBbox(box.EnumerateArray().Select(x => x.GetDouble()).ToArray());
            if (e.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && e.TryGetProperty("coordinates", out _) && e.EnumerateObject().Count() == 2)
                return new CqlGeometry(e.GetRawText());
            if (e.TryGetProperty("type", out type) && type.ValueKind == JsonValueKind.String &&
                type.GetString() == "GeometryCollection" && e.TryGetProperty("geometries", out _) && e.EnumerateObject().Count() == 2)
                return new CqlGeometry(e.GetRawText());
            if (e.TryGetProperty("date", out var date) && e.EnumerateObject().Count() == 1 && date.ValueKind == JsonValueKind.String)
                return new CqlCall("DATE", [new CqlLiteral(date.GetString())]);
            if (e.TryGetProperty("timestamp", out var timestamp) && e.EnumerateObject().Count() == 1 && timestamp.ValueKind == JsonValueKind.String)
                return new CqlCall("TIMESTAMP", [new CqlLiteral(timestamp.GetString())]);
            if (e.TryGetProperty("interval", out var interval) && e.EnumerateObject().Count() == 1 && interval.ValueKind == JsonValueKind.Array && interval.GetArrayLength() == 2)
                return new CqlCall("INTERVAL", interval.EnumerateArray().Select(x => Read(x, depth + 1)).ToArray());
            if (!e.TryGetProperty("op", out var op) || op.ValueKind != JsonValueKind.String || !e.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Array || e.EnumerateObject().Count() != 2 || args.GetArrayLength() > 128)
                throw new ArgumentException("Invalid CQL2 JSON expression.");
            return new CqlCall(op.GetString()!.ToUpperInvariant(), args.EnumerateArray().Select(x => Read(x, depth + 1)).ToArray());
        }
        return e.ValueKind switch
        {
            JsonValueKind.Array => new CqlArray(e.EnumerateArray().Select(x => Read(x, depth + 1)).ToArray()),
            JsonValueKind.String => new CqlLiteral(e.GetString()),
            JsonValueKind.Number => new CqlLiteral(e.GetDecimal()),
            JsonValueKind.True => new CqlLiteral(true),
            JsonValueKind.False => new CqlLiteral(false),
            JsonValueKind.Null => new CqlLiteral(null),
            _ => throw new ArgumentException("Unsupported CQL2 JSON literal.")
        };
    }
    private sealed class TextParser(List<string> tokens)
    {
        private int _pos;
        private string? Peek => _pos < tokens.Count ? tokens[_pos] : null;
        private bool Eat(string value) { if (string.Equals(Peek, value, StringComparison.OrdinalIgnoreCase)) { _pos++; return true; } return false; }
        private void Need(string value) { if (!Eat(value)) throw new ArgumentException($"Expected '{value}' in CQL2 filter."); }
        public CqlNode Parse() { var n = Or(0); if (Peek is not null) throw new ArgumentException("Unexpected CQL2 token."); return n; }
        private CqlNode Or(int d) { var n = And(d + 1); while (Eat("OR")) n = new CqlCall("OR", [n, And(d + 1)]); return n; }
        private CqlNode And(int d) { var n = Predicate(d + 1); while (Eat("AND")) n = new CqlCall("AND", [n, Predicate(d + 1)]); return n; }
        private CqlNode Predicate(int d)
        {
            if (d > 24) throw new ArgumentException("CQL2 filter is too deep.");
            if (Eat("NOT")) return new CqlCall("NOT", [Predicate(d + 1)]);
            if (Peek == "(" && ParenthesizedBoolean()) { Eat("("); var inner = Or(d + 1); Need(")"); return inner; }
            var left = Arithmetic(d + 1);
            if (Eat("IS")) { var neg = Eat("NOT"); Need("NULL"); return new CqlCall(neg ? "IS NOT NULL" : "IS NULL", [left]); }
            var not = Eat("NOT");
            if (Eat("BETWEEN")) { var low = Arithmetic(d + 1); Need("AND"); var high = Arithmetic(d + 1); var n = new CqlCall("BETWEEN", [left, low, high]); return not ? new CqlCall("NOT", [n]) : n; }
            if (Eat("IN"))
            {
                Need("("); var values = new List<CqlNode> { left, Arithmetic(d + 1) };
                while (Eat(",")) { if (values.Count > 128) throw new ArgumentException("CQL2 IN is too large."); values.Add(Arithmetic(d + 1)); }
                Need(")"); var n = new CqlCall("IN", values); return not ? new CqlCall("NOT", [n]) : n;
            }
            if (Eat("LIKE")) { var n = new CqlCall("LIKE", [left, Arithmetic(d + 1)]); return not ? new CqlCall("NOT", [n]) : n; }
            if (Eat("ILIKE")) { var n = new CqlCall("ILIKE", [left, Arithmetic(d + 1)]); return not ? new CqlCall("NOT", [n]) : n; }
            if (not) throw new ArgumentException("Invalid NOT expression.");
            if (Peek is "=" or "<>" or "!=" or "<" or "<=" or ">" or ">=") { var op = tokens[_pos++]; return new CqlCall(op, [left, Arithmetic(d + 1)]); }
            if (left is CqlCall || left is CqlLiteral { Value: bool }) return left;
            throw new ArgumentException("Expected CQL2 predicate.");
        }
        private bool ParenthesizedBoolean()
        {
            var level = 0;
            for (var index = _pos; index < tokens.Count; index++)
            {
                var token = tokens[index];
                if (token == "(") { level++; continue; }
                if (token == ")") { if (--level == 0) return false; continue; }
                if (level == 1 && (token is "=" or "<>" or "!=" or "<" or "<=" or ">" or ">=" ||
                    token.Equals("AND", StringComparison.OrdinalIgnoreCase) || token.Equals("OR", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("IS", StringComparison.OrdinalIgnoreCase) || token.Equals("BETWEEN", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("IN", StringComparison.OrdinalIgnoreCase) || token.Equals("LIKE", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            return false;
        }
        private CqlNode Arithmetic(int d)
        {
            var left = Product(d + 1);
            while (Peek is "+" or "-") { var op = tokens[_pos++]; left = new CqlCall(op, [left, Product(d + 1)]); }
            return left;
        }
        private CqlNode Product(int d)
        {
            var left = Power(d + 1);
            while (Peek is "*" or "/" or "%" || string.Equals(Peek, "DIV", StringComparison.OrdinalIgnoreCase)) { var op = tokens[_pos++]; left = new CqlCall(op.ToUpperInvariant(), [left, Power(d + 1)]); }
            return left;
        }
        private CqlNode Power(int d)
        {
            var left = Value(d + 1);
            return Eat("^") ? new CqlCall("^", [left, Power(d + 1)]) : left;
        }
        private CqlNode ArrayExpression(int d)
        {
            var close = Eat("(") ? ")" : Eat("[") ? "]" : null;
            if (close is null) return Arithmetic(d + 1);
            var values = new List<CqlNode>();
            if (!Eat(close))
            {
                values.Add(Arithmetic(d + 1));
                while (Eat(",")) values.Add(Arithmetic(d + 1));
                Need(close);
            }
            return new CqlArray(values);
        }
        private CqlNode Value(int d)
        {
            if (d > 24 || Peek is null) throw new ArgumentException("Incomplete CQL2 expression.");
            var token = tokens[_pos++];
            if (token == "-") return new CqlCall("NEGATE", [Value(d + 1)]);
            if (token.StartsWith('\'')) return new CqlLiteral(Unescape(token[1..^1]));
            if (decimal.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return new CqlLiteral(number);
            if (token.Equals("NULL", StringComparison.OrdinalIgnoreCase)) return new CqlLiteral(null);
            if (token.Equals("TRUE", StringComparison.OrdinalIgnoreCase)) return new CqlLiteral(true);
            if (token.Equals("FALSE", StringComparison.OrdinalIgnoreCase)) return new CqlLiteral(false);
            if (token == "(") { var inner = Arithmetic(d + 1); Need(")"); return inner; }
            var geometryKeyword = token.ToUpperInvariant() is "POINT" or "LINESTRING" or "POLYGON" or
                "MULTIPOINT" or "MULTILINESTRING" or "MULTIPOLYGON" or "GEOMETRYCOLLECTION";
            if (geometryKeyword)
            {
                var dimension = Peek is not null && (Peek.Equals("Z", StringComparison.OrdinalIgnoreCase) ||
                    Peek.Equals("M", StringComparison.OrdinalIgnoreCase) || Peek.Equals("ZM", StringComparison.OrdinalIgnoreCase))
                    ? tokens[_pos++] : null;
                if (Eat("EMPTY")) return new CqlWkt(token + (dimension is null ? " " : $" {dimension} ") + "EMPTY");
                Need("(");
                var parts = new List<string> { token };
                if (dimension is not null) parts.Add(dimension);
                parts.Add("(");
                var level = 1;
                while (level > 0 && Peek is not null)
                {
                    var part = tokens[_pos++];
                    if (part == "-" && Peek is not null && double.TryParse(Peek, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                        part += tokens[_pos++];
                    if (part == "(") level++;
                    if (part == ")") level--;
                    if (level > 8 || parts.Count > 256 || !Regex.IsMatch(part, @"^[(),-]$|^-?\d+(\.\d+)?([eE][+-]?\d+)?$|^(POINT|LINESTRING|POLYGON|MULTIPOINT|MULTILINESTRING|MULTIPOLYGON|Z|M|ZM)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) throw new ArgumentException("Invalid CQL2 geometry literal.");
                    parts.Add(part);
                }
                if (level != 0) throw new ArgumentException("Incomplete CQL2 geometry literal.");
                return new CqlWkt(string.Join(" ", parts));
            }
            if (Eat("("))
            {
                if (token.Equals("BBOX", StringComparison.OrdinalIgnoreCase))
                {
                    var coords = new List<double>();
                    do { var sign = Eat("-") ? -1 : 1; if (Peek is null || !double.TryParse(tokens[_pos++], NumberStyles.Float, CultureInfo.InvariantCulture, out var coordinate)) throw new ArgumentException("Invalid CQL2 BBOX."); coords.Add(sign * coordinate); } while (Eat(","));
                    Need(")"); return new CqlBbox(coords.ToArray());
                }
                var function = token.ToUpperInvariant();
                var args = new List<CqlNode>();
                if (!Eat(")"))
                {
                    var arrayFunction = function is "A_EQUALS" or "A_CONTAINS" or "A_CONTAINEDBY" or "A_OVERLAPS";
                    args.Add(arrayFunction ? ArrayExpression(d + 1) : Arithmetic(d + 1));
                    while (Eat(",")) args.Add(arrayFunction ? ArrayExpression(d + 1) : Arithmetic(d + 1));
                    Need(")");
                }
                return new CqlCall(function, args);
            }
            if (token.StartsWith('"')) return new CqlProperty(token[1..^1].Replace("\"\"", "\""));
            if (!Regex.IsMatch(token, @"^[\p{L}_:][\p{L}\p{N}_:.\u0300-\u036F]*$", RegexOptions.CultureInvariant)) throw new ArgumentException("Invalid CQL2 value.");
            return new CqlProperty(token);
        }

        private static string Unescape(string value)
        {
            var result = new System.Text.StringBuilder(value.Length);
            for (var index = 0; index < value.Length; index++)
            {
                if (value[index] == '\'' && index + 1 < value.Length && value[index + 1] == '\'')
                {
                    result.Append('\''); index++; continue;
                }
                if (value[index] != '\\') { result.Append(value[index]); continue; }
                if (++index >= value.Length) throw new ArgumentException("Incomplete CQL2 escape sequence.");
                result.Append(value[index] switch
                {
                    'a' => '\a', 'b' => '\b', 't' => '\t', 'n' => '\n', 'v' => '\v',
                    'f' => '\f', 'r' => '\r', '\\' => '\\', '\'' => '\'',
                    _ => throw new ArgumentException($"Unsupported CQL2 escape sequence '\\{value[index]}'.")
                });
            }
            return result.ToString();
        }
    }
}

public static class CqlSql
{
    public static string Compile(CqlNode root, CollectionMetadata collection, int filterSrid,
        List<NpgsqlParameter> parameters, bool epsg4326AxisOrder = false)
    {
        var columns = collection.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        string Parameter(object value)
        {
            var name = "@cql" + parameters.Count;
            parameters.Add(new NpgsqlParameter(name, value));
            return name;
        }
        string Geometry(CqlNode node, string? targetSridExpression = null, int? fixedTargetSrid = null)
        {
            var sourceSrid = filterSrid;
            var targetSrid = fixedTargetSrid ?? collection.Srid ?? 4326;
            string expression;
            if (node is CqlGeometry geo)
            {
                using var doc = JsonDocument.Parse(geo.GeoJson);
                var type = doc.RootElement.GetProperty("type").GetString();
                if (type is not ("Point" or "LineString" or "Polygon" or "MultiPoint" or "MultiLineString" or "MultiPolygon" or "GeometryCollection"))
                    throw new ArgumentException("Unsupported CQL2 geometry type.");
                static bool Coordinate(JsonElement e) => e.ValueKind == JsonValueKind.Array && e.GetArrayLength() is 2 or 3 && e.EnumerateArray().All(v => v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d));
                static bool Sequence(JsonElement e, int min) => e.ValueKind == JsonValueKind.Array && e.GetArrayLength() >= min && e.EnumerateArray().All(Coordinate);
                static bool ValidGeometry(JsonElement geometry, int depth)
                {
                    if (depth > 8 || !geometry.TryGetProperty("type", out var typeNode) || typeNode.ValueKind != JsonValueKind.String)
                        return false;
                    var geometryType = typeNode.GetString();
                    if (geometryType == "GeometryCollection")
                        return geometry.EnumerateObject().Count() == 2 && geometry.TryGetProperty("geometries", out var members) &&
                            members.ValueKind == JsonValueKind.Array && members.GetArrayLength() >= 1 &&
                            members.EnumerateArray().All(member => member.ValueKind == JsonValueKind.Object && ValidGeometry(member, depth + 1));
                    if (geometry.EnumerateObject().Count() != 2 || !geometry.TryGetProperty("coordinates", out var coordinates) || coordinates.ValueKind != JsonValueKind.Array)
                        return false;
                    return geometryType switch
                    {
                        "Point" => Coordinate(coordinates),
                        "LineString" or "MultiPoint" => Sequence(coordinates, geometryType == "LineString" ? 2 : 1),
                        "Polygon" or "MultiLineString" => coordinates.GetArrayLength() > 0 && coordinates.EnumerateArray().All(x => Sequence(x, geometryType == "Polygon" ? 4 : 2)),
                        "MultiPolygon" => coordinates.GetArrayLength() > 0 && coordinates.EnumerateArray().All(p => p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0 && p.EnumerateArray().All(r => Sequence(r, 4))),
                        _ => false
                    };
                }
                var valid = ValidGeometry(doc.RootElement, 0);
                if (!valid) throw new ArgumentException("Invalid CQL2 geometry coordinates.");
                expression = $"ST_SetSRID(ST_GeomFromGeoJSON({Parameter(geo.GeoJson)}), {sourceSrid})";
            }
            else if (node is CqlWkt wkt)
            {
                try { _ = new WKTReader().Read(wkt.Wkt); }
                catch (ParseException ex) { throw new ArgumentException("Invalid CQL2 geometry literal.", ex); }
                expression = $"ST_GeomFromText({Parameter(wkt.Wkt)}, {sourceSrid})";
            }
            else if (node is CqlBbox box)
            {
                var b = (double[])box.Coordinates.Clone();
                var dimensions = b.Length == 4 ? 2 : b.Length == 6 ? 3 : 0;
                if (sourceSrid == 4326 && epsg4326AxisOrder && dimensions > 0)
                {
                    (b[0], b[1]) = (b[1], b[0]);
                    (b[dimensions], b[dimensions + 1]) = (b[dimensions + 1], b[dimensions]);
                }
                if (dimensions == 0 || b.Any(x => !double.IsFinite(x)) || b[1] > b[dimensions + 1] ||
                    dimensions == 3 && b[2] > b[5] || sourceSrid != 4326 && b[0] > b[dimensions] ||
                    sourceSrid == 4326 && (Math.Abs(b[0]) > 180 || Math.Abs(b[dimensions]) > 180 || Math.Abs(b[1]) > 90 || Math.Abs(b[dimensions + 1]) > 90))
                    throw new ArgumentException("Invalid CQL2 bbox.");
                string Envelope(double x1, double x2) => $"ST_MakeEnvelope({Parameter(x1)}, {Parameter(b[1])}, {Parameter(x2)}, {Parameter(b[dimensions + 1])}, {sourceSrid})";
                expression = b[0] > b[dimensions] ? $"ST_Union({Envelope(b[0], 180)}, {Envelope(-180, b[dimensions])})" : Envelope(b[0], b[dimensions]);
            }
            else throw new ArgumentException("Spatial CQL2 operand must be a geometry literal or bbox.");
            if (sourceSrid == 4326 && epsg4326AxisOrder && node is not CqlBbox)
                expression = $"ST_FlipCoordinates({expression})";
            if (targetSridExpression is not null)
                return $"ST_Transform({expression}, {targetSridExpression})";
            return sourceSrid == targetSrid ? expression : $"ST_Transform({expression}, {targetSrid})";
        }
        string CompileNode(CqlNode node, int depth)
        {
            if (depth > 24) throw new ArgumentException("CQL2 filter is too deep.");
            if (node is CqlProperty p)
            {
                if (!columns.TryGetValue(p.Name, out var col)) throw new ArgumentException($"Unknown or hidden CQL2 property '{p.Name}'.");
                return "t.\"" + col.Name.Replace("\"", "\"\"") + "\"";
            }
            if (node is CqlLiteral lit)
            {
                var name = "@cql" + parameters.Count;
                parameters.Add(new NpgsqlParameter(name, lit.Value ?? DBNull.Value));
                return name;
            }
            if (node is CqlArray) throw new ArgumentException("A CQL2 array is only valid in an array predicate.");
            if (node is not CqlCall call) throw new ArgumentException("Invalid CQL2 node.");
            var op = call.Op.ToUpperInvariant(); var a = call.Args;
            ColumnMetadata Column(CqlProperty property)
            {
                if (!columns.TryGetValue(property.Name, out var column))
                    throw new ArgumentException($"Unknown or hidden CQL2 property '{property.Name}'.");
                return column;
            }
            static bool SpatialColumn(ColumnMetadata column) =>
                column.Type.StartsWith("geometry", StringComparison.OrdinalIgnoreCase) ||
                column.Type.StartsWith("geography", StringComparison.OrdinalIgnoreCase);
            bool IsSpatialProperty(CqlProperty property) => SpatialColumn(Column(property)) ||
                property.Name.Equals(collection.GeometryColumn, StringComparison.OrdinalIgnoreCase);
            string SpatialProperty(CqlProperty property)
            {
                var sql = CompileNode(property, depth + 1);
                return Column(property).Type.StartsWith("geography", StringComparison.OrdinalIgnoreCase) ||
                    collection.IsGeography && property.Name.Equals(collection.GeometryColumn, StringComparison.OrdinalIgnoreCase)
                    ? $"({sql})::geometry" : sql;
            }
            string SpatialGeometry(CqlNode node, CqlProperty property, string sql)
            {
                var spatial = SpatialColumnMetadata.Resolve(collection, Column(property));
                return spatial.Srid is > 0
                    ? Geometry(node, fixedTargetSrid: spatial.Srid.Value)
                    : Geometry(node, $"ST_SRID({sql})");
            }
            string TransformProperty(CqlProperty source, CqlProperty target, string targetSql)
            {
                var sourceSql = SpatialProperty(source);
                var sourceSrid = SpatialColumnMetadata.Resolve(collection, Column(source)).Srid;
                var targetSrid = SpatialColumnMetadata.Resolve(collection, Column(target)).Srid;
                if (sourceSrid is > 0 && sourceSrid == targetSrid) return sourceSql;
                var destination = targetSrid is > 0 ? targetSrid.Value.ToString(CultureInfo.InvariantCulture) : $"ST_SRID({targetSql})";
                return $"ST_Transform({sourceSql}, {destination})";
            }
            if (op is "S_INTERSECTS" or "S_CONTAINS" or "S_WITHIN" or "S_DISJOINT" or "S_TOUCHES" or "S_CROSSES" or "S_OVERLAPS" or "S_EQUALS" && a.Count == 2)
            {
                var function = op switch { "S_INTERSECTS" => "ST_Intersects", "S_CONTAINS" => "ST_Contains", "S_WITHIN" => "ST_Within", "S_DISJOINT" => "ST_Disjoint", "S_TOUCHES" => "ST_Touches", "S_CROSSES" => "ST_Crosses", "S_OVERLAPS" => "ST_Overlaps", _ => "ST_Equals" };
                if (a[0] is CqlProperty leftProperty && !IsSpatialProperty(leftProperty) ||
                    a[1] is CqlProperty rightPropertyCheck && !IsSpatialProperty(rightPropertyCheck))
                    throw new ArgumentException("CQL2 spatial predicate requires spatial operands.");
                string left, right;
                if (a[0] is CqlProperty spatial)
                {
                    left = SpatialProperty(spatial);
                    right = a[1] is CqlProperty rightProperty
                        ? TransformProperty(rightProperty, spatial, left)
                        : SpatialGeometry(a[1], spatial, left);
                }
                else if (a[1] is CqlProperty rightProperty)
                {
                    right = SpatialProperty(rightProperty);
                    left = SpatialGeometry(a[0], rightProperty, right);
                }
                else
                {
                    left = Geometry(a[0]);
                    right = Geometry(a[1]);
                }
                return $"{function}({left}, {right})";
            }
            if (op is "S_DWITHIN" or "DWITHIN" && a.Count == 3)
            {
                if (a[0] is not CqlProperty spatial || !columns.TryGetValue(spatial.Name, out var geomColumn) ||
                    !geomColumn.Name.Equals(collection.GeometryColumn, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("CQL2 DWITHIN requires a visible geometry property.");
                if (a[2] is not CqlLiteral { Value: not null } distanceLiteral ||
                    distanceLiteral.Value is null ||
                    !double.TryParse(Convert.ToString(distanceLiteral.Value, CultureInfo.InvariantCulture), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var distance) || !double.IsFinite(distance) || distance < 0)
                    throw new ArgumentException("CQL2 DWITHIN distance must be a finite nonnegative number.");
                var property = SpatialProperty(spatial);
                return $"ST_DWithin({property}, {SpatialGeometry(a[1], spatial, property)}, {Parameter(distance)})";
            }
            if (op is "+" or "-" or "*" or "/" or "%" or "^" or "DIV" && a.Count == 2 && a.All(x => x is CqlProperty or CqlLiteral or CqlCall))
            {
                static IEnumerable<CqlProperty> Properties(CqlNode value) => value switch
                {
                    CqlProperty property => [property],
                    CqlCall nested => nested.Args.SelectMany(Properties),
                    _ => []
                };
                foreach (var numericProperty in a.SelectMany(Properties))
                    if (!columns.TryGetValue(numericProperty.Name, out var col) || !IsNumeric(col.Type)) throw new ArgumentException("Arithmetic requires numeric properties.");
                var lhs = CompileNode(a[0], depth + 1);
                var rhs = CompileNode(a[1], depth + 1);
                if (op == "^") return $"power({lhs}, {rhs})";
                if (op == "DIV") return $"trunc(({lhs}) / ({rhs}))";
                return "(" + lhs + " " + op + " " + rhs + ")";
            }
            if (op == "NEGATE" && a.Count == 1) return "(-" + CompileNode(a[0], depth + 1) + ")";
            if (op is "CASEI" or "ACCENTI" && a.Count == 1)
            {
                var value = CompileNode(a[0], depth + 1);
                if (op == "CASEI") return $"lower({value})";
                var mappings = new (string Accented, string Plain)[] {
                    ("ÁÀÂÄÃÅĀĂĄ", "AAAAAAAAA"), ("áàâäãåāăą", "aaaaaaaaa"),
                    ("ÇĆČ", "CCC"), ("çćč", "ccc"), ("ĎĐ", "DD"), ("ďđ", "dd"),
                    ("ÉÈÊËĒĖĘĚ", "EEEEEEEE"), ("éèêëēėęě", "eeeeeeee"),
                    ("ÍÌÎÏĪĮ", "IIIIII"), ("íìîïīį", "iiiiii"),
                    ("ŁĹĽ", "LLL"), ("łĺľ", "lll"), ("ÑŃŇ", "NNN"), ("ñńň", "nnn"),
                    ("ÓÒÔÖÕØŌŐ", "OOOOOOOO"), ("óòôöõøōő", "oooooooo"),
                    ("ŘŔ", "RR"), ("řŕ", "rr"), ("ŠŚȘŞ", "SSSS"), ("šśșş", "ssss"),
                    ("ŤȚŢ", "TTT"), ("ťțţ", "ttt"),
                    ("ÚÙÛÜŪŮŰŲ", "UUUUUUUU"), ("úùûüūůűų", "uuuuuuuu"),
                    ("ÝŸ", "YY"), ("ýÿ", "yy"), ("ŽŹŻ", "ZZZ"), ("žźż", "zzz") };
                var accented = string.Concat(mappings.Select(mapping => mapping.Accented));
                var plain = string.Concat(mappings.Select(mapping => mapping.Plain));
                return $"translate({value}, {Parameter(accented)}, {Parameter(plain)})";
            }
            if (op is "DATE" or "TIMESTAMP" && a.Count == 1 && a[0] is CqlLiteral { Value: string dateText })
            {
                if (op == "DATE" && DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return Parameter(date.ToDateTime(TimeOnly.MinValue));
                if (op == "TIMESTAMP" && DateTimeOffset.TryParse(dateText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)) return Parameter(timestamp.UtcDateTime);
                throw new ArgumentException("Invalid CQL2 temporal literal.");
            }
            if (op.StartsWith("T_", StringComparison.Ordinal) && a.Count == 2)
            {
                (string Start, string End) Temporal(CqlNode value)
                {
                    if (value is CqlCall { Op: "INTERVAL", Args.Count: 2 } interval)
                    {
                        var start = Temporal(interval.Args[0]); var end = Temporal(interval.Args[1]);
                        return (start.Start, end.End);
                    }
                    if (value is CqlProperty property)
                    {
                        var type = Column(property).Type;
                        if (type != "date" && !type.Contains("timestamp", StringComparison.OrdinalIgnoreCase))
                            throw new ArgumentException("A temporal predicate requires date or timestamp operands.");
                    }
                    else if (value is not CqlCall { Op: "DATE" or "TIMESTAMP" })
                    {
                        if (value is not CqlLiteral { Value: string text })
                            throw new ArgumentException("A temporal predicate requires temporal operands.");
                        if (text == "..") return ("'-infinity'::timestamptz", "'infinity'::timestamptz");
                        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                DateTimeStyles.None, out var date))
                        {
                            var parameter = Parameter(date.ToDateTime(TimeOnly.MinValue));
                            return (parameter, parameter);
                        }
                        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None,
                                out var timestamp))
                        {
                            var parameter = Parameter(timestamp.UtcDateTime);
                            return (parameter, parameter);
                        }
                        throw new ArgumentException("Invalid CQL2 temporal literal.");
                    }
                    var sql = CompileNode(value, depth + 1);
                    return (sql, sql);
                }
                var left = Temporal(a[0]); var right = Temporal(a[1]);
                return op switch
                {
                    "T_AFTER" => $"({left.Start} > {right.End})",
                    "T_BEFORE" => $"({left.End} < {right.Start})",
                    "T_CONTAINS" => $"({left.Start} < {right.Start} and {left.End} > {right.End})",
                    "T_DURING" => $"({left.Start} > {right.Start} and {left.End} < {right.End})",
                    "T_EQUALS" => $"({left.Start} = {right.Start} and {left.End} = {right.End})",
                    "T_DISJOINT" => $"({left.End} < {right.Start} or {left.Start} > {right.End})",
                    "T_INTERSECTS" => $"({left.End} >= {right.Start} and {left.Start} <= {right.End})",
                    "T_MEETS" => $"({left.End} = {right.Start})",
                    "T_METBY" => $"({left.Start} = {right.End})",
                    "T_OVERLAPS" => $"({left.Start} < {right.Start} and {left.End} > {right.Start} and {left.End} < {right.End})",
                    "T_OVERLAPPEDBY" => $"({left.Start} > {right.Start} and {left.Start} < {right.End} and {left.End} > {right.End})",
                    "T_STARTS" => $"({left.Start} = {right.Start} and {left.End} < {right.End})",
                    "T_STARTEDBY" => $"({left.Start} = {right.Start} and {left.End} > {right.End})",
                    "T_FINISHES" => $"({left.End} = {right.End} and {left.Start} > {right.Start})",
                    "T_FINISHEDBY" => $"({left.End} = {right.End} and {left.Start} < {right.Start})",
                    _ => throw new ArgumentException($"Unsupported CQL2 temporal operator '{op}'.")
                };
            }
            if (op is "A_EQUALS" or "A_CONTAINS" or "A_CONTAINEDBY" or "A_OVERLAPS" && a.Count == 2)
            {
                var reference = a.OfType<CqlProperty>().Select(Column).FirstOrDefault(c => c.Type.EndsWith("[]", StringComparison.Ordinal));
                if (reference is null) throw new ArgumentException("A CQL2 array predicate requires at least one array property.");
                string Array(CqlNode value)
                {
                    if (value is CqlProperty property)
                    {
                        if (!Column(property).Type.EndsWith("[]", StringComparison.Ordinal))
                            throw new ArgumentException("A CQL2 array predicate requires array operands.");
                        return CompileNode(value, depth + 1);
                    }
                    if (value is not CqlArray array) throw new ArgumentException("A CQL2 array predicate requires array operands.");
                    var element = new ColumnMetadata { Name = reference.Name, Type = reference.Type[..^2] };
                    var values = array.Values.Select(item =>
                    {
                        if (item is not CqlLiteral literal || literal.Value is null)
                            throw new ArgumentException("Only scalar non-null array literals are supported.");
                        var name = "@cql" + parameters.Count;
                        parameters.Add(FeatureQueryBuilder.CreateParameter(name, element,
                            Convert.ToString(literal.Value, CultureInfo.InvariantCulture)!));
                        return name;
                    }).ToArray();
                    if (values.Length == 0)
                    {
                        if (!Regex.IsMatch(element.Type, @"^[A-Za-z][A-Za-z0-9 ]*(?:\([0-9, ]+\))?$"))
                            throw new ArgumentException("Unsupported PostgreSQL array element type.");
                        return $"CAST(ARRAY[] AS {element.Type}[])";
                    }
                    return "ARRAY[" + string.Join(",", values) + "]";
                }
                var lhs = Array(a[0]); var rhs = Array(a[1]);
                return op switch
                {
                    "A_EQUALS" => $"({lhs} @> {rhs} and {lhs} <@ {rhs})",
                    "A_CONTAINS" => $"({lhs} @> {rhs})",
                    "A_CONTAINEDBY" => $"({lhs} <@ {rhs})",
                    _ => $"({lhs} && {rhs})"
                };
            }
            if (op is "AND" or "OR" && a.Count >= 2 && a.Count <= 128)
                return "(" + string.Join(" " + op.ToLowerInvariant() + " ", a.Select(x => CompileNode(x, depth + 1))) + ")";
            if (op == "NOT" && a.Count == 1) return "(not " + CompileNode(a[0], depth + 1) + ")";
            if (op is "IS NULL" or "IS NOT NULL" or "ISNULL" && a.Count == 1 && a[0] is CqlProperty or CqlCall or CqlLiteral)
                return "(" + CompileNode(a[0], depth + 1) + (op == "IS NOT NULL" ? " is not null)" : " is null)");
            static CqlProperty? ReferenceProperty(CqlNode value) => value switch
            {
                CqlProperty property => property,
                CqlCall call => call.Args.Select(ReferenceProperty).FirstOrDefault(property => property is not null),
                _ => null
            };
            string Operand(CqlNode value, CqlProperty? property)
            {
                if (value is not CqlLiteral literal || literal.Value is null || property is null) return CompileNode(value, depth + 1);
                var col = columns[property.Name];
                var name = "@cql" + parameters.Count;
                parameters.Add(FeatureQueryBuilder.CreateParameter(name, col, Convert.ToString(literal.Value, CultureInfo.InvariantCulture)!));
                return name;
            }
            if (op is "=" or "<>" or "!=" or "<" or "<=" or ">" or ">=" or "LIKE" or "ILIKE" && a.Count == 2 &&
                a.All(value => value is CqlProperty or CqlLiteral or CqlCall))
            {
                var leftProperty = ReferenceProperty(a[0]); var rightProperty = ReferenceProperty(a[1]);
                var lhs = Operand(a[0], rightProperty); var rhs = Operand(a[1], leftProperty);
                return "(" + lhs + " " + (op == "!=" ? "<>" : op) + " " + rhs + ")";
            }
            if (op == "BETWEEN" && a.Count == 3 && a.All(value => value is CqlProperty or CqlCall or CqlLiteral))
            {
                var property = a.Select(ReferenceProperty).FirstOrDefault(item => item is not null);
                return "(" + Operand(a[0], property) + " between " + Operand(a[1], property) + " and " + Operand(a[2], property) + ")";
            }
            if (op == "IN" && a.Count is >= 2 and <= 128 && a[0] is CqlProperty or CqlCall or CqlLiteral)
            {
                var values = a.Count == 2 && a[1] is CqlArray array ? array.Values : a.Skip(1).ToArray();
                if (values.Count is < 1 or > 128) throw new ArgumentException("CQL2 IN requires one or more values.");
                var property = new[] { a[0] }.Concat(values).Select(ReferenceProperty).FirstOrDefault(item => item is not null);
                return "(" + Operand(a[0], property) + " in (" + string.Join(",", values.Select(x => Operand(x, property))) + "))";
            }
            throw new ArgumentException($"Unsupported CQL2 operator or operands '{op}'.");
        }
        return CompileNode(root, 0);
    }
    private static bool IsNumeric(string type) => type is "smallint" or "integer" or "bigint" or "real" or "double precision" || type.StartsWith("numeric", StringComparison.OrdinalIgnoreCase) || type.StartsWith("decimal", StringComparison.OrdinalIgnoreCase);
}
