using Ald.Core;
using Avalonia.Threading;

namespace Ald.Hmi;

/// <summary>
/// 流程停住對話框（規格書 3.3）：非 ALD 步驟失敗時跳出，讓操作員選「重試這一步」或「中止流程」。
/// 等待期間藍燈閃（要人處理）、輸出維持原樣；選了就寫 Event Log。ALD 步驟不在這裡（要一鍵復原再續跑）。
/// </summary>
public partial class MainWindow
{
    private Task<StallChoice> StallAsk(StepStall st) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            _needOp = true;
            _alarmLog?.Add("流程", "Warning", $"流程停住：Step {st.Step + 1} {st.StepName}：{st.Reason}", evt: "EVENT");
            string? r = await Ask("流程停住",
                $"Step {st.Step + 1}「{st.StepName}」沒有完成：\n{st.Reason}\n\n" +
                "目前輸出維持原樣（抽氣照抽）。排除原因後：\n• 按「重試這一步」從這一步重新開始\n• 按「取消」中止流程（之後可用一鍵復原）",
                okText: "重試這一步");
            _needOp = false;
            var c = r is null ? StallChoice.Abort : StallChoice.Retry;
            _alarmLog?.Add(OpSource, "Info", $"流程停住處置：{(c == StallChoice.Retry ? "重試" : "中止")} Step {st.Step + 1} {st.StepName}", evt: "OPERATOR");
            return c;
        });
}
