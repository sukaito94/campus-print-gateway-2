namespace CampusPrint.Gatekeeper.Core.Engine;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}
