FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY KategoriSecici.csproj ./
RUN dotnet restore
COPY . .
RUN dotnet publish -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:10000 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
EXPOSE 10000
# Root olmadan calis (imajdaki hazir 'app' kullanicisi)
USER app
ENTRYPOINT ["dotnet", "KategoriSecici.dll"]
