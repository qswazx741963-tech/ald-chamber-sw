namespace Ald.Core;

/// <summary>
/// 製程中斷點（規格書 3.4）：流程每換一步、ALD 每 10 個 cycle 寫一次；正常做完就刪掉。
/// 開機找到這個檔 = 上次製程沒有正常結束（斷電、IPC 重開、警報、中止），主頁面顯示黃條，按下進一鍵復原。
/// 配方整份存進來，續跑不怕配方檔之後被改過。
/// </summary>
public sealed record RunCheckpoint
{
    public int SchemaVersion { get; init; } = DataFormat.Checkpoint;
    /// <summary>"製程" / "自動跑片" / "批次"。</summary>
    public string Kind { get; init; } = "製程";
    /// <summary>配方全文（RecipeFile 格式），用 <see cref="Recipe"/> 讀出。</summary>
    public string RecipeJson { get; init; } = "";
    public string RecipeName { get; init; } = "";
    public string RecipeFile { get; init; } = "";
    public int Step { get; init; }
    public string StepName { get; init; } = "";
    public StepKind StepKind { get; init; }
    public int AldCyclesDone { get; init; }
    public int AldCycles { get; init; }
    public string WaferId { get; init; } = "";
    public string Lot { get; init; } = "";
    public string User { get; init; } = "";
    /// <summary>跑片履歷 id（續跑 / 中止時更新同一筆）。</summary>
    public long? RunId { get; init; }
    public DateTime StartedUtc { get; init; }
    public DateTime UpdatedUtc { get; init; }
    /// <summary>中斷原因（流程失敗 / 中止時寫；斷電找到的檔是空的）。</summary>
    public string Reason { get; init; } = "";

    /// <summary>給黃條 / 履歷看的一行：「W02 Step 4 ALD cycle 37/100」。</summary>
    public string Text =>
        $"{(WaferId.Length > 0 ? WaferId + " " : "")}{RecipeName} Step {Step + 1} {StepName}" +
        (StepKind == StepKind.Ald ? $" cycle {AldCyclesDone}/{AldCycles}" : "");

    public ProcessRecipe Recipe() => Ald.Core.RecipeFile.Parse(RecipeJson);

    /// <summary>存的是編好的配方（重複區段已轉成 ALD 步驟），步驟索引跟流程引擎一致。</summary>
    public static RunCheckpoint Start(string kind, ProcessRecipe r, string recipeFile, string waferId, string lot, string user, long? runId)
        => StartCompiled(kind, r.Compile(), recipeFile, waferId, lot, user, runId);

    private static RunCheckpoint StartCompiled(string kind, ProcessRecipe r, string recipeFile, string waferId, string lot, string user, long? runId) => new()
    {
        Kind = kind, RecipeJson = Ald.Core.RecipeFile.ToJson(r), RecipeName = r.Name, RecipeFile = recipeFile,
        WaferId = waferId, Lot = lot, User = user, RunId = runId, StartedUtc = DateTime.UtcNow,
        StepName = r.Steps.Count > 0 ? r.Steps[0].Name : "", StepKind = r.Steps.Count > 0 ? r.Steps[0].Kind : StepKind.PumpDown,
    };

    public RunCheckpoint At(RunPosition p) => this with
    {
        Step = p.Step, StepName = p.StepName, StepKind = p.Kind, AldCyclesDone = p.AldCyclesDone, AldCycles = p.AldCycles,
    };

    /// <summary>續跑會從哪裡開始：ALD 從中斷的 cycle，其他步驟從頭重做。</summary>
    public ResumeFrom ResumePoint => new(Step, StepKind == StepKind.Ald ? AldCyclesDone : 0);
}

public sealed class CheckpointStore(string path)
{
    public string Path { get; } = path;

    /// <exception cref="FormatException">檔案是較新版程式寫的。</exception>
    public RunCheckpoint? Load() => JsonFile.Read<RunCheckpoint>(Path, DataFormat.Checkpoint, "中斷點檔");

    public void Save(RunCheckpoint c) => JsonFile.Write(Path, c with { SchemaVersion = DataFormat.Checkpoint, UpdatedUtc = DateTime.UtcNow });

    public void Clear() => JsonFile.Delete(Path);
}
