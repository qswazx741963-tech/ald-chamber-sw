# ALD 正式建置環境（50 年壽命審查 2026-12-15）
#
# 目的：多年後在沒有網路的電腦上，也能編出跟出貨時一模一樣的程式。
#   - 基底映像用 digest 鎖死（tag 會被覆蓋，digest 不會）。
#   - .NET SDK 用 Ubuntu 官方套件（dotnet-sdk-10.0），版本號鎖死。
#   - NuGet 套件由 ipc/**/packages.lock.json 鎖死（版本 + 雜湊）。
#   - Python 套件由 tools/codegen/requirements.txt 鎖死。
#
# 建立（在 repo 根目錄）： docker build -f tools/build-env/Dockerfile -t ald-build:2026.12 .
# 使用：   docker run --rm -v "$PWD":/src -w /src ald-build:2026.12 tools/build-env/build-all.sh
# 封存：   docker save ald-build:2026.12 | gzip > ald-build-2026.12.tar.gz   （出貨封存包要附這個檔）
#
# 升級任何版本 = 改這個檔 + 重跑全部測試 + 換新的映像標籤，不要覆蓋舊標籤。
FROM ubuntu:24.04@sha256:168a88cc61bdd95c8f871e3903d4e0a525e340c2b28a70dadd6d1503ecc7c391

ENV DEBIAN_FRONTEND=noninteractive \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    AVALONIA_TELEMETRY_OPTOUT=1 \
    CI=true

RUN apt-get update && apt-get install -y --no-install-recommends \
        dotnet-sdk-10.0=10.0.116-0ubuntu1~24.04.1 \
        build-essential make gcc-mingw-w64-x86-64 \
        python3 python3-pip python3-venv \
        git ca-certificates zip \
    && rm -rf /var/lib/apt/lists/*

COPY tools/codegen/requirements.txt /tmp/requirements.txt
RUN python3 -m venv /opt/py && /opt/py/bin/pip install --no-cache-dir -r /tmp/requirements.txt
ENV PATH=/opt/py/bin:$PATH
