#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
cp "$root/src/AudioDiagnostics.cs" "$tmp/AudioDiagnostics.cs"
cp "$root/tests/audio-diagnostics.cs.txt" "$tmp/Program.cs"
cat > "$tmp/Tests.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>disable</Nullable>
  </PropertyGroup>
</Project>
XML
"${DOTNET:-dotnet}" run --project "$tmp/Tests.csproj" --configuration Release
