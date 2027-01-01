# syntax=docker/dockerfile:1

FROM --platform=$BUILDPLATFORM node:22-alpine AS frontend-build
WORKDIR /src/web
RUN corepack enable
COPY web/package.json web/pnpm-lock.yaml web/pnpm-workspace.yaml ./
RUN pnpm install --frozen-lockfile
COPY web/ ./
RUN pnpm build

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble AS backend-build
ARG TARGETARCH
WORKDIR /src
COPY Directory.Build.props Router2API.slnx ./
COPY src/Router.Contracts/Router.Contracts.csproj src/Router.Contracts/
COPY src/Router.Infrastructure/Router.Infrastructure.csproj src/Router.Infrastructure/
COPY src/Router.Host/Router.Host.csproj src/Router.Host/
RUN dotnet restore src/Router.Host/Router.Host.csproj -a "$TARGETARCH"
COPY src/ ./src/
COPY --from=frontend-build /src/web/dist ./web/dist
ARG HOST_VERSION
RUN dotnet publish src/Router.Host/Router.Host.csproj -c Release -a "$TARGETARCH" --self-contained false -o /app/publish --no-restore /p:UseAppHost=false -p:HostVersion="$HOST_VERSION"

# 插件生态包含预编译 CLI、Node 原生模块和 Bun 二进制，运行时需要 glibc。
FROM oven/bun:1.4.2 AS bun
FROM node:24.22.3-bookworm-slim AS node
FROM ghcr.io/astral-sh/uv:0.13.7 AS uv

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS runtime
RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
       bash ca-certificates curl python-is-python3 python3 python3-venv tzdata util-linux \
    && rm -rf /var/lib/apt/lists/*
COPY --from=bun /usr/local/bin/bun /usr/local/bin/bun
COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules/npm /usr/local/lib/node_modules/npm
COPY --from=uv /uv /uvx /usr/local/bin/
RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm \
    && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:8080
ENV DOTNET_RUNNING_IN_CONTAINER=true
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false
ENV TZ=Asia/Shanghai
ENV LANG=C.UTF-8
ENV SHELL=/bin/bash
ENV HOME=/app/data/magpie-home
ENV XDG_CONFIG_HOME=/app/data/magpie-home/.config
ENV XDG_CACHE_HOME=/app/data/magpie-home/.cache
ENV XDG_DATA_HOME=/app/data/magpie-home/.local/share
ENV XDG_STATE_HOME=/app/data/magpie-home/.local/state
ENV PATH=/app/data/magpie-home/.local/bin:/app/data/magpie-home/.bun/bin:${PATH}
ENV NPM_CONFIG_UPDATE_NOTIFIER=false
ENV NPM_CONFIG_PREFIX=/app/data/magpie-home/.local
ENV UV_PYTHON_PREFERENCE=only-managed
ENV UV_PYTHON=3.14
COPY --from=backend-build /app/publish ./
COPY --chmod=755 docker-entrypoint.sh /usr/local/bin/router2api-entrypoint
EXPOSE 8080
ENTRYPOINT ["/usr/local/bin/router2api-entrypoint"]
