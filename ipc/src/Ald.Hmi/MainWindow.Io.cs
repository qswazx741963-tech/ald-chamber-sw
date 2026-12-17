using System.Reflection;
using System.Text;
using Ald.Comm.Generated;
using Ald.Core;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace Ald.Hmi;

/// <summary>
/// IO 監看頁（唯讀）：照 shared/modbus/registers.yaml 產生的 Registers.g.cs 列出每塊板的暫存器，
/// 位元型（DI / DO 回授 / 狀態）拆成一顆一顆燈。Input = 板子回報的實際狀態；Holding = IPC 送下去的命令值（每 2 秒讀一次）。
/// 這頁不能下命令（要動輸出到 PM / Loadlock 分頁或手動操作），避免繞過確認視窗。
/// </summary>
public partial class MainWindow
{
    private sealed record IoReg(string Name, ushort Addr, Type? Bits);
    private sealed record IoBoard(string Name, int Slot, ushort Base, IoReg[] Input, IoReg[] Holding);

    private static readonly IoBoard[] IoBoards = typeof(RegisterMap).Assembly.GetTypes()
        .Where(t => t.Namespace == typeof(RegisterMap).Namespace && t.IsClass && t.IsAbstract && t.IsSealed && t.GetField("Slot") is not null)
        .Select(t => new IoBoard(t.Name, (int)t.GetField("Slot")!.GetValue(null)!, (ushort)t.GetField("Base")!.GetValue(null)!,
            Regs(t.GetNestedType("Input")), Regs(t.GetNestedType("Holding"))))
        .OrderBy(b => b.Slot).ToArray();

    /// <summary>暫存器清單；有「名稱Count」常數的是陣列，展開成 名稱[0]、名稱[1]…</summary>
    private static IoReg[] Regs(Type? t)
    {
        if (t is null) return Array.Empty<IoReg>();
        var f = t.GetFields(BindingFlags.Public | BindingFlags.Static).Where(x => x.IsLiteral && x.FieldType == typeof(ushort) && x.Name != "Size").ToList();
        var counts = f.Where(x => x.Name.EndsWith("Count")).ToDictionary(x => x.Name[..^5], x => (int)(ushort)x.GetValue(null)!);
        var l = new List<IoReg>();
        foreach (var x in f.Where(x => !x.Name.EndsWith("Count") || !f.Any(y => y.Name == x.Name[..^5])))
        {
            ushort a = (ushort)x.GetValue(null)!;
            if (counts.TryGetValue(x.Name, out var n) && n > 1)
                for (int i = 0; i < n; i++) l.Add(new IoReg($"{x.Name}[{i}]", (ushort)(a + i), null));
            else l.Add(new IoReg(x.Name, a, t.GetNestedType(x.Name + "Bits")));
        }
        return l.OrderBy(r => r.Addr).ToArray();
    }

    private static readonly Dictionary<string, string> IoBoardText = new()
    {
        ["MainBoard"] = "槽 0 主控板", ["ProcessBoard"] = "槽 1 製程板", ["HeaterBoard"] = "槽 2 加熱板",
        ["VacuumBoard"] = "槽 3 真空板", ["MotionBoard"] = "槽 4 馬達板",
    };

    private ComboBox? _ioBoard;
    private CheckBox? _ioPause, _ioHolding;
    private TextBlock? _ioRegs, _ioInfo;
    private WrapPanel? _ioBits;
    private DateTime _ioAt = DateTime.MinValue, _ioHoldAt = DateTime.MinValue;
    private ushort[]? _ioIn, _ioHold;

