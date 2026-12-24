using System.Buffers.Binary;
using System.Threading.Channels;

namespace UUUsbRedirector.Core;

// Framing is BELOW SslStream: every application byte, including authentication,
// remains protected by TLS. ACKs provide backpressure, not authentication.
// Both peers must use this wire version. Never fall back to plaintext/raw TLS.
// Wire version 1: small frames (Radmin path safety) are pipelined inside one
// write, up to SendWindow unacknowledged frames, instead of one frame per RTT.
// By default a write returns only after every one of its frames is acknowledged, so a
// control message is known to be delivered before the connection is closed.
// EnableStreaming (bulk USB sessions, both peers opted in) returns once the frames are
// inside the window; FlushAsync then waits for the outstanding acknowledgements.
internal sealed class RadminWireStream : Stream
{
    private const int HeaderSize = 10;
    internal const byte WireVersion = 1;
    internal const int PayloadSize = 480; // Conservative cross-network command transport.
    internal const int ReceiveWindow = 256; // Frames a peer may have unacknowledged towards us.
    private const int LegacyReceiveWindow = 64; // Fixed limit of builds that do not advertise a window.
    // UU_WIRE_WINDOW fixes the window and disables streaming; 1 restores stop-and-wait for path diagnosis.
    private static readonly int? ConfiguredWindow =
        int.TryParse(Environment.GetEnvironmentVariable("UU_WIRE_WINDOW"), out var value) ? Math.Clamp(value, 1, LegacyReceiveWindow) : null;
    internal static int SendWindow { get; } = ConfiguredWindow ?? 40;
    private volatile int _window = SendWindow;
    private volatile bool _streaming;
    private readonly Stream _network;
    private readonly TimeSpan _ackTimeout;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _send = new(1), _write = new(1);
    // Credits bound queued data to ReceiveWindow frames, while the network reader always
    // remains available to process reverse-direction ACKs. Blocking that reader
    // on a full channel deadlocks simultaneous TLS records larger than the queue.
    private readonly Channel<ReceivedFrame> _received = Channel.CreateUnbounded<ReceivedFrame>(new UnboundedChannelOptions {
        SingleReader = true, SingleWriter = true });
    private readonly SemaphoreSlim _receiveCredit = new(ReceiveWindow, ReceiveWindow);
    private int _incomingUnacknowledged;
    private Task _ackTask = Task.CompletedTask;
    private readonly Task _reader;
    private readonly object _ackLock = new();
    private TaskCompletionSource _ackProgress = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _inFlight;
    private uint _nextAck;
    private uint _sendSequence, _receiveSequence;
    private byte[]? _current;
    private Task _currentCredit = Task.CompletedTask;
    private int _offset, _disposed;
    private Exception? _failure;
    private sealed record ReceivedFrame(byte[] Bytes, Task CreditReady);

