/* 自動產生，請勿手改。來源：shared/modbus/registers.yaml */
#pragma once
#include <stdint.h>

/*
 * EtherCAT PDO ↔ 暫存器表對應（主控板從站與 IPC 主站共用）
 *   RxPDO 0x1600（主站 → 主控板）：所有 HR，entry = 0x7000:n，每個 16 bit
 *   TxPDO 0x1A00（主控板 → 主站）：所有 IR，entry = 0x6000:n，每個 16 bit
 * 每一段 { 槽號, 區內起始位址, 長度(word), PDO 內 word 偏移 }；PDO 內順序 = 槽號、位址遞增
 */
#define ALD_ECAT_VENDOR_ID     0x00000000u  /* TODO ETG 申請 */
#define ALD_ECAT_PRODUCT_CODE  0x00A1D001u
#define ALD_ECAT_REVISION      4u   /* = map_version */
#define ALD_PDO_RX_WORDS       254u
#define ALD_PDO_TX_WORDS       156u
#define ALD_PDO_RX_INDEX       0x1600u
#define ALD_PDO_TX_INDEX       0x1A00u
#define ALD_PDO_RX_OBJ         0x7000u
#define ALD_PDO_TX_OBJ         0x6000u

typedef struct { uint8_t slot; uint16_t addr; uint16_t len; uint16_t pdo_off; } ald_pdo_seg_t;

#define ALD_PDO_RX_SEGS { \
    { 0u, 0u, 3u, 0u }, /* main */ \
    { 0u, 10u, 1u, 3u }, /* main */ \
    { 0u, 20u, 3u, 4u }, /* main */ \
    { 0u, 30u, 3u, 7u }, /* main */ \
    { 0u, 100u, 4u, 10u }, /* main */ \
    { 0u, 150u, 9u, 14u }, /* main */ \
    { 0u, 160u, 4u, 23u }, /* main */ \
    { 0u, 165u, 4u, 27u }, /* main */ \
    { 0u, 170u, 8u, 31u }, /* main */ \
    { 1u, 0u, 3u, 39u }, /* process */ \
    { 1u, 10u, 1u, 42u }, /* process */ \
    { 1u, 20u, 8u, 43u }, /* process */ \
    { 1u, 100u, 3u, 51u }, /* process */ \
    { 1u, 110u, 16u, 54u }, /* process */ \
    { 1u, 130u, 16u, 70u }, /* process */ \
    { 1u, 150u, 4u, 86u }, /* process */ \
    { 1u, 160u, 32u, 90u }, /* process */ \
    { 2u, 0u, 3u, 122u }, /* heater */ \
    { 2u, 10u, 1u, 125u }, /* heater */ \
    { 2u, 20u, 16u, 126u }, /* heater */ \
    { 2u, 40u, 16u, 142u }, /* heater */ \
    { 2u, 60u, 16u, 158u }, /* heater */ \
    { 2u, 80u, 16u, 174u }, /* heater */ \
    { 2u, 100u, 16u, 190u }, /* heater */ \
    { 2u, 120u, 16u, 206u }, /* heater */ \
    { 2u, 140u, 16u, 222u }, /* heater */ \
    { 3u, 0u, 3u, 238u }, /* vacuum */ \
    { 3u, 10u, 1u, 241u }, /* vacuum */ \
    { 4u, 0u, 3u, 242u }, /* motion */ \
    { 4u, 10u, 1u, 245u }, /* motion */ \
    { 4u, 20u, 4u, 246u }, /* motion */ \
    { 4u, 30u, 2u, 250u }, /* motion */ \
    { 4u, 40u, 2u, 252u }, /* motion */ \
}
#define ALD_PDO_RX_SEG_COUNT 33u

#define ALD_PDO_TX_SEGS { \
    { 0u, 0u, 9u, 0u }, /* main */ \
    { 0u, 10u, 7u, 9u }, /* main */ \
    { 0u, 30u, 3u, 16u }, /* main */ \
    { 0u, 40u, 6u, 19u }, /* main */ \
    { 0u, 100u, 18u, 25u }, /* main */ \
    { 0u, 120u, 3u, 43u }, /* main */ \
    { 0u, 124u, 3u, 46u }, /* main */ \
    { 0u, 128u, 4u, 49u }, /* main */ \
    { 1u, 0u, 9u, 53u }, /* process */ \
    { 1u, 10u, 1u, 62u }, /* process */ \
    { 1u, 20u, 1u, 63u }, /* process */ \
    { 1u, 30u, 9u, 64u }, /* process */ \
    { 1u, 40u, 2u, 73u }, /* process */ \
    { 1u, 50u, 1u, 75u }, /* process */ \
    { 2u, 0u, 9u, 76u }, /* heater */ \
    { 2u, 10u, 1u, 85u }, /* heater */ \
    { 2u, 20u, 1u, 86u }, /* heater */ \
    { 2u, 30u, 16u, 87u }, /* heater */ \
    { 2u, 50u, 16u, 103u }, /* heater */ \
    { 3u, 0u, 9u, 119u }, /* vacuum */ \
    { 3u, 10u, 1u, 128u }, /* vacuum */ \
    { 3u, 20u, 2u, 129u }, /* vacuum */ \
    { 3u, 30u, 8u, 131u }, /* vacuum */ \
    { 4u, 0u, 9u, 139u }, /* motion */ \
    { 4u, 10u, 1u, 148u }, /* motion */ \
    { 4u, 20u, 1u, 149u }, /* motion */ \
    { 4u, 30u, 4u, 150u }, /* motion */ \
    { 4u, 40u, 2u, 154u }, /* motion */ \
}
#define ALD_PDO_TX_SEG_COUNT 28u

