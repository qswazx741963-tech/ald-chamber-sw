# 製程模式切換：PEALD / O3

2026-12-15 定案：**機型設定 ＋ 硬體確認 ＋ 配方標記**，三者一致才能跑配方。

同一台 PM 靠**拆換硬體**在兩種模式間切換（不會兩套同時裝著）：

| 模式 | 硬體 | 打進腔體的反應物 |
| --- | --- | --- |
| PEALD | RF 電源（鎧泰 600 W / 300 W）＋ Match | 電漿 |
| O3 | O2 → O3 Generator（Finesse AOS-6800）→ ALD 閥 AV-1；多餘 O3 經 CV-1 → Destructor AOD101 → 廠務排氣 | O3 |

## 三道檢查

| 檢查 | 來源 | 不一致時 |
| --- | --- | --- |
| 1. 機型設定 | 人機「控制模式」卡 →「切換製程模式」，存 `process.modePath`（預設 `data/process-mode.json`），記誰、何時切 | — |
| 2. 硬體確認 | 製程板 DI `KIT_ID0` / `KIT_ID1`（PM 製程模組上的編碼插頭） | 不給跑配方，頂部列模式標紅 ⚠ |
| 3. 配方標記 | 配方 `processType`（`Peald` / `O3`） | 不給跑配方 |

KIT_ID 編碼（兩條線，斷線不會被當成某一種模式）：

| KIT_ID1 | KIT_ID0 | 判讀 |
| --- | --- | --- |
| 0 | 1 | PEALD 模組 |
| 1 | 0 | O3 模組 |
| 0 | 0 | 沒有模組（未安裝或斷線） |
| 1 | 1 | 編碼錯誤 |

KIT_ID 編碼插頭接好前，`machine.json` 的 `process.requireKitId` 設 `false`（只比對模式設定與配方）。

## 規則

| 項目 | 規則 |
| --- | --- |
| 誰能切 | 工程師以上（`Permission.SwitchProcessMode`） |
| 何時能切 | OFFLINE、沒有流程在跑、ALD 沒在跑、RF 沒開（`process.rfReady` = true 後，讀不到 RF 實際狀態就不准切） |
| 紀錄 | 事件記錄「製程模式 A → B」 |
| 第一次開機 | 沒有模式檔 → 用 `process.defaultMode`（每台機台各自設定） |
| 模式檔壞掉 / 版本太新 | 模式 = 未設定，不猜、不覆蓋，要工程師重新選才能跑配方 |
| RF 互鎖 | RF on 只能在 PEALD 模式（IPC 預檢 `Interlocks`） |
| 配方檢查 | PEALD 配方不能設 O3 %；O3 配方不能有 RF 步驟。配方頁依類型隱藏另一種的欄位 |
| 輔助流程 | 沒有 ALD 段的配方（PM 抽真空 / 回填、漏率測試抽氣）任何模式都能跑 |
| 舊配方 | 讀檔時有 O3 → `O3`，其他 → `Peald`（配方格式第 3 版） |

程式：`ipc/src/Ald.Core/ProcessMode.cs`（`ProcessModes.RunProblems` 是三方檢查的唯一實作，人機與流程引擎都呼叫它）。

## 待辦（等硬體資料）

| 項目 | 等什麼 |
| --- | --- |
| O3 產生器控制（致能、設定 %、Ready / 警報回報）與暫存器 `O3_*` | AOS-6800 背板 INTERFACE / INTERLOCK D-sub 腳位定義（向明遠精密索取） |
| O3 安全互鎖：Destructor 正常、排氣正常才能開產生器；AV-1 只在產生器 Ready 時能開 | 同上，加上 Destructor AOD101 的警報輸出規格 |
| 環境 O3 偵測器 → 直接切產生器 INTERLOCK＋主控板 | 目前機台旁沒有偵測器，建議加裝（SEMI S2） |
| 主控板韌體 RF 互鎖加「KIT = PEALD」 | 主控板 RF 控制（UART）實作時一起做 |
| KIT_ID 編碼插頭接線 | PM 製程模組機構定案 |
