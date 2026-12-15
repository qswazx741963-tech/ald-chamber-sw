# 50 年壽命維護計畫

完整審查（逐層風險、備品、停產對策、來源）：Claude Doc「ALD 設備 50 年壽命架構審查」（2026-12-15）。
這份是 repo 裡要跟著程式走的摘要。凍結介面見 [`interfaces/`](interfaces/README.md)。

## 已在 repo 落實（主程式穩定性，2026-12-15）

| 項目 | 做法 |
| --- | --- |
| .NET 版本 | .NET 10 LTS（.NET 8 已於 2026-11-10 停止支援）；目標框架集中在 `ipc/Directory.Build.props` |
| 人機框架 | Avalonia 11.3（11 系列最新）；Avalonia 12 屬 UI 改版，另案評估 |
| 版本鎖定 | `global.json`（SDK）、`packages.lock.json`（NuGet，CI locked mode）、`requirements.txt`（Python `==`）、CI 固定 `ubuntu-24.04` |
| 建置環境 | `tools/build-env/Dockerfile`（基底映像 digest 鎖死）+ `build-all.sh` 一個指令跑完全部測試 |
| 資料格式 | JSON `schemaVersion`、SQLite `schema_info` 升級、時間一律 UTC（`docs/interfaces/data-formats.md`） |
| 分層保護 | 測試確保核心程式不引用 UI 套件 |

## 每年一次檢查

- [ ] BOM 逐顆查生命週期（Digi-Key / Mouser：Active / NRND / Obsolete），出現 NRND 就啟動最後購買或改版。
- [ ] ST 長期供貨表：STM32H743、STM32G474 是否仍在 10 年清單。
- [ ] .NET / Debian / IgH 支援期限；到期前 1 年評估升級（已出貨機台維持出貨版本，只修 bug）。
- [ ] 用建置容器重跑 `tools/build-env/build-all.sh`，確認封存的環境還能編。
- [ ] 現場：匯出 `ald.db` 與 CSV 備份；檢查 UPS 電池、風扇。

## 出貨封存包（每個出貨版本一份，存兩種以上媒體與地點）

原始碼（git bundle）、建置容器映像（`docker save`）、NuGet 套件快取、IgH 原始碼 tar、STM32 編譯器安裝檔、
安裝包 `ald-ipc-<版本>.tar.gz`、韌體 `.hex`、PCB 中性格式（Gerber、鑽孔檔、BOM CSV、原理圖 PDF、STEP）、本文件。
