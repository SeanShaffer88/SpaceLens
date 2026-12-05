using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualBasic.FileIO;

namespace SpaceLens;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<FileItem> _items = new();
    private CancellationTokenSource? _scanCts;
    private FolderNode? _root;
    private readonly List<string> _deletionLog = new();

    public MainWindow()
    {
        InitializeComponent();
        DetailsList.ItemsSource = _items;
        LoadDrives();
    }

    private void LoadDrives()
    {
        DriveCombo.Items.Clear();
        foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
            DriveCombo.Items.Add(d.Name);
        if (DriveCombo.Items.Count > 0) DriveCombo.SelectedIndex = 0;
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (DriveCombo.SelectedItem is not string drive) return;

        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;

        ScanProgress.Visibility = Visibility.Visible;
        ScanProgress.IsIndeterminate = true;
        StatusText.Text = $"Scanning {drive} …";
        EmptyTreemapHint.Visibility = Visibility.Collapsed;
        _items.Clear();
        TreemapCanvas.Children.Clear();

        try
        {
            _root = await Task.Run(() => ScanFolder(drive, token), token);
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
            ScanProgress.IsIndeterminate = false;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
    }

    private FolderNode ScanFolder(string path, CancellationToken token)
    {
        var trimmed = path.TrimEnd('\\');
        var node = new FolderNode
        {
            Name = System.IO.Path.GetFileName(trimmed) is { Length: > 0 } n ? n : path,
            FullPath = path
        };

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(path))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var child = ScanFolder(dir, token);
                    node.Children.Add(child);
                    node.Size += child.Size;
                    node.FolderCount += child.FolderCount + 1;
                    node.FileCount += child.FileCount;
                }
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
                    node.Files.Add(new FileItem
                    {
                        Name = fi.Name,
                        FullPath = fi.FullName,
                        Size = size,
                        SizeText = FormatSize(size)
                    });
                }
                catch { /* skip */ }
            }
        }
        catch { /* skip whole folder */ }

        return node;
    }

    private void DrawTreemap(FolderNode root)
    {
        TreemapCanvas.Children.Clear();
        if (root.Size == 0) return;

        var rect = new Rect(0, 0, TreemapCanvas.ActualWidth > 0 ? TreemapCanvas.ActualWidth : 800,
                                 TreemapCanvas.ActualHeight > 0 ? TreemapCanvas.ActualHeight : 500);
        LayoutTreemap(root, rect, 0);
    }

    private void LayoutTreemap(FolderNode node, Rect rect, int depth)
    {
        if (rect.Width < 4 || rect.Height < 4 || node.Size == 0) return;

        var hue = (depth * 47) % 360;
        var color = ColorFromHsv(hue, 0.55, 0.75 - depth * 0.04);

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
            _items.Clear();
            foreach (var f in node.Files.OrderByDescending(x => x.Size).Take(200))
                _items.Add(f);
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

        var children = node.Children.Where(c => c.Size > 0).OrderByDescending(c => c.Size).ToList();
        if (children.Count == 0) return;

        double total = children.Sum(c => c.Size);
        bool vertical = rect.Width >= rect.Height;
        double offset = 0;

        foreach (var child in children)
        {
            double ratio = child.Size / total;
            Rect childRect;
            if (vertical)
            {
                double w = rect.Width * ratio;
                childRect = new Rect(rect.X + offset, rect.Y, w, rect.Height);
                offset += w;
            }
            else
            {
                double h = rect.Height * ratio;
                childRect = new Rect(rect.X, rect.Y + offset, rect.Width, h);
                offset += h;
            }
            LayoutTreemap(child, childRect, depth + 1);
        }
    }

    private async void FindDuplicates_Click(object sender, RoutedEventArgs e)
    {
        if (_root == null)
        {
            MessageBox.Show("Scan a drive first.", "SpaceLens");
            return;
        }

        StatusText.Text = "Finding duplicates (this may take a while)…";
        ScanProgress.Visibility = Visibility.Visible;
        ScanProgress.IsIndeterminate = true;
        _items.Clear();

        try
        {
            var dupes = await Task.Run(() => FindDuplicates(_root));
            foreach (var g in dupes.OrderByDescending(g => g.Sum(f => f.Size)))
            {
                foreach (var f in g)
                    _items.Add(f);
                _items.Add(new FileItem { Name = "──────────────", SizeText = "", FullPath = "" });
            }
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

    private static List<List<FileItem>> FindDuplicates(FolderNode root)
    {
        var map = new Dictionary<string, List<FileItem>>();
        CollectFiles(root, map);
        return map.Values.Where(l => l.Count > 1).ToList();
    }

    private static void CollectFiles(FolderNode node, Dictionary<string, List<FileItem>> map)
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
        }
        foreach (var c in node.Children)
            CollectFiles(c, map);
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
                sb.AppendLine($"✓ {f.FullPath}  ({f.SizeText})");
            }
            catch (Exception ex)
            {
                fail++;
                sb.AppendLine($"✗ {f.FullPath}  — {ex.Message}");
            }
        }

        sb.AppendLine(new string('─', 50));
        sb.AppendLine($"Success: {ok}  |  Failed: {fail}  |  Freed: {FormatSize(freed)}");

        _deletionLog.Add(sb.ToString());
        ReportText.Text = sb.ToString();

        foreach (var f in selected)
            _items.Remove(f);

        StatusText.Text = $"Moved {ok} file(s) to Recycle Bin. Freed {FormatSize(freed)}.";
    }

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
