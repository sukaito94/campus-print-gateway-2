namespace CampusPrint.Gatekeeper.Core.Models;

public enum GatekeeperState
{
    Locked = 0,
    Unlocked = 1,
    Draining = 2
}

public enum AuthMode
{
    Online = 0,
    OfflineCache = 1
}

public static class AuthModeExtensions
{
    public static string ToWireString(this AuthMode mode) => mode switch
    {
        AuthMode.Online => "ONLINE",
        AuthMode.OfflineCache => "OFFLINE_CACHE",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
    };

    public static AuthMode ParseWireString(string value) => value switch
    {
        "ONLINE" => AuthMode.Online,
        "OFFLINE_CACHE" => AuthMode.OfflineCache,
        _ => throw new ArgumentException($"Unknown auth_mode: {value}", nameof(value))
    };
}
