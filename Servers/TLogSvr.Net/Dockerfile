FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY 4OpenOrchestrator/Directory.Build.props 4OpenOrchestrator/
COPY 4OpenOrchestrator/FourOpen.Communication/ 4OpenOrchestrator/FourOpen.Communication/
COPY 4OpenOrchestrator/FourOpen.Orchestrator.Protocol/ 4OpenOrchestrator/FourOpen.Orchestrator.Protocol/
COPY 4OpenOrchestrator/FourOpen.Orchestrator.Core/Security/PeerTls.cs 4OpenOrchestrator/FourOpen.Orchestrator.Core/Security/
COPY FourOpen.Monitoring/ FourOpen.Monitoring/
COPY TLogSvr.Net/TLog.Server/ TLogSvr.Net/TLog.Server/
RUN dotnet publish TLogSvr.Net/TLog.Server/TLog.Server.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "TLog.Server.dll"]
