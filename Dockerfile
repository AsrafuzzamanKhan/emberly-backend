# ASP.NET Core API - .NET 10 multi-stage build, runs as non-root on port 8080
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Store.Api/Store.Api.csproj src/Store.Api/
RUN dotnet restore src/Store.Api/Store.Api.csproj
COPY src/ src/
RUN dotnet publish src/Store.Api/Store.Api.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DataProtection__KeysPath=/home/app/keys
COPY --from=build /app/publish .
RUN mkdir -p /home/app/keys && chown -R app:app /home/app
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "Store.Api.dll"]
