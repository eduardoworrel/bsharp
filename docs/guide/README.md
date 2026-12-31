# The B# guide

B# is C# with the parts that set [Blood](https://github.com/anomalyco/blood) apart. This guide assumes that you know C# or a language like it, and explains what is different and why.

| | |
|---|---|
| [Start](start.md) | Install, write a program, test it. |
| [Ownership](ownership.md) | Who frees a value, `mut`, `move`, `view` and `Clone`. |
| [Types](types.md) | Records, sum types, refinements, null, numbers, text and iterators. |
| [Errors](errors.md) | `fails`, `fail`, `?`, `??`, `catch`, `defer`. |
| [Services](services.md) | `needs`, `provide`, layers, and doubles for tests. |
| [Tasks](tasks.md) | `fork`, `scope`, `all`, `race`, `any`, time limits, sharing. |
| [Derived code](derive.md) | JSON, command lines, equality and your own traits. |
| [Tests](testing.md) | `test` blocks, virtual time, other task orders, leaks. |
| [Cryptography and TLS](security.md) | Passwords, encryption, signatures, certificates, HTTPS. |
| [Packages](packages.md) | Projects, dependencies, permissions, versions of B#, rewriting code. |
| [From C#](migrating.md) | `bsharp migrate`: what it converts, and what it leaves to you. |
| [Targets and speed](building.md) | Native programs, WebAssembly, sanitizers, what is fast. |
| [Diagnostics](diagnostics.md) | Every error code and how to fix it. |

Libraries: [collections and queries](../collections.md), [text](../text.md), [HTTP](../http.md), [SQL](../sql.md), [user interfaces](../ui.md), [.NET libraries](../dotnet.md), and the [reference](../reference/README.md) of everything public.
For a list of the differences from C# on one page, see [differences](../differences.md). Whole programs are in [examples](../../examples/README.md).

`eng/run-guide.py` compiles every block of code in these pages and compares what it prints.
