namespace Core.Tracks.Identification;

public interface IMusicBrainzTrackLookup
{
    public Task<MusicBrainzRecording?> FindAsync(Guid recordingId, CancellationToken cancellationToken);
    public Task<MusicBrainzRecording?> FetchAsync(string audioPath, CancellationToken cancellationToken);
}
