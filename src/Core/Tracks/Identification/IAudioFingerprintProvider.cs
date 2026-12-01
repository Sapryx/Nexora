namespace Core.Tracks.Identification;

public interface IAudioFingerprintProvider
{
    public Task<AudioFingerprint?> CreateAsync(string audioPath, CancellationToken cancellationToken);
}
