using System.Security.Cryptography;
using System.Text;
using FSTService.Api;
using FSTService.Sync;
using FSTService.Sync.Songs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FSTService.Tests.Unit;

public sealed class SongsSyncDomainHandlerTests
{
    [Fact]
    public void Delta_coalesces_updates_and_removals_since_cursor()
    {
        using var temp = new TemporaryDirectory();
        var store = CreateStore(temp);
        Seed(store, 7, Item("a", "A"), Item("b", "B"), Item("c", "C"));
        var first = store.GetView()!;
        var cursor = SyncCursor.Parse(SyncCursor.Create(
            [new KeyValuePair<string, string>("songs", $"{first.Epoch}.{first.Revision}")]));
        Seed(store, 7, Item("a", "A2"), Item("c", "C"), Item("d", "D"));
        var handler = new SongsSyncDomainHandler(
            store, Options.Create(new SongsSyncOptions { MaxResetRatio = 2 }));

        var payload = Assert.IsType<SongsSyncDomainPayload>(handler.CreateResponse(cursor).Payload);

        Assert.False(payload.Reset);
        Assert.Equal(new[] { "a", "d" }, payload.Items.Select(item => item.SongId));
        Assert.Equal(new[] { "b" }, payload.Removed);
        Assert.Equal(3, payload.TotalCount);
    }

    [Fact]
    public void Missing_ledger_returns_exact_unavailable_shape()
    {
        using var temp = new TemporaryDirectory();
        var store = CreateStore(temp);
        var handler = new SongsSyncDomainHandler(
            store,
            Options.Create(new SongsSyncOptions()));

        var response = handler.CreateResponse(SyncCursor.Empty);
        var payload =
            Assert.IsType<SongsSyncDomainPayload>(
                response.Payload);

        Assert.False(response.CursorAvailable);
        Assert.Equal("unavailable", payload.Status);
        Assert.False(payload.Reset);
        Assert.Empty(payload.Items);
        Assert.Empty(payload.Removed);
        Assert.Null(payload.Position);
        Assert.Null(payload.PublicationId);
        Assert.Equal(0, payload.TotalCount);
        Assert.Equal(string.Empty, payload.ManifestDigest);
    }

    [Fact]
    public void Delta_forces_reset_at_ratio_and_nudges_publication_lag()
    {
        using var temp = new TemporaryDirectory();
        var store = CreateStore(temp);
        Seed(
            store,
            7,
            Item("a", "A"),
            Item("b", "B"));
        var first = store.GetView()!;
        var cursor = SyncCursor.Parse(
            SyncCursor.Create(
                [
                    new KeyValuePair<string, string>(
                        "songs",
                        $"{first.Epoch}.{first.Revision}"),
                ]));
        Seed(
            store,
            7,
            Item("a", "A2"),
            Item("b", "B2"));
        var trigger = new RecordingTrigger();
        var handler = new SongsSyncDomainHandler(
            store,
            new SongsSyncOptions { MaxResetRatio = 0.5 },
            trigger,
            () => 8);

        var payload =
            Assert.IsType<SongsSyncDomainPayload>(
                handler.CreateResponse(cursor).Payload);

        Assert.True(payload.Reset);
        Assert.Equal(2, payload.Items.Count);
        Assert.Equal("read-lag", Assert.Single(trigger.Reasons));
    }

    private static SongsSyncStore CreateStore(
        TemporaryDirectory temp) =>
        new(
            temp.Path,
            new SongsSyncOptions(),
            NullLogger<SongsSyncStore>.Instance,
            new FakeTimeProvider(DateTimeOffset.UtcNow));

    private static void Seed(
        SongsSyncStore store,
        long publicationId,
        params SongWireItem[] items)
    {
        Assert.True(store.TryAcquireWriterLock(out var lease));
        using (lease)
        {
            var state = store.LoadStateForWriter(lease);
            Assert.True(store.ApplySnapshot(
                lease,
                state,
                new SongsWireSnapshot(
                    1,
                    publicationId,
                    "1",
                    items)));
        }
    }

    private static SongWireItem Item(
        string songId,
        string title)
    {
        var json = Encoding.UTF8.GetBytes(
            $"{{\"songId\":\"{songId}\",\"title\":\"{title}\"}}");
        return new SongWireItem(
            songId,
            json,
            Convert.ToHexStringLower(
                SHA256.HashData(json)));
    }

    private sealed class RecordingTrigger : ISongsSyncTrigger
    {
        public List<string> Reasons { get; } = [];

        public void Request(string reason) =>
            Reasons.Add(reason);
    }
}