/* HR 開機預設值 { 絕對位址, 原始值 }（registers.yaml 的 default）：主控板 reg_image_init 與 IPC 主站程式 bridge_init 都載入 */
typedef struct { uint16_t addr; uint16_t value; } ald_hr_default_t;
#define ALD_HR_DEFAULTS { \
    { 2u, 1000u }, /* main.WATCHDOG_MS */ \
    { 150u, 50u }, /* main.IL_SV_DP_MAX_MTORR */ \
    { 151u, 1u }, /* main.IL_LL_Z_ENABLE */ \
    { 152u, 500u }, /* main.IL_LL_STALE_MS */ \
    { 154u, 5894u }, /* main.IL_ARM_SAFE_POS */ \
    { 156u, 1000u }, /* main.IL_SV_BELOW_MTORR */ \
    { 157u, 10000u }, /* main.IL_LL_JUMP_MTORR */ \
    { 158u, 60u }, /* main.IL_FORELINE_OFF_MAX_S */ \
    { 160u, 2u }, /* main.PM_GAUGE_MODEL */ \
    { 161u, 633u }, /* main.PM_GAUGE_AI_ADDR */ \
    { 162u, 15u }, /* main.PM_GAUGE_FS_MTORR */ \
    { 163u, 16960u }, /* main.PM_GAUGE_FS_MTORR */ \
    { 170u, 2u }, /* main.FL_GAUGE_MODEL */ \
    { 171u, 634u }, /* main.FL_GAUGE_AI_ADDR */ \
    { 174u, 2000u }, /* main.IL_FL_WARN_MTORR */ \
    { 175u, 5000u }, /* main.IL_FL_MAX_MTORR */ \
    { 176u, 2000u }, /* main.IL_FL_DEBOUNCE_MS */ \
    { 177u, 1000u }, /* main.IL_GV_MAX_MTORR */ \
    { 202u, 1000u }, /* process.WATCHDOG_MS */ \
    { 402u, 1000u }, /* heater.WATCHDOG_MS */ \
    { 500u, 800u }, /* heater.PID_KP */ \
    { 501u, 800u }, /* heater.PID_KP */ \
    { 502u, 800u }, /* heater.PID_KP */ \
    { 503u, 800u }, /* heater.PID_KP */ \
    { 504u, 800u }, /* heater.PID_KP */ \
    { 505u, 800u }, /* heater.PID_KP */ \
    { 506u, 800u }, /* heater.PID_KP */ \
    { 507u, 800u }, /* heater.PID_KP */ \
    { 508u, 800u }, /* heater.PID_KP */ \
    { 509u, 800u }, /* heater.PID_KP */ \
    { 510u, 800u }, /* heater.PID_KP */ \
    { 511u, 800u }, /* heater.PID_KP */ \
    { 512u, 800u }, /* heater.PID_KP */ \
    { 513u, 800u }, /* heater.PID_KP */ \
    { 514u, 800u }, /* heater.PID_KP */ \
    { 515u, 800u }, /* heater.PID_KP */ \
    { 520u, 50u }, /* heater.PID_KI */ \
    { 521u, 50u }, /* heater.PID_KI */ \
    { 522u, 50u }, /* heater.PID_KI */ \
    { 523u, 50u }, /* heater.PID_KI */ \
    { 524u, 50u }, /* heater.PID_KI */ \
    { 525u, 50u }, /* heater.PID_KI */ \
    { 526u, 50u }, /* heater.PID_KI */ \
    { 527u, 50u }, /* heater.PID_KI */ \
    { 528u, 50u }, /* heater.PID_KI */ \
    { 529u, 50u }, /* heater.PID_KI */ \
    { 530u, 50u }, /* heater.PID_KI */ \
    { 531u, 50u }, /* heater.PID_KI */ \
    { 532u, 50u }, /* heater.PID_KI */ \
    { 533u, 50u }, /* heater.PID_KI */ \
    { 534u, 50u }, /* heater.PID_KI */ \
    { 535u, 50u }, /* heater.PID_KI */ \
    { 602u, 1000u }, /* vacuum.WATCHDOG_MS */ \
    { 802u, 1000u }, /* motion.WATCHDOG_MS */ \
    { 830u, 1000u }, /* motion.AXIS_SPEED */ \
    { 831u, 1000u }, /* motion.AXIS_SPEED */ \
}
#define ALD_HR_DEFAULT_COUNT 56u
