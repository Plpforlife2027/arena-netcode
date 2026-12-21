# The web service and the game server, as two small images from one file:
#   docker build --target api .
#   docker build --target server .
# Normally compose.yaml builds both.

# Stage 1: compile, with the full .NET SDK. None of this ends up in the images.
FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /repo
# Packages first: Docker reuses this layer until a project file changes.
COPY src/Arena.Shared/Arena.Shared.csproj src/Arena.Shared/
COPY src/Arena.Api/Arena.Api.csproj src/Arena.Api/
COPY src/Arena.Server/Arena.Server.csproj src/Arena.Server/
RUN dotnet restore src/Arena.Api && dotnet restore src/Arena.Server
COPY src/Arena.Shared src/Arena.Shared
COPY src/Arena.Api src/Arena.Api
COPY src/Arena.Server src/Arena.Server
RUN dotnet publish src/Arena.Api -c Release --no-restore -o /out/api \
 && dotnet publish src/Arena.Server -c Release --no-restore -o /out/server

# Stage 2: the web service, on HTTP port 8080.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS api
WORKDIR /app
COPY --from=build /out/api .
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=5s --timeout=3s --start-period=20s --retries=5 \
  CMD wget -qO /dev/null http://127.0.0.1:8080/health
ENTRYPOINT ["dotnet", "Arena.Api.dll"]

# Stage 3: the game server, on UDP port 9050. --public because in a container
# "this PC only" would mean this container only; what is reachable from
# outside is decided by the ports Docker opens.
FROM mcr.microsoft.com/dotnet/runtime:10.0-alpine AS server
WORKDIR /app
COPY --from=build /out/server .
USER $APP_UID
EXPOSE 9050/udp
ENTRYPOINT ["dotnet", "Arena.Server.dll"]
CMD ["9050", "--public"]
