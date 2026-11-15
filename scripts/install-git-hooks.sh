#!/usr/bin/env bash
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
# Installs the pre-push hook into this clone (it is not shared through the repository's config).
cd "$(dirname "$0")/.." || exit 1
hooks=$(git rev-parse --git-path hooks)
mkdir -p "$hooks"
cp scripts/git-hooks/pre-push "$hooks/pre-push"
chmod +x "$hooks/pre-push"
echo "Installed $hooks/pre-push"
