/*
 * main_app.c — 主控板主程式（骨架）
 *
 * 每圈做的事：
 *   1. 通訊層收發（IPC 讀寫 g_ir / g_hr）
 *   2. 收背板：各槽 IR、HELLO
 *   3. 兩層看門狗：IPC → 主控板；各槽 → 主控板
 *   4. Loadlock：收 SLK（UART / RS-485）→ 組 il_inputs → Loadlock 命令閘道（過互鎖才送）→ PM 命令過濾 → 持續監看
 *   5. 送背板：SYNC + 「核准後」的 HR（IPC 寫的是請求，主控板送出去的才算數）
 *   6. 輸出 TRANSFER_PERMIT、SAFE 線，踢硬體看門狗
 *   7. 控壓閥（IQ+ RS-232）、氣體偵測器（Midas-M 繼電器硬線 DI，2026-12-17）
 */
#include "main_app.h"
#include "bp_proto.h"
#include "gauge.h"
#include "hal_port.h"
#include "interlock.h"
#include "ll_gateway.h"
#include "reg_image.h"
#include "tv_link.h"
#include "registers_heater.h"
#include "registers_main.h"
#include "registers_motion.h"
#include "registers_process.h"
#include "registers_vacuum.h"
#include <limits.h>
#include <string.h>

/* 主控板自己的 DO 邏輯通道（實際腳位在 hal_port_stm32.c） */
enum { DO_TRANSFER_PERMIT = 0, DO_BUZZER, DO_TOWER_RED, DO_TOWER_YELLOW, DO_TOWER_GREEN, DO_TOWER_BLUE,
       DO_TV_CLOSE /* IQ+「Close Valve In」（低有效，板上電晶體拉低）：ON = 硬線強制關閥 */ };
/* DI_GAS_BASE 起每台 Midas-M 3 點：AL1_OK、AL2_OK、FAULT_OK（高 = 正常）。
 * Midas-M 繼電器要設成「平常激磁」（fail-safe）：斷線 / 斷電 = 讀到低 = 警報。Fault 繼電器出廠就是平常激磁 */
enum { DI_EMO_OK = 0, DI_CDA_OK, DI_TV_FAULT /* IQ+ Fault Status Out：高 = 故障或沒電 */, DI_GAS_BASE };
#define GAS_MAX_UNITS 3u


/* 製程板 DO 低 7 位元 = ALD_V1~7（前驅物閥） */
#define PROC_ALD_MASK ((uint16_t)((1u << (PROC_HR_DO_CMD_BIT_ALD_V7 + 1u)) - 1u))

static const fieldbus_ops_t *s_bus;
static const ald_slot_def_t s_slots[] = ALD_SLOT_TABLE;
static uint32_t s_slot_rx_ms[ALD_MAX_SLOTS];
static bool     s_slot_hello_ok[ALD_MAX_SLOTS];
static bool     s_slot_ir_seen[ALD_MAX_SLOTS];   /* 收過至少一次 IR（只有 HELLO 不算在線，表裡還是 0） */
static uint8_t  s_cmd_hold[ALD_MAX_SLOTS];
static uint16_t s_hr_out[ALD_SLOT_STRIDE];
static uint16_t s_ipc_hb, s_bp_hb;
static uint32_t s_ipc_hb_ms, s_last_sync_ms;
static bool     s_ipc_seen, s_safe = true;
static bool     s_reset_pending;   /* 收到 RESET_ALARM：先放開自己拉的 SAFE 線，等一下再看線是不是真的回高 */
static uint32_t s_reset_ms;
static ll_gateway_t s_llg;
static uint16_t s_lift_out;   /* 上一次核准送出的 Wafer lift 氣缸命令 */
static uint8_t  s_vac_denied;  /* 持續被擋的真空閥請求（bit0 GV、bit1 Chamber 粗抽）：只在剛被擋那一次記原因，
                                  不然每 10 ms 覆寫 IL_DENY，蓋掉 Loadlock 命令被擋的原因 */
static bool     s_fl_forcing;  /* 共用 Dry Pump：IPC 要前級閥開，但因 LL 粗抽被主控板暫關中 */
static uint32_t s_fl_forced_ms;
static tv_link_t s_tv;
static bool     s_gas_trip;        /* Midas-M AL2 / Fault 持續超過 GAS_DEBOUNCE_MS → 鎖住安全狀態，條件消失才能 RESET */
static uint16_t s_ald_sent;        /* 上一包實際送出的 ALD 閥位元（AL1 時只准維持、不准新開） */
static bool     s_gas_ald_denied;  /* 避免每圈重複記錄 */
static bool     s_gas_block;       /* 任何一台 AL1 / AL2 / Fault：擋開始製程 / RF */
static uint32_t s_gas_bad_since;

static const ald_slot_def_t *slot_def(uint8_t slot)
{
    for (unsigned i = 0; i < ALD_SLOT_TABLE_LEN; i++)
        if (s_slots[i].slot == slot) return &s_slots[i];
    return NULL;
}

static bool slot_online(uint8_t slot, uint32_t now)
{
    return s_slot_hello_ok[slot] && s_slot_ir_seen[slot] && now - s_slot_rx_ms[slot] <= SLOT_TIMEOUT_MS;
}

/* ---------------------------------------------------------------- 背板接收 */
static void bp_receive(uint32_t now)
{
    uint16_t id;
    uint8_t buf[BP_MAX_FRAME], len;
    while (hal_can_recv(&id, buf, &len) == 0) {
        bp_type_t t;
        uint8_t slot, chunk;
        bp_parse_id(id, &t, &slot, &chunk);
        const ald_slot_def_t *def = slot_def(slot);
        if (!def || slot == 0) continue;
        if (t == BP_T_HELLO) {
            bp_hello_t h;
            s_slot_hello_ok[slot] = bp_unpack_hello(buf, len, &h)
                && h.board_type == def->board_type && h.map_version == ALD_MAP_VERSION;
        } else if (t == BP_T_IR && s_slot_hello_ok[slot]) {
            if (bp_unpack_regs(buf, len, ir_slot(slot), def->ir_size) > 0) { s_slot_rx_ms[slot] = now; s_slot_ir_seen[slot] = true; }
        } else if (t == BP_T_SAFE) {
            s_safe = true;   /* 任何一塊板喊 SAFE，全部進安全狀態 */
        }
        /* BP_T_EVENT / BP_T_WAVE：TODO */
    }
}

