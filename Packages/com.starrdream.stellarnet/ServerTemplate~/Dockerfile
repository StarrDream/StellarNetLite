FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish ServerHost/StellarNet.ServerHost.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime:8.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
COPY Config ./Config
EXPOSE 7777/udp 7777/tcp 18090/tcp
ENTRYPOINT ["dotnet", "StellarNet.ServerHost.dll", "--transport", "kcp", "--config-dir", "/app/Config", "--admin-port", "18090"]
