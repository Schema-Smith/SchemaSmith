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

# A sweep's container names are fixed, so a name says which leg a container is and not whose. A run labels every server it
# starts with this, and removes by the label, so it never ends a server another run is testing on.
SS_RUN_LABEL=${SS_RUN_LABEL:-"schemasmith.run=$(date +%Y%m%d-%H%M%S)-$$"}

# [name] : removes the containers this run started, with their volumes; with a name, only that one.
ss_remove_own() {
  local ids
  ids=$(docker ps -aq --filter "label=$SS_RUN_LABEL" ${1:+--filter "name=^$1\$"})
  [ -z "$ids" ] || docker rm -fv $ids >/dev/null 2>&1
}

# <name>... : returns 1, after naming each, when a container of one of these names exists. This run did not start it.
ss_names_free() {
  local name state taken=0
  for name in "$@"; do
    state=$(docker ps -a --filter "name=^$name\$" --format '{{.Status}}')
    [ -n "$state" ] || continue
    echo "A container named $name exists ($state), and another run may be using it. If none is, remove it: docker rm -fv $name" >&2
    taken=1
  done
  return $taken
}

# <directory> : the images its Dockerfile builds FROM, which `docker build` would otherwise pull, with each ARG's default
# put in (the scripts pass no --build-arg).
ss_dockerfile_bases() {
  awk 'toupper($1) == "ARG" { split($2, kv, "="); arg[kv[1]] = kv[2] }
       toupper($1) == "FROM" { i = 2; while ($i ~ /^--/) i++; img = $i; for (k in arg) gsub("\\$\\{" k "\\}", arg[k], img)
                               if (!(img in stage)) print img
                               if (toupper($(i + 1)) == "AS") stage[$(i + 2)] = 1 }' "$1/Dockerfile"
}

# <image:tag> : the engine version the registry serves under a tag now, from its image config (PG_VERSION, MYSQL_VERSION,
# MARIADB_VERSION), so a moving tag is read as it is today with no pull and no local copy. Prints nothing when the
# registry cannot be asked.
ss_registry_version() {
  timeout 60 docker buildx imagetools inspect "$1" --format '{{range (index .Image "linux/amd64").Config.Env}}{{println .}}{{end}}' 2>/dev/null \
    | grep -E '^(PG|MYSQL|MARIADB)_VERSION=' | head -1 | sed -E 's/^[A-Z_]+=([0-9]+:)?//' | grep -oE '^[0-9]+(\.[0-9]+)+'
}
