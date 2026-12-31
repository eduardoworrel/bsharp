# Numbers and dates

## decimal

`decimal` holds up to 28 digits in base ten, so money and measures do not change when written: `0.1m + 0.2m == 0.3m` is true.

- It remembers how many decimals it was written with: `1.50` prints as `1.50`. Equality and hashing go by value, so `1.5` and `1.50` are the same key.
- Results are exact when they fit in 28 digits, and otherwise rounded half to even. Overflow and division by zero end the program, as with integers.
- `decimal.Parse` accepts an exponent and rounds digits that do not fit. `Round`, `Floor`, `Ceiling`, `Truncate` and `Normalize` (which drops zeros at the end) are methods of `decimal`.
- JSON carries the digits as a number, exactly.

## Formats

`$"{x:N2}"`, `x.ToString("N2")` and `string.Format("{0:N2}", x)` take the formats of C#:

| Format | Numbers | Writes |
| --- | --- | --- |
| `D5`, `X4`, `x`, `B8` | integers | digits, hexadecimal and binary with at least that many digits |
| `F2`, `N2`, `P1`, `E3` | all | fixed decimals, with thousands, percentage, exponent |
| `G4`, `R` | all | that many significant digits; the shortest text that reads back the same |
| `#,##0.00;(0.00);none` | all | a pattern, with sections for negative numbers and zero |

`X` and `B` show the bits of the type: `((sbyte)-1).ToString("X")` is `FF`. For the value in another base use `n.ToString(16)`, and `int.Parse(text, 16)` to read it, in bases from 2 to 36.

A type of yours takes formats by implementing `IFormattable`, which is one method: `string ToString(string format)`. A format on a type without it does not compile (BS7004).

Formats do not depend on the machine: the point, the comma and the names of months are always the English ones.

### Rounding

- A `double` is rounded by what it really holds: `2.675.ToString("F2")` is `2.67`, because 2.675 has no exact `double`. Halves that are exact go to the even side: `2.5.ToString("F0")` is `2`.
- `decimal` and patterns round halves away from zero.
- `Math.Round` goes to the even side unless you pass a `MidpointRounding`.

### Different from .NET

- Patterns keep every digit of a number. .NET rounds a `double` to 15 digits and a `float` to 7 first, so `4169186758792288.0` with `0.0` ends in `0.0` instead of `8.0`.
- `P` writes `25%`, without a space.

## Math and bits

`Math` has the functions of .NET for every number type that they make sense for, `decimal` included, and `MathF` those of `float`. `Min` and `Max` give NaN when either side is NaN. `System.Numerics.BitOperations` counts, rotates and finds bits.

## Dates and lengths of time

`DateTime.ToString(format)` takes the standard letters (`d`, `D`, `s`, `u`, `r`…) and patterns such as `yyyy-MM-dd HH:mm:ss.fff`. `f` goes up to nine digits, because a `DateTime` has nanoseconds. Dates are in UTC, so `K` writes `Z` and `zzz` writes `+00:00`.

`DateTime.Parse(text, format)` reads the same formats and fails with a `FormatError`. An offset in the text is applied, and the point before `F` may be missing along with the digits. What the format leaves out is that of 0001-01-01 00:00 and not of today, as in .NET: reading a text never depends on the clock.

`TimeSpan` has parts (`Hours`, `Minutes`…), totals (`TotalHours`…) and formats: `c` is `1.02:03:04.5`, and patterns such as `hh:mm:ss.fff` leave out the sign.
