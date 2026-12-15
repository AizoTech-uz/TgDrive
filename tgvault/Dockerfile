FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY TgVault.csproj ./
RUN dotnet restore TgVault.csproj
COPY . ./
RUN dotnet publish TgVault.csproj -c Release -o /out --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out ./
RUN mkdir -p /data && chown app:app /data
USER app
ENV DATA_DIR=/data \
    PORT=8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_gcServer=0
EXPOSE 8080
VOLUME ["/data"]
HEALTHCHECK --interval=60s --timeout=5s --retries=3 CMD ["dotnet", "TgVault.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "TgVault.dll"]
