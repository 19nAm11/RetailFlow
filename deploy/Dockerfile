# Build from the isolated publish directory created by scripts/build-images.ps1.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8 AS runtime
WORKDIR /app
USER 1654:1654

FROM runtime AS api
COPY api/ ./
EXPOSE 8080
ENTRYPOINT ["dotnet", "RetailFlow.Api.dll"]

FROM runtime AS worker
COPY worker/ ./
ENTRYPOINT ["dotnet", "RetailFlow.Worker.dll"]