/* ---------------------------------------------------------------- 互鎖輸入 */
/* 依型號 / 位址 / 滿刻度讀一顆壓力計。回傳 INT32_MAX = 壓力未知（離線 / 故障 / 未設定 / 超出上限） */
static int32_t read_gauge_mtorr(uint16_t model, uint16_t addr, int32_t fs_mtorr, uint32_t now, gauge_status_t *st)
{
    uint8_t slot = (uint8_t)(addr / ALD_SLOT_STRIDE);
    float torr = 0.0f;
    if (model == GAUGE_NONE || addr >= REG_IMAGE_SIZE || slot == 0) *st = GAUGE_NOT_CONFIGURED;
    else if (!slot_online(slot, now)) *st = GAUGE_OFFLINE;
    else *st = gauge_convert(model, g_ir[addr], (float)fs_mtorr / 1000.0f, &torr);
    if (*st != GAUGE_OK && *st != GAUGE_UNDER_RANGE) return INT32_MAX;
    float m = torr * 1000.0f + 0.5f;
    return m >= 2.0e9f ? INT32_MAX : (int32_t)m;
}

/* PM 壓力：依 HR PM_GAUGE_*（config 型號選單）換算，結果也放進 IR PM_PRES_MTORR / PM_GAUGE_STATUS */
static int32_t pm_pressure_mtorr(uint32_t now)
{
    const uint16_t *hr0 = hr_slot(0);
    uint16_t *ir0 = ir_slot(0);
    gauge_status_t st;
    int32_t p = read_gauge_mtorr(hr0[MAIN_HR_PM_GAUGE_MODEL], hr0[MAIN_HR_PM_GAUGE_AI_ADDR],
                                 reg_get_i32(&hr0[MAIN_HR_PM_GAUGE_FS_MTORR]), now, &st);
    reg_put_i32(&ir0[MAIN_IR_PM_PRES_MTORR], p);
    ir0[MAIN_IR_PM_GAUGE_STATUS] = (uint16_t)st;
    return p;
}

/* LL 擴充壓力計（預留，HR LL_GAUGE_MODEL ≠ NONE 才用）：有設定就取代 SLK 的壓力讀值。
 * SLK 不動；獨立壓力計量得到 1 Torr 以下，也不會有「斷線讀成低於下限」的疑慮 */
static void ll_gauge_override(il_inputs_t *in, uint32_t now)
{
    const uint16_t *hr0 = hr_slot(0);
    uint16_t *ir0 = ir_slot(0);
    uint16_t model = hr0[MAIN_HR_LL_GAUGE_MODEL];
    gauge_status_t st;
    int32_t p = read_gauge_mtorr(model, hr0[MAIN_HR_LL_GAUGE_AI_ADDR], reg_get_i32(&hr0[MAIN_HR_LL_GAUGE_FS_MTORR]), now, &st);
    reg_put_i32(&ir0[MAIN_IR_LL_GAUGE_PRES_MTORR], p);
    ir0[MAIN_IR_LL_GAUGE_STATUS] = (uint16_t)st;
    if (model == GAUGE_NONE) return;                  /* 沒裝：沿用 SLK 讀值 */
    if (p == INT32_MAX) { in->ll_pres_suspect = true; return; }   /* 設了卻讀不到 → 壓力未知 */
    in->ll_pres_mtorr = p;
    in->ll_pres_suspect = false;
}

/* ---------------------------------------------------------------- 防 Turbo 回壓（2026-12-17 使用者定案：保製程、犧牲 Turbo）
 * 前級壓力計假設裝在前級閥之後、跟 Chamber 粗抽共用的管路上（Turbo 隔離時仍量得到管路壓力）。
 * Turbo 到速後：
 *  - GV 關（製程用 Dry pump 抽）且前級 > IL_FL_WARN_MTORR 持續 IL_FL_DEBOUNCE_MS → HIGH：關 Turbo 前級閥隔離 Turbo，
 *    Chamber 粗抽照開、製程繼續；前級降回警告值 80 % 以下自動恢復。隔離超過 IL_FORELINE_OFF_MAX_S → TRIP（停 Turbo）。
 *  - GV 開（Turbo 在抽腔體）且前級 > IL_FL_MAX_MTORR 持續 IL_FL_DEBOUNCE_MS → TRIP：關 GV、停 Turbo。
 *    GV 開時介於警告與上限之間 = HIGH 只警告（GV 開著時關前級閥反而更糟）。
 *  - 壓力計故障 / 超出量程 / 離線 = 壓力很高。
 * TRIP 鎖住到 IPC 把 TURBO_ON 命令清掉且前級回到警告值以下。 */
static uint16_t s_fl_state;
static uint32_t s_fl_warn_since, s_fl_max_since, s_fl_iso_since;
static bool s_fl_warn_on, s_fl_max_on;

