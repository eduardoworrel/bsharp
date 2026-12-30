// B#: not part of Roslyn.
#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;

namespace BSharp;

/// <summary>
/// SHA-256 for cache keys, downloads and Roslyn's own checksums. The one of .NET needs OpenSSL on Linux, and the compiler must start where it is missing.
/// Nothing secret goes through here.
/// </summary>
public sealed class Sha256
{
    private static readonly uint[] s_k = [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5, 0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da, 0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85, 0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3, 0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2];

    private readonly uint[] _state = [0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19];
    private readonly byte[] _rest = new byte[64];
    private int _kept;
    private long _length;

    public static byte[] HashData(ReadOnlySpan<byte> data) { var h = new Sha256(); h.AppendData(data); return h.Finish(); }

    public static byte[] HashData(Stream data)
    {
        var h = new Sha256();
        var buffer = new byte[1 << 16];
        for (int n; (n = data.Read(buffer)) > 0;) h.AppendData(buffer.AsSpan(0, n));
        return h.Finish();
    }

    public void AppendData(ReadOnlySpan<byte> data)
    {
        _length += data.Length;
        if (_kept > 0)
        {
            int n = Math.Min(64 - _kept, data.Length);
            data[..n].CopyTo(_rest.AsSpan(_kept));
            _kept += n;
            data = data[n..];
            if (_kept < 64) return;
            Block(_rest);
            _kept = 0;
        }
        for (; data.Length >= 64; data = data[64..]) Block(data);
        data.CopyTo(_rest);
        _kept = data.Length;
    }

    /// <summary>The hash of everything appended. The object cannot be used again.</summary>
    public byte[] Finish()
    {
        long bits = _length * 8;
        Span<byte> end = stackalloc byte[_kept < 56 ? 64 - _kept : 128 - _kept];
        end.Clear();
        end[0] = 0x80;
        BinaryPrimitives.WriteInt64BigEndian(end[^8..], bits);
        AppendData(end);
        var r = new byte[32];
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(4 * i), _state[i]);
        return r;
    }

    private void Block(ReadOnlySpan<byte> b)
    {
        Span<uint> w = stackalloc uint[64];
        for (int i = 0; i < 16; i++) w[i] = BinaryPrimitives.ReadUInt32BigEndian(b[(4 * i)..]);
        for (int i = 16; i < 64; i++)
        {
            uint x = w[i - 15], y = w[i - 2];
            w[i] = w[i - 16] + (BitOperations.RotateRight(x, 7) ^ BitOperations.RotateRight(x, 18) ^ x >> 3) + w[i - 7] + (BitOperations.RotateRight(y, 17) ^ BitOperations.RotateRight(y, 19) ^ y >> 10);
        }
        var s = _state;
        uint a = s[0], c1 = s[1], c = s[2], d = s[3], e = s[4], f = s[5], g = s[6], h = s[7];
        for (int i = 0; i < 64; i++)
        {
            uint t = h + (BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25)) + (e & f ^ ~e & g) + s_k[i] + w[i];
            uint u = (BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22)) + (a & c1 ^ a & c ^ c1 & c);
            (h, g, f, e, d, c, c1, a) = (g, f, e, d + t, c, c1, a, t + u);
        }
        s[0] += a; s[1] += c1; s[2] += c; s[3] += d; s[4] += e; s[5] += f; s[6] += g; s[7] += h;
    }
}

/// <summary>The same behind the interface Roslyn uses.</summary>
internal sealed class Sha256Algorithm : HashAlgorithm
{
    private Sha256 _hash = new();
    public Sha256Algorithm() => HashSizeValue = 256;
    public override void Initialize() => _hash = new();
    protected override void HashCore(byte[] array, int ibStart, int cbSize) => _hash.AppendData(array.AsSpan(ibStart, cbSize));
    protected override byte[] HashFinal() => _hash.Finish();
}
