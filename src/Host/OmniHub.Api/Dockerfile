# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props nuget.config ./
COPY src/Platform/ src/Platform/
COPY src/Modules/ src/Modules/
COPY src/Host/OmniHub.Api/ src/Host/OmniHub.Api/

RUN dotnet publish src/Host/OmniHub.Api/OmniHub.Api.csproj \
    --configuration Release \
    --output /app/publish \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine AS runtime
RUN apk add --no-cache icu-libs tzdata \
    && mkdir -p /var/lib/omnihub/storage \
    && chown -R $APP_UID:$APP_UID /var/lib/omnihub

WORKDIR /app
COPY --from=build --chown=$APP_UID:$APP_UID /app/publish ./

ENV ASPNETCORE_URLS="http://+:8080" \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT="false" \
    DOTNET_EnableDiagnostics="0" \
    Storage__LocalRootPath="/var/lib/omnihub/storage"

EXPOSE 8080
USER $APP_UID

HEALTHCHECK --interval=15s --timeout=3s --start-period=15s --retries=3 \
    CMD wget -qO- http://127.0.0.1:8080/health || exit 1

ENTRYPOINT ["dotnet", "OmniHub.Api.dll"]
