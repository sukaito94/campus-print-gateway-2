namespace CampusPrint.Gatekeeper.Service;

public sealed class GatekeeperServiceConfig
{
    public const string SectionName = "Gatekeeper";

    public string StationId { get; set; } = "win-kiosk-01";
    public string LinuxBaseUrl { get; set; } = "https://127.0.0.1:8000";
    public string ApiKeyFilePath { get; set; } = @"C:\ProgramData\CampusPrintGatekeeper\station.key";
    public string LocalDbPath { get; set; } = @"C:\ProgramData\CampusPrintGatekeeper\gatekeeper.db";
    public string PipeName { get; set; } = "CampusPrintGatekeeperPipe";
    public int IdleTimeoutSeconds { get; set; } = 45;
    public int MaxSessionTtlSeconds { get; set; } = 180;
    public int MaintenanceIntervalSeconds { get; set; } = 5;
    public int RosterSyncIntervalSeconds { get; set; } = 300;
    public int HeartbeatIntervalSeconds { get; set; } = 30;
    public int DrainStallTimeoutMinutes { get; set; } = 10;
    public int MaxFailedUnlockAttempts { get; set; } = 5;
    public int FailedUnlockCooldownSeconds { get; set; } = 60;

    public string ResolveApiKey()
    {
        if (!string.IsNullOrWhiteSpace(ApiKeyFilePath) && File.Exists(ApiKeyFilePath))
        {
            var key = File.ReadAllText(ApiKeyFilePath).Trim();
            if (!string.IsNullOrEmpty(key))
            {
                return key;
            }
        }

        var envKey = Environment.GetEnvironmentVariable("CPG_STATION_API_KEY")?.Trim();
        if (!string.IsNullOrEmpty(envKey))
        {
            return envKey;
        }

        throw new InvalidOperationException(
            $"Station API key not found. Store the plaintext station API key inside NTFS-protected '{ApiKeyFilePath}' " +
            "(readable only by SYSTEM and Administrators) or set CPG_STATION_API_KEY for local testing.");
    }
}
