# System.Numerics

## BitOperations

Work on the bits of whole numbers.

```csharp
static class BitOperations
{
    /// How many bits are 1.
    static int PopCount(uint v);
    /// Zeros above the highest 1; 32 for zero.
    static int LeadingZeroCount(uint v);
    /// Zeros below the lowest 1; 32 for zero.
    static int TrailingZeroCount(uint v);
    /// Position of the highest 1; 0 for zero.
    static int Log2(uint v);
    static bool IsPow2(uint v);
    /// 0 when the power does not fit.
    static uint RoundUpToPowerOf2(uint v);
    static uint RotateLeft(uint v, int by);
    static uint RotateRight(uint v, int by);
    /// How many bits are 1.
    static int PopCount(ulong v);
    /// Zeros above the highest 1; 64 for zero.
    static int LeadingZeroCount(ulong v);
    /// Zeros below the lowest 1; 64 for zero.
    static int TrailingZeroCount(ulong v);
    /// Position of the highest 1; 0 for zero.
    static int Log2(ulong v);
    static bool IsPow2(ulong v);
    /// 0 when the power does not fit.
    static ulong RoundUpToPowerOf2(ulong v);
    static ulong RotateLeft(ulong v, int by);
    static ulong RotateRight(ulong v, int by);
    static bool IsPow2(int v);
    static bool IsPow2(long v);
}
```