static uint16_t fl_update(uint32_t now)
{
    const uint16_t *hr0 = hr_slot(0);
    uint16_t *ir0 = ir_slot(0);
    const uint16_t *vac = ir_slot(VAC_DEFAULT_SLOT);
    gauge_status_t st;
    uint16_t model = hr0[MAIN_HR_FL_GAUGE_MODEL];
    int32_t p = read_gauge_mtorr(model, hr0[MAIN_HR_FL_GAUGE_AI_ADDR], reg_get_i32(&hr0[MAIN_HR_FL_GAUGE_FS_MTORR]), now, &st);
    reg_put_i32(&ir0[MAIN_IR_FL_PRES_MTORR], p);
    ir0[MAIN_IR_FL_GAUGE_STATUS] = (uint16_t)st;

    int32_t warn = hr0[MAIN_HR_IL_FL_WARN_MTORR], max = hr0[MAIN_HR_IL_FL_MAX_MTORR];
    uint32_t deb = hr0[MAIN_HR_IL_FL_DEBOUNCE_MS] <= MAIN_HR_IL_FL_DEBOUNCE_MS_MAX_RAW ? hr0[MAIN_HR_IL_FL_DEBOUNCE_MS] : 2000u;
    uint16_t iso_s = hr0[MAIN_HR_IL_FORELINE_OFF_MAX_S];
    if (iso_s < MAIN_HR_IL_FORELINE_OFF_MAX_S_MIN_RAW || iso_s > MAIN_HR_IL_FORELINE_OFF_MAX_S_MAX_RAW) iso_s = 60;
    bool turbo_out = vac[VAC_IR_DO_FB] & (1u << VAC_IR_DO_FB_BIT_TURBO_ON);
    bool turbo_req = hr_slot(VAC_DEFAULT_SLOT)[VAC_HR_DO_CMD] & (1u << VAC_HR_DO_CMD_BIT_TURBO_ON);
    bool gv_closed = vac[VAC_IR_DI] & (1u << VAC_IR_DI_BIT_TURBO_GV_CLOSED);
    bool bad = model != GAUGE_NONE && (st == GAUGE_FAULT || st == GAUGE_OVER_RANGE || st == GAUGE_OFFLINE || p == INT32_MAX);
    bool at_speed = vac[VAC_IR_DI] & (1u << VAC_IR_DI_BIT_TURBO_AT_SPEED);
    /* 只在 Turbo 到速後才判斷：起轉時前級本來就還在從大氣往下抽，由 Turbo 控制器自己保護 */
    bool check = model != GAUGE_NONE && turbo_out && at_speed;

    bool over_warn = check && warn > 0 && (bad || p > warn);
    bool over_max  = check && max > 0 && (bad || p > max);
    if (over_warn) { if (!s_fl_warn_on) { s_fl_warn_on = true; s_fl_warn_since = now; } } else s_fl_warn_on = false;
    if (over_max)  { if (!s_fl_max_on)  { s_fl_max_on = true;  s_fl_max_since = now; } }  else s_fl_max_on = false;
    bool warn_hit = s_fl_warn_on && now - s_fl_warn_since >= deb;
    bool max_hit  = s_fl_max_on && now - s_fl_max_since >= deb;
    bool low = warn <= 0 || (!bad && p != INT32_MAX && p <= warn - warn / 5);

    switch (s_fl_state) {
    case MAIN_IR_FL_STATE_TRIP:
        if (!turbo_req && (warn <= 0 || (!bad && p != INT32_MAX && p <= warn))) s_fl_state = MAIN_IR_FL_STATE_NORMAL;
        break;
    case MAIN_IR_FL_STATE_HIGH:
        if (!gv_closed && max_hit) { s_fl_state = MAIN_IR_FL_STATE_TRIP; break; }
        if (gv_closed && now - s_fl_iso_since >= (uint32_t)iso_s * 1000u) { s_fl_state = MAIN_IR_FL_STATE_TRIP; break; }
        if (!turbo_out || low) s_fl_state = MAIN_IR_FL_STATE_NORMAL;   /* 隔離中降速也不放開，等壓力降回來 */
        break;
    default:
        if (!gv_closed && max_hit) s_fl_state = MAIN_IR_FL_STATE_TRIP;
        else if (warn_hit) { s_fl_state = MAIN_IR_FL_STATE_HIGH; s_fl_iso_since = now; }
        break;
    }
    if (s_fl_state != MAIN_IR_FL_STATE_HIGH || !gv_closed) s_fl_iso_since = now;   /* 隔離計時只算 GV 關著的期間 */
    ir0[MAIN_IR_FL_STATE] = s_fl_state;
    return s_fl_state;
}

/* ---------------------------------------------------------------- 氣體偵測器（Midas-M，2026-12-17 使用者定案）
 * AL2 或 Fault 持續 GAS_DEBOUNCE_MS → 進安全狀態（SAFE_N 硬體會切前驅物閥、RF、加熱 SSR；N2 purge 照開）。
 * AL1 = 預警：不進安全狀態，但不准開始製程 / RF。HR GAS_UNITS = 0 → 不檢查（沒裝）。 */
static void gas_update(uint32_t now)
{
    const uint16_t *hr0 = hr_slot(0);
    uint16_t units = hr0[MAIN_HR_GAS_UNITS] > GAS_MAX_UNITS ? GAS_MAX_UNITS : hr0[MAIN_HR_GAS_UNITS];
    uint16_t deb = hr0[MAIN_HR_GAS_DEBOUNCE_MS] <= MAIN_HR_GAS_DEBOUNCE_MS_MAX_RAW ? hr0[MAIN_HR_GAS_DEBOUNCE_MS] : 500u;
    uint16_t bits = 0;
    bool bad = false;
    for (uint16_t u = 0; u < units; u++) {
        uint16_t ch = (uint16_t)(DI_GAS_BASE + u * 3u);
        bool al1 = !hal_di_read(ch), al2 = !hal_di_read((uint16_t)(ch + 1u)), flt = !hal_di_read((uint16_t)(ch + 2u));
        reg_bit(&bits, (uint16_t)(MAIN_IR_GAS_DI_BIT_U1_AL1 + u * 3u), al1);
        reg_bit(&bits, (uint16_t)(MAIN_IR_GAS_DI_BIT_U1_AL2 + u * 3u), al2);
        reg_bit(&bits, (uint16_t)(MAIN_IR_GAS_DI_BIT_U1_FAULT + u * 3u), flt);
        bad |= al2 || flt;
    }
    if (!bad) { s_gas_bad_since = now; s_gas_trip = false; }   /* 條件消失就放開（安全狀態本身仍要 IPC RESET） */
    else if (now - s_gas_bad_since >= deb) s_gas_trip = true;
    s_gas_block = bits != 0;
    reg_bit(&bits, MAIN_IR_GAS_DI_BIT_TRIP, s_gas_trip);
    ir_slot(0)[MAIN_IR_GAS_DI] = bits;
}

