# Build
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props .editorconfig ./
COPY src/RateGuard.Core/RateGuard.Core.csproj src/RateGuard.Core/
COPY src/RateGuard.Redis/RateGuard.Redis.csproj src/RateGuard.Redis/
COPY src/RateGuard.AspNetCore/RateGuard.AspNetCore.csproj src/RateGuard.AspNetCore/
COPY src/RateGuard.LocalServer/RateGuard.LocalServer.csproj src/RateGuard.LocalServer/
COPY src/RateGuard.Demo/RateGuard.Demo.csproj src/RateGuard.Demo/
RUN dotnet restore src/RateGuard.Demo/RateGuard.Demo.csproj
COPY src/ src/
RUN dotnet publish src/RateGuard.Demo/RateGuard.Demo.csproj -c Release -o /app --no-restore

# Run
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
COPY --from=build /app .
USER app
ENTRYPOINT ["dotnet", "RateGuard.Demo.dll"]
