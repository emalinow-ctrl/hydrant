using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hydrant.Core;

public sealed class MountSummaryDto
{
    public string SyncRoot { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Policy { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
    public bool LazyTree { get; set; }
    public bool ValidateData { get; set; }
    public long RequestedBytes { get; set; }
    public long TransferredBytes { get; set; }
    public long CancelledBytesSkipped { get; set; }
    public long Failures { get; set; }
    public long CacheHits { get; set; }
    public long CacheMisses { get; set; }
    public long QuotaEvictions { get; set; }
    public long ValidatedChunks { get; set; }
    public string? DriveLetter { get; set; }
    public string? IconPath { get; set; }
    public string? Label { get; set; }
}

public sealed class DaemonStatusDto
{
    public string Version { get; set; } = "0.10.0";
    public long UptimeSeconds { get; set; }
    public int ActiveMountCount { get; set; }
    public List<MountSummaryDto> Mounts { get; set; } = [];
}

public sealed class ControlRequestDto
{
    public string Action { get; set; } = "status";
    public string[] Args { get; set; } = [];
    public string? SyncRoot { get; set; }
    public bool Unregister { get; set; }
}

public sealed class ControlActionDto
{
    public bool Ok { get; set; }
    public string Action { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class ConflictDto
{
    public string Id { get; set; } = string.Empty;
    public string DetectedUtc { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string? CopyPath { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;

    public static ConflictDto From(ConflictEntry e) => new()
    {
        Id = e.Id,
        DetectedUtc = new DateTime(e.DetectedUtcTicks, DateTimeKind.Utc).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        Path = e.Path,
        CopyPath = e.CopyPath,
        Reason = e.Reason,
        State = e.State,
    };
}

public sealed class ConflictListDto
{
    public bool Ok { get; set; } = true;
    public string Message { get; set; } = string.Empty;
    public List<ConflictDto> Conflicts { get; set; } = [];
}

/// <summary>One line of the <c>subscribe</c> stream.</summary>
public sealed class SyncEventDto
{
    public string Kind { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string? OtherPath { get; set; }
    public long Bytes { get; set; }
    public string? Detail { get; set; }
    public string TimeUtc { get; set; } = string.Empty;

    public static SyncEventDto From(in SyncEvent e, DateTime utc) => new()
    {
        Kind = e.Kind.ToString().ToLowerInvariant(),
        Path = e.Path,
        OtherPath = e.OtherPath,
        Bytes = e.Bytes,
        Detail = e.Detail,
        TimeUtc = utc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
    };
}

public sealed class MountEntryConfigDto
{
    public string Command { get; set; } = "mount";
    public string[] Args { get; set; } = [];
}

public sealed class MountConfigFileDto
{
    public List<MountEntryConfigDto> Mounts { get; set; } = [];
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MountSummaryDto))]
[JsonSerializable(typeof(DaemonStatusDto))]
[JsonSerializable(typeof(ControlRequestDto))]
[JsonSerializable(typeof(ControlActionDto))]
[JsonSerializable(typeof(MountEntryConfigDto))]
[JsonSerializable(typeof(MountConfigFileDto))]
[JsonSerializable(typeof(HopStatDto))]
[JsonSerializable(typeof(ConflictDto))]
[JsonSerializable(typeof(ConflictListDto))]
[JsonSerializable(typeof(SyncEventDto))]
[JsonSerializable(typeof(TimingReportDto))]
public sealed partial class ControlPlaneJsonContext : JsonSerializerContext
{
}

public interface IControlPlaneHandler
{
    DaemonStatusDto GetStatus();
    ControlActionDto AddMount(string[] commandAndArgs);
    ControlActionDto RemoveMount(string syncRoot, bool unregister);
    ControlActionDto DehydrateAll();
    ControlActionDto RequestStop();
    TimingReportDto GetTiming() => new() { Enabled = false };

    ConflictListDto ListConflicts() => new() { Ok = false, Message = "No sync is running here." };

    ControlActionDto ResolveConflict(string id, string choice)
        => new() { Ok = false, Action = "conflict-resolve", Message = "No sync is running here." };

    /// <summary>Starts sending sync events to <paramref name="onEvent"/> until the result is disposed; null when there is no sync.</summary>
    IDisposable? SubscribeSyncEvents(Action<SyncEvent> onEvent) => null;
}

/// <summary>
/// Named-pipe IPC control plane (<c>\\.\pipe\hydrant-ctl</c> on Windows, Unix domain socket backed on Linux)
/// enabling <c>hydrant mounts</c>, <c>hydrant mount-add</c>, <c>hydrant mount-remove</c>, and <c>hydrant ctl</c>
/// to manage a running multi-mount daemon or Windows Service with zero TCP/HTTP attack surface.
/// </summary>
public sealed class ControlPlaneServer : IDisposable
{
    public const string DefaultPipeName = "hydrant-ctl";

    /// <summary>Largest request line the server reads. Every real command is far smaller.</summary>
    public const int MaxRequestBytes = 64 * 1024;

    /// <summary>How long a connected client has to send its whole request line.</summary>
    public static readonly TimeSpan RequestReadTimeout = TimeSpan.FromSeconds(5);

    private readonly string _pipeName;
    private readonly IControlPlaneHandler _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private int _disposed;
    private int _subscribers;

    /// <summary>Most event streams served at once, so streams can never use up every pipe instance.</summary>
    public const int MaxSubscribers = 2;

    public ControlPlaneServer(IControlPlaneHandler handler, string pipeName = DefaultPipeName)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _handler = handler;
        _pipeName = pipeName;
        _loop = Task.Run(() => ServeLoopAsync(_cts.Token));
    }

    private NamedPipeServerStream CreateServerInstance() => new(
        _pipeName,
        PipeDirection.InOut,
        maxNumberOfServerInstances: 4,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task ServeLoopAsync(CancellationToken ct)
    {
        // Always have the next instance listening before the current one is disposed. On Linux
        // and macOS a named pipe is a Unix socket, and disposing the last server instance closes
        // the listener: a client that connected in that gap got "Connection reset by peer"
        // (seen in CI as an intermittent ControlPlaneTests failure). On Windows it also removes
        // the short window where the pipe name doesn't exist.
        NamedPipeServerStream? next = null;
        try
        {
            next = CreateServerInstance();
            while (!ct.IsCancellationRequested)
            {
                if (next is null)
                {
                    break;
                }
                NamedPipeServerStream server = next;
                next = null;
                try
                {
                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    next = CreateServerInstance();

                    string responseJson;
                    using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        // One client at a time is served, so a client that never finishes its line must not hold the pipe.
                        readTimeout.CancelAfter(RequestReadTimeout);
                        BoundedLine request = await ReadBoundedLineAsync(server, MaxRequestBytes, readTimeout.Token).ConfigureAwait(false);
                        if (!request.TooLong && IsSubscribe(request.Line))
                        {
                            if (TryStartStream(server, ct))
                            {
                                server = null!; // the stream task owns it now
                                continue;
                            }
                            responseJson = JsonSerializer.Serialize(
                                new ControlActionDto { Ok = false, Action = "subscribe", Message = "No sync is running here, or too many streams are open." },
                                ControlPlaneJsonContext.Default.ControlActionDto);
                        }
                        else
                        {
                            responseJson = request.TooLong
                                ? JsonSerializer.Serialize(
                                    new ControlActionDto { Ok = false, Action = string.Empty, Message = $"IPC request is larger than {MaxRequestBytes} bytes." },
                                    ControlPlaneJsonContext.Default.ControlActionDto)
                                : DispatchLine(request.Line);
                        }
                    }
                    byte[] respBytes = Encoding.UTF8.GetBytes(responseJson + "\n");
                    await server.WriteAsync(respBytes, ct).ConfigureAwait(false);
                    await server.FlushAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Keep pipe server resilient against abrupt client disconnects.
                }
                finally
                {
                    if (server is not null)
                    {
                        await server.DisposeAsync().ConfigureAwait(false);
                    }
                }

                while (next is null && !ct.IsCancellationRequested)
                {
                    try
                    {
                        next = CreateServerInstance();
                    }
                    catch (IOException)
                    {
                        await Task.Delay(50, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            if (next is not null)
            {
                await next.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static bool IsSubscribe(string? line)
    {
        string t = (line ?? string.Empty).Trim();
        if (t.Equals("subscribe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!t.StartsWith('{'))
        {
            return false;
        }
        try
        {
            return JsonSerializer.Deserialize(t, ControlPlaneJsonContext.Default.ControlRequestDto)?.Action
                .Trim().Equals("subscribe", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Streams one JSON line per sync event until the client goes away. Events queue in a bounded channel, so a slow
    // reader drops the oldest lines instead of slowing sync down.
    private bool TryStartStream(NamedPipeServerStream server, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _subscribers) > MaxSubscribers)
        {
            Interlocked.Decrement(ref _subscribers);
            return false;
        }
        var queue = System.Threading.Channels.Channel.CreateBounded<SyncEventDto>(
            new System.Threading.Channels.BoundedChannelOptions(1024) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest, SingleReader = true });
        IDisposable? subscription = _handler.SubscribeSyncEvents(e => queue.Writer.TryWrite(SyncEventDto.From(e, DateTime.UtcNow)));
        if (subscription is null)
        {
            Interlocked.Decrement(ref _subscribers);
            return false;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                byte[] hello = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                    new ControlActionDto { Ok = true, Action = "subscribe", Message = "Streaming sync events." },
                    ControlPlaneJsonContext.Default.ControlActionDto) + "\n");
                await server.WriteAsync(hello, ct).ConfigureAwait(false);
                await server.FlushAsync(ct).ConfigureAwait(false);
                await foreach (SyncEventDto e in queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    byte[] line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(e, ControlPlaneJsonContext.Default.SyncEventDto) + "\n");
                    await server.WriteAsync(line, ct).ConfigureAwait(false);
                    await server.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // The client disconnected or the server is stopping.
            }
            finally
            {
                subscription.Dispose();
                queue.Writer.TryComplete();
                await server.DisposeAsync().ConfigureAwait(false);
                Interlocked.Decrement(ref _subscribers);
            }
        }, CancellationToken.None);
        return true;
    }

    /// <summary>A request line read with a size cap. <see cref="Line"/> is null when the client closed before sending anything.</summary>
    public readonly record struct BoundedLine(string? Line, bool TooLong);

    /// <summary>
    /// Reads UTF-8 bytes up to the first newline, stopping once <paramref name="maxBytes"/> have arrived without one,
    /// so a hostile client cannot make the server buffer an unbounded line.
    /// </summary>
    public static async Task<BoundedLine> ReadBoundedLineAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        byte[] buffer = new byte[Math.Min(maxBytes + 1, 4096)];
        using var collected = new MemoryStream();
        while (true)
        {
            int n = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                return collected.Length == 0
                    ? new BoundedLine(null, false)
                    : new BoundedLine(Encoding.UTF8.GetString(collected.GetBuffer(), 0, (int)collected.Length), false);
            }
            int nl = Array.IndexOf(buffer, (byte)'\n', 0, n);
            int take = nl >= 0 ? nl : n;
            if (collected.Length + take > maxBytes)
            {
                return new BoundedLine(null, true);
            }
            collected.Write(buffer, 0, take);
            if (nl >= 0)
            {
                int len = (int)collected.Length;
                byte[] raw = collected.GetBuffer();
                if (len > 0 && raw[len - 1] == (byte)'\r')
                {
                    len--;
                }
                return new BoundedLine(Encoding.UTF8.GetString(raw, 0, len), false);
            }
        }
    }

    public string DispatchLine(string? rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return JsonSerializer.Serialize(
                new ControlActionDto { Ok = false, Action = string.Empty, Message = "Empty IPC request." },
                ControlPlaneJsonContext.Default.ControlActionDto);
        }

        string trimmed = rawLine.Trim();
        ControlRequestDto req;
        if (trimmed.StartsWith('{'))
        {
            try
            {
                req = JsonSerializer.Deserialize(trimmed, ControlPlaneJsonContext.Default.ControlRequestDto)
                    ?? new ControlRequestDto { Action = "unknown" };
            }
            catch (JsonException ex)
            {
                return JsonSerializer.Serialize(
                    new ControlActionDto { Ok = false, Action = "invalid-json", Message = ex.Message },
                    ControlPlaneJsonContext.Default.ControlActionDto);
            }
        }
        else
        {
            req = new ControlRequestDto { Action = trimmed.ToLowerInvariant() };
        }

        string act = req.Action.Trim().ToLowerInvariant();
        return act switch
        {
            "status" or "mounts" => JsonSerializer.Serialize(_handler.GetStatus(), ControlPlaneJsonContext.Default.DaemonStatusDto),
            "mount-add" => JsonSerializer.Serialize(_handler.AddMount(req.Args), ControlPlaneJsonContext.Default.ControlActionDto),
            "mount-remove" => JsonSerializer.Serialize(_handler.RemoveMount(req.SyncRoot ?? string.Empty, req.Unregister), ControlPlaneJsonContext.Default.ControlActionDto),
            "dehydrate-all" => JsonSerializer.Serialize(_handler.DehydrateAll(), ControlPlaneJsonContext.Default.ControlActionDto),
            "timing" => JsonSerializer.Serialize(_handler.GetTiming(), ControlPlaneJsonContext.Default.TimingReportDto),
            "stop" => JsonSerializer.Serialize(_handler.RequestStop(), ControlPlaneJsonContext.Default.ControlActionDto),
            "conflicts" => JsonSerializer.Serialize(_handler.ListConflicts(), ControlPlaneJsonContext.Default.ConflictListDto),
            "conflict-resolve" when req.Args.Length == 2 => JsonSerializer.Serialize(_handler.ResolveConflict(req.Args[0], req.Args[1]), ControlPlaneJsonContext.Default.ControlActionDto),
            _ => JsonSerializer.Serialize(
                new ControlActionDto { Ok = false, Action = act, Message = "Unknown command. Use: status | mounts | timing | mount-add | mount-remove | dehydrate-all | stop | conflicts | conflict-resolve | subscribe" },
                ControlPlaneJsonContext.Default.ControlActionDto),
        };
    }

    public static async Task<string> SendRequestAsync(
        ControlRequestDto request,
        string pipeName = DefaultPipeName,
        int timeoutMs = 3000,
        CancellationToken cancellationToken = default)
    {
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);

        string json = JsonSerializer.Serialize(request, ControlPlaneJsonContext.Default.ControlRequestDto);
        byte[] cmdBytes = Encoding.UTF8.GetBytes(json + "\n");
        await client.WriteAsync(cmdBytes, cancellationToken).ConfigureAwait(false);
        await client.FlushAsync(cancellationToken).ConfigureAwait(false);

        using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
        string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        return line ?? string.Empty;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _cts.Cancel();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
        }
        _cts.Dispose();
    }
}
