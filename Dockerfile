# nsgHome – the release image: build with the .NET 10 SDK, run on the ASP.NET Core runtime as the user "app".
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG APP_VERSION=0.0.0-local
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORKDIR /src
COPY Directory.Build.props ./
COPY src/NsgHome.Connectors/NsgHome.Connectors.csproj src/NsgHome.Connectors/
COPY src/NsgHome.Web/NsgHome.Web.csproj src/NsgHome.Web/
RUN dotnet restore src/NsgHome.Web/NsgHome.Web.csproj
COPY src/ src/
RUN dotnet publish src/NsgHome.Web/NsgHome.Web.csproj --configuration Release --no-restore --output /app/publish \
        -p:UseAppHost=false -p:InformationalVersion="$APP_VERSION"

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ARG APP_VERSION=0.0.0-local
ARG VCS_REF=unknown
LABEL org.opencontainers.image.title="nsgHome" \
      org.opencontainers.image.description="Jalousien, Rollläden und Klimaanlage an einer Stelle bedienen" \
      org.opencontainers.image.version="$APP_VERSION" \
      org.opencontainers.image.revision="$VCS_REF"
ENV ASPNETCORE_URLS=http://+:8080 \
    HTTP_PORTS="" \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    NSGHOME_DATA_DIR=/data \
    TZ=Europe/Berlin
# curl for the health check, tzdata for the local time of history and weather.
RUN apt-get update \
 && apt-get install -y --no-install-recommends curl tzdata ca-certificates \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app/publish ./
RUN mkdir -p /data && chown -R app:app /data && chmod 0700 /data
USER app
EXPOSE 8080
VOLUME ["/data"]
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD curl -fsS http://127.0.0.1:8080/api/health || exit 1
ENTRYPOINT ["dotnet", "NsgHome.Web.dll"]
