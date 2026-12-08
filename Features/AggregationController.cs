using Microsoft.AspNetCore.Mvc;
using Npgsql;
using PgDataHub.Auth;
using PgDataHub.Config;
using System.Text.Json;

namespace PgDataHub.Features;

[ApiController]
public sealed class AggregationController(CollectionAccessService access, FeatureQueryBuilder builder) : ControllerBase
{
    [HttpGet("/collections/{collectionId}/aggregate")]
    public async Task<IActionResult> Get(string collectionId, CancellationToken ct)
    {
        var collection = await access.GetAsync(collectionId, User, ct);
        if (collection is null) return NotFound();
        var query = Request.Query.ToDictionary(x => x.Key, x => (string?)x.Value.ToString());
        query.Remove("groupby"); query.Remove("aggregate"); query.Remove("value");
        var parameters = FeatureQueryParametersParser.Parse(query);
        var group = Request.Query["groupby"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var aggregate = Request.Query["aggregate"].ToString();
        var plan = builder.BuildAggregation(collection, parameters, group, aggregate, Request.Query["value"].ToString());
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand(plan.Sql, connection);
        command.Parameters.AddRange(plan.Parameters.ToArray());
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync(ct))
        {
            var row = new Dictionary<string, object?>();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                var name = reader.GetName(i);
                var value = reader.IsDBNull(i) ? null : reader.GetValue(i);
                var rawJson = plan.RawJsonColumns.Contains(name) ||
                    (reader.GetDataTypeName(i) is "json" or "jsonb");
                row[name] = value is string json && rawJson
                    ? JsonSerializer.Deserialize<JsonElement>(json) : value;
            }
            rows.Add(row);
        }
        return Ok(new { groupBy = group, aggregate, numberReturned = rows.Count, groups = rows });
    }
}
