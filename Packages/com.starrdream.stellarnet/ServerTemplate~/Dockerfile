# StellarNet Lite 2.0 — 导出服务端根目录多阶段生产 Dockerfile (.NET 8 Alpine)
# 在导出的独立服务端根目录下执行：
#   docker build -t stellarnet-server:2.0 .
#   docker run -d -p 7777:7777/udp -p 7780:7780/udp -p 7785:7785/udp -p 18080:18080 -p 18090:18090 stellarnet-server:2.0

FROM mcr.microsoft.com/dotnet/sdk:8.0-alpine AS build
WORKDIR /src
COPY . .
RUN dotnet publish ServerHost/StellarNet.ServerHost.csproj -c Release -o /app/publish --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:8.0-alpine AS runtime
WORKDIR /app

RUN addgroup -S stellar && adduser -S stellar -G stellar \
    && mkdir -p /app/Data /app/Logs /app/Config /app/Hotfix \
    && chown -R stellar:stellar /app

COPY --from=build --chown=stellar:stellar /app/publish ./
COPY --chown=stellar:stellar Config ./Config
USER stellar

EXPOSE 7777/udp 7777/tcp 7780/udp 7780/tcp 7785/udp 7785/tcp 18080/tcp 18090/tcp

ENV STELLARNET_SERVICES="all"
ENV STELLARNET_TRANSPORT="kcp"

HEALTHCHECK --interval=15s --timeout=3s --start-period=10s --retries=3 \
  CMD wget -qO- http://127.0.0.1:18090/healthz || exit 1

ENTRYPOINT ["sh", "-c", "dotnet StellarNet.ServerHost.dll --services ${STELLARNET_SERVICES} --transport ${STELLARNET_TRANSPORT} --config-dir /app/Config --admin-host 0.0.0.0"]
