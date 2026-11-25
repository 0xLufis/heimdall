# Multi-stage production build for the Heimdall backend: REST API, SignalR hub, embedded MQTT broker (.NET 10)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /src

# Copy Directory.Build.props and project files for layer caching
COPY Directory.Build.props ./
COPY src/shared/Heimdall.Contracts/Heimdall.Contracts.csproj ./src/shared/Heimdall.Contracts/
COPY src/shared/Heimdall.Shared/Heimdall.Shared.csproj ./src/shared/Heimdall.Shared/
COPY src/backend/Heimdall.Infrastructure/Heimdall.Infrastructure.csproj ./src/backend/Heimdall.Infrastructure/
COPY src/backend/Heimdall.Backend.Api/Heimdall.Backend.Api.csproj ./src/backend/Heimdall.Backend.Api/

# Restore dependencies
RUN dotnet restore src/backend/Heimdall.Backend.Api/Heimdall.Backend.Api.csproj

# Copy application source code
COPY src/shared/ ./src/shared/
COPY src/backend/ ./src/backend/

# Dev and debug features (HEIMDALL_DEV) are compiled in only when this is true; release images keep the default
# false. docker-compose.staging.yml sets it to true (a dev-feature build with dev features switched off at run time,
# debug features on). docs/guide/CONFIGURATION_REFERENCE.md, "Build-time dev features".
ARG HEIMDALL_DEV_FEATURES=false

# Publish optimized Release output
RUN dotnet publish src/backend/Heimdall.Backend.Api/Heimdall.Backend.Api.csproj \
    -c Release \
    -p:HeimdallDevFeatures=${HEIMDALL_DEV_FEATURES} \
    -o /app/publish \
    /p:UseAppHost=false

# Production runtime container
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final

WORKDIR /app

# Create unprivileged system user for zero-trust security
RUN groupadd -g 10001 heimdall && \
    useradd -u 10001 -g heimdall -m -s /bin/false heimdall

COPY --from=build --chown=heimdall:heimdall /app/publish .

USER heimdall

EXPOSE 5001 5099 1883

ENV ASPNETCORE_ENVIRONMENT=Production
ENV ASPNETCORE_URLS=http://+:5001;http://+:5099

ENTRYPOINT ["dotnet", "Heimdall.Backend.Api.dll"]
