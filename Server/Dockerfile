# Multi-stage build for SailwindCoop.Server (.NET 10 headless WorldServer)
# Build from the repository root:
#   docker build -f Server/Dockerfile -t sailwindcoop-server .
# Run:
#   docker run -d --name sailwind-server -p 7777:7777/udp -v sailwind_world:/world sailwindcoop-server

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY libs/ libs/
COPY Net/ Net/
COPY Sync/ Sync/
COPY WorldServer/ WorldServer/
COPY Tools/Fixtures/ Tools/Fixtures/
COPY ServerContracts/ ServerContracts/
COPY Server/ Server/
COPY ServerPlugins/ ServerPlugins/
COPY LICENSE ./

RUN rm -rf Server/bin Server/obj \
    && dotnet publish Server/SailwindCoop.Server.csproj -c Release -o /app/publish --no-self-contained -p:PublishTrimmed=false \
    && mkdir -p /app/publish/server_plugins /tmp/worldmap-plugin \
    && dotnet build ServerPlugins/WorldMap/SailwindWorldMap.ServerPlugin.csproj -c Release -p:SailwindServerContractsDllPath=/app/publish/SailwindCoop.Server.Contracts.dll -p:OutDir=/tmp/worldmap-plugin/ -p:SkipServerBinCopy=true --nologo -v quiet \
    && cp /tmp/worldmap-plugin/SailwindWorldMap.ServerPlugin.dll /app/publish/server_plugins/SailwindWorldMap.ServerPlugin.dll \
    && rm -rf /tmp/worldmap-plugin

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish/ /app/
COPY Server/server.config.example.json /app/server.config.example.json
COPY LICENSE /app/LICENSE
COPY Server/docker-entrypoint.sh /app/docker-entrypoint.sh

RUN mkdir -p /world && chown app:app /world && chmod 777 /world

VOLUME ["/world"]
EXPOSE 7777/udp

# Starts as root only to take over worlds made by older images, then drops to an ordinary account.
ENTRYPOINT ["sh", "/app/docker-entrypoint.sh"]
CMD ["--world", "/world"]
