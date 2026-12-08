using PgDataHub.Metadata;

namespace PgDataHub.Features;

internal readonly record struct SpatialColumnInfo(int? Srid, int? Dimensions);

internal static class SpatialColumnMetadata
{
    internal static SpatialColumnInfo Resolve(CollectionMetadata collection, ColumnMetadata column)
    {
        var (typeSrid, dimensions) = ParseType(column.Type);
        var primary = column.Name.Equals(collection.GeometryColumn, StringComparison.OrdinalIgnoreCase);
        return new(primary ? collection.Srid ?? typeSrid : typeSrid, dimensions);
    }

    private static SpatialColumnInfo ParseType(string type)
    {
        var open = type.IndexOf('(');
        var close = type.LastIndexOf(')');
        if (open < 0 || close <= open) return new(null, null);

        var arguments = type.AsSpan(open + 1, close - open - 1);
        var comma = arguments.LastIndexOf(',');
        if (comma < 0) return new(null, null);

        var geometryType = arguments[..comma].Trim();
        var sridText = arguments[(comma + 1)..].Trim();
        int? srid = int.TryParse(sridText, out var parsedSrid) && parsedSrid > 0 ? parsedSrid : null;

        var dimensions = geometryType.EndsWith("ZM", StringComparison.OrdinalIgnoreCase) ? 4 :
            geometryType.EndsWith("Z", StringComparison.OrdinalIgnoreCase) ||
            geometryType.EndsWith("M", StringComparison.OrdinalIgnoreCase) ? 3 : 2;
        return new(srid, dimensions);
    }
}
