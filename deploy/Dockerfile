FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8 AS runtime
WORKDIR /app
USER 1654:1654

# Build the API from the repository root. Restore inputs are cached separately from source.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS api-restore
WORKDIR /source
COPY global.json ./
COPY src/RetailFlow.Api/RetailFlow.Api.csproj src/RetailFlow.Api/packages.lock.json src/RetailFlow.Api/
COPY src/RetailFlow.Application/RetailFlow.Application.csproj src/RetailFlow.Application/packages.lock.json src/RetailFlow.Application/
COPY src/RetailFlow.Domain/RetailFlow.Domain.csproj src/RetailFlow.Domain/packages.lock.json src/RetailFlow.Domain/
COPY src/RetailFlow.Infrastructure/RetailFlow.Infrastructure.csproj src/RetailFlow.Infrastructure/packages.lock.json src/RetailFlow.Infrastructure/
RUN dotnet restore src/RetailFlow.Api/RetailFlow.Api.csproj --locked-mode

FROM api-restore AS api-build
COPY src/ ./src/
RUN dotnet build src/RetailFlow.Api/RetailFlow.Api.csproj -c Release --no-restore -p:UseAppHost=false -p:DebugType=None

FROM api-build AS api-publish
RUN dotnet publish src/RetailFlow.Api/RetailFlow.Api.csproj -c Release --no-build --no-restore -p:UseAppHost=false -p:DebugType=None -p:IsTransformWebConfigDisabled=true -o /publish

FROM runtime AS api
COPY --from=api-publish /publish/ ./
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
# The deployment platform probes /health/live and /health/ready over HTTPS.
ENTRYPOINT ["dotnet", "RetailFlow.Api.dll"]