    public RadminWireStream(Stream network, TimeSpan? ackTimeout = null) { _network = network; _ackTimeout = ackTimeout ?? TimeSpan.FromSeconds(30);
        // Never capture the caller's SynchronizationContext: on the WPF thread every USB frame would queue behind UI work.
        _reader = Task.Run(ReceiveAsync); }
    /// <summary>Use the receive window the peer advertised inside TLS. Zero means an older peer: keep the original behaviour.</summary>
    internal void EnableStreaming(int peerWindow)
    {
        if (peerWindow < 1 || ConfiguredWindow is not null) return;
        _window = Math.Min(peerWindow, ReceiveWindow);
        _streaming = true;
    }
    private async Task SendFrameAsync(byte type, uint sequence, ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        var frame = new byte[HeaderSize + payload.Length];
        frame[0] = (byte)'U'; frame[1] = (byte)'4'; frame[2] = type; frame[3] = WireVersion;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)payload.Length);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(6), sequence);
        payload.CopyTo(frame.AsMemory(HeaderSize));
        await _send.WaitAsync(token);
        try { await _network.WriteAsync(frame, token); }
        finally { _send.Release(); }
    }
    private async Task ReceiveAsync()
    {
        Exception? failure = null;
        try
        {
            var header = new byte[HeaderSize];
            while (true)
            {
                var first = await _network.ReadAsync(header.AsMemory(0, 1), _stop.Token);
                if (first == 0) break;
                await _network.ReadExactlyAsync(header.AsMemory(1), _stop.Token);
                if (header[0] != 'U' || header[1] != '4' || header[3] != WireVersion)
                    throw new IOException("Incompatible transport. Update UU USB Redirector on both PCs.");
                var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                var sequence = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(6));
                if (header[2] == 2 && length == 0)
                {
                    TaskCompletionSource progressed;
                    lock (_ackLock)
                    {
                        // ACKs arrive strictly in order and only for frames actually in flight.
                        if (_inFlight == 0 || sequence != _nextAck) throw new IOException("Invalid transport acknowledgement.");
                        _nextAck = unchecked(_nextAck + 1); _inFlight--;
                        progressed = _ackProgress;
                        _ackProgress = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                    progressed.TrySetResult();
                }
                else if (header[2] == 1 && length is > 0 and <= PayloadSize && sequence == _receiveSequence)
                {
                    if (Interlocked.Increment(ref _incomingUnacknowledged) > ReceiveWindow)
                        throw new IOException("Peer exceeded transport receive credit.");
                    var bytes = new byte[length];
                    await _network.ReadExactlyAsync(bytes, _stop.Token);
                    var creditReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _ackTask = AcknowledgeAsync(sequence, creditReady, _ackTask);
                    await _received.Writer.WriteAsync(new ReceivedFrame(bytes, creditReady.Task), _stop.Token);
                    _receiveSequence = unchecked(_receiveSequence + 1);
                }
                else throw new IOException("Invalid transport frame.");
            }
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            _failure = failure ?? new EndOfStreamException("The transport peer closed the connection.");
            _received.Writer.TryComplete(failure);
            lock (_ackLock) { _ackProgress.TrySetException(_failure); _ = _ackProgress.Task.Exception; }
        }
    }
    private async Task AcknowledgeAsync(uint sequence, TaskCompletionSource creditReady, Task previous)
    {
        try
        {
            // ACKs are cumulative-in-order on the wire: never send N before N-1.
            await previous;
            await _receiveCredit.WaitAsync(_stop.Token);
            creditReady.TrySetResult();
            // Release the slot before the ACK leaves: the peer may send the next frame immediately.
            Interlocked.Decrement(ref _incomingUnacknowledged);
            await SendFrameAsync(2, sequence, ReadOnlyMemory<byte>.Empty, _stop.Token);
        }
        catch (Exception ex)
        {
            creditReady.TrySetCanceled(); _failure = ex; _stop.Cancel(); _network.Dispose();
        }
    }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        await _write.WaitAsync(linked.Token);
        try
        {
            while (true)
            {
                // Fill the window with this write's remaining frames.
                while (!buffer.IsEmpty && Volatile.Read(ref _inFlight) < _window)
                {
                    if (_failure is { } failure) throw new IOException("Transport closed.", failure);
                    var count = Math.Min(buffer.Length, PayloadSize);
                    lock (_ackLock) _inFlight++; // Publish before sending: the ACK may arrive first.
                    await SendFrameAsync(1, _sendSequence, buffer[..count], linked.Token);
                    _sendSequence = unchecked(_sendSequence + 1);
                    buffer = buffer[count..];
                }
                if (buffer.IsEmpty && _streaming) break;
                if (!await WaitForAckAsync(finished: buffer.IsEmpty, linked.Token)) break;
            }
        }
        catch
        {
            // A canceled partial write cannot be retried without duplicating bytes.
            _stop.Cancel(); _network.Dispose();
            throw;
        }
        finally { _write.Release(); }
    }
    // Returns false when nothing is outstanding and the caller has nothing left to send.
    private async Task<bool> WaitForAckAsync(bool finished, CancellationToken token)
    {
        Task progress;
        lock (_ackLock)
        {
            if (_inFlight == 0 && finished) return false;
            // An ACK may have opened the window between the caller's check and this lock.
            if (!finished && _inFlight < _window) return true;
            progress = _ackProgress.Task;
        }
        if (_failure is { } closed) throw new IOException("Transport closed.", closed);
        try { await progress.WaitAsync(_ackTimeout, token); }
        catch (TimeoutException ex) { throw new IOException("Radmin frame acknowledgement timed out; reconnect required.", ex); }
        catch (Exception ex) when (ex is not OperationCanceledException and not IOException) { throw new IOException("Transport closed.", ex); }
        return true;
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        if (_current is null)
        {
            if (!await _received.Reader.WaitToReadAsync(linked.Token)) return 0;
            var frame = await _received.Reader.ReadAsync(linked.Token);
            _current = frame.Bytes; _currentCredit = frame.CreditReady; _offset = 0;
        }
        var count = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, count).CopyTo(buffer); _offset += count;
        if (_offset == _current.Length)
        {
            await _currentCredit.WaitAsync(linked.Token);
            _current = null; _receiveCredit.Release();
        }
        return count;
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0) { _stop.Cancel(); _network.Dispose(); }
        base.Dispose(disposing);
    }
    public override async ValueTask DisposeAsync() { Dispose(); await _reader; await _ackTask; GC.SuppressFinalize(this); }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Flush() { }
    public override async Task FlushAsync(CancellationToken token)
    {
        if (!_streaming) return; // Every completed write is already acknowledged.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        while (await WaitForAckAsync(finished: true, linked.Token)) { }
    }
    public override bool CanRead => _disposed == 0;
    public override bool CanWrite => _disposed == 0;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
