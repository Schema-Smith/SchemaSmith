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
       toupper($1) == "FROM" { i = 2; while ($i ~ /^--/) i++; img = $i; for (k in arg) gsub("\\$\\{" k "\\}", arg[k], img)
                               if (!(img in stage)) print img
                               if (toupper($(i + 1)) == "AS") stage[$(i + 2)] = 1 }' "$1/Dockerfile"
}

# <image:tag> : returns 1 when the local copy of a moving tag is not the one the registry serves now, or the registry
# cannot be asked, naming the local copy's date. Reads the registry's manifest; pulls nothing.
ss_latest_is_current() {
  local img="$1" remote local_digests created
  created=$(docker image inspect "$img" --format '{{.Created}}' 2>/dev/null | cut -c1-10)
  remote=$(timeout 60 docker buildx imagetools inspect "$img" --format '{{json .Manifest.Digest}}' 2>/dev/null | tr -d '"')
  if [ -z "$remote" ]; then
    echo "  !! could not ask the registry which $img it serves now; the local copy is from $created" >&2
    return 1
  fi
  local_digests=$(docker image inspect "$img" --format '{{range .RepoDigests}}{{.}} {{end}}' 2>/dev/null)
  case " $local_digests" in
    *"@$remote "*) return 0 ;;
  esac
  echo "  !! $img has moved in the registry since the local copy ($created): ask for a pull of $img" >&2
  return 1
}
