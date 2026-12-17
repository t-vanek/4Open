#!/usr/bin/env bash
# Build the same runtime stages when BuildKit cannot reach NuGet.
set -euo pipefail
cd "$(dirname "$0")/../.."
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
publish_component() {
    local name="$1" project="$2" dockerfile="$3"
    dotnet publish "$project" -c Release -o "$work/$name/app"
    chmod -R a+rX "$work/$name/app"
    sed -n '/^FROM mcr.microsoft.com\/dotnet\/aspnet/,$p' "$dockerfile" |
        sed 's|^COPY --from=build /app .|COPY app/ .|' > "$work/$name/Dockerfile"
    docker build -t "open-local/$name:dev" "$work/$name"
}
publish_component agent Servers/4OpenAgent/FourOpen.Agent.Worker Servers/4OpenAgent/Dockerfile
publish_component helper Servers/4OpenOrchestrator/FourOpen.Orchestrator.Docker Servers/4OpenOrchestrator/Dockerfile.control-helper
publish_component host Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host Servers/4OpenOrchestrator/Dockerfile.admin
