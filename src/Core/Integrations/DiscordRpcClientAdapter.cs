using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Logging;
using DiscordRPC;
using DiscordRPC.IO;
using Microsoft.Extensions.Logging;

namespace Core.Integrations;

public sealed class DiscordRpcClientAdapter : IDiscordClient
{
    private const string AppId = "1494383204252258484";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);
    private readonly INamedPipeClient pipe;
    private readonly ILogger<DiscordRpcLogger> logger;
    private readonly Lock presenceLock = new Lock();
    private readonly CancellationTokenSource shutdown = new CancellationTokenSource();
    private Task? worker;
    private RichPresence? latestPresence;
    private long version;
    private long sentVersion;
    private long nonce;
    private string? awaitingNonce;
    private long requestStarted;
    private bool ready;
    private bool isDisposed;

    public event Action<string>? Ready;
    public event Action? ConnectionFailed;
    public event Action<int, string>? Error;

    public DiscordRpcClientAdapter(INamedPipeClient pipe, ILogger<DiscordRpcLogger> logger)
    {
        this.pipe = pipe;
        this.logger = logger;
        pipe.Logger = new DiscordRpcLogger(logger);
    }

    public void Initialize()
    {
        lock(presenceLock)
        {
            if(!isDisposed)
            {
                worker ??= Task.Run(() => RunAsync(shutdown.Token));
            }
        }
    }

    public void SetPresence(RichPresence? presence)
    {
        lock(presenceLock)
        {
            latestPresence = presence?.Clone();
            version++;
        }
    }

    public void Dispose()
    {
        lock(presenceLock)
        {
            if(isDisposed)
            {
                return;
            }

            isDisposed = true;
        }

        shutdown.Cancel();

        try
        {
            worker?.GetAwaiter().GetResult();
        }
        catch(OperationCanceledException) when(shutdown.IsCancellationRequested)
        {
        }
        finally
        {
            pipe.Dispose();
            shutdown.Dispose();
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while(!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if(pipe.Connect(-1))
                {
                    await RunSessionAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    ConnectionFailed?.Invoke();
                }
            }
            catch(Exception exception) when(exception is IOException or JsonException)
            {
                logger.Warn($"(Discord) IPC connection failed: {exception.Message}");
            }
            finally
            {
                pipe.Close();
            }

            await Task.Delay(ReconnectDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RunSessionAsync(CancellationToken cancellationToken)
    {
        ready = false;
        sentVersion = 0;
        awaitingNonce = null;
        requestStarted = Stopwatch.GetTimestamp();
        var handshake = new PipeFrame()
        {
            Opcode = Opcode.Handshake,
            Message = $$"""{"v":1,"client_id":"{{AppId}}"}"""
        };

        if(!pipe.WriteFrame(handshake))
        {
            return;
        }

        try
        {
            while(pipe.IsConnected && !cancellationToken.IsCancellationRequested)
            {
                if(!ProcessIncoming() || !SendPending() || HasTimedOut())
                {
                    return;
                }

                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if(ready && cancellationToken.IsCancellationRequested && pipe.IsConnected)
            {
                WriteActivity(null);
            }
        }
    }

    private bool ProcessIncoming()
    {
        if(!pipe.ReadFrame(out var frame))
        {
            return true;
        }

        switch(frame.Opcode)
        {
            case Opcode.Close:
                return false;
            case Opcode.Ping:
                frame.Opcode = Opcode.Pong;
                return pipe.WriteFrame(frame);
            case Opcode.Frame:
                using(var message = JsonDocument.Parse(frame.Data))
                {
                    ProcessMessage(message.RootElement);
                }

                break;
        }

        return true;
    }

    private void ProcessMessage(JsonElement message)
    {
        string? command = ReadString(message, "cmd");
        string? eventName = ReadString(message, "evt");

        if(command == "SET_ACTIVITY" && awaitingNonce != null && ReadString(message, "nonce") == awaitingNonce)
        {
            awaitingNonce = null;
        }

        if(eventName == "READY" && command == "DISPATCH")
        {
            ready = true;
            Ready?.Invoke(ReadString(ReadProperty(ReadProperty(message, "data"), "user"), "username") ?? "");
        }
        else if(eventName == "ERROR")
        {
            var data = ReadProperty(message, "data");
            var code = ReadProperty(data, "code");
            int errorCode = code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out int value) ? value : 0;
            Error?.Invoke(errorCode, ReadString(data, "message") ?? "");
        }
    }

    private bool SendPending()
    {
        if(!ready || awaitingNonce != null)
        {
            return true;
        }

        RichPresence? presence;

        lock(presenceLock)
        {
            if(sentVersion == version)
            {
                return true;
            }

            sentVersion = version;
            presence = latestPresence;
        }

        return WriteActivity(presence);
    }

    private bool WriteActivity(RichPresence? presence)
    {
        var frame = new PipeFrame() { Opcode = Opcode.Frame };
        frame.SetObject(presence);
        var activity = JsonNode.Parse(frame.Data)?.AsObject();

        if(activity != null)
        {
            activity["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        string id = (++nonce).ToString(CultureInfo.InvariantCulture);
        string activityJson = activity?.ToJsonString() ?? "null";
        frame.Message = FormattableString.Invariant(
            $$"""
            {"cmd":"SET_ACTIVITY","nonce":"{{id}}",
             "args":{"pid":{{Environment.ProcessId}},"activity":{{activityJson}} } }
            """
        );
        awaitingNonce = id;
        requestStarted = Stopwatch.GetTimestamp();
        return pipe.WriteFrame(frame);
    }

    private bool HasTimedOut()
    {
        return (!ready || awaitingNonce != null) && Stopwatch.GetElapsedTime(requestStarted) >= ReplyTimeout;
    }

    private static string? ReadString(JsonElement parent, string name)
    {
        var value = ReadProperty(parent, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static JsonElement ReadProperty(JsonElement parent, string name)
    {
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;
    }
}
