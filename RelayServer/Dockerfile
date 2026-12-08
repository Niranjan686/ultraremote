FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY UltraRemote.Core/UltraRemote.Core.csproj UltraRemote.Core/
COPY RelayServer/RelayServer.csproj RelayServer/
RUN dotnet restore RelayServer/RelayServer.csproj
COPY UltraRemote.Core/ UltraRemote.Core/
COPY RelayServer/ RelayServer/
RUN dotnet publish RelayServer/RelayServer.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 5050
ENTRYPOINT ["dotnet", "RelayServer.dll"]
