# StellarNet Lite 2.0 — 商用多阶段构建 Dockerfile (.NET 8)
# 构建命令（在包根目录或导出服务端目录执行）：
#   docker build -f Deploy/Dockerfile -t stellarnet-server:2.0 .

FROM mcr.microsoft.com/dotnet/sdk:8.0-alpine AS build
WORKDIR /src
COPY . .
RUN dotnet publish StellarNet.ServerHost.csproj -c Release -o /app/publish --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:8.0-alpine AS runtime
WORKDIR /app

# 创建非 root 运维账号（商用安全基线）
RUN addgroup -S stellar && adduser -S stellar -G stellar \
    && mkdir -p /app/Data /app/Logs /app/Config /app/Hotfix \
    && chown -R stellar:stellar /app

COPY --from=build --chown=stellar:stellar /app/publish ./
USER stellar

# KCP/TCP Core(7777), Lockstep(7780), StateSync(7785), HTTP WeakNet(18080), Admin+Metrics(18090)
EXPOSE 7777/udp 7777/tcp 7780/udp 7780/tcp 7785/udp 7785/tcp 18080/tcp 18090/tcp

ENV STELLARNET_SERVICES="all"
ENV STELLARNET_TRANSPORT="kcp"

HEALTHCHECK --interval=15s --timeout=3s --start-period=10s --retries=3 \
  CMD wget -qO- http://127.0.0.1:18090/healthz || exit 1

ENTRYPOINT ["sh", "-c", "dotnet StellarNet.ServerHost.dll --services ${STELLARNET_SERVICES} --transport ${STELLARNET_TRANSPORT} --admin-host 0.0.0.0"]
