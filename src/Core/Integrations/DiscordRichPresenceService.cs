using Core.Library;
using Core.Logging;
using Core.Playback;
using Core.Tracks;
using Core.Tracks.Identification;
using DiscordRPC;
using Microsoft.Extensions.Logging;

namespace Core.Integrations;

public class DiscordRichPresenceService : IRichPresenceService
{
    private const int MaxTextLength = 128;
    private const string Ellipsis = "…";
    private readonly ILogger<DiscordRichPresenceService> logger;
    private readonly IAudioPlayer audioPlayer;
    private readonly IDiscordClient client;
    private readonly IMusicBrainzTrackLookup trackLookup;
    private readonly TimeProvider timeProvider;
    private readonly Lock presenceLock = new Lock();
    private IAudioTrack? currentTrack;
    private Guid? currentRecordingId;
    private MusicBrainzRecording? currentRecording;
    private CancellationTokenSource? lookupCancellation;
    private bool connectionFailureLogged;

    public DiscordRichPresenceService(
        IAudioPlayer audioPlayer,
        IDiscordClient client,
        IMusicBrainzTrackLookup trackLookup,
        TrackTagWriter tagWriter,
        TimeProvider timeProvider,
        ILogger<DiscordRichPresenceService> logger)
    {
        this.audioPlayer = audioPlayer;
        this.client = client;
        this.trackLookup = trackLookup;
        this.timeProvider = timeProvider;
        this.logger = logger;

        client.Ready += OnReady;
        client.ConnectionFailed += OnConnectionFailed;
        client.Error += (code, message) => logger.Warn($"(Discord) Error {code}: {message}");
        audioPlayer.StateChanged += _ => OnPlaybackStateChanged();
        audioPlayer.PlaybackPositionSet += OnPlaybackPositionSet;
        tagWriter.TrackChanged += OnTrackChanged;
    }

    public void Initialize()
    {
        client.Initialize();
    }

    public void UpdateStatus(string title, string artist, string? coverArtUrl = null)
    {
        client.SetPresence(CreatePresence(title, artist, coverArtUrl));
    }

    public static RichPresence CreatePresence(string title, string artist, string? coverArtUrl = null)
    {
        return new RichPresence()
        {
            Details = Truncate(title),
            State = Truncate(artist),
            Type = ActivityType.Listening,
            Assets = coverArtUrl == null ? null : new Assets() { LargeImageKey = coverArtUrl }
        };
    }

    public void OnReady(string username)
    {
        connectionFailureLogged = false;
        logger.Info($"(Discord) Connected as {username}");
    }

    public void OnConnectionFailed()
    {
        if(!connectionFailureLogged)
        {
            connectionFailureLogged = true;
            logger.Info($"(Discord) Discord is not running, rich presence will start when it connects");
        }
    }

    private void OnPlaybackStateChanged()
    {
        lock(presenceLock)
        {
            var state = audioPlayer.State;

            if(state.Status == PlaybackStatus.Paused)
            {
                client.SetPresence(null);
                return;
            }

            var track = state.Track?.AudioTrack;
            var recordingId = track?.Metadata.MusicBrainzRecordingId;
            bool trackChanged = !ReferenceEquals(currentTrack, track) || currentRecordingId != recordingId;

            if(trackChanged)
            {
                currentTrack = track;
                currentRecordingId = recordingId;
                currentRecording = null;
                CancelLookup();
            }

            PublishPresence();

            if(trackChanged && recordingId is Guid id)
            {
                lookupCancellation = new CancellationTokenSource();
                _ = ResolvePresenceAsync(id, lookupCancellation.Token);
            }
        }
    }

    private void OnTrackChanged(IAudioTrack track)
    {
        if(ReferenceEquals(track, audioPlayer.State.Track?.AudioTrack))
        {
            OnPlaybackStateChanged();
        }
    }

    private void OnPlaybackPositionSet(PlaybackState state, float position)
    {
        lock(presenceLock)
        {
            if(state.Status == PlaybackStatus.Playing &&
                ReferenceEquals(state, audioPlayer.State) && ReferenceEquals(state.Track?.AudioTrack, currentTrack))
            {
                PublishPresence(position);
            }
        }
    }

    private async Task ResolvePresenceAsync(Guid recordingId, CancellationToken cancellationToken)
    {
        try
        {
            var recording = await trackLookup.FindAsync(recordingId, cancellationToken).ConfigureAwait(false);
            ApplyLookup(recording, cancellationToken);
        }
        catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void ApplyLookup(MusicBrainzRecording? recording, CancellationToken cancellationToken)
    {
        lock(presenceLock)
        {
            var state = audioPlayer.State;

            if(lookupCancellation?.Token != cancellationToken ||
                !ReferenceEquals(currentTrack, state.Track?.AudioTrack))
            {
                return;
            }

            lookupCancellation.Dispose();
            lookupCancellation = null;
            currentRecording = recording;

            if(recording != null && state.Status == PlaybackStatus.Playing)
            {
                PublishPresence();
            }
        }
    }

    private void CancelLookup()
    {
        using var previous = lookupCancellation;
        lookupCancellation = null;
        previous?.Cancel();
    }

    private void PublishPresence(float? seekPosition = null)
    {
        if(currentTrack == null)
        {
            client.SetPresence(null);
            return;
        }

        var metadata = currentTrack.Metadata;
        var recording = currentRecording;
        var presence = recording == null
            ? CreatePresence(metadata.Title, metadata.JoinedArtists)
            : CreatePresence(recording.Title, string.Join(", ", recording.Artists), recording.CoverArtUrl);

        presence.Timestamps = CreateTimestamps(metadata.Duration, seekPosition ?? audioPlayer.PlaybackPosition);
        client.SetPresence(presence);
    }

    private Timestamps? CreateTimestamps(TimeSpan duration, float position)
    {
        if(duration <= TimeSpan.Zero || !float.IsFinite(position))
        {
            return null;
        }

        var start = timeProvider.GetUtcNow().UtcDateTime - duration * Math.Clamp(position, 0f, 1f);
        return new Timestamps(start, start + duration);
    }

    private static string Truncate(string text)
    {
        if(text.Length <= MaxTextLength)
        {
            return text;
        }

        int length = MaxTextLength - Ellipsis.Length;

        if(char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text.Substring(0, length) + Ellipsis;
    }
}
