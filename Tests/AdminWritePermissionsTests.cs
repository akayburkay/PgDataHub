using Microsoft.Extensions.Logging.Abstractions;
using PgDataHub.Auth;
using PgDataHub.Config;

namespace PgDataHub.Tests;

public sealed class AdminWritePermissionsTests
{
    [Fact]
    public async Task Grants_roundtrip_revoke_and_do_not_reappear_after_role_recreation()
    {
        var path = Path.Combine(Path.GetTempPath(), "pgdh-crud-" + Guid.NewGuid().ToString("N") + ".ini");
        try
        {
            File.WriteAllText(path, "[crud]\ninsert.editor=public.legacy\n[role.editor]\ncollections.allow=public.*\n");
            var config = PgDataHubConfig.Load(path);
            var auth = new AuthService(config, NullLogger<AuthService>.Instance);
            await auth.UpsertRoleAsync("editor", new() {
                CollectionsAllow = ["public.orders"],
                InsertAllow = ["public.orders"], UpdateAllow = ["public.orders"], DeleteAllow = []
            });
            var info = Assert.Single(await auth.ListRolesAsync());
            Assert.Equal(["public.orders"], info.InsertAllow);
            Assert.Equal(["public.orders"], info.UpdateAllow);
            Assert.Empty(info.DeleteAllow);
            var saved = PgDataHubConfig.Load(path);
            Assert.Equal(["public.orders"], saved.WriteGrants["insert.editor"]);
            Assert.Single(File.ReadAllLines(path), l => l == "[crud]");
            await auth.UpsertRoleAsync("editor", new() { CollectionsAllow = ["public.orders"], InsertAllow = [], UpdateAllow = [], DeleteAllow = [] });
            Assert.Empty(PgDataHubConfig.Load(path).WriteGrants["insert.editor"]);
            Assert.Equal(DeleteRoleResult.Deleted, await auth.DeleteRoleAsync("editor"));
            await auth.UpsertRoleAsync("editor", new() { CollectionsAllow = ["*"] });
            Assert.Empty(Assert.Single(await auth.ListRolesAsync()).InsertAllow);
            Assert.DoesNotContain("insert.editor", PgDataHubConfig.Load(path).WriteGrants.Keys);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Older_clients_do_not_erase_existing_write_grants()
    {
        var path = Path.Combine(Path.GetTempPath(), "pgdh-crud-" + Guid.NewGuid().ToString("N") + ".ini");
        try
        {
            File.WriteAllText(path, "[crud]\ninsert.editor=public.orders\n[role.editor]\ncollections.allow=public.orders\n");
            var auth = new AuthService(PgDataHubConfig.Load(path), NullLogger<AuthService>.Instance);
            await auth.UpsertRoleAsync("editor", new() { CollectionsAllow = ["public.orders"] });
            Assert.Equal(["public.orders"], Assert.Single(await auth.ListRolesAsync()).InsertAllow);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Explicit_two_collection_selection_excludes_others_and_other_schemas()
    {
        string[] include = ["public.orders", "public.customers"];
        Assert.True(ExposureRules.Allows("public", "orders", include, []));
        Assert.True(ExposureRules.Allows("public", "customers", include, []));
        Assert.False(ExposureRules.Allows("public", "payments", include, []));
        Assert.False(ExposureRules.Allows("private", "orders", include, []));
        Assert.False(ExposureRules.Allows("public", "orders", [], []));
        Assert.False(ExposureRules.Allows("public", "orders", ["public.*"], ["public.orders"]));
        Assert.True(ExposureRules.Allows("public", "orders", ["orders"], []));
    }

    [Fact]
    public void Identical_include_and_exclude_are_rejected_but_pattern_exceptions_are_allowed()
    {
        Assert.Throws<ArgumentException>(() => ExposureRules.ValidateDisjoint([" public.orders "], ["PUBLIC.orders"], "collections"));
        ExposureRules.ValidateDisjoint(["public.*"], ["public.private"], "collections");
    }

    [Fact]
    public async Task Publication_revocation_filters_cached_metadata_and_direct_collection_lookup()
    {
        var config = new PgDataHubConfig { Collections = new() { Include = ["public.orders", "public.customers"] } };
        var metadata = new PgDataHub.Metadata.MetadataService(config,
            NullLogger<PgDataHub.Metadata.MetadataService>.Instance);
        // Simulate an already populated discovery cache, then change publication settings.
        var rows = new[] { "orders", "customers", "payments" }.Select(name =>
            new PgDataHub.Metadata.CollectionMetadata { Schema = "public", Name = name }).ToList();
        var cacheType = typeof(PgDataHub.Metadata.MetadataService).GetNestedType("MetadataCache",
            System.Reflection.BindingFlags.NonPublic)!;
        var cache = Activator.CreateInstance(cacheType, nonPublic: true)!;
        cacheType.GetProperty("Collections")!.SetValue(cache, rows);
        cacheType.GetProperty("CollectionLookup")!.SetValue(cache,
            rows.ToDictionary(c => c.Schema + "." + c.Name, StringComparer.OrdinalIgnoreCase));
        typeof(PgDataHub.Metadata.MetadataService).GetField("_cache",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(metadata, cache);
        Assert.Equal(2, (await metadata.GetCollectionsAsync()).Count);
        Assert.Null(await metadata.GetCollectionAsync("public", "payments"));
        Assert.NotNull(await metadata.GetCollectionAsync("public", "orders"));
        config.Collections.Include = [];
        Assert.Empty(await metadata.GetCollectionsAsync());
        Assert.Null(await metadata.GetCollectionAsync("public", "orders"));
    }
}