    private void WireIo()
    {
        var root = new DockPanel();
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(0, 0, 0, 6) };
        bar.Children.Add(new TextBlock { Text = "IO 監看（唯讀）", FontSize = 18, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center });
        _ioBoard = new ComboBox { Width = 180, ItemsSource = IoBoards.Select(b => IoBoardText.GetValueOrDefault(b.Name, b.Name)).ToList(), SelectedIndex = 0 };
        _ioBoard.SelectionChanged += (_, _) => { _ioAt = _ioHoldAt = DateTime.MinValue; _ioHold = null; };
        bar.Children.Add(_ioBoard);
        _ioHolding = new CheckBox { Content = "也顯示命令值（Holding）" };
        _ioHolding.IsCheckedChanged += (_, _) => { _ioAt = _ioHoldAt = DateTime.MinValue; };
        bar.Children.Add(_ioHolding);
        _ioPause = new CheckBox { Content = "暫停更新" };
        bar.Children.Add(_ioPause);
        var csv = new Button { Content = "匯出 CSV…" };
        csv.Click += async (_, _) => await ExportIo();
        bar.Children.Add(csv);
        _ioInfo = new TextBlock { Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center };
        bar.Children.Add(_ioInfo);
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);

        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("520,*") };
        _ioRegs = new TextBlock { FontFamily = new FontFamily("monospace"), FontSize = 12, Margin = new(8) };
        var left = new Border { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.Parse("#B8C4D0")), BorderThickness = new(1), Child = new ScrollViewer { Content = _ioRegs } };
        g.Children.Add(left);
        _ioBits = new WrapPanel { Margin = new(8) };
        var right = new Border { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.Parse("#B8C4D0")), BorderThickness = new(1), Margin = new(8, 0, 0, 0), Child = new ScrollViewer { Content = _ioBits } };
        Grid.SetColumn(right, 1);
        g.Children.Add(right);
        root.Children.Add(g);
        C<Border>("HostIo").Child = root;
    }

    private IoBoard IoSel => IoBoards[Math.Max(0, _ioBoard?.SelectedIndex ?? 0)];

    private ushort[]? ReadHoldingAll(IoBoard b)
    {
        if (_m is null || b.Holding.Length == 0) return null;
        int size = b.Holding.Max(r => r.Addr) - b.Base + 1;
        var all = new ushort[size];
        for (int off = 0; off < size; off += 100)
        {
            var part = _m.RawHolding((ushort)(b.Base + off), (ushort)Math.Min(100, size - off));
            if (part is null) return null;
            Array.Copy(part, 0, all, off, part.Length);
        }
        return all;
    }

    private void RenderIo()
    {
        if (_ioRegs is null || _m is null || !C<Border>("HostIo").IsEffectivelyVisible) return;
        if (_ioPause!.IsChecked == true || DateTime.Now - _ioAt < TimeSpan.FromMilliseconds(500)) return;
        _ioAt = DateTime.Now;
        var b = IoSel;
        _ioIn = _m.RawInput(b.Slot);
        bool hold = _ioHolding!.IsChecked == true;
        if (hold && DateTime.Now - _ioHoldAt > TimeSpan.FromSeconds(2)) { _ioHoldAt = DateTime.Now; _ioHold = ReadHoldingAll(b); }
        _ioInfo!.Text = _ioIn is null ? "這塊板離線（或主控板未連線）" : $"更新 {DateTime.Now:HH:mm:ss}";

        var sb = new StringBuilder();
        sb.AppendLine("位址   名稱                      數值      HEX");
        void Dump(string title, IoReg[] regs, ushort[]? data)
        {
            sb.AppendLine($"── {title} ──");
            foreach (var r in regs)
            {
                int i = r.Addr - b.Base;
                string v = data is not null && i >= 0 && i < data.Length ? $"{data[i],8}  0x{data[i]:X4}" : "       —";
                sb.AppendLine($"{r.Addr,5}  {r.Name,-24} {v}");
            }
        }
        Dump("Input（實際狀態）", b.Input, _ioIn);
        if (hold) Dump("Holding（命令值）", b.Holding, _ioHold);
        _ioRegs.Text = sb.ToString();

        _ioBits!.Children.Clear();
        void Bits(string kind, IoReg[] regs, ushort[]? data)
        {
            foreach (var r in regs.Where(x => x.Bits is not null && x.Bits.IsDefined(typeof(FlagsAttribute), false)))
            {
                int i = r.Addr - b.Base;
                ushort v = data is not null && i >= 0 && i < data.Length ? data[i] : (ushort)0;
                var box = new StackPanel { Width = 260, Margin = new(0, 0, 12, 10) };
                box.Children.Add(new TextBlock { Text = $"{kind} {r.Name}（{r.Addr}）", FontWeight = FontWeight.Bold });
                foreach (var name in Enum.GetNames(r.Bits!))
                {
                    ushort bit = Convert.ToUInt16(Enum.Parse(r.Bits!, name));
                    bool on = data is not null && (v & bit) != 0;
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    row.Children.Add(new Avalonia.Controls.Shapes.Ellipse
                    {
                        Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center,
                        Fill = data is null ? Brushes.LightGray : on ? new SolidColorBrush(Color.Parse("#2E9E4F")) : new SolidColorBrush(Color.Parse("#C9D3DE")),
                    });
                    row.Children.Add(new TextBlock { Text = $"b{Math.Log2(bit):0} {name}", FontFamily = new FontFamily("monospace"), FontSize = 12 });
                    box.Children.Add(row);
                }
                _ioBits.Children.Add(box);
            }
        }
        Bits("IN", b.Input, _ioIn);
        if (hold) Bits("CMD", b.Holding, _ioHold);
    }

    private async Task ExportIo()
    {
        var b = IoSel;
        var sp = StorageProvider;
        if (!sp.CanSave) { _status = "這個平台不能選檔案"; return; }
        var f = await sp.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "匯出 IO", SuggestedFileName = $"io-{b.Name}-{DateTime.Now:yyyyMMdd-HHmmss}.csv", DefaultExtension = "csv" });
        if (f is null) return;
        var sb = new StringBuilder("kind,addr,name,value\n");
        foreach (var (kind, regs, data) in new[] { ("IN", b.Input, _ioIn), ("CMD", b.Holding, _ioHold) })
            foreach (var r in regs)
            {
                int i = r.Addr - b.Base;
                sb.Append($"{kind},{r.Addr},{r.Name},{(data is not null && i >= 0 && i < data.Length ? data[i].ToString() : "")}\n");
            }
        await using var s = await f.OpenWriteAsync();
        await using var w = new StreamWriter(s, new UTF8Encoding(true));
        await w.WriteAsync(sb.ToString());
        _status = $"IO 已匯出：{f.Name}";
    }
}
