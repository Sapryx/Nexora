namespace Core.Tracks.Identification;

public class MusicBrainzRecording
{
    public required Guid Id { get; init; }
    public required string Title { get; init; }
    public required IReadOnlyList<string> Artists { get; init; }
    public string? CoverArtUrl { get; init; }
}
