using System.Text.Json.Serialization;

namespace Core.Tracks.Identification;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FpcalcResult))]
[JsonSerializable(typeof(AcoustIdLookupResponse))]
[JsonSerializable(typeof(MusicBrainzRecordingResponse))]
[JsonSerializable(typeof(MusicBrainzReleasesResponse))]
internal partial class TrackIdentificationJsonContext : JsonSerializerContext
{
}

internal class FpcalcResult
{
    public double Duration { get; init; }
    public string? Fingerprint { get; init; }
}

internal class AcoustIdLookupResponse
{
    public string? Status { get; init; }
    public AcoustIdMatch?[]? Results { get; init; }
}

internal class AcoustIdMatch
{
    public double Score { get; init; }
    public AcoustIdRecording?[]? Recordings { get; init; }
}

internal class AcoustIdRecording
{
    public Guid Id { get; init; }
}

internal class MusicBrainzRecordingResponse
{
    public Guid Id { get; init; }
    public string? Title { get; init; }

    [JsonPropertyName("artist-credit")]
    public MusicBrainzArtistCredit?[]? Artists { get; init; }
}

internal class MusicBrainzArtistCredit
{
    public string? Name { get; init; }
}

internal class MusicBrainzReleasesResponse
{
    public MusicBrainzRelease?[]? Releases { get; init; }

    [JsonPropertyName("release-count")]
    public int ReleaseCount { get; init; }
}

internal class MusicBrainzRelease
{
    public Guid Id { get; init; }
    public string? Title { get; init; }
    public string? Date { get; init; }
    public string? Status { get; init; }
    public MusicBrainzMedium?[]? Media { get; init; }

    [JsonPropertyName("release-group")]
    public MusicBrainzReleaseGroup? ReleaseGroup { get; init; }

    [JsonPropertyName("cover-art-archive")]
    public MusicBrainzCoverArt? CoverArt { get; init; }
}

internal class MusicBrainzReleaseGroup
{
    [JsonPropertyName("primary-type")]
    public string? PrimaryType { get; init; }

    [JsonPropertyName("secondary-types")]
    public string[]? SecondaryTypes { get; init; }

    [JsonPropertyName("first-release-date")]
    public string? FirstReleaseDate { get; init; }
}

internal class MusicBrainzMedium
{
    public MusicBrainzTrack?[]? Tracks { get; init; }
}

internal class MusicBrainzTrack
{
    public MusicBrainzRecordingResponse? Recording { get; init; }
}

internal class MusicBrainzCoverArt
{
    public bool Front { get; init; }
}
