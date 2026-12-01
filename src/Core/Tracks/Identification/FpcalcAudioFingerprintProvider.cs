using System.Diagnostics;
using System.Text.Json;

namespace Core.Tracks.Identification;

public class FpcalcAudioFingerprintProvider : IAudioFingerprintProvider
{
    private const int PartialFingerprintExitCode = 3;

    public Task<AudioFingerprint?> CreateAsync(string audioPath, CancellationToken cancellationToken)
    {
        return Task.Run(() => RunFpcalcAsync(audioPath, cancellationToken), cancellationToken);
    }

    private static async Task<AudioFingerprint?> RunFpcalcAsync(string audioPath, CancellationToken cancellationToken)
    {
        if(!File.Exists(audioPath))
        {
            return null;
        }

        var startInfo = new ProcessStartInfo("fpcalc")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-json", Path.GetFullPath(audioPath) }
        };
        using var process = Process.Start(startInfo);

        if(process == null)
        {
            return null;
        }

        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Stop(process);
            await Task.WhenAll(output, errors).ConfigureAwait(false);
        }

        string json = await output.ConfigureAwait(false);

        return process.ExitCode is 0 or PartialFingerprintExitCode ? ParseFingerprint(json) : null;
    }

    private static void Stop(Process process)
    {
        try
        {
            if(!process.HasExited)
            {
                process.Kill();
            }
        }
        catch(InvalidOperationException) when(process.HasExited)
        {
        }
    }

    private static AudioFingerprint? ParseFingerprint(string json)
    {
        var result = JsonSerializer.Deserialize(json, TrackIdentificationJsonContext.Default.FpcalcResult);

        if(result == null || string.IsNullOrWhiteSpace(result.Fingerprint) ||
            result.Duration < 1 || result.Duration > int.MaxValue)
        {
            return null;
        }

        return new AudioFingerprint()
        {
            DurationSeconds = (int)result.Duration,
            Value = result.Fingerprint
        };
    }
}
