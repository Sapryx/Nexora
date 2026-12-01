namespace Tests.Shared.Integrations;

public class DiscordActivity
{
    public required string? Details { get; init; }
    public required string? State { get; init; }
    public string? LargeImage { get; init; }
    public long? CreatedAtUnixMilliseconds { get; init; }
    public long? StartUnixMilliseconds { get; init; }
    public long? EndUnixMilliseconds { get; init; }
}
