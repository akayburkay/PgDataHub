using System.Text.Json;
using PgDataHub.Config;
using PgDataHub.Features;

namespace PgDataHub.Tests;

public sealed class MutationTests
{
    [Theory]
    [InlineData("{\"hidden\":1}")]
    [InlineData("{\"name\":1,\"name\":2}")]
    [InlineData("{\"id\":2}")]
    [InlineData("{}")]
    [InlineData("[]")]
    public void Patch_rejects_unauthorized_ambiguous_or_empty_fields(string payload)
    {
        var collection = TestData.Collection("id", "name");
        using var json = JsonDocument.Parse(payload);
        Assert.Throws<ArgumentException>(() =>
            MutationController.ValidateFields(collection, json.RootElement, "update"));
    }

    [Fact]
    public void Insert_preserves_omitted_defaults_and_explicit_nulls()
    {
        using var json = JsonDocument.Parse("{\"name\":null}");
        var fields = MutationController.ValidateFields(TestData.Collection("id", "name"), json.RootElement, "insert");
        Assert.Single(fields);
        Assert.Equal("name", fields[0].Name);
    }

    [Fact]
    public void Existing_configuration_grants_no_write_access()
    {
        Assert.Empty(new PgDataHubConfig().WriteGrants);
    }
}
