namespace Imageflow.Internal.Helpers;

internal static class ArraySegmentExtensions
{
    internal static bool TryGetBufferSliceAfterPosition(this MemoryStream stream, out ArraySegment<byte> segment)
    {
        if (stream.TryGetBuffer(out var wholeStream) && wholeStream is { Array: not null })
        {
            var position = stream.Position;
            var length = stream.Length;
            if (position < 0)
            {
                throw new InvalidOperationException("Stream position cannot be negative");
            }

            if (length > int.MaxValue || position > int.MaxValue)
            {
                throw new OverflowException("Streams cannot exceed 2GB");
            }

            if (position >= length)
            {
                segment = new ArraySegment<byte>(wholeStream.Array, wholeStream.Offset + (int)length, 0);
                return true;
            }

            var remainingStreamLength = (int)(length - position);
            segment = new ArraySegment<byte>(wholeStream.Array, wholeStream.Offset + (int)position, remainingStreamLength);
            return true;
        }

        segment = default;
        return false;
    }

    internal static bool TryGetBufferSliceAllWrittenData(this MemoryStream stream, out ArraySegment<byte> segment)
    {
        if (stream.TryGetBuffer(out var wholeStream) && wholeStream is { Array: not null })
        {
            if (stream.Length > int.MaxValue)
            {
                throw new OverflowException("Streams cannot exceed 2GB");
            }

            segment = new ArraySegment<byte>(wholeStream.Array, wholeStream.Offset, (int)stream.Length);
            return true;
        }

        segment = default;
        return false;
    }

    internal static ReadOnlyMemory<byte> GetWrittenMemory(this MemoryStream stream)
    {
        return stream.TryGetBufferSliceAllWrittenData(out var segment) ? new ReadOnlyMemory<byte>(segment.Array, segment.Offset, segment.Count) : stream.ToArray();
    }
}
