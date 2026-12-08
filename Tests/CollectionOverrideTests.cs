using Microsoft.Extensions.Logging.Abstractions;
using PgDataHub.Metadata;

namespace PgDataHub.Tests;

public sealed class CollectionOverrideTests
{
    [Fact]
    public void Apply_makes_hide_win_over_allow()
    {
        var filtered = CollectionOverrideApplier.Apply(
            TestData.Collection("id", "secret", "name"), ["id", "secret"], ["secret"], true,
            NullLogger.Instance);

        Assert.Equal(["id"], filtered.Columns.Select(c => c.Name));
    }

    [Fact]
    public void Apply_does_not_mutate_original_metadata()
    {
        var original = TestData.Collection("id", "secret");
        var filtered = CollectionOverrideApplier.Apply(original, [], ["secret"], true, NullLogger.Instance);

        Assert.Equal(2, original.Columns.Count);
        Assert.Equal(["id"], filtered.Columns.Select(c => c.Name));
    }

    [Fact]
    public void Apply_hides_vector_when_hidden_source_or_unknown_trigger_provenance_could_leak()
    {
        var original = TestData.Collection("id", "public_text", "secret", "safe_fts", "unsafe_fts", "trigger_fts");
        foreach (var column in original.Columns.Where(c => c.Name.EndsWith("fts"))) column.Type = "tsvector";
        original.Columns.Single(c => c.Name == "safe_fts").GeneratedFromColumns = ["public_text"];
        original.Columns.Single(c => c.Name == "unsafe_fts").GeneratedFromColumns = ["secret"];

        var filtered = CollectionOverrideApplier.Apply(original, [], ["secret"], true, NullLogger.Instance);

        Assert.Contains(filtered.Columns, c => c.Name == "safe_fts");
        Assert.DoesNotContain(filtered.Columns, c => c.Name == "unsafe_fts");
        Assert.DoesNotContain(filtered.Columns, c => c.Name == "trigger_fts");
    }
}
