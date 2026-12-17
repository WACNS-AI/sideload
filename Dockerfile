# syntax=docker/dockerfile:1
# IPAHub host image (linux/arm64 for the Oracle server; any TARGETARCH works).
# The SDK stage runs on the build machine's own architecture and cross-publishes for the target one, so an amd64 CI
# runner builds the arm64 image without emulation: the final stage has no RUN step.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src

# Restore first, from the project files only, so a code change does not invalidate the restore layer.
# NuGet packages live in a cache mount (one per architecture), not in an image layer.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/IPAHub.Domain/IPAHub.Domain.csproj src/IPAHub.Domain/
COPY src/IPAHub.Contracts/IPAHub.Contracts.csproj src/IPAHub.Contracts/
COPY src/IPAHub.Application/IPAHub.Application.csproj src/IPAHub.Application/
COPY src/IPAHub.Infrastructure/IPAHub.Infrastructure.csproj src/IPAHub.Infrastructure/
COPY src/IPAHub.Host/IPAHub.Host.csproj src/IPAHub.Host/
RUN --mount=type=cache,id=nuget-$TARGETARCH,target=/root/.nuget/packages,sharing=locked \
    dotnet restore src/IPAHub.Host/IPAHub.Host.csproj -a $TARGETARCH

# The repository layout is kept as is: IPAHub.Infrastructure.csproj embeds ..\..\database\migrations\*.sql, so the
# migrations must sit at /src/database/migrations or the image would ship without them.
COPY src/ src/
COPY database/migrations/ database/migrations/
# Publish restores again (no --no-restore): when the restore layer comes from the build cache but this machine's
# cache mount is empty, NuGet downloads the missing packages instead of failing.
RUN --mount=type=cache,id=nuget-$TARGETARCH,target=/root/.nuget/packages,sharing=locked \
    dotnet publish src/IPAHub.Host/IPAHub.Host.csproj -c Release -a $TARGETARCH -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
# The commit the image was built from; the CI passes it (deploy.yml, build-args GIT_SHA).
ARG GIT_SHA=unknown
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=8080 \
    APP_COMMIT=$GIT_SHA
EXPOSE 8080
# Liveness only (/health/live via Program.cs --healthcheck). deploy/setup.sh waits for "healthy" after a deploy, and
# the ipahub-heal cron job restarts the app container when it turns "unhealthy".
HEALTHCHECK --interval=30s --timeout=10s --start-period=120s --start-interval=5s --retries=3 \
    CMD ["dotnet", "IPAHub.Host.dll", "--healthcheck"]
# The aspnet image ships a non-root "app" user; APP_UID is 1654 in the .NET 8+ images (docs/deploy.md).
USER $APP_UID
ENTRYPOINT ["dotnet", "IPAHub.Host.dll"]
