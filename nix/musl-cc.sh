#!/usr/bin/env bash
# NativeAOT invokes the linker with --target=<triple>, which the musl gcc
# driver rejects. Drop only that argument and delegate everything else.
set -euo pipefail

gcc=${MUSL_GCC:-x86_64-unknown-linux-musl-gcc}

args=()
for arg in "$@"; do
  [[ $arg == --target=* ]] && continue
  args+=("$arg")
done

exec "$gcc" "${args[@]}"