/* ---------------------------------------------------------------- 控壓閥（Nor-Cal TBV + IQ+，2026-12-17）
 * IPC 寫 HR TV_MODE / TV_SP_*，主控板依互鎖決定實際送出的模式（IR TV_MODE_OUT）：
 *   PM vent 中 → 強制關（另外硬線拉 Close Valve In，通訊斷了也關得掉）
 *   安全狀態 → 強制全開（讓 N2 purge 把前驅物抽走；vent 優先）
 * HR TV_ENABLE = DISABLED → 不送命令、不輪詢、不動硬線。 */
static void tv_update(const il_inputs_t *in, uint32_t now)
{
    const uint16_t *hr0 = hr_slot(0);
    uint16_t *ir0 = ir_slot(0);
    bool en = hr0[MAIN_HR_TV_ENABLE] == MAIN_HR_TV_ENABLE_ENABLED;
    int32_t fs = reg_get_i32(&hr0[MAIN_HR_TV_GAUGE_FS_MTORR]);
    if (fs < MAIN_HR_TV_GAUGE_FS_MTORR_MIN_RAW || fs > MAIN_HR_TV_GAUGE_FS_MTORR_MAX_RAW) fs = 10000;
    uint16_t mode = hr0[MAIN_HR_TV_MODE] <= MAIN_HR_TV_MODE_PRESSURE ? hr0[MAIN_HR_TV_MODE] : MAIN_HR_TV_MODE_OPEN;
    bool f_close = en && in->pm_venting;
    bool f_open = en && !f_close && s_safe;
    if (f_close) mode = MAIN_HR_TV_MODE_CLOSE;
    else if (f_open) mode = MAIN_HR_TV_MODE_OPEN;
    int32_t sp_p = (int32_t)hr0[MAIN_HR_TV_SP_PRESSURE];   /* scale 0.001 Torr = mTorr */
    if (sp_p > fs) sp_p = fs;

    hal_do_write(DO_TV_CLOSE, f_close);
    uint16_t st = 0;
    if (en) {
        tv_step(&s_tv, mode, hr0[MAIN_HR_TV_SP_POSITION], sp_p, fs, now);
        bool on = tv_online(&s_tv, now);
        reg_bit(&st, MAIN_IR_TV_STATUS_BIT_ONLINE, on);
        reg_bit(&st, MAIN_IR_TV_STATUS_BIT_FAULT, hal_di_read(DI_TV_FAULT));
        ir0[MAIN_IR_TV_PRESSURE] = !on || s_tv.pres_mtorr < 0 ? 0xFFFFu
                                 : (uint16_t)(s_tv.pres_mtorr > 65534 ? 65534 : s_tv.pres_mtorr);
        ir0[MAIN_IR_TV_POSITION] = !on || s_tv.pos_x10 < 0 ? 0xFFFFu : (uint16_t)s_tv.pos_x10;
    } else {
        tv_init(&s_tv);
        ir0[MAIN_IR_TV_PRESSURE] = 0xFFFFu;
        ir0[MAIN_IR_TV_POSITION] = 0xFFFFu;
    }
    reg_bit(&st, MAIN_IR_TV_STATUS_BIT_FORCED_CLOSE, f_close);
    reg_bit(&st, MAIN_IR_TV_STATUS_BIT_FORCED_OPEN, f_open);
    reg_bit(&st, MAIN_IR_TV_STATUS_BIT_ENABLED, en);
    ir0[MAIN_IR_TV_STATUS] = st;
    ir0[MAIN_IR_TV_MODE_OUT] = mode;
}

