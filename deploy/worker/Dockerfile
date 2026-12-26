# Build this image from the repository root.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS restore
WORKDIR /source
COPY global.json ./
COPY src/RetailFlow.Worker/RetailFlow.Worker.csproj src/RetailFlow.Worker/packages.lock.json src/RetailFlow.Worker/
COPY src/RetailFlow.Application/RetailFlow.Application.csproj src/RetailFlow.Application/packages.lock.json src/RetailFlow.Application/
COPY src/RetailFlow.Domain/RetailFlow.Domain.csproj src/RetailFlow.Domain/packages.lock.json src/RetailFlow.Domain/
COPY src/RetailFlow.Infrastructure/RetailFlow.Infrastructure.csproj src/RetailFlow.Infrastructure/packages.lock.json src/RetailFlow.Infrastructure/
RUN dotnet restore src/RetailFlow.Worker/RetailFlow.Worker.csproj --locked-mode

FROM restore AS build
COPY src/ ./src/
RUN dotnet build src/RetailFlow.Worker/RetailFlow.Worker.csproj -c Release --no-restore -p:UseAppHost=false -p:DebugType=None

FROM build AS publish
RUN dotnet publish src/RetailFlow.Worker/RetailFlow.Worker.csproj -c Release --no-build --no-restore -p:UseAppHost=false -p:DebugType=None -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8 AS runtime
WORKDIR /app
COPY --from=publish /publish/ ./
ENV DOTNET_ENVIRONMENT=Production
USER 1654:1654
STOPSIGNAL SIGTERM
ENTRYPOINT ["dotnet", "RetailFlow.Worker.dll"]
