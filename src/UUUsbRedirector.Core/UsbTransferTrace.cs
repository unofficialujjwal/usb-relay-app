using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace UUUsbRedirector.Core;

// Passive, bounded diagnostic observer. Never alters forwarded bytes or logs USB payloads.
internal sealed class UsbTransferTrace
{
    private readonly ConcurrentDictionary<uint, (uint Direction, uint Endpoint, long Start)> _pending = new();
    private readonly Action<string> _log;
    private int _lines;
    public UsbTransferTrace(Action<string> log) { _log = log; }
    private void Log(string message)
    {
        if (Interlocked.Increment(ref _lines) <= 240) _log(message);
    }
    public Observer Create(bool outbound) => new(this, outbound);
    internal sealed class Observer
    {
        private readonly UsbTransferTrace _owner;
        private readonly bool _outbound;
        private readonly byte[] _header = new byte[48];
        private int _used;
        private long _skip;
        private bool _enabled = true;
        public Observer(UsbTransferTrace owner, bool outbound)
        { _owner = owner; _outbound = outbound; _skip = outbound ? 40 : 320; }
        private uint U(int offset) => BinaryPrimitives.ReadUInt32BigEndian(_header.AsSpan(offset, 4));
        private int I(int offset) => BinaryPrimitives.ReadInt32BigEndian(_header.AsSpan(offset, 4));
        public void Feed(ReadOnlySpan<byte> bytes)
        {
            if (!_enabled) return;
            try
            {
                while (!bytes.IsEmpty)
                {
                    if (_skip > 0)
                    {
                        int skip = (int)Math.Min(_skip, bytes.Length);
                        _skip -= skip; bytes = bytes[skip..]; continue;
                    }
                    int n = Math.Min(48 - _used, bytes.Length);
                    bytes[..n].CopyTo(_header.AsSpan(_used));
                    _used += n; bytes = bytes[n..];
                    if (_used != 48) continue;
                    _used = 0;
                    uint command = U(0), sequence = U(4), direction = U(12), endpoint = U(16);
                    if (_outbound && command == 1)
                    {
                        int length = I(24), packets = I(32);
                        if (length < 0 || packets > 65536 || direction > 1 || endpoint > 15) { _enabled = false; return; }
                        if (_owner._pending.Count < 4096)
                            _owner._pending[sequence] = (direction, endpoint, System.Diagnostics.Stopwatch.GetTimestamp());
                        _owner.Log($"URB submit seq={sequence} ep={endpoint} dir={direction} bytes={length} iso={packets}");
                        _skip = (direction == 0 ? length : 0L) + Math.Max(0, packets) * 16L;
                    }
                    else if (_outbound && command == 2)
                        _owner.Log($"URB cancel seq={sequence} target={U(20)}");
                    else if (!_outbound && command == 3)
                    {
                        int status = I(20), length = I(24), packets = I(32);
                        if (length < 0 || packets > 65536 || !_owner._pending.TryRemove(sequence, out var request))
                        { _owner.Log($"URB trace cannot correlate completion seq={sequence}; observation stopped."); _enabled = false; return; }
                        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(request.Start).TotalMilliseconds;
                        _owner.Log($"URB complete seq={sequence} ep={request.Endpoint} dir={request.Direction} status={status} bytes={length} elapsed={ms:F0}ms");
                        _skip = (request.Direction == 1 ? length : 0L) + Math.Max(0, packets) * 16L;
                    }
                    else if (!_outbound && command == 4)
                        _owner.Log($"URB cancel reply seq={sequence} status={I(20)}");
                    else { _owner.Log($"URB trace unexpected command={command}; observation stopped."); _enabled = false; return; }
                }
            }
            catch (Exception) { _enabled = false; }
        }
    }
}
