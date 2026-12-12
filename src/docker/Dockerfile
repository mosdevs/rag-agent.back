# Keep the repository SDK unchanged; image digests were resolved from the official registries.
FROM mcr.microsoft.com/dotnet/sdk:10.0.100-rc.2-noble@sha256:ed46c853a4f100ba7aab2394e9fb9f9b8989e93346b04632dbce11e5da7623d8 AS sdk
WORKDIR /source
COPY global.json Directory.Build.props Directory.Packages.props ./

# Source-only edits reuse the dependency layer. Keep the original project paths so
# central package management and transitive ProjectReferences resolve identically.
FROM sdk AS restore
ARG SERVICE
COPY src/CRA.Shared.Kernel/CRA.Shared.Kernel.csproj src/CRA.Shared.Kernel/
COPY src/CRA.Shared.Messaging/CRA.Shared.Messaging.csproj src/CRA.Shared.Messaging/
COPY src/CRA.Shared.Observability/CRA.Shared.Observability.csproj src/CRA.Shared.Observability/
COPY src/CRA.AuthService/Domain/CRA.AuthService.Domain.csproj src/CRA.AuthService/Domain/
COPY src/CRA.AuthService/Application/CRA.AuthService.Application.csproj src/CRA.AuthService/Application/
COPY src/CRA.AuthService/Infrastructure/CRA.AuthService.Infrastructure.csproj src/CRA.AuthService/Infrastructure/
COPY src/CRA.AuthService/Api/CRA.AuthService.Api.csproj src/CRA.AuthService/Api/
COPY src/CRA.ChatService/Domain/CRA.ChatService.Domain.csproj src/CRA.ChatService/Domain/
COPY src/CRA.ChatService/Application/CRA.ChatService.Application.csproj src/CRA.ChatService/Application/
COPY src/CRA.ChatService/Infrastructure/CRA.ChatService.Infrastructure.csproj src/CRA.ChatService/Infrastructure/
COPY src/CRA.ChatService/Api/CRA.ChatService.Api.csproj src/CRA.ChatService/Api/
COPY src/CRA.FileService/Domain/CRA.FileService.Domain.csproj src/CRA.FileService/Domain/
COPY src/CRA.FileService/Application/CRA.FileService.Application.csproj src/CRA.FileService/Application/
COPY src/CRA.FileService/Infrastructure/CRA.FileService.Infrastructure.csproj src/CRA.FileService/Infrastructure/
COPY src/CRA.FileService/Api/CRA.FileService.Api.csproj src/CRA.FileService/Api/
COPY src/CRA.ApiGateway/CRA.ApiGateway.csproj src/CRA.ApiGateway/
RUN case "$SERVICE" in AuthService|ChatService|FileService) project="src/CRA.$SERVICE/Api/CRA.$SERVICE.Api.csproj" ;; ApiGateway) project="src/CRA.ApiGateway/CRA.ApiGateway.csproj" ;; *) exit 1 ;; esac \
    && dotnet restore "$project"

FROM restore AS build
ARG SERVICE
COPY src/ ./src/
RUN case "$SERVICE" in AuthService|ChatService|FileService) project="src/CRA.$SERVICE/Api/CRA.$SERVICE.Api.csproj" ;; ApiGateway) project="src/CRA.ApiGateway/CRA.ApiGateway.csproj" ;; *) exit 1 ;; esac \
    && dotnet publish "$project" --no-restore --configuration Release --output /publish /p:UseAppHost=false /p:PublishSingleFile=false

# Installing the pinned design tool does not depend on application source.
FROM sdk AS ef-tools
ENV DOTNET_ROLL_FORWARD=Major DOTNET_ROLL_FORWARD_TO_PRERELEASE=1
RUN dotnet tool install dotnet-ef --version 9.0.3 --tool-path /tools

FROM build AS migration-build
ARG SERVICE
ENV DOTNET_ROLL_FORWARD=Major DOTNET_ROLL_FORWARD_TO_PRERELEASE=1
COPY --from=ef-tools /tools /tools
RUN case "$SERVICE" in AuthService|ChatService|FileService) ;; *) exit 1 ;; esac \
    && /tools/dotnet-ef migrations script --idempotent --configuration Release --no-build \
       --project "src/CRA.$SERVICE/Infrastructure" --startup-project "src/CRA.$SERVICE/Infrastructure" \
       --output /migration.sql \
    && sed -i '1s/^\xEF\xBB\xBF//' /migration.sql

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
