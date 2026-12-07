using Microsoft.Data.SqlClient;
using System.Text.Json;

namespace StiElection;

/// <summary>Creates SQL Server connections using a connection string supplied by the deployment.</summary>
public static class DatabaseConnection
{
    private const string ConnectionEnvironmentVariable = "STIELECTION_SQL_CONNECTION_STRING";

    public static string GetConnectionString()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(ConnectionEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment;

        var configPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (File.Exists(configPath))
        {
            using var stream = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.TryGetProperty("ConnectionStrings", out var connections) &&
                connections.TryGetProperty("ElectionDatabase", out var value))
            {
                var configured = value.GetString();
                if (!string.IsNullOrWhiteSpace(configured)) return configured;
            }
        }

        throw new InvalidOperationException(
            $"SQL Server is not configured. Set {ConnectionEnvironmentVariable} or add " +
            "ConnectionStrings:ElectionDatabase to appsettings.json.");
    }

    public static SqlConnection CreateConnection() => new(GetConnectionString());
}