static void build_inputs(il_inputs_t *in, uint32_t now)
{
    memset(in, 0, sizeof *in);
    const uint16_t *hr0 = hr_slot(0);
    const uint16_t *proc = ir_slot(PROC_DEFAULT_SLOT);
    const uint16_t *vac = ir_slot(VAC_DEFAULT_SLOT);
    const uint16_t *mot = ir_slot(MOT_DEFAULT_SLOT);
    uint16_t purge = hr_slot(PROC_DEFAULT_SLOT)[PROC_HR_PURGE_VALVES];

    in->safe_active = s_safe;
    in->pm_slots_ok = slot_online(PROC_DEFAULT_SLOT, now) && slot_online(VAC_DEFAULT_SLOT, now)
                   && slot_online(MOT_DEFAULT_SLOT, now);
    uint32_t stale = hr0[MAIN_HR_IL_LL_STALE_MS] ? hr0[MAIN_HR_IL_LL_STALE_MS] : 500u;
    ll_fill_inputs(&s_llg, in, now, stale);

    in->pm_pres_mtorr = pm_pressure_mtorr(now);
    ll_gauge_override(in, now);
    in->pm_process_running = (proc[COM_IR_STATUS] & (1u << COM_IR_STATUS_BIT_RUNNING))
                          || (proc[PROC_IR_DO_FB] & PROC_ALD_MASK & (uint16_t)~purge);
    in->pm_rf_on = hr0[MAIN_HR_RF_ON] != 0;            /* TODO 改用 RF 電源實際回報 */
    in->pm_venting = vac[VAC_IR_DO_FB] & (1u << VAC_IR_DO_FB_BIT_CHAMBER_VENT);
    in->pm_turbo_gv_closed = vac[VAC_IR_DI] & (1u << VAC_IR_DI_BIT_TURBO_GV_CLOSED);
    in->pm_chamber_rough_open = vac[VAC_IR_DO_FB] & (1u << VAC_IR_DO_FB_BIT_CHAMBER_ROUGH);
    in->pm_foreline_open = vac[VAC_IR_DO_FB] & (1u << VAC_IR_DO_FB_BIT_TURBO_ROUGH);

    /* 交接（2026-11-11 使用者確認）：Heater module 在下位、Wafer lift 在 down → 手臂送片進來 →
     * Wafer lift up 接住 → 手臂退出 → Heater module up 到 Process 位置。
     * 取片時 Wafer lift 在 up（片在 pin 上），所以交接位置 = Heater 在下位 + Wafer lift 停在上 / 下任一定位。 */
    bool lift_dn = mot[MOT_IR_DI] & (1u << MOT_IR_DI_BIT_WAFER_LIFT_DOWN);
    bool lift_up = mot[MOT_IR_DI] & (1u << MOT_IR_DI_BIT_WAFER_LIFT_UP);
    uint16_t hstate = mot[MOT_IR_AXIS_STATE + 0];
    in->pm_heater_down = mot[MOT_IR_DI] & (1u << MOT_IR_DI_BIT_HEATER_DOWN);
    in->pm_heater_moving = hstate == 1u || hstate == 2u;            /* 1 moving, 2 homing */
    in->pm_at_transfer = in->pm_heater_down && !in->pm_heater_moving && (lift_dn != lift_up);

    in->sv_mode = hr0[MAIN_HR_IL_SV_MODE] == MAIN_HR_IL_SV_MODE_DIFF ? MAIN_HR_IL_SV_MODE_DIFF : MAIN_HR_IL_SV_MODE_BELOW;
    uint16_t below = hr0[MAIN_HR_IL_SV_BELOW_MTORR];
    if (below < MAIN_HR_IL_SV_BELOW_MTORR_MIN_RAW || below > MAIN_HR_IL_SV_BELOW_MTORR_MAX_RAW) below = 1000;
    in->sv_below_mtorr = below;
    uint16_t dp = hr0[MAIN_HR_IL_SV_DP_MAX_MTORR];
    if (dp < MAIN_HR_IL_SV_DP_MAX_MTORR_MIN_RAW || dp > MAIN_HR_IL_SV_DP_MAX_MTORR_MAX_RAW) dp = 50;
    in->sv_dp_max_mtorr = dp;
    in->ll_z_enabled = hr0[MAIN_HR_IL_LL_Z_ENABLE] != MAIN_HR_IL_LL_Z_ENABLE_DISABLED;
    in->arm_safe_pos = reg_get_i32(&hr0[MAIN_HR_IL_ARM_SAFE_POS]);
    in->fl_state = fl_update(now);
    in->gv_max_mtorr = hr0[MAIN_HR_IL_GV_MAX_MTORR] <= MAIN_HR_IL_GV_MAX_MTORR_MAX_RAW ? hr0[MAIN_HR_IL_GV_MAX_MTORR] : 1000;
    in->gas_alarm = s_gas_block;
}

static void record_deny(uint32_t deny, il_action_t act)
{
    if (!deny) return;
    ir_slot(0)[MAIN_IR_IL_DENY] = (uint16_t)deny;
    ir_slot(0)[MAIN_IR_IL_DENY2] = (uint16_t)(deny >> 16);
    ir_slot(0)[MAIN_IR_IL_DENY_ACTION] = (uint16_t)act;
}

/* ---------------------------------------------------------------- 共用 Dry Pump
 * IPC 要 Turbo 前級閥開（Turbo 需要前級），但 LL 粗抽中被暫關：關超過 HR IL_FORELINE_OFF_MAX_S
 * → 停 LL 粗抽（保護 Turbo），IL_DENY2 FORELINE_TIMEOUT 告訴 IPC 原因 */
static void foreline_watch(uint8_t react, uint32_t now)
{
    bool want = hr_slot(VAC_DEFAULT_SLOT)[VAC_HR_DO_CMD] & (1u << VAC_HR_DO_CMD_BIT_TURBO_ROUGH);
    bool forced = want && (react & IL_REACT_FORELINE_OFF);
    if (!forced) { s_fl_forcing = false; return; }
    if (!s_fl_forcing) { s_fl_forcing = true; s_fl_forced_ms = now; return; }
    uint16_t max_s = hr_slot(0)[MAIN_HR_IL_FORELINE_OFF_MAX_S];
    if (max_s < MAIN_HR_IL_FORELINE_OFF_MAX_S_MIN_RAW || max_s > MAIN_HR_IL_FORELINE_OFF_MAX_S_MAX_RAW) max_s = 60;
    if (now - s_fl_forced_ms >= (uint32_t)max_s * 1000u) {
        ll_gateway_stop_rough(&s_llg, ir_slot(0), now);
        record_deny(IL_DENY2(FORELINE_TIMEOUT), IL_ACT_LL_PUMP);
        s_fl_forced_ms = now;   /* 重新計時，不會每圈一直送停止命令 */
    }
}

/* ---------------------------------------------------------------- PM 命令過濾
 * IPC 寫進 g_hr 的是「請求」；這裡複製一份到 s_hr_out，把不准的位元清掉再送出去。 */
