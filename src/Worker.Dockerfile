# syntax=docker/dockerfile:1.7
ARG WORKER=Supplier
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG WORKER
WORKDIR /src
# .editorconfig incluído: as severidades de análise (ex.: CA1848=none) valem também no build da imagem
COPY global.json Directory.Build.props Directory.Packages.props ChinaMarket.slnx .editorconfig ./
COPY src/ChinaMarket.Core/ChinaMarket.Core.csproj                   src/ChinaMarket.Core/
COPY src/ChinaMarket.Matching/ChinaMarket.Matching.csproj           src/ChinaMarket.Matching/
COPY src/ChinaMarket.Scraping.Core/ChinaMarket.Scraping.Core.csproj src/ChinaMarket.Scraping.Core/
COPY src/ChinaMarket.Worker.${WORKER}/ChinaMarket.Worker.${WORKER}.csproj src/ChinaMarket.Worker.${WORKER}/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore src/ChinaMarket.Worker.${WORKER}/ChinaMarket.Worker.${WORKER}.csproj
COPY src/ src/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish src/ChinaMarket.Worker.${WORKER}/ChinaMarket.Worker.${WORKER}.csproj -c Release -o /app/publish --no-restore

# Imagem oficial com Chromium/Firefox/WebKit + deps do SO; versão DEVE casar com Microsoft.Playwright no CPM
FROM mcr.microsoft.com/playwright/dotnet:v1.59.0-jammy AS runtime
ARG WORKER
ENV TZ=America/Sao_Paulo DOTNET_ENVIRONMENT=Production PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
WORKDIR /app
COPY --from=build /app/publish .
RUN mkdir -p /app/evidence && useradd -m -u 10001 chinamarket && chown -R chinamarket /app
USER chinamarket
ENV WORKER_DLL=ChinaMarket.Worker.${WORKER}.dll
ENTRYPOINT ["sh", "-c", "dotnet $WORKER_DLL"]
