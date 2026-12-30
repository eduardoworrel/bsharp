Subconjunto do Roslyn da Microsoft (tag `Visual-Studio-2026-Version-18.9.3`, commit `35d9211b841e7613c1d2f8f5af6d628ace696c4c`), licença MIT.

O primeiro commit deste repositório traz as fontes sem mudança de linguagem; o `git log src/roslyn` mostra cada modificação do B#. Os `.csproj` e o `Directory.Build.props` são próprios, porque o build oficial depende de feeds internos.
Depois de editar `Syntax.xml`, `BoundNodes.xml`, `ErrorCode.cs` ou um `.resx`, rode `eng/regen.sh`.
