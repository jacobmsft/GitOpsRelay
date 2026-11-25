# Build with the SDK version pinned in global.json, then run on the smaller ASP.NET runtime image.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/GitOpsRelay.Server/GitOpsRelay.Server.csproj -c Release -o /app -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
# git and ssh are only needed for local-path or SSH remotes; HTTPS remotes are read without them.
RUN apt-get update \
    && apt-get install -y --no-install-recommends git openssh-client \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir /data \
    && chown "$APP_UID" /data
WORKDIR /app
COPY --from=build /app .
# Only used with GITOPSRELAY_STORAGE_MODE=sqlite; mount a volume at /data to keep it across containers.
ENV GITOPSRELAY_SQLITE_PATH=/data/gitopsrelay.db
# Run as the image's built-in non-root user.
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "GitOpsRelay.Server.dll"]
