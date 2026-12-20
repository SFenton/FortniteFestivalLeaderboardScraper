using FSTService.Persistence;
using Npgsql;

namespace FSTService.Sync.Offline;

/// <summary>Creates dedicated non-pooled advisory sessions without exposing data-source credentials.</summary>
internal static class OfflineAdvisoryConnections
{
    internal static NpgsqlConnection FromConnectionString(string connectionString)
    {
        using var original = new NpgsqlConnection(connectionString);
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, Multiplexing = false };
        return original.CloneWith(settings.ConnectionString);
    }

    internal static NpgsqlConnection Create(NpgsqlDataSource source, PostgresUnpooledConnectionFactory? factory = null, string? applicationName = null)
    {
        if (factory is not null)
        {
            var connection = factory.CreateConnection();
            if (applicationName is null) return connection;
            try
            {
                var settings = new NpgsqlConnectionStringBuilder(connection.ConnectionString) { ApplicationName = applicationName };
                var named = connection.CloneWith(settings.ConnectionString);
                connection.Dispose();
                return named;
            }
            catch { connection.Dispose(); throw; }
        }

        using var original = source.CreateConnection();
        var cloneSettings = new NpgsqlConnectionStringBuilder(source.ConnectionString) { Pooling = false, Multiplexing = false };
        if (applicationName is not null) cloneSettings.ApplicationName = applicationName;
        return original.CloneWith(cloneSettings.ConnectionString);
    }
}
