/*
 * tv_link.h — 控壓閥（Throttle valve）串列埠驅動：Nor-Cal TBV + IQ+ 整合控制器（2026-12-17）
 *
 * IQ+ RS-232：9600 8N1、無流控；命令以 CR 結尾，回覆以 CR LF 結尾；不分大小寫。
 *   O = 全開、C = 全關、Vxx.x = 定位置（% 開度）
 *   T11 + Sxx.xx + D1 = 定壓力（設定值單位是 CDG1 滿刻度的 %）
 *   R5 → "P+xx.xx"（壓力，% 滿刻度）、R6 → "V+xxx.xx"（開度 %）
 * 本模組只做通訊：模式 / 設定值由 main_app 決定（含互鎖蓋掉 IPC 命令），這裡負責送出與輪詢。
 * 命令有變就馬上送，沒變也每 TV_RESEND_MS 重送一次（IQ+ 重開機後會回到全開，要把命令補回去）。
 * 純邏輯 + hal_uart_*，可在 PC 上測。
 */
#pragma once
#include <stdbool.h>
#include <stdint.h>

#define TV_POLL_MS     100u    /* R5 / R6 輪流查詢間隔 */
#define TV_ONLINE_MS   1000u   /* 超過這麼久沒有有效回覆 = 離線 */
#define TV_RESEND_MS   2000u   /* 命令沒變也定期重送 */
#define TV_LINE_MAX    32

typedef struct {
    char     rx[TV_LINE_MAX];
    uint8_t  rx_len;
    bool     rx_ovf;
    uint32_t last_poll_ms, last_rx_ms, last_cmd_ms;
    bool     rx_seen;
    uint8_t  poll_idx;          /* 0 = R5 壓力、1 = R6 開度 */
    bool     cmd_valid;         /* 已送過命令 */
    uint16_t cmd_mode;          /* MAIN_HR_TV_MODE_* */
    uint16_t cmd_sp;            /* POSITION：0.1 % 單位；PRESSURE：0.01 % 滿刻度單位 */
    int32_t  pres_mtorr;        /* -1 = 還沒讀到 */
    int32_t  pos_x10;           /* 0.1 % 單位；-1 = 還沒讀到 */
} tv_link_t;

void tv_init(tv_link_t *t);
/* 每圈呼叫：收回覆、需要時送命令、輪詢。fs_mtorr = CDG 滿刻度。
 * mode = MAIN_HR_TV_MODE_*；sp_pos_x10 = 0~1000；sp_mtorr = 壓力設定值 */
void tv_step(tv_link_t *t, uint16_t mode, uint16_t sp_pos_x10, int32_t sp_mtorr, int32_t fs_mtorr, uint32_t now);
bool tv_online(const tv_link_t *t, uint32_t now);
/* 解析一行回覆（測試用）：認得就更新狀態回傳 true */
bool tv_parse_line(tv_link_t *t, const char *line, int32_t fs_mtorr);
