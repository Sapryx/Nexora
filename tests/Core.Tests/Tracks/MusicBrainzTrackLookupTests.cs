using System.Net;
using Core.Tracks.Identification;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Core.Tests.Tracks;

public class MusicBrainzTrackLookupTests
{
    private const string Id = "ee497f3e-9b2a-4ea6-ba5c-c438e4b9d682";
    private const string ReleaseId = "db6677f4-814b-48ed-a50a-15f73ee02167";
    private const string SingleId = "a9c23ee3-4396-4f3a-8ccc-1264faec98dc";
    private const string AlbumId = "614a6919-f453-4d04-8e2f-30afb4a7913b";
    private const string CompilationId = "ddaa2d4d-314e-3e7c-b1d0-f6d207f5aa2f";
    private const string AudioPath = "song.opus";
    private const string Match = $$"""{"status":"ok","results":[{"score":0.99,"recordings":[{"id":"{{Id}}"}]}]}""";

    private const string CanonicalRecording = $$$"""
        {"id":"{{{Id}}}","title":"Remote Title","artist-credit":[
            {"name":"First Artist","joinphrase":" feat. ","artist":{"name":"Canonical Name"}},
            {"name":"Second Artist","joinphrase":""}
        ]}
        """;

    private const string RecordingRelease = $$$"""
        {"id":"{{{ReleaseId}}}","media":[{"tracks":[
            {"recording":{"id":"{{{SingleId}}}","title":"Another Song"}},
            {"title":"Edition Track Title","recording":{{{CanonicalRecording}}}}
        ]}]}
        """;

    private readonly Mock<IAudioFingerprintProvider> fingerprint = new Mock<IAudioFingerprintProvider>();

