using System.Net.Sockets;
using Ald.Core;
using NModbus;

namespace Ald.Comm;

/// <summary>
/// Honeywell Midas-M 氣體偵測器：Modbus TCP 讀濃度與狀態（只顯示 / 記錄 / 復歸，2026-12-17）。
/// 互鎖不靠這裡：AL1 / AL2 / Fault 繼電器硬線進主控板 DI，IPC 或網路掛掉一樣有效。
///
/// 暫存器（手冊 Modbus/TCP 章，FC03，40001 = 位址 0）：
///   40003 警報狀態、40004 故障狀態（bit0~3 通道、bit4 裝置）、40005 最重要故障代碼
///   40007~40014 通道 1~4 濃度 float32（ppm / %LEL / %vol；ppb 顯示時仍以 ppm 回報）
///   40038 / 40050 / 40062 / 40074 起各通道 12 個：氣體選擇、AL1 / AL2 門檻（float32）、單位、警報狀態（bit0 AL1、bit1 AL2）、故障狀態…
///   40122 = 命令（0x015E 復歸警報與故障）、40123 = 0x3626 執行
/// TODO 實機確認：float32 字組順序（config floatLowWordFirst）、通道區塊內欄位順序、Unit ID。
/// </summary>
public sealed class MidasReader : IDisposable
{
    private const ushort ReadCount = 85;          // 40001~40085
    private const ushort ChBlock0 = 37, ChBlockLen = 12;
    private static readonly string[] Units = { "", "mA", "%LEL", "%vol", "ppm", "ppm", "mg/m³" };   // 4 = ppb 顯示，值仍是 ppm

    private readonly GasDetectorConfig _cfg;
    private readonly int _unit;
    private readonly object _lock = new();
    private TcpClient? _tcp;
    private IModbusMaster? _master;
    private CancellationTokenSource? _cts;
    private volatile GasDetectorReading _last;

    public MidasReader(GasDetectorConfig cfg, int unit)
    {
        _cfg = cfg;
        _unit = unit;
        _last = GasDetectorReading.Offline(unit);
    }

    public GasDetectorReading Last => _last;

    public void Start()
    {
        if (string.IsNullOrWhiteSpace(_cfg.Host)) return;   // 沒設 IP = 只靠硬線
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        new Thread(() => Loop(token)) { IsBackground = true, Name = $"Midas{_unit}" }.Start();
    }

    private void Loop(CancellationToken ct)
    {
        var factory = new ModbusFactory();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                lock (_lock)
                {
                    if (_master is null)
                    {
                        _tcp = new TcpClient { ReceiveTimeout = 1000, SendTimeout = 1000 };
                        if (!_tcp.ConnectAsync(_cfg.Host, _cfg.Port).Wait(2000)) throw new IOException("連不上");
                        _master = factory.CreateMaster(_tcp);
                        _master.Transport.ReadTimeout = 1000;
                        _master.Transport.Retries = 0;
                    }
                    var regs = _master.ReadHoldingRegisters(_cfg.UnitId, 0, ReadCount);
                    _last = Parse(regs, _cfg, _unit) with { Time = DateTime.Now };
                }
            }
            catch (Exception)
            {
                lock (_lock) Drop();
                _last = GasDetectorReading.Offline(_unit);
            }
            ct.WaitHandle.WaitOne(_cfg.PollMs);
        }
    }

    private void Drop()
    {
        _master?.Dispose(); _master = null;
        _tcp?.Dispose(); _tcp = null;
    }

    /// <summary>復歸 Midas-M 的閂鎖警報與故障（前面板按鈕的同等動作）。沒連上回 false。</summary>
    public bool ResetAlarms()
    {
        lock (_lock)
        {
            if (_master is null) return false;
            try { _master.WriteMultipleRegisters(_cfg.UnitId, 121, new ushort[] { 0x015E, 0x3626 }); return true; }
            catch (Exception) { Drop(); return false; }
        }
    }

    /// <summary>40001 起的暫存器 → 讀值（純函式，單元測試用）。</summary>
    public static GasDetectorReading Parse(ushort[] r, GasDetectorConfig cfg, int unit)
    {
        if (r.Length < ReadCount) return GasDetectorReading.Offline(unit);
        var ch = new List<GasChannelReading>();
        ushort faultState = r[3];
        for (int c = 0; c < 4; c++)
        {
            string gas = c < cfg.Gases.Count ? cfg.Gases[c] : "";
            if (gas.Length == 0) continue;
            int b = ChBlock0 + c * ChBlockLen;
            ushort unitCode = r[b + 5], alarm = r[b + 6];
            double v = F32(r, 6 + 2 * c, cfg.FloatLowWordFirst);
            ch.Add(new(gas, v, unitCode < Units.Length ? Units[unitCode] : "",
                (alarm & 1) != 0, (alarm & 2) != 0, (faultState >> c & 1) != 0 || r[b + 7] != 0));
        }
        return new(unit, true, ch, r[4]);
    }

    private static double F32(ushort[] r, int i, bool lowFirst)
    {
        uint hi = lowFirst ? r[i + 1] : r[i], lo = lowFirst ? r[i] : r[i + 1];
        float f = BitConverter.UInt32BitsToSingle(hi << 16 | lo);
        return float.IsFinite(f) ? f : double.NaN;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        lock (_lock) Drop();
    }
}
