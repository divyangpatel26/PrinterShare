#!/usr/bin/env bash
# Cross-language end-to-end test on one Mac: starts the real .NET agent (dev host, mock printer) and runs the
# Swift client tests against it over HTTPS. Proves the protocol, NOT a physical print.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
DATA="$(mktemp -d -t printershare-e2e)"
PORT="${PORT:-47699}"
LOG="$DATA/devhost.log"

dotnet build "$ROOT/windows/src/PrinterShare.Agent.DevHost" -v quiet -nologo >/dev/null
# Run the built DLL directly so $PID is the agent itself (dotnet run would leave a child process behind).
dotnet "$ROOT/windows/src/PrinterShare.Agent.DevHost/bin/Debug/net10.0/PrinterShare.Agent.DevHost.dll" \
  --data "$DATA" --port "$PORT" --share-all --pair --no-stdin >"$LOG" 2>&1 &
PID=$!
trap 'kill $PID 2>/dev/null || true; rm -rf "$DATA"' EXIT

for _ in $(seq 1 100); do grep -q READY "$LOG" 2>/dev/null && break; sleep 0.2; done
grep -q READY "$LOG" || { cat "$LOG"; echo "dev host did not start"; exit 1; }

cd "$ROOT/mac"
PRINTERSHARE_E2E_DIR="$DATA" PRINTERSHARE_E2E_PORT="$PORT" swift test --filter EndToEndTests "$@"
echo "Mock printouts were in: $DATA/mock-printouts (deleted on exit)"