    public MusicBrainzTrackLookupTests()
    {
        fingerprint.Setup(it => it.CreateAsync(AudioPath, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AudioFingerprint() { DurationSeconds = 234, Value = "test-fingerprint" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FindAndFetchAsync_SameRecording_ShareOneMusicBrainzResult(bool findFirst)
    {
        int musicBrainzRequests = 0;
        using var http = new HttpClient(new LookupHandler(async request =>
        {
            if(request.Method == HttpMethod.Post)
            {
                Assert.Equal("https://api.acoustid.org/v2/lookup", request.RequestUri?.AbsoluteUri);
                Assert.Equal("app-key", Assert.Single(request.Headers.GetValues("Acoustid-App-Key")));
                Assert.Equal("user-key", Assert.Single(request.Headers.GetValues("Acoustid-User-Key")));
                Assert.NotNull(request.Content);
                Assert.Equal(
                    "duration=234&fingerprint=test-fingerprint&meta=recordingids",
                    await request.Content.ReadAsStringAsync()
                );

                return Json($$"""
                    {"status":"ok","results":[
                        {"score":0.85,"recordings":[{"id":"c51d85ac-6a32-4fea-9c0a-0a07fed4ed07"}]},
                        {"score":1.0},
                        {"score":0.99,"recordings":[{"id":"{{Id}}"}]}
                    ]}
                """);
            }

            musicBrainzRequests++;

            Assert.Equal("/ws/2/release", request.RequestUri?.AbsolutePath);
            Assert.Equal(
                $"?recording={Id}&fmt=json&inc=release-groups+recordings+artist-credits&limit=100&offset=0",
                request.RequestUri?.Query
            );
            Assert.StartsWith("Nexora", request.Headers.UserAgent.ToString());
            Assert.Equal("application/json", Assert.Single(request.Headers.Accept).MediaType);
            Assert.False(request.Headers.Contains("Acoustid-User-Key"));
            return ReleasePage(
                $$$"""
                {{{RecordingRelease}}},
                {"id":"{{{SingleId}}}","release-group":{"primary-type":"Single"},"cover-art-archive":{"front":true}}
                """,
                count: 2
            );
        }));

        var lookup = CreateLookup(http);
        var found = findFirst ? await lookup.FindAsync(Guid.Parse(Id), CancellationToken.None) : null;
        var recording = await lookup.FetchAsync(AudioPath, CancellationToken.None);
        found ??= await lookup.FindAsync(Guid.Parse(Id), CancellationToken.None);

        Assert.NotNull(recording);
        Assert.Same(recording, found);
        Assert.Equal(Guid.Parse(Id), recording.Id);
        Assert.Equal("Remote Title", recording.Title);
        Assert.Equal(["First Artist", "Second Artist"], recording.Artists);
        Assert.Equal($"https://coverartarchive.org/release/{SingleId}/front-1200", recording.CoverArtUrl);
        Assert.Equal(1, musicBrainzRequests);
    }

    [Fact]
    public async Task FindAsync_SameRecordingRequestedConcurrently_SharesOneMusicBrainzResult()
    {
        int requests = 0;
        var respond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new LookupHandler(async _ =>
        {
            requests++;
            await respond.Task;
            return ReleasePage();
        }));
        var lookup = CreateLookup(http);
        var id = Guid.Parse(Id);

        var first = lookup.FindAsync(id, CancellationToken.None);
        var second = lookup.FindAsync(id, CancellationToken.None);
        respond.SetResult();
        var result = await first;

        Assert.NotNull(result);
        Assert.Same(result, await second);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task FetchAsync_MusicBrainzRequestPending_StartsAcoustIdLookup()
    {
        var musicBrainz = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var acoustIdRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new LookupHandler(request =>
        {
            if(request.Method == HttpMethod.Post)
            {
                acoustIdRequested.SetResult();
                return Task.FromResult(Json(Match));
            }

            return musicBrainz.Task;
        }));
        var lookup = CreateLookup(http);
        var rpc = lookup.FindAsync(Guid.Parse(Id), CancellationToken.None);
        var fetch = lookup.FetchAsync(AudioPath, CancellationToken.None);

        try
        {
            await acoustIdRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(rpc.IsCompleted);
        }
        finally
        {
            musicBrainz.SetResult(ReleasePage());
        }

        Assert.Same(await rpc, await fetch);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 1)]
    [InlineData(HttpStatusCode.GatewayTimeout, 1)]
    [InlineData(HttpStatusCode.BadGateway, 2)]
    public async Task FindAsync_TemporaryMusicBrainzError_RetriesOnce(HttpStatusCode status, int failures)
    {
        int requests = 0;
        using var http = new HttpClient(new LookupHandler(_ => Task.FromResult(
            ++requests <= failures ? new HttpResponseMessage(status) : ReleasePage()
        )));

        var recording = await CreateLookup(http).FindAsync(Guid.Parse(Id), CancellationToken.None);

        Assert.Equal(failures == 1, recording != null);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData(true, true, "Official", true, SingleId)]
    [InlineData(false, true, "Official", true, AlbumId)]
    [InlineData(false, true, "Bootleg", true, CompilationId)]
    [InlineData(false, false, "Official", true, CompilationId)]
    [InlineData(false, false, "Official", false, null)]
    public async Task FindAsync_PrefersSingleThenOfficialAlbumThenOtherReleaseWithCover(
        bool singleHasCover,
        bool albumHasCover,
        string albumStatus,
        bool compilationHasCover,
        string? coverId)
    {
        string singleFront = singleHasCover ? "true" : "false";
        string albumFront = albumHasCover ? "true" : "false";
        string compilationFront = compilationHasCover ? "true" : "false";
        using var http = new HttpClient(new LookupHandler(request =>
        {
            Assert.Equal("/ws/2/release", request.RequestUri?.AbsolutePath);
            return Task.FromResult(ReleasePage(
                $$$"""
                {{{RecordingRelease}}},
                {"id":"{{{CompilationId}}}","status":"Official","date":"2026",
                 "release-group":{"primary-type":"Album","secondary-types":["Compilation"]},
                 "cover-art-archive":{"front":{{{compilationFront}}}}},
                {"id":"{{{AlbumId}}}","status":"{{{albumStatus}}}","date":"2025",
                 "release-group":{"primary-type":"Album"},"cover-art-archive":{"front":{{{albumFront}}}}},
                {"id":"{{{SingleId}}}","date":"2024",
                 "release-group":{"primary-type":"Single"},"cover-art-archive":{"front":{{{singleFront}}}}}
                """,
                count: 4
            ));
        }));

        var recording = await CreateLookup(http).FindAsync(Guid.Parse(Id), CancellationToken.None);

        Assert.NotNull(recording);
        Assert.Equal(
            coverId == null ? null : $"https://coverartarchive.org/release/{coverId}/front-1200",
            recording.CoverArtUrl
        );
    }

    [Fact]
    public async Task FindAsync_MultipleReleasePages_ConsidersCoversFromEveryPage()
    {
        int requests = 0;
        using var http = new HttpClient(new LookupHandler(request =>
        {
            Assert.Equal("/ws/2/release", request.RequestUri?.AbsolutePath);
            Assert.EndsWith($"&offset={requests}", request.RequestUri?.Query);
            requests++;
            return Task.FromResult(requests == 1
                ? ReleasePage(RecordingRelease, count: 2)
                : ReleasePage(
                    $$$"""
                    {"id":"{{{AlbumId}}}","status":"Official",
                     "release-group":{"primary-type":"Album"},"cover-art-archive":{"front":true}}
                    """,
                    count: 2
                ));
        }));

        var recording = await CreateLookup(http).FindAsync(Guid.Parse(Id), CancellationToken.None);

        Assert.NotNull(recording);
        Assert.Equal($"https://coverartarchive.org/release/{AlbumId}/front-1200", recording.CoverArtUrl);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData("""{"status":"ok","results":[{"score":1.0}]}""")]
    [InlineData($$"""{"status":"ok","results":[{"score":0.7,"recordings":[{"id":"{{Id}}"}]}]}""")]
    [InlineData("""{"status":"error"}""")]
    [InlineData("""{"status":"ok","results":[]}""")]
    public async Task FetchAsync_NoLinkedRecording_DoesNotRequestMusicBrainz(string result)
    {
        int requests = 0;
        using var http = new HttpClient(new LookupHandler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            requests++;
            return Task.FromResult(Json(result));
        }));

        var lookup = CreateLookup(http);
        Assert.Null(await lookup.FetchAsync(AudioPath, CancellationToken.None));
        Assert.Null(await lookup.FetchAsync(AudioPath, CancellationToken.None));
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.OK, """{"title":"Incomplete Recording"}""")]
    public async Task FetchAsync_UnavailableRecording_ReturnsNoPartialMetadata(HttpStatusCode status, string body)
    {
        using var http = new HttpClient(new LookupHandler(request => Task.FromResult(
            request.Method == HttpMethod.Post ? Json(Match) : new HttpResponseMessage(status)
            {
                Content = new StringContent(body)
            }
        )));

        Assert.Null(await CreateLookup(http).FetchAsync(AudioPath, CancellationToken.None));
    }

    [Fact]
    public async Task FindAsync_RecordingWithoutReleases_ReturnsMetadataWithoutCover()
    {
        using var http = new HttpClient(new LookupHandler(request => Task.FromResult(
            request.RequestUri?.AbsolutePath switch
            {
                $"/ws/2/recording/{Id}" => Json(CanonicalRecording),
                "/ws/2/release" => ReleasePage("", count: 0),
                _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
            }
        )));

        var recording = await CreateLookup(http, appKey: null).FindAsync(Guid.Parse(Id), CancellationToken.None);

        Assert.NotNull(recording);
        Assert.Equal(Guid.Parse(Id), recording.Id);
        Assert.Equal("Remote Title", recording.Title);
        Assert.Null(recording.CoverArtUrl);
        fingerprint.VerifyNoOtherCalls();
    }

    private MusicBrainzTrackLookup CreateLookup(HttpClient http, string? appKey = "app-key")
    {
        long timestamp = 0;
        var clock = new Mock<TimeProvider>() { CallBase = true };
        clock.Setup(it => it.GetTimestamp())
            .Returns(() => Interlocked.Add(ref timestamp, TimeProvider.System.TimestampFrequency));

        return new MusicBrainzTrackLookup(
            NullLogger<MusicBrainzTrackLookup>.Instance,
            fingerprint.Object,
            http,
            clock.Object,
            appKey,
            "user-key"
        );
    }

    private static HttpResponseMessage Json(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    private static HttpResponseMessage ReleasePage(string releases = RecordingRelease, int count = 1)
    {
        return Json($$$"""{"release-count":{{{count}}},"releases":[{{{releases}}}]}""");
    }

    private sealed class LookupHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> send;

        public LookupHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send)
        {
            this.send = send;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return send(request);
        }
    }
}
