#include "tv_link.h"
#include "hal_port.h"
#include "registers_main.h"
#include <stdio.h>
#include <string.h>

void tv_init(tv_link_t *t)
{
    memset(t, 0, sizeof *t);
    t->pres_mtorr = -1;
    t->pos_x10 = -1;
}

bool tv_online(const tv_link_t *t, uint32_t now)
{
    return t->rx_seen && now - t->last_rx_ms <= TV_ONLINE_MS;
}

/* "+12.34" / "12.3" → 1234（小數兩位，多的截掉）。格式不對回傳 false */
static bool parse_x100(const char *p, int32_t *out)
{
    bool neg = false;
    if (*p == '+' || *p == '-') { neg = *p == '-'; p++; }
    int32_t ip = 0, fp = 0, fd = 0;
    bool digits = false;
    while (*p >= '0' && *p <= '9') { if (ip > 100000) return false; ip = ip * 10 + (*p++ - '0'); digits = true; }
    if (*p == '.') {
        p++;
        while (*p >= '0' && *p <= '9') { if (fd < 2) { fp = fp * 10 + (*p - '0'); fd++; } p++; digits = true; }
    }
    if (!digits) return false;
    while (*p == ' ') p++;
    if (*p) return false;
    while (fd < 2) { fp *= 10; fd++; }
    *out = (ip * 100 + fp) * (neg ? -1 : 1);
    return true;
}

bool tv_parse_line(tv_link_t *t, const char *line, int32_t fs_mtorr)
{
    int32_t v;
    if ((line[0] == 'P' || line[0] == 'p') && parse_x100(line + 1, &v)) {
        if (v < 0) v = 0;
        int64_t m = (int64_t)v * fs_mtorr / 10000;        /* v = % × 100 */
        t->pres_mtorr = m > INT32_MAX ? INT32_MAX : (int32_t)m;
        return true;
    }
    if ((line[0] == 'V' || line[0] == 'v') && parse_x100(line + 1, &v)) {
        if (v < 0) v = 0;
        if (v > 10000) v = 10000;
        t->pos_x10 = v / 10;
        return true;
    }
    return false;
}

static void send(const char *s) { hal_uart_write(HAL_UART_THROTTLE, s, (uint16_t)strlen(s)); }

static void send_cmd(uint16_t mode, uint16_t sp)
{
    char b[24];
    switch (mode) {
    case MAIN_HR_TV_MODE_CLOSE:    send("C\r"); break;
    case MAIN_HR_TV_MODE_POSITION: snprintf(b, sizeof b, "V%u.%u\r", sp / 10u, sp % 10u); send(b); break;
    case MAIN_HR_TV_MODE_PRESSURE: snprintf(b, sizeof b, "T11\rS%u.%02u\rD1\r", sp / 100u, sp % 100u); send(b); break;
    default:                       send("O\r"); break;
    }
}

void tv_step(tv_link_t *t, uint16_t mode, uint16_t sp_pos_x10, int32_t sp_mtorr, int32_t fs_mtorr, uint32_t now)
{
    /* 收 */
    int c;
    while ((c = hal_uart_read_byte(HAL_UART_THROTTLE)) >= 0) {
        if (c == '\r') continue;
        if (c == '\n') {
            t->rx[t->rx_len] = 0;
            if (!t->rx_ovf && t->rx_len && tv_parse_line(t, t->rx, fs_mtorr)) { t->last_rx_ms = now; t->rx_seen = true; }
            t->rx_len = 0; t->rx_ovf = false;
            continue;
        }
        if (t->rx_len >= TV_LINE_MAX - 1) { t->rx_ovf = true; continue; }
        t->rx[t->rx_len++] = (char)c;
    }

    /* 命令：設定值換成 IQ+ 的單位；壓力設定值以 % 滿刻度送（限 0~100 %） */
    uint16_t sp = 0;
    if (mode == MAIN_HR_TV_MODE_POSITION) sp = sp_pos_x10 > 1000u ? 1000u : sp_pos_x10;
    else if (mode == MAIN_HR_TV_MODE_PRESSURE) {
        int64_t x = fs_mtorr > 0 && sp_mtorr > 0 ? (int64_t)sp_mtorr * 10000 / fs_mtorr : 0;
        sp = (uint16_t)(x > 10000 ? 10000 : x);
    } else if (mode > MAIN_HR_TV_MODE_PRESSURE) mode = MAIN_HR_TV_MODE_OPEN;
    if (!t->cmd_valid || mode != t->cmd_mode || sp != t->cmd_sp || now - t->last_cmd_ms >= TV_RESEND_MS) {
        send_cmd(mode, sp);
        t->cmd_valid = true; t->cmd_mode = mode; t->cmd_sp = sp; t->last_cmd_ms = now;
        t->last_poll_ms = now;   /* 這一圈不再塞查詢，下一個 TV_POLL_MS 再問 */
        return;
    }

    /* 輪詢 */
    if (now - t->last_poll_ms >= TV_POLL_MS) {
        t->last_poll_ms = now;
        send(t->poll_idx ? "R6\r" : "R5\r");
        t->poll_idx ^= 1u;
    }
}
