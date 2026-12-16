# Multi-stage build: restore + publish with the .NET 10 SDK, run on the slim ASP.NET runtime.
# The .slnx solution format is not understood by older tooling, so we build the server project directly.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./

COPY FourOpen.Orchestrator.Protocol/FourOpen.Orchestrator.Protocol.csproj FourOpen.Orchestrator.Protocol/
COPY FourOpen.Orchestrator.Data/FourOpen.Orchestrator.Data.csproj FourOpen.Orchestrator.Data/
COPY FourOpen.Orchestrator.Core/FourOpen.Orchestrator.Core.csproj FourOpen.Orchestrator.Core/
RUN dotnet restore FourOpen.Orchestrator.Core/FourOpen.Orchestrator.Core.csproj

COPY FourOpen.Orchestrator.Protocol/ FourOpen.Orchestrator.Protocol/
COPY FourOpen.Orchestrator.Data/ FourOpen.Orchestrator.Data/
COPY FourOpen.Orchestrator.Core/ FourOpen.Orchestrator.Core/
RUN dotnet publish FourOpen.Orchestrator.Core/FourOpen.Orchestrator.Core.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
EXPOSE 3615
ENTRYPOINT ["dotnet", "FourOpen.Orchestrator.Core.dll"]
