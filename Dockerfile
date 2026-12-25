FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/RateLimiting.Redis/RateLimiting.Redis.csproj src/RateLimiting.Redis/
COPY samples/Api/Api.csproj samples/Api/
RUN dotnet restore samples/Api/Api.csproj
COPY src/ src/
COPY samples/ samples/
RUN dotnet publish samples/Api/Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "RateLimiting.Sample.dll"]
