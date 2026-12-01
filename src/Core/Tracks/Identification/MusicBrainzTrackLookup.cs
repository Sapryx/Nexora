using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Core.Collections;
using Core.Logging;
using Microsoft.Extensions.Logging;

namespace Core.Tracks.Identification;

public class MusicBrainzTrackLookup : IMusicBrainzTrackLookup
{
    private const double MinimumMatchScore = 0.8;
    private const int CacheCapacity = 128;
    private const string UserAgent = "Nexora (+https://github.com/Sapryx/Nexora)";
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RequestInterval = TimeSpan.FromSeconds(1);
    private readonly ILogger<MusicBrainzTrackLookup> logger;
    private readonly IAudioFingerprintProvider fingerprintProvider;
    private readonly HttpClient httpClient;
    private readonly TimeProvider timeProvider;
    private readonly string? appKey;
    private readonly string? userKey;
    private readonly RequestTiming musicBrainzRequests = new RequestTiming();
    private readonly RequestTiming acoustIdRequests = new RequestTiming();
    private readonly SemaphoreSlim recordingGate = new SemaphoreSlim(1, 1);

    private readonly LruCache<Guid, MusicBrainzRecording> recordingCache =
        new LruCache<Guid, MusicBrainzRecording>(CacheCapacity, _ => 1);

    public MusicBrainzTrackLookup(
        ILogger<MusicBrainzTrackLookup> logger,
        IAudioFingerprintProvider fingerprintProvider,
        HttpClient httpClient,
        TimeProvider timeProvider,
        string? appKey,
        string? userKey)
    {
        this.logger = logger;
        this.fingerprintProvider = fingerprintProvider;
        this.httpClient = httpClient;
        this.timeProvider = timeProvider;
        this.appKey = appKey;
        this.userKey = userKey;

        if(string.IsNullOrWhiteSpace(appKey))
        {
            logger.Info($"AcoustID lookup is disabled because the application key is missing");
        }
    }

    public Task<MusicBrainzRecording?> FindAsync(Guid recordingId, CancellationToken cancellationToken)
    {
        return LookupAsync(token => ReadRecordingAsync(recordingId, token), cancellationToken);
    }

    public Task<MusicBrainzRecording?> FetchAsync(string audioPath, CancellationToken cancellationToken)
    {
        return string.IsNullOrWhiteSpace(appKey)
            ? Task.FromResult<MusicBrainzRecording?>(null)
            : LookupAsync(token => FetchRecordingAsync(audioPath, token), cancellationToken);
    }

    private async Task<MusicBrainzRecording?> LookupAsync(
        Func<CancellationToken, Task<MusicBrainzRecording?>> lookup,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LookupTimeout);

        try
        {
            var recording = await lookup(timeout.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return recording;
        }
        catch(OperationCanceledException) when(!cancellationToken.IsCancellationRequested)
        {
            logger.Debug($"Track metadata lookup timed out");
            return null;
        }
        catch(Exception ex) when(ex is HttpRequestException or IOException or Win32Exception or JsonException
            or FormatException)
        {
            logger.Debug($"Track metadata lookup failed: {ex.GetType().Name}");
            return null;
        }
    }