static void filter_hr(uint8_t slot, const il_inputs_t *in, uint8_t react)
{
    const ald_slot_def_t *def = slot_def(slot);
    memcpy(s_hr_out, hr_slot(slot), def->hr_size * sizeof(uint16_t));
    s_hr_out[COM_HR_HEARTBEAT] = s_bp_hb;

    if (slot == PROC_DEFAULT_SLOT) {
        uint16_t purge = s_hr_out[PROC_HR_PURGE_VALVES];
        uint16_t ald_bits = s_hr_out[PROC_HR_DO_CMD] & PROC_ALD_MASK & (uint16_t)~purge;
        /* PM-12（2026-12-17）：氣體偵測器有任何警報 → 不准「開始」製程；已在跑的不因 AL1 中斷 */
        if (s_hr_out[COM_HR_COMMAND] == COM_HR_COMMAND_START && in->gas_alarm) {
            record_deny(IL_DENY2(GAS_ALARM), IL_ACT_PM_PROCESS);
            s_hr_out[COM_HR_COMMAND] = COM_HR_COMMAND_NONE;
        }
        /* 同上：IPC 直接開閥的步驟（通氣 / 確認溫度）不經 START，AL1 時一樣不准「新開」製程氣體閥；
         * 已經開著的維持（不中斷），關掉後就不能再開，直到警報解除 */
        if (in->gas_alarm) {
            uint16_t newbits = ald_bits & (uint16_t)~s_ald_sent;
            if (newbits) {
                if (!s_gas_ald_denied) record_deny(IL_DENY2(GAS_ALARM), IL_ACT_PM_PROCESS);
                s_gas_ald_denied = true;
                s_hr_out[PROC_HR_DO_CMD] &= (uint16_t)~newbits;
                ald_bits &= (uint16_t)~newbits;
            } else s_gas_ald_denied = false;
        } else s_gas_ald_denied = false;
        if (s_hr_out[COM_HR_COMMAND] == COM_HR_COMMAND_START || ald_bits) {
            uint32_t d = il_check(IL_ACT_PM_PROCESS, in);
            if (d) {
                record_deny(d, IL_ACT_PM_PROCESS);
                if (s_hr_out[COM_HR_COMMAND] == COM_HR_COMMAND_START) s_hr_out[COM_HR_COMMAND] = COM_HR_COMMAND_NONE;
                s_hr_out[PROC_HR_DO_CMD] &= (uint16_t)~ald_bits;
            }
        }
        if (react & IL_REACT_PM_ABORT) {
            s_hr_out[COM_HR_COMMAND] = COM_HR_COMMAND_STOP;
            s_hr_out[PROC_HR_DO_CMD] &= (uint16_t)~(PROC_ALD_MASK & (uint16_t)~purge);
        }
        s_ald_sent = s_hr_out[PROC_HR_DO_CMD] & PROC_ALD_MASK & (uint16_t)~purge;
    } else if (slot == VAC_DEFAULT_SLOT) {
        uint16_t vent = 1u << VAC_HR_DO_CMD_BIT_CHAMBER_VENT;
        if (s_hr_out[VAC_HR_DO_CMD] & vent) {
            uint32_t d = il_check(IL_ACT_PM_VENT, in);
            if (d || (react & IL_REACT_PM_ABORT)) { record_deny(d, IL_ACT_PM_VENT); s_hr_out[VAC_HR_DO_CMD] &= (uint16_t)~vent; }
        }
        /* PM-06：SV 不是確定關閉 → Turbo GV 不准開；已開著的也會在下一包被關掉（每 10 ms 重新判斷） */
        uint16_t gv = 1u << VAC_HR_DO_CMD_BIT_TURBO_GV;
        if (s_hr_out[VAC_HR_DO_CMD] & gv) {
            uint32_t d = il_check(IL_ACT_PM_TURBO_GV_OPEN, in);
            if (d && !(s_vac_denied & 1u)) record_deny(d, IL_ACT_PM_TURBO_GV_OPEN);
            if (d) s_hr_out[VAC_HR_DO_CMD] &= (uint16_t)~gv;
            s_vac_denied = (uint8_t)((s_vac_denied & ~1u) | (d ? 1u : 0u));
        } else s_vac_denied &= (uint8_t)~1u;
        /* PM-07 / MON-05：共用 Dry Pump。LL 粗抽中 → Chamber 粗抽不准開、Turbo 前級閥暫關。
         * 每包都從 IPC 的請求重算，所以 LL 抽完下一包就自動恢復 IPC 要的狀態 */
        uint16_t crough = 1u << VAC_HR_DO_CMD_BIT_CHAMBER_ROUGH;
        if (s_hr_out[VAC_HR_DO_CMD] & crough) {
            uint32_t d = il_check(IL_ACT_PM_CHAMBER_ROUGH, in);
            if (d && !(s_vac_denied & 2u)) record_deny(d, IL_ACT_PM_CHAMBER_ROUGH);
            if (d) s_hr_out[VAC_HR_DO_CMD] &= (uint16_t)~crough;
            s_vac_denied = (uint8_t)((s_vac_denied & ~2u) | (d ? 2u : 0u));
        } else s_vac_denied &= (uint8_t)~2u;
        if (react & IL_REACT_FORELINE_OFF)
            s_hr_out[VAC_HR_DO_CMD] &= (uint16_t)~((1u << VAC_HR_DO_CMD_BIT_TURBO_ROUGH) | crough);
        /* MON-06：製程中前級壓力高 → 關 Turbo 前級閥隔離 Turbo（Chamber 粗抽照開，製程繼續） */
        uint16_t tr = 1u << VAC_HR_DO_CMD_BIT_TURBO_ROUGH;
        if ((react & IL_REACT_FL_ISOLATE) && (s_hr_out[VAC_HR_DO_CMD] & tr)) {
            if (!(s_vac_denied & 8u)) record_deny(IL_DENY2(FORELINE_HIGH), IL_ACT_PM_TURBO_GV_OPEN);
            s_hr_out[VAC_HR_DO_CMD] &= (uint16_t)~tr;
            s_vac_denied |= 8u;
        } else s_vac_denied &= (uint8_t)~8u;
        /* MON-07：跳脫 → 停 Turbo（GV 已由上面的 il_check 擋掉） */
        uint16_t ton = 1u << VAC_HR_DO_CMD_BIT_TURBO_ON;
        if ((react & IL_REACT_FL_TRIP) && (s_hr_out[VAC_HR_DO_CMD] & ton)) {
            if (!(s_vac_denied & 4u)) record_deny(IL_DENY2(FORELINE_TRIP), IL_ACT_PM_TURBO_GV_OPEN);
            s_hr_out[VAC_HR_DO_CMD] &= (uint16_t)~ton;
            s_vac_denied |= 4u;
        } else s_vac_denied &= (uint8_t)~4u;
    } else if (slot == MOT_DEFAULT_SLOT) {
        /* PM-04 / MON-04：Heater module（軸 0） */
        uint16_t *hc = &s_hr_out[MOT_HR_AXIS_CMD + 0];
        if (*hc == MOT_HR_AXIS_CMD_MOVE || *hc == MOT_HR_AXIS_CMD_HOME) {
            uint32_t d = il_check(IL_ACT_PM_HEATER_MOVE, in);
            if (d) { record_deny(d, IL_ACT_PM_HEATER_MOVE); *hc = MOT_HR_AXIS_CMD_NONE; }
        }
        if (react & IL_REACT_HEATER_STOP) *hc = MOT_HR_AXIS_CMD_STOP;
        /* PM-05：Wafer lift 氣缸。命令有變化才檢查；不准就維持上一次核准的狀態（不是清成 0，避免片掉下來） */
        uint16_t mask = (1u << MOT_HR_DO_CMD_BIT_WAFER_LIFT_UP) | (1u << MOT_HR_DO_CMD_BIT_WAFER_LIFT_DOWN);
        uint16_t want = s_hr_out[MOT_HR_DO_CMD] & mask;
        if (want != s_lift_out) {
            uint32_t d = il_check(IL_ACT_PM_LIFT_MOVE, in);
            if (d) record_deny(d, IL_ACT_PM_LIFT_MOVE);
            else   s_lift_out = want;
        }
        s_hr_out[MOT_HR_DO_CMD] = (uint16_t)((s_hr_out[MOT_HR_DO_CMD] & (uint16_t)~mask) | s_lift_out);
    }
    if (s_safe) s_hr_out[COM_HR_COMMAND] = COM_HR_COMMAND_ENTER_SAFE;
}

