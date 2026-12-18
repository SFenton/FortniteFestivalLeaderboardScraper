using FSTService.Persistence;

namespace FSTService.Tests.Unit;

public sealed class OfflineSyncSchemaTests
{
    [Fact]
    public void Schema_is_idempotent_2038_safe_and_ordered_after_max_score()
    {
        var plan=DatabaseInitializer.GetSchemaInitializationPlan();
        var index=Array.FindIndex(plan.ToArray(),x=>x.Name=="offline-sync");
        Assert.True(index>0); Assert.Equal("max-score-maintenance",plan[index-1].Name);
        Assert.True(plan[index].UseShortTransaction); Assert.Equal("2s",plan[index].LockTimeout);
        Assert.Contains("publication_id BIGINT",OfflineSyncSchema.Sql);
        Assert.Contains("EXTRACT(EPOCH FROM clock_timestamp())::bigint - 1700000000",OfflineSyncSchema.Sql);
        Assert.Contains("ON CONFLICT (key) DO NOTHING",OfflineSyncSchema.Sql);
        Assert.DoesNotContain("ALTER TABLE",OfflineSyncSchema.Sql);
    }
}
