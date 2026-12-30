#!/usr/bin/env bash
# Regenerates the code derived from Syntax.xml, BoundNodes.xml, ErrorCode.cs and the .resx files.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"; r="$root/src/roslyn/src"
python3 "$root/eng/resx.py" "$r/Compilers/Core/Portable/CodeAnalysisResources.resx" Microsoft.CodeAnalysis.CodeAnalysisResources "$r/Compilers/Core/Portable/Generated/Resources.g.cs"
python3 "$root/eng/resx.py" "$r/Compilers/CSharp/Portable/CSharpResources.resx" Microsoft.CodeAnalysis.CSharp.CSharpResources "$r/Compilers/CSharp/Portable/Generated/Resources.g.cs"
[ "${1:-}" = "--resx" ] && exit 0
g="$r/Tools/CompilerGeneratorTools/Source"; cs="$r/Compilers/CSharp/Portable"
dotnet run --project "$g/CSharpSyntaxGenerator" -- "$cs/Syntax/Syntax.xml" "$cs/Generated/CSharpSyntaxGenerator/CSharpSyntaxGenerator.SourceGenerator"
dotnet run --project "$g/BoundTreeGenerator" -- CSharp "$cs/BoundTree/BoundNodes.xml" "$cs/Generated/BoundNodes.xml.Generated.cs"
dotnet run --project "$g/CSharpErrorFactsGenerator" -- "$cs/Errors/ErrorCode.cs" "$cs/Generated/ErrorFacts.Generated.cs"
