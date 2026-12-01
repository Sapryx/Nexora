using Core.Integrations;
using Core.Logging;
using DiscordRPC;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.Shared.Integrations;

namespace Core.Tests.Integrations;

[Trait("Category", "Slow")]
[Trait("Covers", "src/Core/Integrations/DiscordRpcClientAdapter.cs")]
[Trait("Covers", "tests/Tests.Shared/Integrations")]
public sealed class DiscordRpcClientAdapterTests : IDisposable
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(15);
    private readonly FakeDiscordPipe pipe = new FakeDiscordPipe();
    private readonly DiscordRpcClientAdapter adapter;

    public DiscordRpcClientAdapterTests()
    {
        adapter = new DiscordRpcClientAdapter(pipe, NullLogger<DiscordRpcLogger>.Instance);
    }

    [Fact]
    public async Task Initialize_DiscordRunning_RaisesReadyWithUsername()
    {
        TaskCompletionSource<string> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.Ready += username => ready.TrySetResult(username);
        pipe.Start();

        adapter.Initialize();

        Assert.Equal("user", await ready.Task.WaitAsync(EventTimeout));
    }

    [Fact]
    public async Task Initialize_DiscordClosed_RaisesConnectionFailed()
    {
        TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.ConnectionFailed += () => failed.TrySetResult();

        adapter.Initialize();

        await failed.Task.WaitAsync(EventTimeout);
    }

    [Fact]
    public async Task Error_SentByDiscord_RaisesErrorWithCodeAndMessage()
    {
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<string> error = new(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.Ready += _ => ready.TrySetResult();
        adapter.Error += (code, message) => error.TrySetResult($"{code} {message}");
        pipe.Start();
        adapter.Initialize();
        await ready.Task.WaitAsync(EventTimeout);

        pipe.SendError(4000, "Bad activity");

        Assert.Equal("4000 Bad activity", await error.Task.WaitAsync(EventTimeout));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://coverartarchive.org/release/db6677f4-814b-48ed-a50a-15f73ee02167/front-1200")]
    public void SetPresence_DiscordRunning_ShowsPresence(string? coverArtUrl)
    {
        pipe.Start();
        adapter.Initialize();

        adapter.SetPresence(DiscordRichPresenceService.CreatePresence("Psycho", "Muse", coverArtUrl));

        pipe.WaitUntil(() => pipe.Activity != null);
        Assert.Equal("Psycho", pipe.Activity?.Details);
        Assert.Equal("Muse", pipe.Activity?.State);
        Assert.Equal(coverArtUrl, pipe.Activity?.LargeImage);
    }

    [Fact]
    public void SetPresence_ReplyPending_SendsOnlyLatestTrackAndSeekAfterReply()
    {
        const string cover = "https://coverartarchive.org/release/db6677f4-814b-48ed-a50a-15f73ee02167/front-1200";
        pipe.Start();
        pipe.HoldActivityReply("Psycho");
        adapter.Initialize();
        adapter.SetPresence(DiscordRichPresenceService.CreatePresence("Psycho", "Muse", cover));
        pipe.WaitUntil(() => pipe.Activity?.LargeImage == cover);
        long firstPublished = Assert.IsType<long>(pipe.Activity?.CreatedAtUnixMilliseconds);

        adapter.SetPresence(DiscordRichPresenceService.CreatePresence("Uprising", "Muse"));
        var latest = DiscordRichPresenceService.CreatePresence("Uprising", "Muse");
        latest.Timestamps = new Timestamps(DateTime.UnixEpoch.AddSeconds(5), DateTime.UnixEpoch.AddMinutes(3));
        adapter.SetPresence(latest);
        int reads = pipe.ReadCount;
        pipe.WaitUntil(() => pipe.ReadCount >= reads + 2);
        Assert.Equal("Psycho", pipe.Activity?.Details);

        pipe.ReleaseActivityReply();

        Assert.True(SpinWait.SpinUntil(() => pipe.Activity?.Details == "Uprising", TimeSpan.FromMilliseconds(500)));
        Assert.True(pipe.Activity?.CreatedAtUnixMilliseconds > firstPublished);
        Assert.Equal(5000, pipe.Activity?.StartUnixMilliseconds);
    }

    [Fact]
    public void Reconnect_PresenceSet_ShowsPresenceAgain()
    {
        pipe.Start();
        adapter.Initialize();
        adapter.SetPresence(new RichPresence() { Details = "Psycho", State = "Muse" });
        pipe.WaitUntil(() => pipe.Activity != null);

        pipe.Reload();

        pipe.WaitUntil(() => pipe.ReceivedActivity);
        Assert.Equal("Psycho", pipe.Activity?.Details);
    }

    public void Dispose()
    {
        adapter.Dispose();
    }
}
