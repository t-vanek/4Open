FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY 4OpenOrchestrator/Directory.Build.props 4OpenOrchestrator/
COPY 4OpenOrchestrator/FourOpen.Orchestrator.Protocol/ 4OpenOrchestrator/FourOpen.Orchestrator.Protocol/
COPY 4OpenOrchestrator/FourOpen.Orchestrator.Core/Security/PeerTls.cs 4OpenOrchestrator/FourOpen.Orchestrator.Core/Security/
COPY FourOpen.Monitoring/ FourOpen.Monitoring/
COPY 4OpenOrchestrator/FourOpen.Communication/ 4OpenOrchestrator/FourOpen.Communication/
COPY 4OpenOrchestrator/FourOpen.Agent.Contracts/ 4OpenOrchestrator/FourOpen.Agent.Contracts/
COPY 4OpenOrchestrator/FourOpen.Orchestrator.Operations/ContainerWire.cs 4OpenOrchestrator/FourOpen.Orchestrator.Operations/
COPY 4OpenAgent/FourOpen.Agent.Worker/ 4OpenAgent/FourOpen.Agent.Worker/
RUN dotnet publish 4OpenAgent/FourOpen.Agent.Worker/FourOpen.Agent.Worker.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS="" DOTNET_EnableDiagnostics=0
RUN mkdir -m 0700 /var/lib/4open-agent && chown "$APP_UID" /var/lib/4open-agent
USER $APP_UID
ENTRYPOINT ["dotnet", "FourOpen.Agent.Worker.dll"]
