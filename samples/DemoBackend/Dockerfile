# syntax=docker/dockerfile:1
# Build from the repository root:  docker build -f samples/DemoBackend/Dockerfile -t sluice-demo-backend .

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY samples/DemoBackend/DemoBackend.csproj samples/DemoBackend/
RUN dotnet restore samples/DemoBackend/DemoBackend.csproj -a $TARGETARCH
COPY samples/DemoBackend/ samples/DemoBackend/
RUN dotnet publish samples/DemoBackend/DemoBackend.csproj -c Release -a $TARGETARCH --no-restore -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS final
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "DemoBackend.dll"]
