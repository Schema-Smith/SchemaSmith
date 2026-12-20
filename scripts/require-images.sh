# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
# Sourced. SchemaSmith's scripts pull no image: a moving tag pulled mid-run tests something nobody chose, and a pull can
# take an hour on a slow link. Every `docker run` says `--pull never`, nothing runs `docker pull`, and a script checks
# the images it needs before it starts anything, naming every one that is missing.

# <image>... : returns 1, after naming each missing image, when any is not on this machine.
ss_require_images() {
  local img missing=0
  for img in "$@"; do
    [ -n "$img" ] || continue
    if ! docker image inspect "$img" >/dev/null 2>&1; then
      echo "Image $img is not on this machine, and this script pulls nothing: ask for it." >&2
      missing=1
    fi
  done
  return $missing
}

# <directory> : the images its Dockerfile builds FROM, which `docker build` would otherwise pull, with each ARG's default
# put in (the scripts pass no --build-arg).
ss_dockerfile_bases() {
  awk 'toupper($1) == "ARG" { split($2, kv, "="); arg[kv[1]] = kv[2] }
       toupper($1) == "FROM" { img = $2; for (k in arg) gsub("\\$\\{" k "\\}", arg[k], img); print img }' "$1/Dockerfile"
}
