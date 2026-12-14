# syntax=docker/dockerfile:1
# Images for the CourierTracking API, the Blazor Web app and the database migration bundle.
#   docker build --target api      -t courier-tracking/api .
#   docker build --target web      -t courier-tracking/web .
#   docker build --target migrator -t courier-tracking/migrator .
# The runtime images run as the unprivileged "app" user (UID 1654) that the .NET images provide, listen on port 8080
# over plain HTTP, and expect TLS to end at a reverse proxy or load balancer in front of them.

ARG DOTNET_VERSION=10.0

# ---------------------------------------------------------------- build
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
# Project files first, so the restore layer is reused until a dependency changes.
COPY global.json dotnet-tools.json CourierTracking.slnx ./
COPY src/CourierTracking.Domain/CourierTracking.Domain.csproj                 src/CourierTracking.Domain/
COPY src/CourierTracking.Contracts/CourierTracking.Contracts.csproj           src/CourierTracking.Contracts/
COPY src/CourierTracking.Application/CourierTracking.Application.csproj       src/CourierTracking.Application/
COPY src/CourierTracking.Infrastructure/CourierTracking.Infrastructure.csproj src/CourierTracking.Infrastructure/
COPY src/CourierTracking.Api/CourierTracking.Api.csproj                       src/CourierTracking.Api/
COPY src/CourierTracking.Web/CourierTracking.Web.csproj                       src/CourierTracking.Web/
RUN dotnet restore src/CourierTracking.Api/CourierTracking.Api.csproj \
 && dotnet restore src/CourierTracking.Web/CourierTracking.Web.csproj \
 && dotnet tool restore
COPY src/ src/
RUN dotnet publish src/CourierTracking.Api/CourierTracking.Api.csproj -c Release -o /out/api --no-restore /p:UseAppHost=false \
 && dotnet publish src/CourierTracking.Web/CourierTracking.Web.csproj -c Release -o /out/web --no-restore /p:UseAppHost=false

# ---------------------------------------------------------------- migration bundle
FROM build AS bundle
# A self-contained executable that applies pending EF Core migrations: ./efbundle --connection "<connection string>"
RUN dotnet ef migrations bundle --project src/CourierTracking.Infrastructure/CourierTracking.Infrastructure.csproj \
      --configuration Release --output /out/efbundle --force

# ---------------------------------------------------------------- runtime base
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS runtime
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    Logging__Json=true
EXPOSE 8080

# ---------------------------------------------------------------- api
FROM runtime AS api
WORKDIR /app
# Proof-of-delivery files live under /app/data; mount a volume there. The folder is created owned by the app user,
# so a new named volume starts writable.
RUN mkdir -p /app/data/private-files && chown -R "$APP_UID" /app/data
ENV FileStorage__RootPath=/app/data/private-files
COPY --from=build /out/api .
USER $APP_UID
ENTRYPOINT ["dotnet", "CourierTracking.Api.dll"]

# ---------------------------------------------------------------- web
FROM runtime AS web
WORKDIR /app
COPY --from=build /out/web .
USER $APP_UID
ENTRYPOINT ["dotnet", "CourierTracking.Web.dll"]

# ---------------------------------------------------------------- migrator
FROM runtime AS migrator
WORKDIR /app
COPY --from=bundle /out/efbundle .
USER $APP_UID
ENTRYPOINT ["./efbundle"]
