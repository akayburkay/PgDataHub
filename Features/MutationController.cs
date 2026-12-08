using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;
using PgDataHub.Auth;
using PgDataHub.Config;
using PgDataHub.Metadata;

namespace PgDataHub.Features;

// All mutations go through the same collection/column/row authorization as reads.
[ApiController]
[RequestSizeLimit(1_048_576)]
public sealed class MutationController(CollectionAccessService access, FeatureQueryBuilder builder,
    PgDataHubConfig config) : ControllerBase
{
    [HttpPost("/collections/{collectionId}/items")]
    public Task<IActionResult> Insert(string collectionId, [FromBody] JsonElement body, CancellationToken ct)
        => Execute(collectionId, null, "insert", body, ct);

    [HttpPatch("/collections/{collectionId}/items/{id}")]
    public Task<IActionResult> Update(string collectionId, string id, [FromBody] JsonElement body, CancellationToken ct)
        => Execute(collectionId, id, "update", body, ct);

    [HttpDelete("/collections/{collectionId}/items/{id}")]
    public Task<IActionResult> Delete(string collectionId, string id, CancellationToken ct)
        => Execute(collectionId, id, "delete", default, ct);

    [HttpPatch("/collections/{collectionId}/items")]
    public Task<IActionResult> UpdateFiltered(string collectionId, [FromBody] JsonElement body, CancellationToken ct)
        => Execute(collectionId, null, "update", body, ct);

    [HttpDelete("/collections/{collectionId}/items")]
    public Task<IActionResult> DeleteFiltered(string collectionId, CancellationToken ct)
        => Execute(collectionId, null, "delete", default, ct);

    [HttpGet("/collections/{collectionId}/items/{id}/version")]
    public async Task<IActionResult> Version(string collectionId, string id, CancellationToken ct)
    {
        var collection = await access.GetAsync(collectionId, User, ct);
        if (collection is null) return NotFound();
        if (collection.Type != "BASE TABLE" || collection.PrimaryKey is null)
            throw new ArgumentException("Versions require a base table with a visible primary key.");
        if (Request.Query.Count != 0) throw new ArgumentException("Version requests do not accept query parameters.");
        await using var connection = await Db.OpenConnectionAsync(ct);
        var version = await ReadVersion(collection, id, connection, null, ct);
        if (version is null) return NotFound();
        Response.Headers.ETag = version;
        Response.Headers.CacheControl = "no-store";
        return Ok(new { version });
    }

    private async Task<string?> ReadVersion(CollectionMetadata collection, string id,
        NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct)
    {
        var key = collection.Columns.Single(c => c.Name == collection.PrimaryKey);
        var parameters = new List<NpgsqlParameter> { FeatureQueryBuilder.CreateParameter("key", key, id) };
        var where = new List<string> { "t." + Q(key.Name) + "=@key" };
        builder.AppendRowFilters(collection, where, parameters);
        await using var command = new NpgsqlCommand("select t.xmin::text,t.ctid::text from " +
            Q(collection.Schema) + "." + Q(collection.Name) + " t where " + string.Join(" and ", where) +
            (tx is null ? "" : " for update"), connection, tx);
        command.Parameters.AddRange(parameters.ToArray());
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var scope = JsonSerializer.Serialize(new[] { collection.Schema, collection.Name,
            Convert.ToString(parameters[0].Value, System.Globalization.CultureInfo.InvariantCulture), reader.GetString(0), reader.GetString(1) });
        return "\"" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope))) + "\"";
    }

    private static string Q(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    private async Task<IActionResult> Execute(string collectionId, string? id, string operation,
        JsonElement body, CancellationToken ct)
    {
        var collection = await access.GetAsync(collectionId, User, ct);
        if (collection is null) return NotFound();
        var preferences = Request.Headers["Prefer"].ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (preferences.Any(p => p is not ("return=minimal" or "return=representation" or "resolution=merge-duplicates")) ||
            preferences.Distinct().Count() != preferences.Length ||
            preferences.Contains("return=minimal") && preferences.Contains("return=representation"))
            throw new ArgumentException("Invalid or conflicting mutation preferences.");
        var upsert = preferences.Contains("resolution=merge-duplicates");
        if (upsert && operation != "insert") throw new ArgumentException("Upsert requires POST.");
        var bulk = id is null && operation != "insert";
        var expectedVersion = Request.Headers.IfMatch.ToString();
        if (expectedVersion.Length != 0 && (id is null || operation == "insert" ||
            expectedVersion.Length != 66 || expectedVersion[0] != '"' || expectedVersion[^1] != '"' ||
            !expectedVersion[1..^1].All(char.IsAsciiHexDigit)))
            throw new ArgumentException("If-Match requires one exact version token and a single-row PATCH/DELETE.");
        // Authentication being disabled must never silently enable writes.
        if (!config.Auth.Enabled || User.Identity?.IsAuthenticated != true ||
            User.HasClaim("pgdatahub:source", PrincipalSource.Anonymous.ToString()))
            throw new CollectionAccessDeniedException();
        var roles = User.RoleNames().Where(role =>
            config.WriteGrants.TryGetValue(operation + "." + role, out var patterns) &&
            patterns.Any(pattern => Glob.Match(collectionId, pattern)) &&
            (!upsert || config.WriteGrants.TryGetValue("update." + role, out var updatePatterns) &&
                updatePatterns.Any(pattern => Glob.Match(collectionId, pattern)))).ToArray();
        if (roles.Length == 0) throw new CollectionAccessDeniedException();
        var roleType = ((ClaimsIdentity)User.Identity).RoleClaimType;
        var writeUser = new ClaimsPrincipal(new ClaimsIdentity(
            User.Claims.Where(c => c.Type != roleType).Concat(roles.Select(r => new Claim(roleType, r))),
            "write", ClaimTypes.Name, roleType));
        // Intersect readable columns with the writing roles' own access rules.
        // A second read-only JWT role must not widen write access.
        collection = await access.ApplyAsync(collection, writeUser, ct);
        if (collection.Type != "BASE TABLE" || string.IsNullOrEmpty(collection.PrimaryKey) ||
            !collection.Columns.Any(c => c.Name == collection.PrimaryKey))
            throw new ArgumentException("Writes require a base table with a visible single-column key.");
        if (!bulk && Request.Query.Keys.Any(k => !upsert || k != "on_conflict"))
            throw new ArgumentException("Unsupported mutation query parameter.");
        var conflictColumns = upsert ? (Request.Query.ContainsKey("on_conflict")
            ? Request.Query["on_conflict"].ToString().Split(',', StringSplitOptions.TrimEntries)
            : new[] { collection.PrimaryKey! }) : [];
        if (conflictColumns.Distinct().Count() != conflictColumns.Length || conflictColumns.Any(c =>
            !collection.Columns.Any(column => column.Name == c)))
            throw new ArgumentException("Conflict targets must be distinct visible columns.");
        var representation = preferences.Contains("return=representation");
        var rows = operation == "delete" ? new[] { default(JsonElement) } :
            body.ValueKind == JsonValueKind.Array && operation == "insert"
                ? body.EnumerateArray().ToArray() : new[] { body };
        if (rows.Length is < 1 or > 100) throw new ArgumentException("Supply between 1 and 100 rows.");

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var settings = new NpgsqlCommand(
            "set local lock_timeout='2s'; set local statement_timeout='15s'; set local idle_in_transaction_session_timeout='20s'", connection, tx))
            await settings.ExecuteNonQueryAsync(ct);
        var table = Q(collection.Schema) + "." + Q(collection.Name);
        await using (var keyCheck = new NpgsqlCommand("""
            select exists(select 1 from pg_index i join pg_attribute a
            on a.attrelid=i.indrelid and a.attnum=i.indkey[0]
            where i.indrelid=@table::regclass and i.indisprimary
            and i.indnkeyatts=1 and a.attname=@key)
            """, connection, tx))
        {
            keyCheck.Parameters.AddWithValue("table", table);
            keyCheck.Parameters.AddWithValue("key", collection.PrimaryKey);
            if (await keyCheck.ExecuteScalarAsync(ct) is not true)
                throw new ArgumentException("Writes require a single-column primary key.");
        }
        var results = new List<JsonElement>();
        var targets = new List<(JsonElement Row, string? Id)>();
        if (bulk)
        {
            if (Request.Query.Any(p => p.Value.Count != 1) || Request.Query.Keys.Any(k =>
                ReservedQueryKeys.Names.Contains(k) && k is not ("filter" or "filter-lang" or "filter-crs" or "bbox" or "bbox-crs" or "datetime")))
                throw new ArgumentException("Bulk writes accept only filtering parameters.");
            var parsed = FeatureQueryParametersParser.Parse(Request.Query.ToDictionary(p => p.Key, p => (string?)p.Value.ToString()));
            if (parsed.Filters.Count == 0 && parsed.Cql is null && parsed.Bbox is null && parsed.DateTime is null)
                throw new ArgumentException("Bulk writes require an explicit filter.");
            var cap = Math.Min(1000, config.Feature.MaxLimit - 1);
            if (cap < 1) throw new ArgumentException("Feature maxLimit must be at least 2 for bulk writes.");
            if (operation == "update") ValidateFields(collection, body, operation);
            var selection = builder.Build(collection, new FeatureQueryParameters {
                Limit = cap + 1, Select = [collection.PrimaryKey!], Filters = parsed.Filters, Cql = parsed.Cql,
                FilterCrsSrid = parsed.FilterCrsSrid, FilterCrsReference = parsed.FilterCrsReference,
                FilterEpsg4326AxisOrder = parsed.FilterEpsg4326AxisOrder, DateTime = parsed.DateTime,
                Bbox = parsed.Bbox, BboxCrsSrid = parsed.BboxCrsSrid, BboxCrsReference = parsed.BboxCrsReference,
                BboxEpsg4326AxisOrder = parsed.BboxEpsg4326AxisOrder });
            await using var select = new NpgsqlCommand(selection.Sql + " for update", connection, tx);
            select.Parameters.AddRange(selection.Parameters.ToArray());
            await using var selected = await select.ExecuteReaderAsync(ct);
            while (await selected.ReadAsync(ct))
                targets.Add((body, Convert.ToString(selected.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)));
            if (targets.Count > cap) throw new ArgumentException($"Bulk write exceeds the {cap}-row atomic limit; narrow the filter.");
        }
        else targets.AddRange(rows.Select(row => (row, id)));
        foreach (var target in targets)
        {
            var row = target.Row;
            id = target.Id;
            if (expectedVersion.Length != 0)
            {
                var current = await ReadVersion(collection, id!, connection, tx, ct);
                if (current is null) throw new KeyNotFoundException();
                if (!string.Equals(current, expectedVersion, StringComparison.Ordinal))
                    return StatusCode(412, new ProblemDetails { Status = 412, Title = "The row has changed; fetch its version and retry." });
            }
            var fields = operation == "delete" ? [] : ValidateFields(collection, row, operation);
            // Check live catalog metadata too: cached metadata may predate a DDL change.
            foreach (var field in fields)
            {
                await using var writable = new NpgsqlCommand("""
                    select a.attgenerated = '' and a.attidentity <> 'a'
                    from pg_attribute a where a.attrelid = @table::regclass
                    and a.attname = @column and a.attnum > 0 and not a.attisdropped
                    """, connection, tx);
                writable.Parameters.AddWithValue("table", table);
                writable.Parameters.AddWithValue("column", field.Name);
                if (await writable.ExecuteScalarAsync(ct) is not true)
                    throw new ArgumentException("A supplied column is generated or is not writable.");
            }
            await using var command = new NpgsqlCommand { Connection = connection, Transaction = tx };
            var where = new List<string>();
            var parameters = new List<NpgsqlParameter>();
            if (id is not null)
            {
                var key = collection.Columns.Single(c => c.Name == collection.PrimaryKey);
                parameters.Add(FeatureQueryBuilder.CreateParameter("key", key, id));
                where.Add("t." + Q(key.Name) + "=@key");
            }
            builder.AppendRowFilters(collection, where, parameters);
            var predicate = where.Count == 0 ? "true" : string.Join(" and ", where);
            string Value(ColumnMetadata column)
            {
                var name = Q(column.Name);
                if (column.Type.StartsWith("geometry", StringComparison.OrdinalIgnoreCase) ||
                    column.Type.StartsWith("geography", StringComparison.OrdinalIgnoreCase))
                {
                    if (column.Name != collection.GeometryColumn || collection.Srid is null)
                        throw new ArgumentException("Geometry writes require a known primary geometry SRID.");
                    var geometry = row.GetProperty(column.Name);
                    if (geometry.ValueKind == JsonValueKind.Null) return "null";
                    if (geometry.ValueKind != JsonValueKind.Object ||
                        !geometry.TryGetProperty("type", out var geometryType) ||
                        geometryType.GetString() is not ("Point" or "MultiPoint" or "LineString" or
                            "MultiLineString" or "Polygon" or "MultiPolygon" or "GeometryCollection"))
                        throw new ArgumentException("Supply a GeoJSON Geometry in CRS84.");
                    command.Parameters.AddWithValue("geometry", geometry.GetRawText());
                    return "ST_Transform(ST_SetSRID(ST_GeomFromGeoJSON(@geometry),4326)," +
                        collection.Srid.Value + ")" + (collection.IsGeography ? "::geography" : "");
                }
                return "(json_populate_record(null::" + table + ", @body))." + name;
            }
            if (operation == "insert")
                command.CommandText = fields.Length == 0 ? "insert into " + table + " default values" :
                    "insert into " + table + " as t (" + string.Join(",", fields.Select(f => Q(f.Name))) +
                    ") select " + string.Join(",", fields.Select(Value));
            else if (operation == "update")
                command.CommandText = "update " + table + " t set " +
                    string.Join(",", fields.Select(f => Q(f.Name) + "=" + Value(f))) + " where " + predicate;
            else command.CommandText = "delete from " + table + " t where " + predicate;
            if (upsert)
            {
                if (fields.Length == 0) throw new ArgumentException("Upsert requires explicit fields.");
                var updates = fields.Where(f => f.Name != collection.PrimaryKey && !conflictColumns.Contains(f.Name)).ToArray();
                var assignments = updates.Length == 0 ? Q(collection.PrimaryKey) + "=t." + Q(collection.PrimaryKey) :
                    string.Join(",", updates.Select(f => Q(f.Name) + "=excluded." + Q(f.Name)));
                command.CommandText += " on conflict (" + string.Join(",", conflictColumns.Select(Q)) +
                    ") do update set " + assignments + " where " + predicate;
            }
            command.CommandText += " returning " + Q(collection.PrimaryKey);
            command.Parameters.AddRange(parameters.ToArray());
            if (operation != "delete")
                command.Parameters.AddWithValue("body", NpgsqlDbType.Json,
                    JsonSerializer.Serialize(row.EnumerateObject()
                        .Where(p => p.Name != collection.GeometryColumn)
                        .ToDictionary(p => p.Name, p => p.Value)));
            var keyValue = await command.ExecuteScalarAsync(ct);
            if (keyValue is null) { if (upsert) throw new CollectionAccessDeniedException(); throw new KeyNotFoundException(); }
            if (operation == "delete") continue;
            // WITH CHECK equivalent: inspect the final tuple after defaults and triggers.
            var query = builder.BuildFeatureById(collection,
                Convert.ToString(keyValue, System.Globalization.CultureInfo.InvariantCulture)!);
            await using var check = new NpgsqlCommand(query.Sql, connection, tx);
            check.Parameters.AddRange(query.Parameters.ToArray());
            await using var reader = await check.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new CollectionAccessDeniedException();
            if (representation)
            {
                var values = new Dictionary<string, object?>();
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var column = collection.Columns.First(c => c.Name == reader.GetName(i));
                    var value = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    values[column.Name] = value is string json &&
                        (reader.GetDataTypeName(i) is "json" or "jsonb" ||
                         column.Type.StartsWith("geometry") || column.Type.StartsWith("geography"))
                        ? JsonSerializer.Deserialize<JsonElement>(json) : value;
                }
                results.Add(JsonSerializer.SerializeToElement(values));
            }
        }
        await tx.CommitAsync(ct);
        Response.Headers["Preference-Applied"] = representation ? "return=representation" : "return=minimal";
        if (upsert) Response.Headers["Preference-Applied"] += ", resolution=merge-duplicates";
        Response.Headers["X-Affected-Rows"] = targets.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!representation) return StatusCode(operation == "insert" ? 201 : 204);
        return StatusCode(operation == "insert" ? 201 : 200, results);
    }

    internal static ColumnMetadata[] ValidateFields(CollectionMetadata collection, JsonElement row, string operation)
    {
        if (row.ValueKind != JsonValueKind.Object) throw new ArgumentException("Each row must be a JSON object.");
        var fields = new List<ColumnMetadata>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in row.EnumerateObject())
        {
            if (!names.Add(property.Name)) throw new ArgumentException("Duplicate property.");
            var column = collection.Columns.FirstOrDefault(c => c.Name == property.Name)
                ?? throw new ArgumentException("Unknown or unauthorized property.");
            if (operation == "update" && column.Name == collection.PrimaryKey)
                throw new ArgumentException("Updating resource keys is not supported.");
            fields.Add(column);
        }
        if (operation == "update" && fields.Count == 0) throw new ArgumentException("PATCH requires at least one property.");
        return fields.ToArray();
    }
}