static void bp_send_all(const il_inputs_t *in, uint8_t react, uint32_t now)
{
    if (now - s_last_sync_ms < BP_SYNC_MS) return;
    s_last_sync_ms = now;
    s_bp_hb++;

    uint8_t buf[BP_MAX_FRAME];
    bp_sync_t sy = { s_bp_hb, now, (uint8_t)((s_safe ? BP_SYNC_SAFE_REQ : 0) | (s_safe ? 0 : BP_SYNC_RUN_OK)) };
    hal_can_send(bp_make_id(BP_T_SYNC, BP_BROADCAST_SLOT, 0), buf, bp_pack_sync(buf, &sy));

    for (unsigned i = 0; i < ALD_SLOT_TABLE_LEN; i++) {
        uint8_t slot = s_slots[i].slot;
        if (slot == 0) continue;
        filter_hr(slot, in, react);
        bp_send_image(BP_T_HR, slot, s_hr_out, s_slots[i].hr_size);
        /* 一次性命令（START / STOP / RESET_ALARM）轉送幾輪後清掉，避免重複執行 */
        uint16_t *cmd = &hr_slot(slot)[COM_HR_COMMAND];
        if (*cmd != COM_HR_COMMAND_NONE && ++s_cmd_hold[slot] >= CMD_HOLD_FRAMES) { *cmd = COM_HR_COMMAND_NONE; s_cmd_hold[slot] = 0; }
    }
}

/* ---------------------------------------------------------------- IPC 看門狗 */
static bool s_ipc_ok;

/* 燈塔 / 蜂鳴器：燈號規則與閃爍由 IPC 決定（HR DO_CMD）。主控板只做兩件保底：
 * 安全狀態一定亮紅燈；IPC 斷線時其他燈與蜂鳴器關掉（沒有人能消音），只留紅燈。
 * 實際輸出回報在 IR DO_OUT。 */
static void tower_out(void)
{
    uint16_t cmd = s_ipc_ok ? hr_slot(0)[MAIN_HR_DO_CMD] : 0;
    bool red = s_safe || (cmd >> MAIN_HR_DO_CMD_BIT_TOWER_RED & 1u);
    bool out[5] = { cmd >> MAIN_HR_DO_CMD_BIT_BUZZER & 1u, red, cmd >> MAIN_HR_DO_CMD_BIT_TOWER_YELLOW & 1u,
                    cmd >> MAIN_HR_DO_CMD_BIT_TOWER_GREEN & 1u, cmd >> MAIN_HR_DO_CMD_BIT_TOWER_BLUE & 1u };
    static const uint16_t ch[5] = { DO_BUZZER, DO_TOWER_RED, DO_TOWER_YELLOW, DO_TOWER_GREEN, DO_TOWER_BLUE };
    static const uint16_t bit[5] = { MAIN_IR_DO_OUT_BIT_BUZZER, MAIN_IR_DO_OUT_BIT_TOWER_RED, MAIN_IR_DO_OUT_BIT_TOWER_YELLOW,
                                     MAIN_IR_DO_OUT_BIT_TOWER_GREEN, MAIN_IR_DO_OUT_BIT_TOWER_BLUE };
    uint16_t fb = 0;
    for (unsigned i = 0; i < 5; i++) { hal_do_write(ch[i], out[i]); reg_bit(&fb, bit[i], out[i]); }
    ir_slot(0)[MAIN_IR_DO_OUT] = fb;
}