    private async Task<MusicBrainzRecording?> FetchRecordingAsync(string audioPath, CancellationToken cancellationToken)
    {
        var fingerprint = await fingerprintProvider.CreateAsync(audioPath, cancellationToken).ConfigureAwait(false);

        if(fingerprint == null)
        {
            return null;
        }

        var id = await FindRecordingIdAsync(fingerprint, cancellationToken).ConfigureAwait(false);
        return id == null
            ? null
            : await ReadRecordingAsync(id.Value, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Guid?> FindRecordingIdAsync(
        AudioFingerprint fingerprint,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.acoustid.org/v2/lookup");
        request.Headers.Add("Acoustid-App-Key", appKey);

        if(!string.IsNullOrWhiteSpace(userKey))
        {
            request.Headers.Add("Acoustid-User-Key", userKey);
        }

        request.Content = new FormUrlEncodedContent(new Dictionary<string, string?>
        {
            ["duration"] = fingerprint.DurationSeconds.ToString(CultureInfo.InvariantCulture),
            ["fingerprint"] = fingerprint.Value,
            ["meta"] = "recordingids"
        });
        var response = await ReadResponseAsync(
            request,
            TrackIdentificationJsonContext.Default.AcoustIdLookupResponse,
            cancellationToken
        ).ConfigureAwait(false);

        if(response?.Status != "ok")
        {
            return null;
        }

        return (response.Results ?? [])
            .OfType<AcoustIdMatch>()
            .Where(it => it.Score >= MinimumMatchScore)
            .OrderByDescending(it => it.Score)
            .SelectMany(it => it.Recordings ?? [])
            .OfType<AcoustIdRecording>()
            .Where(it => it.Id != Guid.Empty)
            .Select(it => (Guid?)it.Id)
            .FirstOrDefault();
    }

    private async Task<MusicBrainzRecording?> ReadRecordingAsync(Guid id, CancellationToken cancellationToken)
    {
        if(recordingCache.TryGet(id, out var cached))
        {
            return cached;
        }

        await recordingGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return recordingCache.TryGet(id, out cached)
                ? cached
                : await FetchRecordingByIdAsync(id, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            recordingGate.Release();
        }
    }

    private async Task<MusicBrainzRecording?> FetchRecordingByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var releases = await ReadReleasesAsync(id, cancellationToken).ConfigureAwait(false);

        if(releases == null)
        {
            return null;
        }

        var recording = releases
            .SelectMany(it => it?.Media ?? [])
            .SelectMany(it => it?.Tracks ?? [])
            .Select(it => it?.Recording)
            .FirstOrDefault(it => it?.Id == id);
        recording ??= await ReadMusicBrainzResponseAsync(
            $"https://musicbrainz.org/ws/2/recording/{id}?fmt=json&inc=artist-credits",
            TrackIdentificationJsonContext.Default.MusicBrainzRecordingResponse,
            cancellationToken
        ).ConfigureAwait(false);

        if(recording == null || recording.Id != id || string.IsNullOrWhiteSpace(recording.Title))
        {
            return null;
        }

        var artists = (recording.Artists ?? [])
            .Select(it => it?.Name?.Trim())
            .OfType<string>()
            .Where(it => it.Length > 0)
            .ToList();

        if(artists.Count == 0)
        {
            return null;
        }

        var result = new MusicBrainzRecording()
        {
            Id = recording.Id,
            Title = recording.Title,
            Artists = artists,
            CoverArtUrl = SelectCoverArt(releases, recording.Title)
        };

        if(!cancellationToken.IsCancellationRequested)
        {
            recordingCache.Set(id, result);
        }

        return result;
    }

    private async Task<MusicBrainzRelease?[]?> ReadReleasesAsync(Guid recordingId, CancellationToken cancellationToken)
    {
        var releases = new List<MusicBrainzRelease?>();
        int offset = 0;

        while(true)
        {
            var response = await ReadMusicBrainzResponseAsync(
                $"https://musicbrainz.org/ws/2/release?recording={recordingId}&fmt=json" +
                $"&inc=release-groups+recordings+artist-credits&limit=100&offset={offset}",
                TrackIdentificationJsonContext.Default.MusicBrainzReleasesResponse,
                cancellationToken
            ).ConfigureAwait(false);

            if(response?.Releases is not { } page)
            {
                return null;
            }

            releases.AddRange(page);
            offset += page.Length;

            if(offset >= response.ReleaseCount)
            {
                return releases.ToArray();
            }

            if(page.Length == 0)
            {
                return null;
            }
        }
    }

    private static string? SelectCoverArt(MusicBrainzRelease?[] releases, string recordingTitle)
    {
        string title = recordingTitle.Trim();
        var release = releases
            .OfType<MusicBrainzRelease>()
            .Where(it => it.Id != Guid.Empty && it.CoverArt?.Front == true)
            .OrderBy(GetCoverPriority)
            .ThenByDescending(it => string.Equals(it.Title?.Trim(), title, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(
                it => it.ReleaseGroup?.FirstReleaseDate is { Length: > 0 } date ? date : it.Date,
                StringComparer.Ordinal
            )
            .ThenByDescending(it => it.Date, StringComparer.Ordinal)
            .ThenByDescending(it => it.Status == "Official")
            .ThenBy(it => it.Id)
            .FirstOrDefault();
        return release == null ? null : $"https://coverartarchive.org/release/{release.Id}/front-1200";
    }

    private static int GetCoverPriority(MusicBrainzRelease release)
    {
        if(release.ReleaseGroup?.PrimaryType == "Single")
        {
            return 0;
        }

        return release.Status == "Official" && release.ReleaseGroup?.PrimaryType == "Album" &&
            release.ReleaseGroup.SecondaryTypes?.Contains("Compilation") != true
            ? 1
            : 2;
    }

    private async Task<T?> ReadMusicBrainzResponseAsync<T>(
        string url,
        JsonTypeInfo<T> jsonType,
        CancellationToken cancellationToken) where T : class
    {
        for(int attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            request.Headers.Accept.ParseAdd("application/json");

            try
            {
                return await ReadResponseAsync(request, jsonType, cancellationToken).ConfigureAwait(false);
            }
            catch(HttpRequestException ex) when(attempt == 0 && ex.StatusCode is
                HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            {
                logger.Debug($"MusicBrainz returned HTTP {(int?)ex.StatusCode}, retrying the request");
            }
        }
    }

    private async Task<T?> ReadResponseAsync<T>(
        HttpRequestMessage request,
        JsonTypeInfo<T> jsonType,
        CancellationToken cancellationToken) where T : class
    {
        string? host = request.RequestUri?.Host;
        var timing = host == "musicbrainz.org" ? musicBrainzRequests : acoustIdRequests;
        await timing.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if(timing.LastRequest is long previous)
            {
                var delay = RequestInterval - timeProvider.GetElapsedTime(previous);

                if(delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(false);
                }
            }

            timing.LastRequest = timeProvider.GetTimestamp();
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            timing.LastRequest = timeProvider.GetTimestamp();

            if(response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if(!response.IsSuccessStatusCode)
            {
                logger.Debug($"{host} returned HTTP {(int)response.StatusCode}");
                response.EnsureSuccessStatusCode();
            }

            using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            return await JsonSerializer.DeserializeAsync(content, jsonType, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            timing.Gate.Release();
        }
    }

    private sealed class RequestTiming
    {
        public SemaphoreSlim Gate { get; } = new SemaphoreSlim(1, 1);
        public long? LastRequest { get; set; }
    }
}
