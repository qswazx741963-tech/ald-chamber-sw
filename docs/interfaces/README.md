# 凍結介面（50 年壽命審查，2026-12-15）

原則：**每一層壞了或停產時能單獨換掉，其他層不用重做。** 做法是層與層之間只靠下面 4 份「介面」溝通，
介面以外的一切（IPC 型號、作業系統、EtherCAT 主站實作、人機框架、MCU、板子設計）都視為可替換的實作。

| # | 介面 | 隔開哪兩層 | 規格（唯一來源） | 版本號 |
| --- | --- | --- | --- | --- |
| 1 | 暫存器表（EtherCAT PDO / IPC 內部 Modbus TCP） | 人機 ↔ ald-ecat ↔ 主控板 | `shared/modbus/registers.yaml` → `register-map.md` | `map_version` |
| 2 | 背板協議（CAN FD） | 主控板 ↔ 執行板 | `docs/backplane.md`、`firmware/common/bp_proto.h` | HELLO 帶 `fw_version`、`map_version` |
| 3 | 硬體抽象層 HAL | 韌體應用邏輯 ↔ MCU / 周邊晶片 | `firmware/common/hal_port.h` | 檔頭註解 |
| 4 | 資料格式（配方、設定、資料庫） | 任何一版程式 ↔ 現場累積的資料 | [`data-formats.md`](data-formats.md) | 各檔 `schemaVersion`、SQLite `schema_info` |

## 相容規則（4 份介面都適用）

1. **只增不改**：新增暫存器 / 欄位 / 訊息可以；已發布的位址、欄位名稱、單位、意義不改、不刪。
   真的要改 → 新增一個新的，舊的標「停用」但保留位置。
2. **改了就升版本號**，並在同一個 PR 更新規格與產生檔（`gen_registers.py --check` 會擋）。
3. **新版讀得懂舊版**：讀到舊版本要自動升級（資料）或維持相容行為（通訊）。
4. **舊版遇到新版要明確拒絕**，不要猜：通訊 `map_version` 不符拒絕連線；資料版本比程式新拒讀、不覆蓋。

## 換掉某一層時要動什麼

| 要換的東西 | 只需要改 | 不用動 |
| --- | --- | --- |
| IPC 主機（停產 / 故障） | 重裝 OS → `install.sh` → 還原 `/etc/ald`、`/var/lib/ald` | 程式、韌體、PCB |
| 作業系統版本 | 重編、重跑測試；必要時換 IgH 版本 | 人機邏輯、韌體 |
| EtherCAT 主站（IgH 停更） | 新寫一個 `ipc/ecat-master/src/ecat_xxx.c` 實作 `ecat_master.h` | 人機、韌體 |
| 人機框架（.NET / Avalonia） | 只重寫 `Ald.Hmi`；`Ald.Core` / `Ald.Data` / `Ald.Comm` 不可引用 UI 套件（測試 `CoreLayers_DoNotDependOnUiFramework` 會擋） | 其他全部 |
| MCU（STM32 停產） | 新寫 `hal_port_<mcu>.c` | `app/` 應用邏輯、暫存器表 |
| EtherCAT 從站晶片（LAN9252） | 主控板的 ESC 存取層 | 暫存器表、IPC |
| 執行板 / 子板 | 新板子只要插得上背板、講同一版背板協議 | 主控板、IPC |
| 外部儀器（真空計、MFC、RF） | `machine.json` 的換算設定，或該儀器的驅動模組 | 其他全部 |