static void ipc_watchdog(uint32_t now)
{
    uint16_t *hr0 = hr_slot(0), *ir0 = ir_slot(0);
    if (hr0[COM_HR_HEARTBEAT] != s_ipc_hb) {
        s_ipc_hb = hr0[COM_HR_HEARTBEAT];
        s_ipc_hb_ms = now;
        s_ipc_seen = true;
    }
    uint16_t wd = hr0[COM_HR_WATCHDOG_MS];
    if (wd < COM_HR_WATCHDOG_MS_MIN_RAW || wd > COM_HR_WATCHDOG_MS_MAX_RAW) wd = 1000;
    bool ok = s_ipc_seen && now - s_ipc_hb_ms < wd && s_bus->link_up();
    s_ipc_ok = ok;
    reg_bit(&ir0[COM_IR_STATUS], COM_IR_STATUS_BIT_WATCHDOG_TRIPPED, s_ipc_seen && !ok);
    if (!ok) s_safe = true;
    if (s_gas_trip) { if (!s_safe) s_reset_pending = false; s_safe = true; }
    if (!hal_safe_line_ok() || !hal_di_read(DI_EMO_OK)) { if (!s_safe) s_reset_pending = false; s_safe = true; }

    /* 解除安全狀態：IPC 連線正常 + 硬體線正常 + IPC 下 RESET_ALARM。
     * SAFE 線是開集極線，主控板在安全狀態時自己也在拉低，所以要先放開 SAFE_RELEASE_MS
     * 再讀：線回高 = 沒有別人（EMO 迴路、其他板）在拉，才真的解除；否則維持安全狀態、重新拉低。 */
    if (hr0[COM_HR_COMMAND] == COM_HR_COMMAND_RESET_ALARM) {
        hr0[COM_HR_COMMAND] = COM_HR_COMMAND_NONE;
        if (s_safe && ok && hal_di_read(DI_EMO_OK)) { s_reset_pending = true; s_reset_ms = now; }
    } else if (hr0[COM_HR_COMMAND] == COM_HR_COMMAND_ENTER_SAFE) {
        hr0[COM_HR_COMMAND] = COM_HR_COMMAND_NONE;
        s_safe = true;
    }
    if (s_reset_pending && now - s_reset_ms >= SAFE_RELEASE_MS) {
        s_reset_pending = false;
        if (ok && hal_safe_line_ok() && hal_di_read(DI_EMO_OK) && !s_gas_trip) s_safe = false;
    }
    if (!s_safe) s_reset_pending = false;
    ir0[COM_IR_HEARTBEAT_ECHO] = s_ipc_hb;
}

/* ---------------------------------------------------------------- 主程式 */
void main_app_init(const fieldbus_ops_t *bus)
{
    s_bus = bus;
    reg_image_init();
    ll_gateway_init(&s_llg);
    s_vac_denied = 0;
    s_fl_forcing = false;
    tv_init(&s_tv);
    s_gas_trip = s_gas_block = s_gas_ald_denied = false;
    s_ald_sent = 0;
    s_gas_bad_since = 0;
    hal_do_write(DO_TRANSFER_PERMIT, false);   /* 開機先拉掉傳送許可 */
    uint16_t *ir0 = ir_slot(0);
    ir0[COM_IR_BOARD_TYPE] = MAIN_BOARD_TYPE;
    ir0[COM_IR_FW_VERSION] = MAIN_FW_VERSION;
    ir0[COM_IR_MAP_VERSION] = ALD_MAP_VERSION;
    ir0[COM_IR_SLOT_ID] = 0;
    s_bus->init();
}

void main_app_loop(void)
{
    uint32_t now = hal_millis();
    uint16_t *ir0 = ir_slot(0);

    s_bus->poll();
    bp_receive(now);
    gas_update(now);
    ipc_watchdog(now);

    ll_gateway_rx(&s_llg, ir0, now);
    il_inputs_t in;
    build_inputs(&in, now);
    ll_gateway_step(&s_llg, ir0, hr_slot(0), &in, now);
    uint8_t react = il_monitor(&in);
    foreline_watch(react, now);
    tv_update(&in, now);

    bool permit = !(react & IL_REACT_PERMIT_OFF);
    hal_do_write(DO_TRANSFER_PERMIT, permit);
    hal_safe_line_pull(s_safe && !s_reset_pending);
    tower_out();
    bp_send_all(&in, react, now);

    /* 狀態回報 */
    uint16_t online = 1;   /* 槽 0 = 自己 */
    for (unsigned i = 0; i < ALD_SLOT_TABLE_LEN; i++)
        if (s_slots[i].slot && slot_online(s_slots[i].slot, now)) online |= (uint16_t)(1u << s_slots[i].slot);
    ir0[MAIN_IR_SLOT_ONLINE] = online;
    uint16_t di = 0;
    reg_bit(&di, MAIN_IR_DI_BIT_SAFE_LINE_OK, hal_safe_line_ok());
    reg_bit(&di, MAIN_IR_DI_BIT_EMO_OK, hal_di_read(DI_EMO_OK));
    reg_bit(&di, MAIN_IR_DI_BIT_CDA_OK, hal_di_read(DI_CDA_OK));
    reg_bit(&di, MAIN_IR_DI_BIT_TRANSFER_PERMIT_OUT, permit);
    ir0[MAIN_IR_DI] = di;
    ir0[MAIN_IR_SYS_STATE] = s_safe ? MAIN_IR_SYS_STATE_SAFE
                           : in.pm_process_running ? MAIN_IR_SYS_STATE_PROCESS
                           : (in.ll_sv != SLK_SV_CLOSED) ? MAIN_IR_SYS_STATE_TRANSFER
                           : MAIN_IR_SYS_STATE_IDLE;
    reg_bit(&ir0[COM_IR_STATUS], COM_IR_STATUS_BIT_SAFE_STATE, s_safe);
    reg_bit(&ir0[COM_IR_STATUS], COM_IR_STATUS_BIT_READY, !s_safe);
    ir0[COM_IR_BOARD_COUNTER]++;
    /* TODO RF 串列埠閘道（等鎧泰手冊） */

    hal_iwdg_kick();
}
