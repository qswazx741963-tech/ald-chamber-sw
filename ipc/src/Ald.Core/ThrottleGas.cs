namespace Ald.Core;

// =====================================================================
// 控壓閥（Throttle valve）與氣體偵測器（Honeywell Midas-M），2026-12-17
//
// 控壓閥：Nor-Cal TBV + IQ+ 整合控制器（暫定 TBV-QPDG），裝在 Dry pump 粗抽管，製程 0.2~10 Torr。
//   IPC 寫主控板 HR TV_MODE / TV_SP_*；主控板用 RS-232 跟 IQ+ 講話，並依互鎖蓋掉命令
//   （PM vent → 強制關 + 硬線 Close Valve In；安全狀態 → 強制全開，讓 N2 purge 繼續抽走）。
//   回授要用線性 0–10 V 的電容式壓力計（CDG），config throttleValve.gaugeFullScaleTorr 要跟 IQ+ 內的設定一致。
// 氣體偵測器：Midas-M 一台 = 一個取樣點、最多 4 種氣體。
//   互鎖：AL1 / AL2 / Fault 繼電器乾接點硬線進主控板 DI（AL2 / Fault → 安全狀態、加熱一起斷；AL1 → 不准開始製程）。
//   顯示 / 記錄：IPC 用 Modbus TCP 讀濃度（MidasReader），通訊斷了不影響互鎖。
// =====================================================================

/// <summary>控壓閥模式（= 主控板 HR TV_MODE）。</summary>
public enum ThrottleMode : ushort { Open = 0, Close = 1, Position = 2, Pressure = 3 }

/// <summary>配方步驟 / 手動頁的控壓閥設定。Value：Position = 開度 %、Pressure = Torr，其他不用。</summary>
public sealed record ThrottleSetting(ThrottleMode Mode, double Value = 0)
{
    public static readonly ThrottleSetting FullOpen = new(ThrottleMode.Open);

    public IEnumerable<string> Validate(double gaugeFullScaleTorr)
    {
        if (Mode == ThrottleMode.Position && Value is < 0 or > 100) yield return "控壓閥開度需在 0–100 %";
        if (Mode == ThrottleMode.Pressure)
        {
            double max = Math.Min(gaugeFullScaleTorr, 10);
            if (!(Value > 0) || Value > max) yield return $"控壓閥壓力需在 0–{max:G3} Torr（回授壓力計滿刻度 {gaugeFullScaleTorr:G3} Torr）";
        }
    }

    public override string ToString() => Mode switch
    {
        ThrottleMode.Open => "全開",
        ThrottleMode.Close => "全關",
        ThrottleMode.Position => $"開度 {Value:0.#} %",
        _ => $"控壓 {Value:G3} Torr",
    };
}

public sealed record ThrottleValveConfig
{
    /// <summary>有沒有裝（false = 主控板不送命令、配方的控壓閥欄位忽略）。</summary>
    public bool Enabled { get; init; }
    public string Model { get; init; } = "Nor-Cal TBV-QPDG（IQ+，RS-232）";
    /// <summary>IQ+ 回授 CDG（CDG1）滿刻度 Torr，要跟 IQ+ 內的設定一致。</summary>
    public double GaugeFullScaleTorr { get; init; } = 10;
    /// <summary>「到設定壓力」的容差（% 設定值），配方等壓力穩定用。</summary>
    public double AtSetpointTolPct { get; init; } = 10;
}

/// <summary>Midas-M 一台（一個取樣點）。</summary>
public sealed record GasDetectorConfig
{
    public string Name { get; init; } = "";
    /// <summary>取樣點位置（氣體箱 / ALD 閥塊 / 機架內）。</summary>
    public string Location { get; init; } = "";
    /// <summary>Modbus TCP（Midas-M 出廠 IP 169.254.60.47，請改成固定 IP）。空字串 = 不讀濃度（只靠硬線 DI）。</summary>
    public string Host { get; init; } = "";
    public int Port { get; init; } = 502;
    public byte UnitId { get; init; } = 1;
    /// <summary>4 個通道各裝什麼氣體（顯示用，""= 沒裝 / dummy）。例 ["H2","NH3","O2","O3"]。</summary>
    public List<string> Gases { get; init; } = new();
    /// <summary>float32 字組順序：true = 低字組在前（手冊寫 little-endian / Intel，實機要確認）。</summary>
    public bool FloatLowWordFirst { get; init; } = true;
    public int PollMs { get; init; } = 1000;
}

/// <summary>主控板 IR GAS_DI 一台的繼電器狀態（true = 該狀態成立）。</summary>
public readonly record struct GasRelayState(bool Al1, bool Al2, bool Fault)
{
    public bool Any => Al1 || Al2 || Fault;
}

/// <summary>Modbus TCP 讀到的一個通道。</summary>
public sealed record GasChannelReading(string Gas, double Value, string Unit, bool Al1, bool Al2, bool Fault);

/// <summary>Modbus TCP 讀到的一台 Midas-M。Online = false 時其他欄位不可信。</summary>
public sealed record GasDetectorReading(int Unit, bool Online, IReadOnlyList<GasChannelReading> Channels, int TopFault = 0, DateTime Time = default)
{
    public static GasDetectorReading Offline(int unit) => new(unit, false, Array.Empty<GasChannelReading>());
}
