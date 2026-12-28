# Built from the root of the repository: docker build -f deploy/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo
COPY global.json Directory.Build.props ./
COPY src/ src/
RUN dotnet restore src/AdaStok.Web/AdaStok.Web.csproj --locked-mode
RUN dotnet publish src/AdaStok.Web/AdaStok.Web.csproj -c Release --no-restore -o /app

# No shell and no package manager. The extra variant has the languages and time zones the app needs.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "AdaStok.Web.dll"]
