#!/usr/bin/env bash
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
# Runs packaging/install/install.sh, piped as users pipe it, under each shell named, against a fake release: curl and
# uname are stand-ins, so no network is used and both a Linux and a macOS bundle can be installed on one machine. The
# macOS case has no ICU libraries in its bundle and only shasum on its PATH, as on a Mac without coreutils.
# Usage: run-tests.sh <shell>...   (every shell named must be installed: a missing one fails, it is not skipped)
set -u
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT="$DIR/../install.sh"
[ "$#" -gt 0 ] || { echo "usage: $0 <shell>..."; exit 2; }

WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
VERSION=9.9.9
TOOLS="SchemaQuench SchemaTongs DataTongs SchemaShears"

# A release: one bundle per RID and the SHA256SUMS beside them.
mkdir -p "$WORK/release"
for rid in linux-x64 osx-arm64; do
  mkdir -p "$WORK/bundle-$rid"
  for t in $TOOLS; do printf '#!/bin/sh\necho %s\n' "$t" > "$WORK/bundle-$rid/$t"; done
  case "$rid" in linux-*) : > "$WORK/bundle-$rid/libicudata.so.72"; : > "$WORK/bundle-$rid/libicuuc.so.72" ;; esac
  tar -czf "$WORK/release/SchemaSmith-$VERSION-$rid.tar.gz" -C "$WORK/bundle-$rid" .
done
(cd "$WORK/release" && sha256sum ./*.tar.gz | sed 's#  \./#  #' > SHA256SUMS)

# The stand-ins. curl copies the release file a URL names to the -o path; uname answers as $FAKE_OS / $FAKE_ARCH.
mkdir -p "$WORK/shim"
cat > "$WORK/shim/curl" <<EOF
#!/bin/sh
out=""; url=""
while [ "\$#" -gt 0 ]; do
  case "\$1" in -o) out=\$2; shift ;; https://*) url=\$1 ;; esac
  shift
done
[ -f "$WORK/release/\${url##*/}" ] || exit 22
cp "$WORK/release/\${url##*/}" "\$out"
EOF
cat > "$WORK/shim/uname" <<'EOF'
#!/bin/sh
case "$1" in -s) echo "$FAKE_OS" ;; -m) echo "$FAKE_ARCH" ;; *) echo "$FAKE_OS" ;; esac
EOF
REAL_SHA=$(command -v sha256sum)
cat > "$WORK/shim/shasum" <<EOF
#!/bin/sh
[ "\$1" = "-a" ] && [ "\$2" = "256" ] || exit 2
"$REAL_SHA" "\$3"
EOF
chmod +x "$WORK/shim/"*

# The macOS PATH: links to what install.sh runs, without sha256sum, so it must take the shasum branch.
mkdir -p "$WORK/macpath"
for c in mktemp rm mkdir tar gzip install awk sed tr basename id cat grep cp; do
  ln -s "$(command -v "$c")" "$WORK/macpath/$c"
done

fails=0
for shell in "$@"; do
  shell_path=$(command -v "$shell") || { echo "FAIL - $shell is not installed"; fails=$((fails+1)); continue; }
  for case in linux osx; do
    if [ "$case" = linux ]; then os=Linux; arch=x86_64; path="$WORK/shim:$PATH"; libs=2
    else os=Darwin; arch=arm64; path="$WORK/shim:$WORK/macpath"; libs=0; fi
    dest="$WORK/out-$shell-$case"
    log="$WORK/log-$shell-$case"
    env -i HOME="$WORK" PATH="$path" FAKE_OS=$os FAKE_ARCH=$arch INSTALL_VERSION=$VERSION INSTALL_DIR="$dest" \
      "$shell_path" < "$SCRIPT" > "$log" 2>&1
    rc=$?
    missing=""
    for t in $TOOLS; do
      lower=$(printf '%s' "$t" | tr '[:upper:]' '[:lower:]')
      [ -x "$dest/$lower" ] || missing="$missing $lower"
    done
    got_libs=$(find "$dest" -maxdepth 1 -name 'libicu*.so.*' 2>/dev/null | wc -l | tr -d ' ')
    if [ "$rc" -eq 0 ] && [ -z "$missing" ] && [ "$got_libs" -eq "$libs" ]; then
      echo "ok   - $shell, $case: four tools and $libs ICU libraries installed"
    else
      echo "FAIL - $shell, $case: exit $rc, missing:${missing:- none}, ICU libraries $got_libs of $libs"
      sed 's/^/       /' "$log" | tail -5
      fails=$((fails+1))
    fi
  done
done
[ "$fails" -eq 0 ] && echo "all install.sh cases passed" || echo "$fails install.sh case(s) failed"
[ "$fails" -eq 0 ]
