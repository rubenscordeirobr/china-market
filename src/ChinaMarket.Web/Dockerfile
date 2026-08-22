# syntax=docker/dockerfile:1.7
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# .editorconfig incluído: as severidades de análise (ex.: CA1848=none) valem também no build da imagem
COPY global.json Directory.Build.props Directory.Packages.props ChinaMarket.slnx .editorconfig ./
COPY src/ChinaMarket.Core/ChinaMarket.Core.csproj           src/ChinaMarket.Core/
COPY src/ChinaMarket.Matching/ChinaMarket.Matching.csproj   src/ChinaMarket.Matching/
COPY src/ChinaMarket.Web/ChinaMarket.Web.csproj             src/ChinaMarket.Web/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore src/ChinaMarket.Web/ChinaMarket.Web.csproj
COPY src/ src/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish src/ChinaMarket.Web/ChinaMarket.Web.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends curl tzdata && rm -rf /var/lib/apt/lists/*
ENV TZ=America/Sao_Paulo ASPNETCORE_URLS=http://+:8080 DOTNET_gcServer=0
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 8080
ENTRYPOINT ["dotnet", "ChinaMarket.Web.dll"]
