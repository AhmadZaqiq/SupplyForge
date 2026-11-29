#!/usr/bin/env bash
#
# test-all.sh — run all SupplyForge test projects sequentially.
#
# Runs the seven test projects one at a time (never in parallel) to avoid
# SQL Server CPU contention when multiple integration test projects create
# and drop throwaway databases concurrently.
#
# Usage:
#   scripts/test-all.sh                  # run all test projects
#   scripts/test-all.sh --integration-only  # run only the three SQL Server integration projects
#
# Exit codes:
#   0   all projects passed
#   1   invalid argument or script error
#   (non-zero from dotnet test propagates on first failure)

set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"

INTEGRATION_ONLY=false

for arg in "$@"; do
  case "$arg" in
    --integration-only) INTEGRATION_ONLY=true ;;
    --help|-h)
      echo "Usage: $0 [--integration-only]"
      echo "  --integration-only  Run only the three SQL Server integration test projects."
      exit 0
      ;;
    *)
      echo "Unknown argument: $arg" >&2
      echo "Usage: $0 [--integration-only]" >&2
      exit 1
      ;;
  esac
done

run_test() {
  local project="$1"
  echo ""
  echo "========================================"
  echo "  Running: $project"
  echo "========================================"
  dotnet test "$ROOT/$project"
}

if [ "$INTEGRATION_ONLY" = true ]; then
  run_test "tests/Inventory.IntegrationTests"
  run_test "tests/PlatformCore.IntegrationTests"
  run_test "tests/MasterData.IntegrationTests"
else
  run_test "tests/Inventory.UnitTests"
  run_test "tests/PlatformCore.UnitTests"
  run_test "tests/MasterData.UnitTests"
  run_test "tests/ArchitectureTests"
  run_test "tests/Inventory.IntegrationTests"
  run_test "tests/PlatformCore.IntegrationTests"
  run_test "tests/MasterData.IntegrationTests"
fi

echo ""
echo "All test projects passed."
