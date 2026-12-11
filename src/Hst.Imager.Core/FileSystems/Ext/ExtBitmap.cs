using System;
using System.Numerics;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Bitmap with 64-bit indexes for blocks and inodes in ext file systems.
/// </summary>
public class ExtBitmap
{
    private readonly ulong[] _words;

    public long Length { get; }

    public ExtBitmap(long length)
    {
        Length = length;
        _words = new ulong[(length + 63) / 64];
    }

    public bool this[long index]
    {
        get => (_words[index >> 6] & (1UL << (int)(index & 63))) != 0;
        set
        {
            if (value)
            {
                _words[index >> 6] |= 1UL << (int)(index & 63);
            }
            else
            {
                _words[index >> 6] &= ~(1UL << (int)(index & 63));
            }
        }
    }

    /// <summary>
    /// Set or clear count bits from start.
    /// </summary>
    public void SetRange(long start, long count, bool value)
    {
        var end = start + count;
        var index = start;
        while (index < end && (index & 63) != 0)
        {
            this[index++] = value;
        }

        while (index + 64 <= end)
        {
            _words[index >> 6] = value ? ulong.MaxValue : 0;
            index += 64;
        }

        while (index < end)
        {
            this[index++] = value;
        }
    }

    /// <summary>
    /// Count bits set from start to end, end not included.
    /// </summary>
    public long CountSet(long start, long end)
    {
        long count = 0;
        var index = start;
        while (index < end && (index & 63) != 0)
        {
            if (this[index++])
            {
                count++;
            }
        }

        while (index + 64 <= end)
        {
            count += BitOperations.PopCount(_words[index >> 6]);
            index += 64;
        }

        while (index < end)
        {
            if (this[index++])
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Find first bit clear from start to end, end not included. Returns -1 if all bits are set.
    /// </summary>
    public long NextClear(long start, long end) => Next(start, end, true);

    /// <summary>
    /// Find first bit set from start to end, end not included. Returns -1 if no bits are set.
    /// </summary>
    public long NextSet(long start, long end) => Next(start, end, false);

    private long Next(long start, long end, bool clear)
    {
        var index = start;
        while (index < end)
        {
            var word = _words[index >> 6];
            if (clear)
            {
                word = ~word;
            }

            word &= ulong.MaxValue << (int)(index & 63);
            if (word != 0)
            {
                var found = (index & ~63L) + BitOperations.TrailingZeroCount(word);
                return found < end ? found : -1;
            }

            index = (index & ~63L) + 64;
        }

        return -1;
    }

    /// <summary>
    /// Find first index from start to end, end not included, where bit is set in this bitmap, but not in other
    /// bitmaps. Returns -1 if not found.
    /// </summary>
    public long NextSetExcept(long start, long end, params ExtBitmap[] others)
    {
        var index = start;
        while (index < end)
        {
            var wordIndex = index >> 6;
            var word = _words[wordIndex];
            foreach (var other in others)
            {
                if (wordIndex < other._words.Length)
                {
                    word &= ~other._words[wordIndex];
                }
            }

            word &= ulong.MaxValue << (int)(index & 63);
            if (word != 0)
            {
                var found = (index & ~63L) + BitOperations.TrailingZeroCount(word);
                return found < end ? found : -1;
            }

            index = (index & ~63L) + 64;
        }

        return -1;
    }

    /// <summary>
    /// Copy bitmap to a bitmap with new length. Bits after length of this bitmap are clear.
    /// </summary>
    public ExtBitmap Copy(long length)
    {
        var copy = new ExtBitmap(length);
        Array.Copy(_words, copy._words, Math.Min(_words.Length, copy._words.Length));
        if (length < Length && (length & 63) != 0)
        {
            copy._words[^1] &= (1UL << (int)(length & 63)) - 1;
        }

        return copy;
    }

    /// <summary>
    /// Copy count bits from start to bytes in ext bitmap format, where bit 0 of byte 0 is first bit.
    /// </summary>
    public void CopyTo(long start, long count, Span<byte> bytes)
    {
        for (var i = 0L; i < count; i++)
        {
            if (this[start + i])
            {
                bytes[(int)(i >> 3)] |= (byte)(1 << (int)(i & 7));
            }
        }
    }

    /// <summary>
    /// Set count bits from start from bytes in ext bitmap format, where bit 0 of byte 0 is first bit.
    /// </summary>
    public void CopyFrom(ReadOnlySpan<byte> bytes, long start, long count)
    {
        for (var i = 0L; i < count; i++)
        {
            this[start + i] = (bytes[(int)(i >> 3)] & (1 << (int)(i & 7))) != 0;
        }
    }
}
