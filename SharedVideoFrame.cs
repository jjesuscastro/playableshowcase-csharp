using System.Buffers;

namespace PlayableRecorder;

internal sealed class SharedVideoFrame : IDisposable
{
    private int _referenceCount = 1;
    private byte[]? _buffer;

    public SharedVideoFrame(byte[] buffer, int length)
    {
        _buffer = buffer;
        Length = length;
    }

    public int Length { get; }
    public byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(SharedVideoFrame));

    public SharedVideoFrame AddReference()
    {
        while (true)
        {
            var current = Volatile.Read(ref _referenceCount);
            if (current <= 0) throw new ObjectDisposedException(nameof(SharedVideoFrame));
            if (Interlocked.CompareExchange(ref _referenceCount, current + 1, current) == current)
                return this;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _referenceCount) != 0) return;
        var buffer = Interlocked.Exchange(ref _buffer, null);
        if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
    }
}
