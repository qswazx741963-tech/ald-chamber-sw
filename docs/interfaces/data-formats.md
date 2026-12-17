# 資料格式規範

程式會換很多次，資料要一直讀得懂。所有落地的資料都照這份規範。程式實作：`Ald.Core/DataFormat.cs`（JSON）、`Ald.Data/Db.cs`（SQLite）。

## 通用規則

| 項目 | 規定 |
| --- | --- |
| 編碼 | UTF-8（中文直接存，不轉 `\uXXXX`） |
| 單位 | 寫在欄位名稱：`…Torr`、`…DegC`、`…S`（秒）、`…Ms`（毫秒）、`…Sccm`、`…Pct` |
| 時間（JSON） | ISO 8601，含時區（例 `2026-12-15T09:00:00+08:00`） |
| 時間（SQLite） | **一律 UTC**，固定格式 `yyyy-MM-ddTHH:mm:ss.fffZ`；畫面與匯出再轉本機時間 |
| 存檔 | 先寫 `.tmp` 再取代，斷電不會留下半個檔 |
| 匯出 CSV | UTF-8（含 BOM，Excel 直接開）、逗號分隔、第一列欄位名稱 |

## JSON 檔案

最上層一律有 `"schemaVersion": <整數>`。沒有這個欄位的舊檔 = 第 1 版。

| 檔案 | 位置（IPC） | 目前版本 | 版本歷史 |
| --- | --- | --- | --- |
| 配方 | `/var/lib/ald/recipes/*.json` | 6 | 1：單一 `ald` 區塊（無版本欄位）→ 2：多段 `segments` → 3：加 `processType`（`Peald` / `O3`，舊檔依有無 O3 判斷補上）→ 4：步驟清單 `steps`（抽真空 / 確認溫度 / 通氣 / ALD / 回填；舊檔讀入時自動轉換）→ 5：通用步驟 + 重複區段 `loops` → 6：步驟加 `throttle`（控壓閥 `{ "mode": "Open/Close/Position/Pressure", "value": 開度 % 或 Torr }`，沒有 = 沿用；第 5 版直接讀） |
| 機台設定 machine.json | `/etc/ald/machine.json` | 1 | |
| 晶圓位置 wafer.json | `/var/lib/ald/wafer.json` | 1 | |
| 加熱常駐設定 heaters.json | `/var/lib/ald/heaters.json` | 1 | |
| 製程模式 process-mode.json | `/var/lib/ald/data/process-mode.json`（config `process.modePath`） | 1 | `mode`（`Peald` / `O3`）、`changedBy`、`changedAtUtc` |

讀檔行為：

- 版本 ≤ 程式支援 → 讀進來、在記憶體升級到目前版本；存檔寫目前版本。
- 版本 > 程式支援（新版軟體寫的）→ 配方、machine.json 拒讀並說明原因；wafer.json / heaters.json / process-mode.json 當成「不明 / 未設定」，請人員重新確認（製程模式未設定時不能跑配方）。

## SQLite 資料庫（`/var/lib/ald/ald.db`）

- `PRAGMA user_version = 1`：表示使用下面的版本制度。
- `schema_info(component, version, updated)`：每個元件記自己的資料表版本，開檔時依序跑還沒跑過的升級步驟（每步一個交易）。
- 資料庫版本比程式新 → 拒絕開啟（不冒險寫壞）。
- 升級步驟只能加在最後；已發布的步驟永遠不改。

| 元件 | 資料表 | 目前版本 | 版本歷史 |
| --- | --- | --- | --- |
| alarm | `alarm` | 2 | 1：建表 → 2：時間改 UTC |
| runs | `runs` | 2 | 1：建表 → 2：`t_start`、`t_end` 改 UTC |
| trend | `trend` | 2 | 1：建表 → 2：`time` 改 UTC |
| users | `users` | 2 | 1：建表 → 2：`created` 改 UTC |
| maint | `maint`、`leak_test` | 2 | 1：建表 → 2：`reset_time`、`time` 改 UTC |

注意：第一次用新版程式開舊資料庫時，會把既有時間全部轉成 UTC（趨勢資料多時要等一下，只做一次）。

## 長期保存

SQLite 是美國國會圖書館建議的長期保存格式，開發者計畫支援到 2050 年且檔案格式向後相容（https://sqlite.org/lts.html）。
建議每年把 `ald.db` 與 CSV 匯出各存一份到 IPC 以外的地方。
