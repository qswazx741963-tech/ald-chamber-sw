/*
 * tv_emu.c — 控壓閥模擬：Nor-Cal TBV + IQ+（RS-232 ASCII，見 firmware/main_board/app/tv_link.h）
 * 閥裝在 Chamber 粗抽管上：plant.c 的粗抽抽速 × g_world.tv_pos（0 = 全關、1 = 全開）。
 * 上電狀態 = 全開（跟實機初始化完成後一樣），所以沒啟用控壓閥時物理行為跟以前相同。
 * CDG 滿刻度固定當 10 Torr（= 主控板 HR TV_GAUGE_FS_MTORR 預設值）。
 */
#include "world.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define TV_EMU_FS_TORR 10.0f
#define TV_EMU_SLEW    1.0f      /* 全行程約 1 s（實機約 0.1 s，放慢一點方便看） */

enum { M_OPEN, M_CLOSE, M_POS, M_PRES };
static struct { int mode; float pos_sp, pres_sp_pct, s_val; int s_type; char line[32]; int len; } s;

void tv_emu_init(void)
{
    memset(&s, 0, sizeof s);
    s.mode = M_OPEN;
    s.s_type = 11;
    g_world.tv_pos = 1.0f;
}

static void reply(const char *str) { vm_uart_to_board(0 /* HAL_UART_THROTTLE */, str, (uint16_t)strlen(str)); }

static void handle(char *c)
{
    for (char *p = c; *p; p++) if (*p >= 'a' && *p <= 'z') *p = (char)(*p - 32);
    char b[32];
    if (!strcmp(c, "O")) s.mode = M_OPEN;
    else if (!strcmp(c, "C")) s.mode = M_CLOSE;
    else if (!strcmp(c, "R5")) {
        float pct = g_world.pm_torr / TV_EMU_FS_TORR * 100.0f;
        snprintf(b, sizeof b, "P+%.2f\r\n", pct > 110.0f ? 110.0f : pct); reply(b);
    } else if (!strcmp(c, "R6")) { snprintf(b, sizeof b, "V+%06.2f\r\n", g_world.tv_pos * 100.0f); reply(b); }
    else if (c[0] == 'V') { s.pos_sp = strtof(c + 1, NULL) / 100.0f; s.mode = M_POS; }
    else if (c[0] == 'T') s.s_type = atoi(c + 1);
    else if (c[0] == 'S') s.s_val = strtof(c + 1, NULL);
    else if (!strcmp(c, "D1")) {
        if (s.s_type == 10) { s.pos_sp = s.s_val / 100.0f; s.mode = M_POS; }
        else { s.pres_sp_pct = s.s_val; s.mode = M_PRES; }
    }
}

void tv_emu_rx(const char *str, uint16_t len)
{
    for (uint16_t i = 0; i < len; i++) {
        char ch = str[i];
        if (ch == '\r' || ch == '\n') { if (s.len) { s.line[s.len] = 0; handle(s.line); s.len = 0; } continue; }
        if (s.len < (int)sizeof s.line - 1) s.line[s.len++] = ch;
    }
}

void tv_emu_step(float dt, bool force_close)
{
    float target;
    if (force_close) target = 0.0f;                         /* 硬線 Close Valve In */
    else switch (s.mode) {
    case M_CLOSE: target = 0.0f; break;
    case M_POS:   target = s.pos_sp; break;
    case M_PRES: {                                          /* 很簡單的積分控制：壓力高就開大 */
        float err = g_world.pm_torr / TV_EMU_FS_TORR * 100.0f - s.pres_sp_pct;
        target = g_world.tv_pos + err * 0.08f * dt;
        break;
    }
    default:      target = 1.0f; break;
    }
    if (target < 0.0f) target = 0.0f;
    if (target > 1.0f) target = 1.0f;
    float d = target - g_world.tv_pos, lim = TV_EMU_SLEW * dt;
    g_world.tv_pos += d > lim ? lim : d < -lim ? -lim : d;
}
