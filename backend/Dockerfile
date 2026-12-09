# Control backend container (cloud-agnostic, D5). Build from the repo root:
#   docker build -f backend/Dockerfile -t rdc-api .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY backend/src ./backend/src
RUN dotnet publish backend/src/Rdc.Api -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
USER $APP_UID
EXPOSE 8080
# Run migrations as a separate job with the owner role: `dotnet Rdc.Api.dll --migrate`
ENTRYPOINT ["dotnet", "Rdc.Api.dll"]
