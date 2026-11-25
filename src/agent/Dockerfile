# Multi-stage production build for Heimdall Industrial Edge Agent (.NET 10)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /src

# Copy Directory.Build.props and project files for layer caching
COPY Directory.Build.props ./
COPY src/shared/Heimdall.Contracts/Heimdall.Contracts.csproj ./src/shared/Heimdall.Contracts/
COPY src/shared/lua-sandbox/Heimdall.Lua.Sandbox.csproj ./src/shared/lua-sandbox/
COPY src/agent/Heimdall.Agent.Daemon/Heimdall.Agent.Daemon.csproj ./src/agent/Heimdall.Agent.Daemon/

# Restore dependencies
RUN dotnet restore src/agent/Heimdall.Agent.Daemon/Heimdall.Agent.Daemon.csproj

# Copy application source code
COPY src/shared/ ./src/shared/
COPY src/agent/ ./src/agent/

# Dev and debug features (HEIMDALL_DEV) are compiled in only when this is true; release images keep the default
# false. docker-compose.staging.yml sets it to true (a dev-feature build with dev features switched off at run time,
# debug features on). docs/guide/CONFIGURATION_REFERENCE.md, "Build-time dev features".
ARG HEIMDALL_DEV_FEATURES=false

# Publish optimized Release output
RUN dotnet publish src/agent/Heimdall.Agent.Daemon/Heimdall.Agent.Daemon.csproj \
    -c Release \
    -p:HeimdallDevFeatures=${HEIMDALL_DEV_FEATURES} \
    -o /app/publish \
    /p:UseAppHost=false

# Production runtime container
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final

WORKDIR /app

# Create unprivileged system user for edge security
RUN groupadd -g 10002 heimdall-agent && \
    useradd -u 10002 -g heimdall-agent -m -s /bin/false heimdall-agent

COPY --from=build --chown=heimdall-agent:heimdall-agent /app/publish .

USER heimdall-agent

EXPOSE 5998

ENV DOTNET_ENVIRONMENT=Production
ENV AGENT_URLS=http://0.0.0.0:5998

ENTRYPOINT ["dotnet", "Heimdall.Agent.Daemon.dll"]
