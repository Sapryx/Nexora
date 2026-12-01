using Core.Integrations;
using Core.Library;
using Core.Playback;
using Core.Playlists;
using Core.Storage.Tags;
using Core.Tracks;
using Core.Tracks.Identification;
using DiscordRPC;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Tests.Shared.Logging;
using Tests.Shared.Playback;

namespace Core.Tests.Integrations;

public class DiscordRichPresenceServiceTests
{
    private static readonly TimeSpan PresenceTimeout = TimeSpan.FromSeconds(2);
    private static readonly Guid RecordingId = Guid.Parse("ee497f3e-9b2a-4ea6-ba5c-c438e4b9d682");
    private readonly Mock<IAudioPlayer> audioPlayerMock = AudioPlayerMock.Create();
    private readonly Mock<IDiscordClient> discordClientMock = new Mock<IDiscordClient>();
    private readonly Mock<IMusicBrainzTrackLookup> trackLookupMock = new Mock<IMusicBrainzTrackLookup>();

    [Fact]
    public void CreatePresence_TextWithinLimit_KeepsItAsIs()
    {
        var presence = DiscordRichPresenceService.CreatePresence("Title", "Artist");

        Assert.Equal("Title", presence.Details);
        Assert.Equal("Artist", presence.State);
        Assert.Null(presence.Assets);
    }

    [Fact]
    public void CreatePresence_TextOfExactlyLimit_KeepsItAsIs()
    {
        string text = new string('a', 128);

        var presence = DiscordRichPresenceService.CreatePresence(text, text);

        Assert.Equal(text, presence.Details);
        Assert.Equal(text, presence.State);
    }

    [Fact]
    public void CreatePresence_TextLongerThanLimit_TruncatesToLimitWithEllipsis()
    {
        string text = new string('ж', 300);

        var presence = DiscordRichPresenceService.CreatePresence(text, text);

        Assert.Equal(new string('ж', 127) + "…", presence.Details);
        Assert.Equal(new string('ж', 127) + "…", presence.State);
    }

    [Fact]
    public void CreatePresence_SurrogatePairCrossesLimit_DoesNotSplitIt()
    {
        string text = new string('a', 126) + "😀😀";

        var presence = DiscordRichPresenceService.CreatePresence(text, "Artist");

        Assert.Equal(new string('a', 126) + "…", presence.Details);
    }

    [Fact]
    public void OnConnectionFailed_CalledRepeatedly_LogsInfoOnce()
    {
        var logger = new TestLogger<DiscordRichPresenceService>();
        var service = CreateService(logger);

        service.OnConnectionFailed();
        service.OnConnectionFailed();

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.StartsWith("(Discord)", entry.Message);
    }

    [Fact]
    public void OnConnectionFailed_AfterReady_LogsAgain()
    {
        var logger = new TestLogger<DiscordRichPresenceService>();
        var service = CreateService(logger);
        service.OnConnectionFailed();
        service.OnReady("user");

        service.OnConnectionFailed();

        Assert.Equal(2, logger.Entries.Count(it => it.Message.Contains("not running")));
    }

    [Fact]
    public void OnReady_Called_LogsInfoWithUsername()
    {
        var logger = new TestLogger<DiscordRichPresenceService>();
        var service = CreateService(logger);

        service.OnReady("user");

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal("(Discord) Connected as user", entry.Message);
    }

    [Fact]
    public void UpdateStatus_TextLongerThanLimit_DoesNotThrow()
    {
        var service = CreateService(NullLogger<DiscordRichPresenceService>.Instance);
        string text = new string('a', 300);

        var exception = Record.Exception(() => service.UpdateStatus(text, text));

        Assert.Null(exception);
    }

    [Fact]
    public void StateChanged_PlayingTrack_ShowsTrackInPresence()
    {
        var service = CreateService(NullLogger<DiscordRichPresenceService>.Instance);

        ChangeState(PlaybackState.Playing(CreatePlaylistItem()));

        discordClientMock.Verify(it => it.SetPresence(
            It.Is<RichPresence?>(presence =>
                presence != null && presence.Details == "Psycho" && presence.State == "Muse" &&
                presence.Timestamps == null && presence.Assets == null)
        ));
        trackLookupMock.VerifyNoOtherCalls();
    }

