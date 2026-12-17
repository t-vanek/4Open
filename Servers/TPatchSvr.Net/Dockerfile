# Multi-stage build: restore + publish with the .NET 10 SDK, run on the slim ASP.NET runtime.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY 4OpenOrchestrator/Directory.Build.props 4OpenOrchestrator/
COPY 4OpenOrchestrator/FourOpen.Communication/ 4OpenOrchestrator/FourOpen.Communication/
COPY 4OpenOrchestrator/FourOpen.Orchestrator.Protocol/ 4OpenOrchestrator/FourOpen.Orchestrator.Protocol/
COPY 4OpenOrchestrator/FourOpen.Orchestrator.Core/Security/PeerTls.cs 4OpenOrchestrator/FourOpen.Orchestrator.Core/Security/
COPY FourOpen.Monitoring/ FourOpen.Monitoring/
COPY TPatchSvr.Net/ TPatchSvr.Net/
WORKDIR /src/TPatchSvr.Net
RUN dotnet publish TPatch.Server/TPatch.Server.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
EXPOSE 3715
ENTRYPOINT ["dotnet", "TPatch.Server.dll"]
