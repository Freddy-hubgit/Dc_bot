# Build and restore only in the SDK image.
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY DiscordBot.csproj ./
RUN dotnet restore DiscordBot.csproj
COPY . .
RUN dotnet publish DiscordBot.csproj -c Release --no-restore -o /out /p:UseAppHost=false

# The running bot only requires the .NET runtime, not the SDK or NuGet.
FROM mcr.microsoft.com/dotnet/runtime:8.0 AS runtime
WORKDIR /app
COPY --from=build /out/ ./
RUN mkdir -p /app/data && chown app:app /app/data
ENV BOT_DATA_DIR=/app/data \
    DOTNET_EnableDiagnostics=0
USER app
ENTRYPOINT ["dotnet", "DiscordBot.dll"]
