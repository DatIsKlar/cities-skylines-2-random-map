using System;
using System.Runtime.InteropServices;

namespace RandomMap.Generation
{
    /// <summary>
    /// Shared FNV-1a 64-bit hashes used by Preview sweeps, in-game load logs, and reload verification.
    /// The float overload hashes two floats at a time via <see cref="MemoryMarshal.Cast{TFrom,TTo}"/>
    /// (intentional: matches the offline <c>heights_hash</c>/<c>water_hash</c> baselines bit-for-bit;
    /// an odd trailing float, if any, is ignored by Cast).
    /// </summary>
    public static class FnvHash
    {
        public const ulong kOffsetBasis = 14695981039346656037UL;
        public const ulong kPrime = 1099511628211UL;

        /// <summary>FNV-1a over the raw bits (two floats at a time): equal hashes mean bit-identical output.</summary>
        public static ulong HashFloats(float[] a)
        {
            if (a == null)
            {
                return 0;
            }
            ulong h = kOffsetBasis;
            ReadOnlySpan<ulong> words = MemoryMarshal.Cast<float, ulong>(a.AsSpan());
            foreach (ulong v in words)
            {
                h ^= v;
                h *= kPrime;
            }
            return h;
        }

        /// <summary>FNV-1a over each 16-bit heightmap sample (used by in-game reload verification).</summary>
        public static ulong HashUShorts(ushort[] a)
        {
            if (a == null)
            {
                return 0;
            }
            ulong h = kOffsetBasis;
            foreach (ushort v in a)
            {
                h = (h ^ v) * kPrime;
            }
            return h;
        }
    }
}
