using System.Security.Cryptography;
using System.Text;
using FSTService.Api;
using FSTService.Sync.Songs;
using Microsoft.Extensions.Logging.Abstractions;

namespace FSTService.Tests.Unit;

public sealed class SongsSyncStoreTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("""{"formatVersion":999,"epoch":"future"}""")]
    [InlineData("""{"formatVersion":1,"epoch":""}""")]
    public void Invalid_state_does_not_replace_the_last_valid_view(string invalid)
    {
        using var temp = new TemporaryDirectory();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new SongsSyncStore(temp.Path, new SongsSyncOptions(),
            NullLogger<SongsSyncStore>.Instance, clock);
        Assert.True(Commit(store, Snapshot(1, Item("a", """{"songId":"a"}"""))));
        File.WriteAllText(store.StatePath, invalid);

        clock.Advance(TimeSpan.FromSeconds(6));

        Assert.Equal(1, store.GetView()!.Revision);
        var reader = new SongsSyncStore(temp.Path, new SongsSyncOptions(),
            NullLogger<SongsSyncStore>.Instance, clock);
        Assert.Null(reader.GetView());
    }

    [Fact]
    public void Failed_state_commit_preserves_the_view_and_cleans_up_staging()
    {
        using var temp = new TemporaryDirectory();
        var store = CreateStore(temp);
        Assert.True(Commit(store, Snapshot(1, Item("a", """{"songId":"a"}"""))));
        Assert.True(store.TryAcquireWriterLock(out var lease));
        using (lease)
        {
            var state = store.LoadStateForWriter(lease);
            File.Delete(store.StatePath);
            Directory.CreateDirectory(store.StatePath);

            Assert.ThrowsAny<IOException>(() => store.CommitState(lease, state));
        }

        Assert.Equal(1, store.GetView()!.Revision);
        Assert.Empty(Directory.EnumerateFileSystemEntries(store.TemporaryDirectory));
    }

    [Fact]
    public void Expired_change_revisions_are_compacted_as_complete_groups()
    {
        using var temp = new TemporaryDirectory();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new SongsSyncStore(temp.Path,
            new SongsSyncOptions { ChangeRetention = TimeSpan.FromDays(1) },
            NullLogger<SongsSyncStore>.Instance, clock);
        Assert.True(Commit(store, Snapshot(1, Item("a", """{"songId":"a"}"""))));
        clock.Advance(TimeSpan.FromDays(2));
        Assert.True(Commit(store, Snapshot(2, Item("a", """{"songId":"a"}"""))));

        var view = store.GetView()!;
        Assert.Equal(1, view.MinRetainedRevision);
        Assert.Equal("meta", Assert.Single(view.Changes).Kind);
    }

    [Fact]
    public void Reader_reloads_changed_state_and_retains_last_valid_view_for_corruption()
    {
        using var temp = new TemporaryDirectory();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var writer = CreateStore(temp);
        Assert.True(Commit(writer, Snapshot(1, Item("a", """{"songId":"a"}"""))));
        var reader = new SongsSyncStore(
            temp.Path, new SongsSyncOptions(), NullLogger<SongsSyncStore>.Instance, clock);
        Assert.Equal(1, reader.GetView()!.Revision);

        Assert.True(Commit(writer, Snapshot(2, Item("a", """{"songId":"a","title":"new"}"""))));
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(2, reader.GetView()!.Revision);
        File.WriteAllText(writer.StatePath, "{invalid");
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(2, reader.GetView()!.Revision);
        var newReader = new SongsSyncStore(
            temp.Path, new SongsSyncOptions(), NullLogger<SongsSyncStore>.Instance, clock);
        Assert.Null(newReader.GetView());
    }

    [Fact]
    public void Store_rejects_foreign_or_disposed_writer_leases()
    {
        using var firstTemp = new TemporaryDirectory();
        using var secondTemp = new TemporaryDirectory();
        var first = CreateStore(firstTemp);
        var second = CreateStore(secondTemp);
        Assert.True(first.TryAcquireWriterLock(out var lease));
        Assert.Throws<InvalidOperationException>(() => second.LoadStateForWriter(lease));
        lease.Dispose();
        Assert.Throws<InvalidOperationException>(() => first.LoadStateForWriter(lease));
    }

    [Fact]
    public void Store_applies_one_revision_and_persists_manifest_digest()
    {
        using var temp = new TemporaryDirectory();
        var store = CreateStore(temp);
        var first = Snapshot(
            41,
            Item("song-b", """{"songId":"song-b","title":"B"}"""),
            Item("song-a", """{"songId":"song-a","title":"A"}"""));

        Assert.True(Commit(store, first));
        var view = store.GetView();

        Assert.NotNull(view);
        Assert.Equal(1, view.Revision);
        Assert.Equal(41, view.PublicationId);
        Assert.Equal(2, view.Items.Count);
        var expectedDigest = Convert.ToHexStringLower(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    $"song-a\t{first.Items[1].Sha256}\n"
                    + $"song-b\t{first.Items[0].Sha256}\n")));
        Assert.Equal(expectedDigest, view.ManifestDigest);
        Assert.False(Commit(store, first));
        Assert.Equal(1, store.GetView()!.Revision);
    }

    [Fact]
    public void Store_guards_catalog_collapse_and_compacts_whole_revisions()
    {
        using var temp = new TemporaryDirectory();
        var store = CreateStore(
            temp,
            new SongsSyncOptions
            {
                MaxChangeEntries = 1,
                ChangeRetention = TimeSpan.FromDays(30),
            });
        Assert.True(Commit(
            store,
            Snapshot(
                1,
                Item("a", """{"songId":"a"}"""),
                Item("b", """{"songId":"b"}"""),
                Item("c", """{"songId":"c"}"""))));
        Assert.False(Commit(
            store,
            Snapshot(1, Item("a", """{"songId":"a"}"""))));
        Assert.True(Commit(
            store,
            Snapshot(
                2,
                Item("a", """{"songId":"a","title":"A"}"""),
                Item("b", """{"songId":"b"}"""),
                Item("c", """{"songId":"c"}"""),
                Item("d", """{"songId":"d"}"""))));

        var view = store.GetView()!;
        Assert.Equal(2, view.Revision);
        Assert.Equal(view.Revision, view.MinRetainedRevision);
        Assert.Empty(view.Changes);
        Assert.True(File.Exists(store.StatePath));
        Assert.True(File.Exists(store.WriterLockPath));
    }

    private static SongsSyncStore CreateStore(
        TemporaryDirectory temp,
        SongsSyncOptions? options = null) =>
        new(
            temp.Path,
            options ?? new SongsSyncOptions(),
            NullLogger<SongsSyncStore>.Instance,
            new FakeTimeProvider(DateTimeOffset.UtcNow));

    private static bool Commit(
        SongsSyncStore store,
        SongsWireSnapshot snapshot)
    {
        Assert.True(store.TryAcquireWriterLock(out var lease));
        using (lease)
        {
            var state = store.LoadStateForWriter(lease);
            return store.ApplySnapshot(lease, state, snapshot);
        }
    }

    private static SongsWireSnapshot Snapshot(
        long publicationId,
        params SongWireItem[] items) =>
        new(
            10,
            publicationId,
            "1",
            items);

    private static SongWireItem Item(
        string songId,
        string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        return new SongWireItem(
            songId,
            bytes,
            Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }
}
