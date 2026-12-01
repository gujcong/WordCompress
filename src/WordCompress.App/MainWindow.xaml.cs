using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using WordCompress.Core;

namespace WordCompress.App;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<FileRow> _rows = new();
    private CancellationTokenSource? _cts;
    private FileRow? _activeRow;

    public MainWindow()
    {
        InitializeComponent();
        FileList.ItemsSource = _rows;
    }

    private sealed class FileRow : INotifyPropertyChanged
    {
        private string _status = "待处理", _resultText = "-";
        public string Path { get; init; } = "";
        public string OriginalText { get; init; } = "";
        public string ResultText { get => _resultText; set { _resultText = value; Changed(nameof(ResultText)); } }
        public string Status { get => _status; set { _status = value; Changed(nameof(Status)); } }
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed(string n) => PropertyChanged?.Invoke(this, new(n));
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            AddFiles(files);
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "支持的文档 (*.docx;*.pdf)|*.docx;*.pdf|Word 文档 (*.docx)|*.docx|PDF 文档 (*.pdf)|*.pdf",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true) AddFiles(dlg.FileNames);
    }

    private void AddFiles(string[] files)
    {
        foreach (var f in files)
        {
            string ext = Path.GetExtension(f);
            if (!ext.Equals(".docx", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(f)) continue;
            if (_rows.Any(r => r.Path.Equals(f, StringComparison.OrdinalIgnoreCase))) continue;
            var len = new FileInfo(f).Length;
            _rows.Add(new FileRow { Path = f, OriginalText = Human(len) });
        }
        StatusText.Text = $"共 {_rows.Count} 个文件";
    }

    private void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in FileList.SelectedItems.Cast<FileRow>().ToList())
            _rows.Remove(row);
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => _rows.Clear();

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0) { MessageBox.Show(this, "请先添加 docx 或 PDF 文件", "提示"); return; }
        long target = ParseTarget();
        if (target < 0) { MessageBox.Show(this, "目标大小格式不正确（数字，单位 MB 或 KB）", "提示"); return; }
        if (!TryParsePct(out int pct))
        {
            MessageBox.Show(this, "清晰度保护值需要是 10 到 100 之间的数字（单位 %）", "提示");
            return;
        }

        var opt = new CompressOptions
        {
            TargetBytes = target,
            MinDisplayPct = pct,
            AllowOpaqueLossy = OptLossy.IsChecked == true,
            AllowDownscale = OptDownscale.IsChecked == true,
            AllowWebP = OptWebP.IsChecked == true,
            AllowRemoveUnusedFonts = OptFonts.IsChecked == true,
            AllowFontSubsetting = OptFonts.IsChecked == true
        };
        var work = _rows.ToList();
        StartBtn.IsEnabled = false;
        CancelBtn.IsEnabled = true;
        Progress.IsIndeterminate = false;
        Progress.Value = 0;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        try
        {
            for (int i = 0; i < work.Count; i++)
            {
                var row = work[i];
                _activeRow = row;
                token.ThrowIfCancellationRequested();
                row.Status = "压缩中 0%";
                StatusText.Text = $"第 {i + 1}/{work.Count} 个文件：{Path.GetFileName(row.Path)}";
                try
                {
                    string dst = NextOutputPath(row.Path);
                    CompressProgress latest = new(0, "");
                    var progress = new Progress<CompressProgress>(p => latest = p);
                    // 后台只在阶段变化时上报，这里按 0.5s 重绘，进度条才不会长时间停在同一数字
                    using var tick = new System.Threading.Timer(_ =>
                    {
                        if (token.IsCancellationRequested) return; // 取消后不要再覆盖"取消中/已取消"
                        var p = latest;
                        string msg = p.Message.Length > 22 ? p.Message[..22] : p.Message;
                        int pct = Math.Min(99, p.Percent);
                        Dispatcher.Invoke(() =>
                        {
                            row.Status = $"{pct}% {msg}";
                            Progress.Value = (i + pct / 100.0) * 100.0 / work.Count;
                        });
                    }, null, 500, 500);
                    var rep = await Task.Run(() => new Compressor().CompressFile(row.Path, dst, opt, progress, token), token);
                    Dispatcher.Invoke(() =>
                    {
                        row.ResultText = Human(rep.FinalBytes);
                        string warning = rep.Warnings.Count > 0
                            ? "（" + ShortErr(new InvalidOperationException(rep.Warnings[0])) + "）"
                            : "";
                        // 完成态的 100% 是进度，压缩比例单独写成"压至NN%"，避免两者混淆
                        row.Status = rep.TargetMet
                            ? $"100% 完成，压至{RatioPct(rep.FinalBytes, rep.OriginalBytes)}" + warning
                            : $"100% 未达标，最小约 {Human(rep.MinimalReachableBytes)}";
                        Progress.Value = (i + 1) * 100.0 / work.Count;
                    });
                }
                catch (OperationCanceledException)
                {
                    row.Status = "已取消";
                    throw;
                }
                catch (Exception ex)
                {
                    row.Status = "失败: " + ShortErr(ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消";
        }
        finally
        {
            Progress.IsIndeterminate = false;
            StartBtn.IsEnabled = true;
            CancelBtn.IsEnabled = false;
            _activeRow = null;
            _cts.Dispose();
            _cts = null;
            if (StatusText.Text != "已取消")
            {
                StatusText.Text = "全部处理结束";
                Progress.Value = 100;
            }
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_cts == null) return;
        _cts.Cancel();
        // 后台 unwind 需要一点时间，先把当前行标出来，界面不至于看起来没反应
        if (_activeRow is { } row && row.Status != "已取消") row.Status = "取消中…";
        StatusText.Text = "取消中…";
    }

    /// <summary>清晰度保护值：10–100 的整数百分比。留空按默认 60 处理。</summary>
    private bool TryParsePct(out int pct)
    {
        pct = 60;
        var text = MinDisplayPct.Text.Trim();
        if (text.Length == 0) return true;
        if (!int.TryParse(text, out int v)) return false;
        if (v < 10 || v > 100) return false;
        pct = v;
        return true;
    }

    private long ParseTarget()
    {
        var text = TargetSize.Text.Trim();
        if (text.Length == 0) return 0;
        if (!double.TryParse(text, out double v) || v < 0) return -1;
        double unit = UnitKB.IsChecked == true ? 1024 : 1024 * 1024;
        long bytes = (long)(v * unit);
        return bytes < 0 ? -1 : bytes;
    }

    private static string NextOutputPath(string src)
    {
        string dir = Path.GetDirectoryName(src) ?? "";
        string name = Path.GetFileNameWithoutExtension(src);
        string candidate = Path.Combine(dir, name + "_compressed" + Path.GetExtension(src));
        int i = 2;
        while (File.Exists(candidate))
            candidate = Path.Combine(dir, $"{name}_compressed{i++}{Path.GetExtension(src)}");
        return candidate;
    }

    private static string Human(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.00}MB",
        >= 1024 => $"{bytes / 1024.0:0.0}KB",
        _ => bytes + "B"
    };

    private static string RatioPct(long final, long original) =>
        original > 0 ? $"{final * 100.0 / original:0}%" : "-";

    private static string ShortErr(Exception ex) =>
        ex.Message.Length > 60 ? ex.Message.Substring(0, 60) + "…" : ex.Message;
}
