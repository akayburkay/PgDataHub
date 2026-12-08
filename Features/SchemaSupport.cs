using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PgDataHub.Metadata;

namespace PgDataHub.Features;

internal enum OgcSchemaKind { Returnables, Queryables, Sortables }

internal static class SchemaSupport
{
    internal static bool IsSpatial(CollectionMetadata collection, ColumnMetadata column) =>
        column.Name.Equals(collection.GeometryColumn, StringComparison.OrdinalIgnoreCase) ||
        column.Type.StartsWith("geometry", StringComparison.OrdinalIgnoreCase) ||
        column.Type.StartsWith("geography", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSortable(CollectionMetadata collection, ColumnMetadata column)
    {
        var type = column.Type.ToLowerInvariant();
        return !IsSpatial(collection, column) && !type.EndsWith("[]", StringComparison.Ordinal) &&
            type is not "json" and not "jsonb" and not "xml" and not "bytea";
    }

    internal static JsonObject Build(CollectionMetadata collection, string id, OgcSchemaKind kind,
        IReadOnlyDictionary<string, string>? references = null)
    {
        var properties = new JsonObject();
        var temporalRoleAssigned = false;
        var sequence = 1;
        foreach (var column in collection.Columns)
        {
            if (kind == OgcSchemaKind.Sortables && !IsSortable(collection, column)) continue;
            var property = Column(collection, column, includeNull: kind == OgcSchemaKind.Returnables);
            property["title"] = column.Name;
            property["x-ogc-propertySeq"] = sequence++;
            if (column.Name.Equals(collection.PrimaryKey, StringComparison.OrdinalIgnoreCase))
            {
                property["x-ogc-role"] = "id";
                if (kind == OgcSchemaKind.Returnables) property["readOnly"] = true;
            }
            else if (column.Name.Equals(collection.GeometryColumn, StringComparison.OrdinalIgnoreCase))
                property["x-ogc-role"] = "primary-geometry";
            else if (!temporalRoleAssigned && IsTemporal(column))
            {
                if (property["type"] is JsonArray temporalTypes)
                    property["type"] = temporalTypes.OfType<JsonValue>()
                        .First(value => value.TryGetValue<string>(out var type) && type != "null").GetValue<string>();
                property["x-ogc-role"] = "primary-instant";
                temporalRoleAssigned = true;
            }
            if (kind == OgcSchemaKind.Returnables &&
                !column.Name.Equals(collection.PrimaryKey, StringComparison.OrdinalIgnoreCase) &&
                references is not null && references.TryGetValue(column.Name, out var target))
            {
                if (property["type"] is JsonArray types)
                    property["type"] = types.OfType<JsonValue>()
                        .First(value => value.TryGetValue<string>(out var type) && type != "null").GetValue<string>();
                property["x-ogc-role"] = "reference";
                property["x-ogc-collectionId"] = target;
            }
            properties[column.Name] = property;
        }
        return new JsonObject {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = id,
            ["title"] = $"{collection.Schema}.{collection.Name}",
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false
        };
    }

    internal static JsonObject Column(CollectionMetadata collection, ColumnMetadata column, bool includeNull)
    {
        if (IsSpatial(collection, column))
        {
            var geometryType = column.Name.Equals(collection.GeometryColumn, StringComparison.OrdinalIgnoreCase)
                ? collection.GeometryType
                : Regex.Match(column.Type, @"^(?:geometry|geography)\(([^,\)]+)", RegexOptions.IgnoreCase).Groups[1].Value;
            geometryType = geometryType?.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
            if (geometryType is not null && geometryType.EndsWith("zm", StringComparison.Ordinal)) geometryType = geometryType[..^2];
            else if (geometryType is not null && (geometryType.EndsWith('z') || geometryType.EndsWith('m'))) geometryType = geometryType[..^1];
            var format = geometryType is "point" or "multipoint" or "linestring" or "multilinestring" or
                "polygon" or "multipolygon" or "geometrycollection" ? geometryType : "any";
            return new JsonObject { ["format"] = "geometry-" + format };
        }

        var type = column.Type.ToLowerInvariant();
        if (type.EndsWith("[]", StringComparison.Ordinal))
            return WithNull(new JsonObject { ["type"] = "array", ["items"] = Scalar(type[..^2]) }, includeNull && column.Nullable);
        if (type is "json" or "jsonb")
        {
            var types = new JsonArray("object", "array", "string", "number", "boolean");
            if (includeNull && column.Nullable) types.Add("null");
            return new JsonObject { ["type"] = types };
        }
        return WithNull(Scalar(type), includeNull && column.Nullable);
    }

    private static JsonObject Scalar(string type)
    {
        var schema = new JsonObject();
        if (type is "smallint") { schema["type"] = "integer"; schema["format"] = "int16"; }
        else if (type is "integer" or "serial") { schema["type"] = "integer"; schema["format"] = "int32"; }
        else if (type is "bigint" or "bigserial") { schema["type"] = "integer"; schema["format"] = "int64"; }
        else if (type == "real") { schema["type"] = "number"; schema["format"] = "float"; }
        else if (type == "double precision") { schema["type"] = "number"; schema["format"] = "double"; }
        else if (type.StartsWith("numeric") || type.StartsWith("decimal")) schema["type"] = "number";
        else if (type == "boolean") schema["type"] = "boolean";
        else { schema["type"] = "string"; }
        if (type.Contains("timestamp")) schema["format"] = "date-time";
        else if (type == "date") schema["format"] = "date";
        else if (type is "time" or "time without time zone" or "time with time zone") schema["format"] = "time";
        else if (type == "uuid") schema["format"] = "uuid";
        else if (type is "inet" or "cidr") schema["format"] = "ip";
        else if (type == "bytea") schema["format"] = "byte";
        else if (type.StartsWith("interval", StringComparison.Ordinal)) schema["format"] = "duration";
        return schema;
    }

    private static JsonObject WithNull(JsonObject schema, bool nullable)
    {
        if (!nullable || schema["type"] is not JsonValue type || !type.TryGetValue<string>(out var value)) return schema;
        schema["type"] = new JsonArray(value, "null");
        return schema;
    }

    private static bool IsTemporal(ColumnMetadata column) => column.Type.Equals("date", StringComparison.OrdinalIgnoreCase) ||
        column.Type.Contains("timestamp", StringComparison.OrdinalIgnoreCase);
}
