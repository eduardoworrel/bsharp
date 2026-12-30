Subset of Microsoft's Roslyn (tag `Visual-Studio-2026-Version-18.9.3`, commit `35d9211b841e7613c1d2f8f5af6d628ace696c4c`), MIT license.

The first commit of this repository brings the sources with no language change; `git log src/roslyn` shows every B# modification. The `.csproj` files and `Directory.Build.props` are our own, because the official build depends on internal feeds.
After editing `Syntax.xml`, `BoundNodes.xml`, `ErrorCode.cs` or a `.resx`, run `eng/regen.sh`.
