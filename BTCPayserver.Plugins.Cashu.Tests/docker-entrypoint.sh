#!/bin/sh
set -e

set -- --filter-trait "Category=Integration"
if [ -n "$TEST_FILTERS" ]; then
  # Microsoft.Testing.Platform's --filter preserves VSTest filter expressions.
  set -- --filter "$TEST_FILTERS"
fi

dotnet "bin/${CONFIGURATION_NAME:-Release}/net10.0/BTCPayserver.Plugins.Cashu.Tests.dll" "$@" \
  --output Detailed --show-stdout Failed --show-stderr Failed --progress on --ansi off \
  --report-gh --xunit-diagnostics on --long-running 180 < /dev/null
