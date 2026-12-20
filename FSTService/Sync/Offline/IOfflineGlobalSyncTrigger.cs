namespace FSTService.Sync.Offline;

/// <summary>Wakes the global offline builder after publication/maintenance.</summary>
public interface IOfflineGlobalSyncTrigger { void Request(string reason); }
public sealed class NullOfflineGlobalSyncTrigger : IOfflineGlobalSyncTrigger { public void Request(string reason) { } }
