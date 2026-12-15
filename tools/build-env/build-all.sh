#!/usr/bin/env bash
# 一個指令跑完全部檢查與測試（跟 CI 相同）。在建置容器內或已裝好工具的 Linux 上執行。
set -euo pipefail
cd "$(dirname "$0")/../.."
python3 tools/codegen/gen_registers.py --check
make -C firmware/tests
make -C sim
make -C ipc/ecat-master test all
(cd ipc && CI=true dotnet test AldChamber.sln)
echo "全部通過"
