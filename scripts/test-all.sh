#!/usr/bin/env bash
#
# test-all.sh — run all SupplyForge test projects sequentially.
#
# Runs every test project one at a time (never in parallel) to avoid
# SQL Server CPU contention when multiple integration test projects create
# and drop throwaway databases concurrently.
#
# Usage:
#   scripts/test-all.sh                     # run all 21 test projects
#   scripts/test-all.sh --integration-only  # run only the eleven SQL Server integration test projects
#   scripts/test-all.sh --unit-only         # run only the ten unit/architecture projects
#
# Exit codes:
#   0   all projects passed
#   1   invalid argument or script error
#   (non-zero from dotnet test propagates on first failure)

set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"

INTEGRATION_ONLY=false
UNIT_ONLY=false

for arg in "$@"; do
  case "$arg" in
    --integration-only) INTEGRATION_ONLY=true ;;
    --unit-only) UNIT_ONLY=true ;;
    --help|-h)
      echo "Usage: $0 [--integration-only | --unit-only]"
      echo "  --integration-only  Run only the nine SQL Server integration test projects."
      echo "  --unit-only         Run only the eight unit test projects + ArchitectureTests."
      exit 0
      ;;
    *)
      echo "Unknown argument: $arg" >&2
      echo "Usage: $0 [--integration-only | --unit-only]" >&2
      exit 1
      ;;
  esac
done

if [ "$INTEGRATION_ONLY" = true ] && [ "$UNIT_ONLY" = true ]; then
  echo "Cannot combine --integration-only and --unit-only" >&2
  exit 1
fi

run_test() {
  local project="$1"
  echo ""
  echo "========================================"
  echo "  Running: $project"
  echo "========================================"
  dotnet test "$ROOT/$project"
}

UNIT_PROJECTS=(
  "tests/Inventory.UnitTests"
  "tests/PlatformCore.UnitTests"
  "tests/MasterData.UnitTests"
  "tests/Procurement.UnitTests"
  "tests/Inbound.UnitTests"
  "tests/Finance.UnitTests"
  "tests/Sales.UnitTests"
  "tests/Shipping.UnitTests"
  "tests/Reporting.UnitTests"
  "tests/ArchitectureTests"
)

INTEGRATION_PROJECTS=(
  "tests/Inventory.IntegrationTests"
  "tests/PlatformCore.IntegrationTests"
  "tests/MasterData.IntegrationTests"
  "tests/Procurement.IntegrationTests"
  "tests/Inbound.IntegrationTests"
  "tests/Finance.IntegrationTests"
  "tests/Sales.IntegrationTests"
  "tests/Shipping.IntegrationTests"
  "tests/Fulfillment.IntegrationTests"
  "tests/Reporting.IntegrationTests"
  "tests/DemoData.IntegrationTests"
)

if [ "$INTEGRATION_ONLY" = true ]; then
  for project in "${INTEGRATION_PROJECTS[@]}"; do
    run_test "$project"
  done
elif [ "$UNIT_ONLY" = true ]; then
  for project in "${UNIT_PROJECTS[@]}"; do
    run_test "$project"
  done
else
  for project in "${UNIT_PROJECTS[@]}"; do
    run_test "$project"
  done
  for project in "${INTEGRATION_PROJECTS[@]}"; do
    run_test "$project"
  done
fi

echo ""
echo "All test projects passed."