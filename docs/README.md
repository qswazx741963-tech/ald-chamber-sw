# docs

| 檔案 | 內容 |
| --- | --- |
| `architecture.md` | 三階架構、各層分工、通訊、EtherCAT 設計、穩定度原則 |
| `ipc-software.md` | IPC 底層：MachineService、警報、流程引擎、SQLite 記錄、整機模擬器（`ald-ecat --sim`） |
| `hmi-screen-spec.md` | 人機畫面規格：每頁顯示內容、權限、ONLINE/OFFLINE 差別、對話框、資料介面對照、換框架檢查清單 |
| `linux-ipc-setup.md` | IPC（ARK-1222）Linux + PREEMPT_RT + IgH EtherCAT 主站安裝 |
| `backplane.md` | 背板訊號與 CAN FD 訊框格式 |
| `interlocks.md` | 互鎖清單：硬體 / 主控板 / IPC 三層，含 Loadlock ↔ PM |
| `gauges.md` | 真空計型號選單、換算公式、故障電壓、類比輸入硬體注意、Turbo 介面摘要 |
| `loadlock-integration.md` | SLK Loadlock 模組對接：主控板經 RS-485 控制、互鎖、命令對照、發現的風險 |
| `safe-state.md` | 什麼時候進安全狀態、每一點輸出的安全狀態 |
| `longevity.md` | 50 年壽命維護計畫：已落實項目、每年檢查清單、出貨封存包內容 |
| `interfaces/` | 凍結介面（暫存器表、背板協議、HAL、資料格式）與相容規則；`data-formats.md` 資料格式規範 |
| `io-list/` | I/O 定義表原檔（New ALD chamber SW definition-1 11052026.xlsx 放這裡） |
