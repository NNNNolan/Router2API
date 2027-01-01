#!/bin/sh
set -eu
mkdir -p /app/data /app/plugins /app/Config \
  "$HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME" "$XDG_DATA_HOME" "$XDG_STATE_HOME" \
  "$HOME/.local/bin" "$HOME/.bun/bin"
# Standard Magpie plugin paths share the host-owned persistent account store.
if [ ! -e "$XDG_CONFIG_HOME/magpie" ] && [ ! -L "$XDG_CONFIG_HOME/magpie" ]; then
  ln -s /app/plugins/.magpie "$XDG_CONFIG_HOME/magpie"
fi
# 不捆绑、覆盖或从网络下载提供方插件；由操作者安装审阅过的独立发行包。
exec dotnet /app/Router.Host.dll
