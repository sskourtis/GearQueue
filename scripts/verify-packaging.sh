#!/usr/bin/env bash
#
# Verifies that all GearQueue packages can be consumed together, from their
# packed .nupkgs, without version conflicts or NU1605 package downgrades.
#
# This catches dependency-range bugs (e.g. a floating "9.*" that snapshots to
# the latest patch and forces a downgrade on consumers) that project references
# and the unit tests cannot see, because only the packed nuspec carries the
# dependency version ranges.
#
# Usage:
#   scripts/verify-packaging.sh [version] [tfm]
#   scripts/verify-packaging.sh 1.0.0-verify net9.0
#
set -euo pipefail

VERSION="${1:-1.0.0-verify}"
TFM="${2:-net9.0}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"

# The floor patch of the runtime major we simulate the consumer pinning to.
# A consumer on this exact patch must still restore cleanly against our packages.
case "$TFM" in
    net8.0)  BASELINE="8.0.0" ;;
    net9.0)  BASELINE="9.0.0" ;;
    net10.0) BASELINE="10.0.0" ;;
    *) echo "Unsupported TFM: $TFM" >&2; exit 1 ;;
esac

WORK="$(mktemp -d)"
FEED="$WORK/feed"
APP="$WORK/consumer"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$FEED" "$APP"

echo "==> Packing all packages @ $VERSION into a local feed"
for proj in \
    src/GearQueue/GearQueue.csproj \
    src/GearQueue.DependencyInjection/GearQueue.DependencyInjection.csproj \
    src/GearQueue.PrometheusNet/GearQueue.PrometheusNet.csproj \
    src/GearQueue.Newtonsoft.Json/GearQueue.Newtonsoft.Json.csproj \
    src/GearQueue.ProtoBufNet/GearQueue.ProtoBufNet.csproj; do
    dotnet pack "$ROOT/$proj" -c Release -p:Version="$VERSION" -o "$FEED" >/dev/null
done

echo "==> Building a consumer ($TFM) that references EVERY package"
echo "    and pins Microsoft.Extensions.* to the $BASELINE floor (NU1605 => error)"

cat > "$APP/nuget.config" <<EOF
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$FEED" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF

cat > "$APP/Consumer.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>$TFM</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <!-- A package downgrade must fail the build, like a strict consumer. -->
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <WarningsAsErrors>\$(WarningsAsErrors);NU1605</WarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="GearQueue" Version="$VERSION" />
    <PackageReference Include="GearQueue.DependencyInjection" Version="$VERSION" />
    <PackageReference Include="GearQueue.PrometheusNet" Version="$VERSION" />
    <PackageReference Include="GearQueue.Newtonsoft.Json" Version="$VERSION" />
    <PackageReference Include="GearQueue.ProtoBufNet" Version="$VERSION" />
    <!-- Simulate a consumer that has NOT upgraded to the latest patch. -->
    <PackageReference Include="Microsoft.Extensions.Hosting" Version="$BASELINE" />
  </ItemGroup>
</Project>
EOF

echo 'internal class Program { static void Main() { } }' > "$APP/Program.cs"

dotnet build "$APP/Consumer.csproj" -c Release

echo ""
echo "==> OK: all 5 packages restore & build together on $TFM with the $BASELINE floor"
