using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;

namespace SpaceLens;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<FileItem> _items = new();
    private readonly List<FileItem> _master = new();
    private CancellationTokenSource? _scanCts;
    private FolderNode? _root;
    private readonly List<string> _deletionLog = new();
    private readonly List<DeletionEntry> _deletionEntries = new();

    public MainWindow()
    {
        InitializeComponent();
        DetailsList.ItemsSource = _items;
        LoadDrives();
    }

    private void LoadDrives()
    {
        DriveList.Items.Clear();
        foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
            DriveList.Items.Add(d.Name);
        if (DriveList.Items.Count > 0) DriveList.SelectedIndex = 0;
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        var drives = DriveList.SelectedItems.Cast<string>().ToList();
        if (drives.Count == 0)
        {
            StatusText.Text = "Select at least one drive first.";
            return;
        }

        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;

        ScanProgress.Visibility = Visibility.Visible;
        ScanProgress.IsIndeterminate = false;
        ScanProgress.Value = 0;
        StatusText.Text = $"Scanning {string.Join(", ", drives)} …";
        EmptyTreemapHint.Visibility = Visibility.Collapsed;
        SetItems(Enumerable.Empty<FileItem>());
        TreemapCanvas.Children.Clear();

        var progress = new Progress<ScanProgressInfo>(p =>
        {
            ScanProgress.Value = Math.Min(99.9, p.Percent);
            StatusText.Text = $"Scanning {p.CurrentPath}  —  {p.Percent:0.#}%";
        });

        try
        {
            _root = await Task.Run(() => ScanDrives(drives, token, progress), token);
            if (token.IsCancellationRequested) return;

            StatusText.Text = $"Scanned. Total size: {FormatSize(_root.Size)} — drawing treemap…";
            DrawTreemap(_root);
            StatusText.Text = $"Ready. Total: {FormatSize(_root.Size)} | Folders: {_root.FolderCount} | Files: {_root.FileCount}";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Scan cancelled.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error: {ex.Message}";
        }
        finally
        {
            ScanProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
    }

    private sealed class ScanState
    {
        public long ScannedBytes;
        public long TotalBytes = 1;
        public string CurrentPath = "";
        public int Tick;
    }

    private sealed class ScanProgressInfo
    {
        public double Percent { get; init; }
        public string CurrentPath { get; init; } = "";
    }

    private FolderNode ScanDrives(List<string> drives, CancellationToken token, IProgress<ScanProgressInfo> progress)
    {
        var root = new FolderNode
        {
            Name = drives.Count == 1 ? drives[0].TrimEnd('\\') : "Selected drives",
            FullPath = string.Join(", ", drives)
        };
        var state = new ScanState
        {
            TotalBytes = Math.Max(1, drives.Sum(d =>
            {
                try { return new DriveInfo(d).TotalSize; }
                catch { return 0L; }
            }))
        };

        foreach (var drive in drives)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var child = ScanFolder(drive, token, state, progress);
                root.Children.Add(child);
                root.Size += child.Size;
                root.FolderCount += child.FolderCount + 1;
                root.FileCount += child.FileCount;
            }
            catch (OperationCanceledException) { throw; }
            catch { /* skip inaccessible drive */ }
        }
        return root;
    }

    private static void Report(ScanState state, IProgress<ScanProgressInfo>? progress)
    {
        if (progress == null) return;
        state.Tick++;
        if ((state.Tick & 0x3F) != 0) return;
        progress.Report(new ScanProgressInfo
        {
            Percent = 100.0 * state.ScannedBytes / state.TotalBytes,
            CurrentPath = state.CurrentPath
        });
    }

    private FolderNode ScanFolder(string path, CancellationToken token, ScanState state, IProgress<ScanProgressInfo>? progress)
    {
        var trimmed = path.TrimEnd('\\');
        var node = new FolderNode
        {
            Name = System.IO.Path.GetFileName(trimmed) is { Length: > 0 } n ? n : path,
            FullPath = path
        };
        state.CurrentPath = path;
        Report(state, progress);

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(path))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var child = ScanFolder(dir, token, state, progress);
                    node.Children.Add(child);
                    node.Size += child.Size;
                    node.FolderCount += child.FolderCount + 1;
                    node.FileCount += child.FileCount;
                }
                catch (OperationCanceledException) { throw; }
                catch { /* skip inaccessible */ }
            }

            foreach (var file in Directory.EnumerateFiles(path))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var fi = new FileInfo(file);
                    var size = fi.Length;
                    node.Size += size;
                    node.FileCount++;
                    state.ScannedBytes += size;
                    node.Files.Add(new FileItem
                    {
                        Name = fi.Name,
                        FullPath = fi.FullName,
                        Size = size,
                        SizeText = FormatSize(size)
                    });
                    Report(state, progress);
                }
                catch { /* skip */ }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* skip whole folder */ }

        return node;
    }

    private void DrawTreemap(FolderNode root)
    {
        TreemapCanvas.Children.Clear();
        if (root.Size == 0) return;

        var rect = new Rect(0, 0, TreemapCanvas.ActualWidth > 0 ? TreemapCanvas.ActualWidth : 800,
                                 TreemapCanvas.ActualHeight > 0 ? TreemapCanvas.ActualHeight : 500);
        DrawTile(root, rect, 0);
    }

    private void DrawTile(FolderNode node, Rect rect, int depth)
    {
        if (rect.Width < 4 || rect.Height < 4 || node.Size == 0) return;

        var hue = (depth * 47) % 360;
        var color = ColorFromHsv(hue, 0.55, Math.Max(0.35, 0.75 - depth * 0.04));

        var border = new Border
        {
            Background = new SolidColorBrush(color),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            Width = rect.Width,
            Height = rect.Height,
            Cursor = Cursors.Hand,
            ToolTip = $"{node.Name}\n{FormatSize(node.Size)}\n{node.FullPath}"
        };
        Canvas.SetLeft(border, rect.X);
        Canvas.SetTop(border, rect.Y);

        border.MouseLeftButtonDown += (s, e) =>
        {
            SetItems(node.Files.OrderByDescending(x => x.Size).Take(200));
            StatusText.Text = $"{node.Name} — {FormatSize(node.Size)} | {node.FileCount} files";
        };

        TreemapCanvas.Children.Add(border);

        if (rect.Width > 60 && rect.Height > 24)
        {
            var label = new TextBlock
            {
                Text = node.Name,
                Foreground = Brushes.White,
                FontSize = Math.Min(13, rect.Height / 3),
                FontWeight = FontWeights.SemiBold,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(label, rect.X + 4);
            Canvas.SetTop(label, rect.Y + 3);
            TreemapCanvas.Children.Add(label);
        }

        var children = node.Children.Where(c => c.Size > 0).ToList();
        if (children.Count > 0) Squarify(children, rect, depth + 1);
    }

    private void Squarify(List<FolderNode> children, Rect rect, int depth)
    {
        double total = children.Sum(c => c.Size);
        if (total <= 0 || rect.Width < 1 || rect.Height < 1) return;

        var items = children
            .Select(c => (Node: c, Area: c.Size / total * rect.Width * rect.Height))
            .OrderByDescending(x => x.Area)
            .ToList();

        var remaining = rect;
        var row = new List<(FolderNode Node, double Area)>();
        double rowArea = 0;

        void FlushRow()
        {
            if (row.Count == 0) return;
            bool horizontal = remaining.Width >= remaining.Height;
            double side = horizontal ? remaining.Height : remaining.Width;
            if (side <= 0 || rowArea <= 0)
            {
                row.Clear();
                rowArea = 0;
                return;
            }
            double thickness = rowArea / side;
            double offset = 0;
            foreach (var (node, area) in row)
            {
                double len = area / thickness;
                Rect r = horizontal
                    ? new Rect(remaining.X, remaining.Y + offset, thickness, len)
                    : new Rect(remaining.X + offset, remaining.Y, len, thickness);
                offset += len;
                DrawTile(node, r, depth);
            }
            if (horizontal)
                remaining = new Rect(remaining.X + thickness, remaining.Y, Math.Max(0, remaining.Width - thickness), remaining.Height);
            else
                remaining = new Rect(remaining.X, remaining.Y + thickness, remaining.Width, Math.Max(0, remaining.Height - thickness));
            row.Clear();
            rowArea = 0;
        }

        foreach (var item in items)
        {
            if (row.Count > 0)
            {
                double worstWith = WorstRatio(row.Append(item).ToList(), rowArea + item.Area, remaining);
                double worstWithout = WorstRatio(row, rowArea, remaining);
                if (worstWith > worstWithout) FlushRow();
            }
            row.Add(item);
            rowArea += item.Area;
        }
        FlushRow();
    }

    private static double WorstRatio(List<(FolderNode Node, double Area)> row, double rowArea, Rect rect)
    {
        if (row.Count == 0 || rowArea <= 0) return double.MaxValue;
        bool horizontal = rect.Width >= rect.Height;
        double side = horizontal ? rect.Height : rect.Width;
        if (side <= 0) return double.MaxValue;
        double s2 = side * side;
        double a2 = rowArea * rowArea;
        double worst = 0;
        foreach (var (_, area) in row)
        {
            double ratio = Math.Max(s2 * area / a2, a2 / (s2 * area));
            if (ratio > worst) worst = ratio;
        }
        return worst;
    }

    private async void FindDuplicates_Click(object sender, RoutedEventArgs e)
    {
        if (_root == null)
        {
            MessageBox.Show("Scan at least one drive first.", "SpaceLens");
            return;
        }

        StatusText.Text = "Finding duplicates (this may take a while)…";
        ScanProgress.Visibility = Visibility.Visible;
        ScanProgress.IsIndeterminate = false;
        ScanProgress.Value = 0;
        SetItems(Enumerable.Empty<FileItem>());

        var progress = new Progress<ScanProgressInfo>(p =>
        {
            ScanProgress.Value = Math.Min(99.9, p.Percent);
            StatusText.Text = $"Hashing files… {p.Percent:0.#}% ({p.CurrentPath})";
        });

        try
        {
            var dupes = await Task.Run(() => FindDuplicates(_root, progress));
            var list = new List<FileItem>();
            foreach (var g in dupes.OrderByDescending(g => g.Sum(f => f.Size)))
            {
                foreach (var f in g)
                    list.Add(f);
                list.Add(new FileItem { Name = "──────────────", SizeText = "", FullPath = "" });
            }
            SetItems(list);
            StatusText.Text = $"Found {dupes.Count} duplicate groups.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error: {ex.Message}";
        }
        finally
        {
            ScanProgress.Visibility = Visibility.Collapsed;
        }
    }

    private static List<List<FileItem>> FindDuplicates(FolderNode root, IProgress<ScanProgressInfo>? progress)
    {
        var map = new Dictionary<string, List<FileItem>>();
        int total = Math.Max(1, root.FileCount);
        int done = 0;
        CollectFiles(root, map, progress, ref done, total);
        return map.Values.Where(l => l.Count > 1).ToList();
    }

    private static void CollectFiles(FolderNode node, Dictionary<string, List<FileItem>> map,
        IProgress<ScanProgressInfo>? progress, ref int done, int total)
    {
        foreach (var f in node.Files)
        {
            try
            {
                using var stream = File.OpenRead(f.FullPath);
                using var sha = SHA256.Create();
                var hash = Convert.ToHexString(sha.ComputeHash(stream));
                if (!map.TryGetValue(hash, out var list))
                    map[hash] = list = new List<FileItem>();
                list.Add(f);
            }
            catch { /* skip locked/inaccessible */ }
            done++;
            if (progress != null && (done & 0x3F) == 0)
                progress.Report(new ScanProgressInfo { Percent = 100.0 * done / total, CurrentPath = f.Name });
        }
        foreach (var c in node.Children)
            CollectFiles(c, map, progress, ref done, total);
    }

    private void SetItems(IEnumerable<FileItem> items)
    {
        _master.Clear();
        _master.AddRange(items);
        ApplyFilter();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        if (ExtFilterBox == null || MinSizeCombo == null) return;
        var ext = ExtFilterBox.Text.Trim().TrimStart('.').ToLowerInvariant();
        long minSize = 0;
        if (MinSizeCombo.SelectedItem is ComboBoxItem cbi && cbi.Tag is string tag && long.TryParse(tag, out var v))
            minSize = v;

        _items.Clear();
        foreach (var f in _master.Where(f =>
            string.IsNullOrEmpty(f.FullPath) ||
            ((ext.Length == 0 || f.Name.EndsWith("." + ext, StringComparison.OrdinalIgnoreCase)) && f.Size >= minSize)))
        {
            _items.Add(f);
        }
    }

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = DetailsList.SelectedItems.Cast<FileItem>()
            .Where(f => !string.IsNullOrEmpty(f.FullPath) && File.Exists(f.FullPath))
            .ToList();

        if (selected.Count == 0)
        {
            MessageBox.Show("Select one or more files first.", "SpaceLens");
            return;
        }

        var result = MessageBox.Show(
            $"Move {selected.Count} file(s) to the Recycle Bin?\n\nThis is safe and recoverable.",
            "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes) return;

        int ok = 0, fail = 0;
        long freed = 0;
        var sb = new StringBuilder();
        sb.AppendLine($"Deletion report — {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine(new string('─', 50));

        foreach (var f in selected)
        {
            try
            {
                FileSystem.DeleteFile(f.FullPath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                ok++;
                freed += f.Size;
                _deletionEntries.Add(new DeletionEntry { Success = true, Path = f.FullPath, SizeText = f.SizeText });
                sb.AppendLine($"✓ {f.FullPath}  ({f.SizeText})");
            }
            catch (Exception ex)
            {
                fail++;
                _deletionEntries.Add(new DeletionEntry { Success = false, Path = f.FullPath, SizeText = f.SizeText, Error = ex.Message });
                sb.AppendLine($"✗ {f.FullPath}  — {ex.Message}");
            }
        }

        sb.AppendLine(new string('─', 50));
        sb.AppendLine($"Success: {ok}  |  Failed: {fail}  |  Freed: {FormatSize(freed)}");

        _deletionLog.Add(sb.ToString());
        ReportText.Text = sb.ToString();

        foreach (var f in selected)
        {
            _items.Remove(f);
            _master.Remove(f);
        }

        StatusText.Text = $"Moved {ok} file(s) to Recycle Bin. Freed {FormatSize(freed)}.";
    }

    private void ExportReport_Click(object sender, RoutedEventArgs e)
    {
        if (_deletionEntries.Count == 0)
        {
            MessageBox.Show("Nothing to export — no deletions yet.", "SpaceLens");
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Export deletion report",
            FileName = $"spacelens-deletion-report-{DateTime.Now:yyyyMMdd-HHmmss}",
            Filter = "Text report (*.txt)|*.txt|CSV (*.csv)|*.csv"
        };
        if (dlg.ShowDialog() != true) return;

        if (dlg.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new StringBuilder();
            sb.AppendLine("Success,Path,Size,Error");
            foreach (var en in _deletionEntries)
                sb.AppendLine($"{(en.Success ? "yes" : "no")},\"{Csv(en.Path)}\",{en.SizeText},\"{Csv(en.Error)}\"");
            File.WriteAllText(dlg.FileName, sb.ToString());
        }
        else
        {
            File.WriteAllText(dlg.FileName, string.Join(Environment.NewLine + Environment.NewLine, _deletionLog));
        }
        StatusText.Text = $"Report exported to {dlg.FileName}";
    }

    private void ExportList_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0)
        {
            MessageBox.Show("Nothing to export — the list is empty.", "SpaceLens");
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Export list as CSV",
            FileName = $"spacelens-list-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            Filter = "CSV (*.csv)|*.csv"
        };
        if (dlg.ShowDialog() != true) return;

        var sb = new StringBuilder();
        sb.AppendLine("Name,Size,SizeBytes,Path");
        foreach (var f in _items)
            sb.AppendLine($"\"{Csv(f.Name)}\",{f.SizeText},{f.Size},\"{Csv(f.FullPath)}\"");
        File.WriteAllText(dlg.FileName, sb.ToString());
        StatusText.Text = $"Exported {_items.Count} row(s) to {dlg.FileName}";
    }

    private static string Csv(string value) => value.Replace("\"", "\"\"");

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        int u = 0;
        while (size >= 1024 && u < units.Length - 1) { size /= 1024; u++; }
        return $"{size:0.##} {units[u]}";
    }

    private static Color ColorFromHsv(double h, double s, double v)
    {
        h = (h % 360 + 360) % 360;
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60) % 2 - 1));
        double m = v - c;
        double r = 0, g = 0, b = 0;
        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }
        return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_root != null) DrawTreemap(_root);
    }

    private sealed class DeletionEntry
    {
        public bool Success { get; init; }
        public string Path { get; init; } = "";
        public string SizeText { get; init; } = "";
        public string Error { get; init; } = "";
    }
}

public class FolderNode
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public long Size { get; set; }
    public int FileCount { get; set; }
    public int FolderCount { get; set; }
    public List<FolderNode> Children { get; } = new();
    public List<FileItem> Files { get; } = new();
}

public class FileItem
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public long Size { get; set; }
    public string SizeText { get; set; } = "";
}
