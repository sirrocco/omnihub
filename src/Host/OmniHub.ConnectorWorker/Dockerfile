# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props nuget.config ./
COPY src/Platform/ src/Platform/
COPY src/Modules/Catalog/OmniHub.Catalog.Contracts/ src/Modules/Catalog/OmniHub.Catalog.Contracts/
COPY src/Modules/Integrations/OmniHub.Integrations.Contracts/ src/Modules/Integrations/OmniHub.Integrations.Contracts/
COPY src/Modules/Inventory/OmniHub.Inventory.Contracts/ src/Modules/Inventory/OmniHub.Inventory.Contracts/
COPY src/Modules/Orders/OmniHub.Orders.Contracts/ src/Modules/Orders/OmniHub.Orders.Contracts/
COPY src/Modules/Shipping/OmniHub.Shipping.Contracts/ src/Modules/Shipping/OmniHub.Shipping.Contracts/
COPY src/Connectors/ src/Connectors/
COPY src/Host/OmniHub.ConnectorWorker/ src/Host/OmniHub.ConnectorWorker/

RUN dotnet publish src/Host/OmniHub.ConnectorWorker/OmniHub.ConnectorWorker.csproj \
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

HEALTHCHECK --interval=15s --timeout=3s --start-period=15s --retries=3 \
    CMD wget -qO- http://127.0.0.1:8080/health || exit 1

ENTRYPOINT ["dotnet", "OmniHub.ConnectorWorker.dll"]
