namespace Core.Storage.Tags;

public class MetadataChange
{
    public required string AudioPath { get; init; }

    /// <summary>The new title, or <c>null</c> to keep the current one.</summary>
    public string? Title { get; init; }

    /// <summary>The new artists, or <c>null</c> to keep the current ones.</summary>
    public IReadOnlyList<string>? Artists { get; init; }

    public string? MusicBrainzRecordingId { get; init; }
    public bool HasChanges => Title != null || Artists != null || MusicBrainzRecordingId != null;
}
