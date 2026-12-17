# Multi-stage build: restore + publish with the .NET 10 SDK, run on the slim ASP.NET runtime.
# The .slnx solution format is not understood by older tooling, so we build the server project directly.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY 4OpenOrchestrator/Directory.Build.props 4OpenOrchestrator/
COPY 4OpenOrchestrator/FourOpen.Communication/ 4OpenOrchestrator/FourOpen.Communication/
COPY 4OpenOrchestrator/FourOpen.Orchestrator.Protocol/ 4OpenOrchestrator/FourOpen.Orchestrator.Protocol/
COPY 4OpenOrchestrator/FourOpen.Orchestrator.Core/Security/PeerTls.cs 4OpenOrchestrator/FourOpen.Orchestrator.Core/Security/
COPY FourOpen.Monitoring/ FourOpen.Monitoring/
COPY TLoginSvr.Net/ TLoginSvr.Net/
WORKDIR /src/TLoginSvr.Net
RUN dotnet publish TLogin.Server/TLogin.Server.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
EXPOSE 4816
ENTRYPOINT ["dotnet", "TLogin.Server.dll"]
