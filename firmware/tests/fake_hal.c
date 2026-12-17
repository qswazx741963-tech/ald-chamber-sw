#include "fake_hal.h"
#include "hal_port.h"
#include <string.h>

uint32_t fake_now;
bool fake_do[32], fake_di[32], fake_safe_line = true, fake_safe_pulled;
uint16_t fake_ai[16];
uint8_t fake_slot, fake_board_type;
char fake_uart_tx[4096], fake_tv_tx[4096];
int fake_can_sent;

static char rx_buf[4096], tv_rx_buf[1024];
static size_t rx_head, rx_len, tv_rx_head, tv_rx_len;
static struct { uint16_t id; uint8_t d[64]; uint8_t len; } can_q[64];
static int can_head, can_len;

uint8_t fake_ecat_al_state;

void fake_reset(void)
{
    fake_now = 0;
    fake_ecat_al_state = 1;
    memset(fake_do, 0, sizeof fake_do);
    memset(fake_di, 0, sizeof fake_di);
    memset(fake_ai, 0, sizeof fake_ai);
    fake_safe_line = true;
    fake_safe_pulled = false;
    fake_uart_tx[0] = 0;
    fake_tv_tx[0] = 0;
    fake_can_sent = 0;
    rx_head = rx_len = 0;
    tv_rx_head = tv_rx_len = 0;
    memset(fake_tc_ok, 0, sizeof fake_tc_ok);
    memset(fake_step_busy, 0, sizeof fake_step_busy);
    memset(fake_step_fault, 0, sizeof fake_step_fault);
    memset(fake_step_pos, 0, sizeof fake_step_pos);
    can_head = can_len = 0;
}

void fake_uart_rx_push(const char *s)
{
    size_t n = strlen(s);
    memcpy(rx_buf + rx_len, s, n);
    rx_len += n;
}

void fake_tv_rx_push(const char *s)
{
    size_t n = strlen(s);
    if (tv_rx_len + n > sizeof tv_rx_buf) tv_rx_head = tv_rx_len = 0;
    memcpy(tv_rx_buf + tv_rx_len, s, n);
    tv_rx_len += n;
}

void fake_can_rx_push(uint16_t id, const uint8_t *d, uint8_t len)
{
    can_q[can_len].id = id;
    memcpy(can_q[can_len].d, d, len);
    can_q[can_len].len = len;
    can_len++;
}

uint32_t hal_millis(void) { return fake_now; }
void hal_do_write(uint16_t ch, bool on) { if (ch < 32) fake_do[ch] = on; }
bool hal_di_read(uint16_t ch) { return ch < 32 && fake_di[ch]; }
uint16_t hal_ai_read_mv(uint16_t ch) { return ch < 16 ? fake_ai[ch] : 0; }
uint16_t fake_ao[16];
void hal_ao_write_mv(uint16_t ch, uint16_t mv) { if (ch < 16) fake_ao[ch] = mv; }
int hal_can_send(uint16_t id, const uint8_t *data, uint8_t len) { (void)id; (void)data; (void)len; fake_can_sent++; return 0; }
int hal_can_recv(uint16_t *id, uint8_t *data, uint8_t *len)
{
    if (can_head >= can_len) return -1;
    *id = can_q[can_head].id;
    memcpy(data, can_q[can_head].d, can_q[can_head].len);
    *len = can_q[can_head].len;
    can_head++;
    return 0;
}
uint8_t hal_slot_id(void) { return fake_slot; }
uint8_t hal_board_type_straps(void) { return fake_board_type; }
bool hal_safe_line_ok(void) { return fake_safe_line && !fake_safe_pulled; }   /* 開集極線：自己拉低也讀到低 */
void hal_safe_line_pull(bool pull_low) { fake_safe_pulled = pull_low; }
int hal_uart_write(uint8_t port, const char *s, uint16_t len)
{
    char *buf = port == HAL_UART_THROTTLE ? fake_tv_tx : fake_uart_tx;   /* 其他埠沿用 Loadlock 的緩衝（舊測試） */
    size_t cap = port == HAL_UART_THROTTLE ? sizeof fake_tv_tx : sizeof fake_uart_tx;
    size_t cur = strlen(buf);
    if (cur + len >= cap) cur = 0, buf[0] = 0;
    memcpy(buf + cur, s, len);
    buf[cur + len] = 0;
    return 0;
}
int hal_uart_read_byte(uint8_t port)
{
    if (port == HAL_UART_THROTTLE) return tv_rx_head < tv_rx_len ? (unsigned char)tv_rx_buf[tv_rx_head++] : -1;
    return rx_head < rx_len ? (unsigned char)rx_buf[rx_head++] : -1;
}
void hal_iwdg_kick(void) {}
bool hal_ecat_init(void) { return true; }
void hal_ecat_poll(void) {}
uint8_t hal_ecat_al_state(void) { return fake_ecat_al_state; }

/* 熱電偶 / 步進：測試用簡單假實作 */
float   fake_tc[16];
bool    fake_tc_ok[16];
int32_t fake_step_pos[2], fake_step_target[2];
bool    fake_step_busy[2], fake_step_fault[2];
bool hal_tc_read(uint16_t ch, float *degc) { if (ch >= 16 || !fake_tc_ok[ch]) return false; *degc = fake_tc[ch]; return true; }
void hal_step_move(uint8_t a, int32_t target, uint16_t sps) { (void)sps; if (a < 2) { fake_step_target[a] = target; fake_step_busy[a] = true; } }
void hal_step_home(uint8_t a, uint16_t sps) { (void)sps; if (a < 2) { fake_step_target[a] = 0; fake_step_busy[a] = true; } }
void hal_step_stop(uint8_t a) { if (a < 2) fake_step_busy[a] = false; }
int32_t hal_step_pos(uint8_t a) { return a < 2 ? fake_step_pos[a] : 0; }
bool hal_step_busy(uint8_t a) { return a < 2 && fake_step_busy[a]; }
bool hal_step_fault(uint8_t a) { return a < 2 && fake_step_fault[a]; }
