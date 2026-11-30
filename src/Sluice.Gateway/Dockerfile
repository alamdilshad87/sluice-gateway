# syntax=docker/dockerfile:1
# Build from the repository root:  docker build -f src/Sluice.Gateway/Dockerfile -t sluice-gateway .
# Multi-arch:                      docker buildx build --platform linux/amd64,linux/arm64 -f src/Sluice.Gateway/Dockerfile .
#
# The SDK stage always runs on the build machine's own architecture ($BUILDPLATFORM) and
# cross-compiles for $TARGETARCH, so arm64 images build fast on amd64 (no QEMU emulation of the SDK).

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src

# Restore first (cached until a project file changes).
COPY src/Sluice.Gateway/Sluice.Gateway.csproj src/Sluice.Gateway/
COPY src/Sluice.RateLimiting/Sluice.RateLimiting.csproj src/Sluice.RateLimiting/
RUN dotnet restore src/Sluice.Gateway/Sluice.Gateway.csproj -a $TARGETARCH

COPY src/ src/
RUN dotnet publish src/Sluice.Gateway/Sluice.Gateway.csproj -c Release -a $TARGETARCH --no-restore -o /app /p:UseAppHost=false

# Chiseled = distroless Ubuntu: no shell or package manager, runs as non-root "app" user.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS final
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=0
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Sluice.Gateway.dll"]
