#!/usr/bin/env bash
# Tests and builds the Windows app on the Mac, in Microsoft's .NET SDK container (needs Docker).
#   windows/build.sh          tests, then releases/windows/SonoffDashboard-<version>-windows-x64.exe
#   windows/build.sh --test   tests, then windows/build/SonoffDashboard-test.exe: the same app, but
#                             SONOFF_TEST_CLOUD=http://127.0.0.1:<port> puts a fake eWeLink in the real one's place
set -euo pipefail
cd "$(dirname "$0")/.."
ARGS="" NAME=SonoffDashboard.exe
if [ "${1:-}" = --test ]; then ARGS="-p:TestHooks=true"; NAME=SonoffDashboard-test.exe; fi
mkdir -p windows/build
# Source is copied inside the container, so no bin/obj folders land in the project. The tests and
# the build run at the same time, each on its own copy.
docker run --rm --memory 3g -v "$PWD/windows:/src:ro" -v "$PWD/windows/build:/out" -v sonoffdashboard-nuget:/root/.nuget \
  -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 mcr.microsoft.com/dotnet/sdk:10.0 bash -euc "
    mkdir /t /b; cp -r /src/Core /src/Tests /t; cp -r /src/Core /src/App /b
    (cd /t && dotnet test Tests -nologo -v q) > /tmp/tests.txt 2>&1 & tests=\$!
    built=0; (cd /b && dotnet publish App -c Release -nologo -v q $ARGS -o /tmp/pub) || built=\$?
    passed=0; wait \$tests || passed=\$?
    cat /tmp/tests.txt
    [ \$passed = 0 ] && [ \$built = 0 ]
    cp /tmp/pub/SonoffDashboard.exe /out/$NAME"
if [ "${1:-}" != --test ]; then
  VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' windows/App/SonoffDashboard.csproj)"
  mkdir -p releases/windows; rm -f releases/windows/SonoffDashboard-*.exe
  cp "windows/build/$NAME" "releases/windows/SonoffDashboard-$VERSION-windows-x64.exe"
  ls -l releases/windows
fi
