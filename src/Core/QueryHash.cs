using System.Buffers.Binary;
using System.Security.Cryptography;

namespace NGql.Core;

/// <summary>
/// An immutable SHA-256 digest of a query, suitable for use as a dictionary key.
/// Equality compares all 32 bytes. The encoding can change between library versions.
/// </summary>
public readonly record struct QueryHash
{
    /// <summary>The number of bytes in a query digest.</summary>
    public const int SizeInBytes = SHA256.HashSizeInBytes;

    private readonly ulong _first;
    private readonly ulong _second;
    private readonly ulong _third;
    private readonly ulong _fourth;

    internal QueryHash(ReadOnlySpan<byte> digest)
    {
        _first = BinaryPrimitives.ReadUInt64LittleEndian(digest);
        _second = BinaryPrimitives.ReadUInt64LittleEndian(digest[8..]);
        _third = BinaryPrimitives.ReadUInt64LittleEndian(digest[16..]);
        _fourth = BinaryPrimitives.ReadUInt64LittleEndian(digest[24..]);
    }

    /// <summary>Copies the digest into the first 32 bytes of <paramref name="destination"/>.</summary>
    /// <exception cref="ArgumentException">The destination has fewer than 32 bytes.</exception>
    public void CopyTo(Span<byte> destination)
    {
        if (destination.Length < SizeInBytes)
            throw new ArgumentException("The destination must contain at least 32 bytes.", nameof(destination));

        BinaryPrimitives.WriteUInt64LittleEndian(destination, _first);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..], _second);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..], _third);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[24..], _fourth);
    }

    /// <summary>Returns the digest as 64 uppercase hexadecimal characters.</summary>
    public override string ToString()
    {
        Span<byte> digest = stackalloc byte[SizeInBytes];
        CopyTo(digest);
        return Convert.ToHexString(digest);
    }
}
