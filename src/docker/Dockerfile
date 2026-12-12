# Keep the repository SDK unchanged; image digests were resolved from the official registries.
FROM mcr.microsoft.com/dotnet/sdk:10.0.100-rc.2-noble@sha256:ed46c853a4f100ba7aab2394e9fb9f9b8989e93346b04632dbce11e5da7623d8 AS build
ARG SERVICE
WORKDIR /source
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/ ./src/
RUN case "$SERVICE" in AuthService|ChatService|FileService) project="src/CRA.$SERVICE/Api/CRA.$SERVICE.Api.csproj" ;; ApiGateway) project="src/CRA.ApiGateway/CRA.ApiGateway.csproj" ;; *) exit 1 ;; esac \
    && dotnet restore "$project" \
    && dotnet publish "$project" --no-restore --configuration Release --output /publish /p:UseAppHost=false /p:PublishSingleFile=false

FROM build AS migration-build
ARG SERVICE
ENV DOTNET_ROLL_FORWARD=Major DOTNET_ROLL_FORWARD_TO_PRERELEASE=1
RUN case "$SERVICE" in AuthService|ChatService|FileService) ;; *) exit 1 ;; esac \
    && dotnet tool install dotnet-ef --version 9.0.3 --tool-path /tools \
    && /tools/dotnet-ef migrations script --idempotent --configuration Release --no-build \
       --project "src/CRA.$SERVICE/Infrastructure" --startup-project "src/CRA.$SERVICE/Infrastructure" \
       --output /migration.sql

# An operator starts migrations separately. APIs never execute migrations on startup.
FROM postgres:17.7-bookworm@sha256:86e0b703649d7a792bd9243ee28afc9d8f7c6b2b5638077c9d6882d4d472bbfd AS migrations
COPY --from=migration-build /migration.sql /migrations/migration.sql
COPY src/docker/migrate.sh /migrations/migrate.sh
USER postgres
ENTRYPOINT ["/bin/sh", "/migrations/migrate.sh"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0.0-rc.2-noble@sha256:5b201bc57156a9f70d58a86112dc7a8217cf3a885740a8fe914b0782ee09647e AS runtime
ARG SERVICE
ENV CRA_SERVICE=$SERVICE ASPNETCORE_HTTP_PORTS=8080 ASPNETCORE_ENVIRONMENT=Production DOTNET_EnableDiagnostics=0
WORKDIR /app
COPY --from=build --chown=app:app /publish/ ./
COPY --chown=app:app src/docker/entrypoint.sh src/docker/healthcheck.sh ./
USER app
EXPOSE 8080 8443
HEALTHCHECK --interval=10s --timeout=3s --start-period=30s --retries=5 CMD ["/bin/bash", "/app/healthcheck.sh"]
ENTRYPOINT ["/bin/sh", "/app/entrypoint.sh"]
