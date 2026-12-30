# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props nuget.config ./
COPY src/Platform/OmniHub.Platform.Abstractions/ src/Platform/OmniHub.Platform.Abstractions/
COPY src/Platform/OmniHub.Platform.Observability/ src/Platform/OmniHub.Platform.Observability/
COPY src/Host/OmniHub.EdgeProxy/ src/Host/OmniHub.EdgeProxy/

RUN dotnet publish src/Host/OmniHub.EdgeProxy/OmniHub.EdgeProxy.csproj \
    --configuration Release \
    --output /app/publish \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine AS runtime
RUN apk add --no-cache icu-libs tzdata

WORKDIR /app
COPY --from=build --chown=$APP_UID:$APP_UID /app/publish ./

ENV ASPNETCORE_URLS="http://+:8080" \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT="false" \
    DOTNET_EnableDiagnostics="0"

EXPOSE 8080
USER $APP_UID

HEALTHCHECK --interval=15s --timeout=3s --start-period=10s --retries=3 \
    CMD wget -qO- http://127.0.0.1:8080/health || exit 1

ENTRYPOINT ["dotnet", "OmniHub.EdgeProxy.dll"]
