#!/usr/bin/env bash
# Package only published applications and public configuration. Never include a live runtime directory.
set -euo pipefail
if [ "$#" -ne 2 ] && { [ "$#" -ne 4 ] || [ "$3" != "--sdk-archive" ]; }; then
    echo "Usage: bash release.sh OUTPUT_DIRECTORY RELEASE_SIGNING_KEY [--sdk-archive ASPNET_BASE_DIGEST]" >&2
    exit 2
fi
if [[ -z "$1" || "$1" == *$'\n'* || "$2" == *$'\n'* ]]; then
    echo "Expected a release directory and signing key" >&2
    exit 2
fi
output=$(realpath -ms -- "$1")
resolved=$(realpath -m -- "$1")
if [[ "$output" != "$resolved" || -L "$output" || ( -e "$output" && ! -d "$output" ) ]]; then
    echo "The release directory must not be a file or symbolic link" >&2
    exit 2
fi
if [[ -d "$output" ]]; then
    first=$(find "$output" -mindepth 1 -maxdepth 1 -print -quit)
    if [[ -n "$first" ]]; then
        echo "Choose a new or empty release directory" >&2
        exit 2
    fi
fi
key=$(realpath -e -- "$2")
[[ -f "$key" && -r "$key" ]] || { echo "Expected a readable signing key" >&2; exit 2; }
openssl pkey -in "$key" -check -noout >/dev/null

# Keep both packages private until both signatures have been verified. A sibling
# staging directory permits a single rename, even when TMPDIR is on another disk.
parent=$(dirname -- "$output")
mkdir -p -- "$parent"
work=$(mktemp -d -- "$parent/.4open-release.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
publish="$work/publish"
mkdir "$publish" "$work/4OpenAgent" "$work/4OpenAdmin"
openssl pkey -in "$key" -pubout -out "$publish/release.pem"
# A valid key need not support the digest used by the package verifier.
openssl dgst -sha256 -sign "$key" -out /dev/null "$publish/release.pem"
cd -- "$(dirname -- "$0")"
cp bootstrap.py compose.yaml catalog.example.json upgrade.example.json smoke.yaml 4Open-Europe.example.yaml README.md "$work/4OpenAgent"
if [ "$#" -eq 4 ]; then
    platform=linux-amd64
    python3 -B sdk_images.py "$work/4OpenAgent" "$4"
else
    bash build-local.sh
    images=(open-local/agent:dev open-local/helper:dev open-local/host:dev)
    platform=$(docker image inspect --format '{{.Os}}-{{.Architecture}}' open-local/agent:dev)
    [[ "$platform" =~ ^[a-z0-9._-]+-[a-z0-9._-]+$ ]] || { echo "Invalid image platform" >&2; exit 1; }
    docker image inspect --format '{{.Id}}' "${images[@]}" > "$work/4OpenAgent/image-ids"
    docker image save -o "$work/4OpenAgent/images.tar" "${images[@]}"
fi
dotnet publish "../../Tools/4OpenAdmin/src/4OpenAdmin.Console" -c Release -p:UseAppHost=false -o "$work/4OpenAdmin"
cp README.md "$work/4OpenAdmin/"
for component in 4OpenAgent 4OpenAdmin; do
    archive="$publish/$component-pilot.tar.gz"
    if [ "$component" = 4OpenAgent ]; then archive="$publish/$component-$platform-pilot.tar.gz"; fi
    tar -C "$work" -czf "$archive" "$component"
    openssl dgst -sha256 -sign "$key" -out "$archive.sig" "$archive"
    openssl dgst -sha256 -verify "$publish/release.pem" -signature "$archive.sig" "$archive"
done

# No copy fallback and no nesting into a directory populated by a competing release.
if [[ -d "$output" ]]; then chmod --reference="$output" "$publish"; fi
python3 -I -c 'import os, sys; os.rename(sys.argv[1], sys.argv[2])' "$publish" "$output"
sha256sum "$output/4OpenAgent-$platform-pilot.tar.gz" "$output/4OpenAdmin-pilot.tar.gz"