    [Fact]
    public void StateChanged_Stopped_ClearsPresence()
    {
        var service = CreateService(NullLogger<DiscordRichPresenceService>.Instance);
        ChangeState(PlaybackState.Playing(CreatePlaylistItem()));

        ChangeState(PlaybackState.Stopped);

        discordClientMock.Verify(it => it.SetPresence(null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://coverartarchive.org/release/db6677f4-814b-48ed-a50a-15f73ee02167/front-1200")]
    public async Task StateChanged_PlayingWithRecordingId_SendsLocalThenEnrichedPresence(string? coverArtUrl)
    {
        var lookup = new TaskCompletionSource<MusicBrainzRecording?>();
        var published = new TaskCompletionSource<RichPresence>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = CreatePlaylistItem(recordingId: RecordingId);
        var recording = new MusicBrainzRecording()
        {
            Id = RecordingId,
            Title = "MusicBrainz Title",
            Artists = ["First Artist", "Second Artist"],
            CoverArtUrl = coverArtUrl
        };
        trackLookupMock.Setup(it => it.FindAsync(RecordingId, It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                var local = Assert.IsType<RichPresence>(Assert.Single(discordClientMock.Invocations).Arguments[0]);
                Assert.Equal("Psycho", local.Details);
                Assert.Equal("Muse", local.State);
            })
            .Returns(lookup.Task);
        discordClientMock.Setup(it => it.SetPresence(It.Is<RichPresence?>(presence =>
            presence != null && presence.Details == recording.Title)))
            .Callback<RichPresence>(presence => published.TrySetResult(presence));
        CreateService(NullLogger<DiscordRichPresenceService>.Instance);
        discordClientMock.Invocations.Clear();

        ChangeState(PlaybackState.Playing(item));

        Assert.Single(discordClientMock.Invocations);
        lookup.SetResult(recording);

        var presence = await published.Task.WaitAsync(PresenceTimeout);
        Assert.Equal("MusicBrainz Title", presence.Details);
        Assert.Equal("First Artist, Second Artist", presence.State);
        Assert.Equal(coverArtUrl, presence.Assets?.LargeImageKey);
        trackLookupMock.Verify(it => it.FindAsync(RecordingId, It.IsAny<CancellationToken>()), Times.Once);
        trackLookupMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task StateChanged_LookupFinishesWhilePaused_KeepsPresenceHiddenUntilResume()
    {
        var lookup = new TaskCompletionSource<MusicBrainzRecording?>();
        var item = CreatePlaylistItem(recordingId: RecordingId);
        var recording = new MusicBrainzRecording()
        {
            Id = RecordingId,
            Title = "Remote Title",
            Artists = ["Remote Artist"]
        };
        trackLookupMock.Setup(it => it.FindAsync(RecordingId, It.IsAny<CancellationToken>()))
            .Returns(lookup.Task);
        CreateService(NullLogger<DiscordRichPresenceService>.Instance);

        ChangeState(PlaybackState.Playing(item));
        discordClientMock.Invocations.Clear();
        ChangeState(PlaybackState.Paused(item));
        await Task.Run(() => lookup.SetResult(recording));

        discordClientMock.Verify(it => it.SetPresence(null), Times.Once);
        discordClientMock.VerifyNoOtherCalls();

        ChangeState(PlaybackState.Playing(item));

        discordClientMock.Verify(
            it => it.SetPresence(It.Is<RichPresence?>(presence =>
                presence != null && presence.Details == recording.Title)),
            Times.Once
        );
        trackLookupMock.Verify(it => it.FindAsync(RecordingId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StateChanged_LookupFinishesAfterSwitchOrStop_DiscardsOldRecording(bool stop)
    {
        var lookup = new TaskCompletionSource<MusicBrainzRecording?>();
        CancellationToken token = default;
        var item = CreatePlaylistItem(recordingId: RecordingId);
        trackLookupMock.Setup(it => it.FindAsync(RecordingId, It.IsAny<CancellationToken>()))
            .Callback<Guid, CancellationToken>((_, cancellationToken) => token = cancellationToken)
            .Returns(lookup.Task);
        var service = CreateService(NullLogger<DiscordRichPresenceService>.Instance);

        ChangeState(PlaybackState.Playing(item));
        ChangeState(stop ? PlaybackState.Stopped : PlaybackState.Playing(CreatePlaylistItem("another.opus")));
        var recording = new MusicBrainzRecording()
        {
            Id = Guid.NewGuid(),
            Title = "Old Title",
            Artists = ["Old Artist"]
        };
        await Task.Run(() => lookup.SetResult(recording));

        Assert.True(token.IsCancellationRequested);
        discordClientMock.Verify(
            it => it.SetPresence(It.Is<RichPresence?>(presence => presence != null && presence.Details == "Old Title")),
            Times.Never
        );
    }

    [Fact]
    public async Task TrackChanged_CurrentRecordingIdCleared_UsesLocalMetadata()
    {
        var writer = new TrackTagWriter(
            NullLogger<TrackTagWriter>.Instance,
            Mock.Of<IMetadataSaver>(),
            audioPlayerMock.Object
        );
        CreateService(NullLogger<DiscordRichPresenceService>.Instance, writer);
        trackLookupMock.Setup(it => it.FindAsync(RecordingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MusicBrainzRecording() { Id = RecordingId, Title = "Remote", Artists = ["Remote"] });
        var item = CreatePlaylistItem(recordingId: RecordingId);
        ChangeState(PlaybackState.Playing(item));
        discordClientMock.Invocations.Clear();

        Assert.True(await writer.EditAsync(item.AudioTrack, "Psycho", ["Muse"], ""));

        discordClientMock.Verify(it => it.SetPresence(
            It.Is<RichPresence?>(presence => presence != null && presence.Details == "Psycho")
        ));
        trackLookupMock.Verify(it => it.FindAsync(RecordingId, It.IsAny<CancellationToken>()), Times.Once);
        trackLookupMock.VerifyNoOtherCalls();
    }

    private DiscordRichPresenceService CreateService(
        ILogger<DiscordRichPresenceService> logger,
        TrackTagWriter? writer = null)
    {
        writer ??= new TrackTagWriter(
            NullLogger<TrackTagWriter>.Instance,
            Mock.Of<IMetadataSaver>(),
            audioPlayerMock.Object
        );

        return new DiscordRichPresenceService(
            audioPlayerMock.Object,
            discordClientMock.Object,
            trackLookupMock.Object,
            writer,
            TimeProvider.System,
            logger
        );
    }

    private void ChangeState(PlaybackState state)
    {
        audioPlayerMock.SetupGet(it => it.State).Returns(state);
        audioPlayerMock.Raise(it => it.StateChanged += null, state);
    }

    private static IPlaylistItem CreatePlaylistItem(string path = "psycho.opus", Guid? recordingId = null)
    {
        var metadata = new Metadata()
        {
            Title = "Psycho",
            Artists = ["Muse"],
            MusicBrainzRecordingId = recordingId
        };
        var track = new AudioTrack(path, metadata);

        return Mock.Of<IPlaylistItem>(it => it.AudioTrack == track);
    }
}
