// Cache Cleaner - finds cache folders on every fixed drive and clears the ones you tick.
// Build, from this folder in PowerShell:
//   $n = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
//   & "$n\csc.exe" /target:winexe /optimize /win32icon:CacheCleaner.ico "/lib:$n,$n\WPF" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll /out:CacheCleaner.exe CacheCleaner.cs
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

[assembly: System.Reflection.AssemblyTitle("Cache Cleaner")]
[assembly: System.Reflection.AssemblyProduct("Cache Cleaner")]
[assembly: System.Reflection.AssemblyDescription("Finds and cleans cache folders. " + CacheCleaner.About.Website)]
[assembly: System.Reflection.AssemblyCompany(CacheCleaner.About.Creator)]
[assembly: System.Reflection.AssemblyCopyright("Copyright \u00A9 2026 " + CacheCleaner.About.Creator)]
[assembly: System.Reflection.AssemblyVersion(CacheCleaner.About.Version)]

namespace CacheCleaner
{
    // Shown at the bottom of the window and in the file's Properties > Details.
    public static class About
    {
        public const string Version = "1.0.0";
        public const string Creator = "Purple Dragon Foundation Ltd";
        public const string Website = "https://www.purpledragonfoundationltd.xyz/";
    }

    public class CacheItem
    {
        public string Path;
        public string Program;
        public bool Safe;          // ticked by default
        public int MinAgeHours;    // only touch files older than this (temp folders)
        public long Size;
    }

    public class CleanResult
    {
        public long FreedBytes;
        public int Deleted;
        public int Skipped;        // in use, or no permission
    }

    public static class Engine
    {
        static readonly StringComparer IC = StringComparer.OrdinalIgnoreCase;

        // Names that only ever hold rebuildable data when found inside AppData.
        static readonly HashSet<string> SafeNames = new HashSet<string>(IC) {
            "Code Cache", "GPUCache", "ShaderCache", "GrShaderCache", "GraphiteDawnCache", "DawnCache",
            "DawnGraphiteCache", "DawnWebGPUCache", "CachedData", "INetCache", "D3DSCache",
            "DXCache", "GLCache", "cache2", "npm-cache" };

        // Folders never searched: Windows itself, installers needed for uninstall/repair,
        // and program code, where a folder called "cache" is source code and not a cache.
        static readonly HashSet<string> NeverEnter = new HashSet<string>(IC) {
            "$Recycle.Bin", "System Volume Information", "Recovery", "Package Cache", "WindowsApps",
            "node_modules", "site-packages", "dist-packages", ".git", "src", "vendor", "include" };

        // Look like caches by name, but hold real app data.
        static readonly HashSet<string> NotACache = new HashSet<string>(IC) { "LocalCache", "RoamingCache" };

        public static List<string> Protected = DefaultProtected();

        static string Folder(Environment.SpecialFolder f) { return Environment.GetFolderPath(f); }

        static List<string> DefaultProtected()
        {
            string local = Folder(Environment.SpecialFolder.LocalApplicationData);
            return new List<string> {
                Path.Combine(local, "Claude-Data"),
                Path.Combine(local, "Temp", "claude"),
                Path.Combine(Path.GetTempPath(), "claude")
            };
        }

        public static bool IsProtected(string path)
        {
            string p = path.TrimEnd('\\') + "\\";
            return Protected.Any(x => p.StartsWith(x.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }

        // Links are never followed: a link inside a cache may point at real files elsewhere.
        static bool IsLink(FileSystemInfo i) { return (i.Attributes & FileAttributes.ReparsePoint) != 0; }

        static FileSystemInfo[] List(DirectoryInfo d)
        {
            try { return d.GetFileSystemInfos(); }
            catch (Exception) { return null; }
        }

        static bool OldEnough(FileSystemInfo i, int hours)
        {
            if (hours <= 0) return true;
            DateTime newest = i.LastWriteTimeUtc > i.CreationTimeUtc ? i.LastWriteTimeUtc : i.CreationTimeUtc;
            return newest < DateTime.UtcNow.AddHours(-hours);
        }

        // Fixed, well-known locations.
        public static List<CacheItem> KnownLocations()
        {
            string local = Folder(Environment.SpecialFolder.LocalApplicationData);
            string home = Folder(Environment.SpecialFolder.UserProfile);
            string win = Folder(Environment.SpecialFolder.Windows);
            string pf86 = Folder(Environment.SpecialFolder.ProgramFilesX86);
            string temp = Path.GetTempPath().TrimEnd('\\');
            string localTemp = Path.Combine(local, "Temp");
            var l = new List<CacheItem>();
            Add(l, localTemp, "Temporary files", true, 24);
            // A custom TEMP folder may also hold files the user put there, so it is not ticked.
            if (!IC.Equals(temp, localTemp)) Add(l, temp, "Temporary files (custom TEMP folder)", false, 24);
            Add(l, Path.Combine(win, "Temp"), "Windows temporary files", true, 24);
            Add(l, Path.Combine(win, "SoftwareDistribution", "Download"), "Windows Update downloads", true, 24);
            Add(l, Path.Combine(local, "pip", "cache"), "pip (Python)", true, 0);
            Add(l, Path.Combine(pf86, "Steam", "appcache", "httpcache"), "Steam web cache", true, 0);
            Add(l, Path.Combine(home, ".nuget", "packages"), "NuGet packages (re-download needed)", false, 0);
            Add(l, Path.Combine(home, ".gradle", "caches"), "Gradle (re-download needed)", false, 0);
            return l;
        }

        static void Add(List<CacheItem> l, string path, string program, bool safe, int hours)
        {
            if (Directory.Exists(path))
                l.Add(new CacheItem { Path = path, Program = program, Safe = safe, MinAgeHours = hours });
        }

        public static List<CacheItem> Scan(IEnumerable<string> roots, List<CacheItem> known, Action<string> progress, Func<bool> cancelled)
        {
            var found = new Dictionary<string, CacheItem>(IC);
            foreach (CacheItem k in known) found[k.Path] = k;
            string win = Folder(Environment.SpecialFolder.Windows);
            var stack = new Stack<string>(roots);
            int n = 0;
            while (stack.Count > 0)
            {
                if (cancelled()) break;
                string dir = stack.Pop();
                if (++n % 500 == 0) progress(dir);
                FileSystemInfo[] kids = List(new DirectoryInfo(dir));
                if (kids == null) continue;
                bool chromium = kids.Any(k => IC.Equals(k.Name, "Code Cache") || IC.Equals(k.Name, "GPUCache"));
                foreach (FileSystemInfo k in kids)
                {
                    DirectoryInfo d = k as DirectoryInfo;
                    if (d == null || IsLink(d) || NeverEnter.Contains(d.Name)) continue;
                    if (IC.Equals(d.FullName, win) || found.ContainsKey(d.FullName) || IsProtected(d.FullName)) continue;
                    bool looksLikeCache = SafeNames.Contains(d.Name)
                        || d.Name.EndsWith("cache", StringComparison.OrdinalIgnoreCase)
                        || IC.Equals(d.Name, "caches") || IC.Equals(d.Name, "CacheStorage");
                    if (!looksLikeCache || NotACache.Contains(d.Name)) { stack.Push(d.FullName); continue; }
                    bool inAppData = d.FullName.IndexOf("\\AppData\\", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool safe = inAppData && (SafeNames.Contains(d.Name) || (chromium && IC.Equals(d.Name, "Cache")));
                    found[d.FullName] = new CacheItem { Path = d.FullName, Program = ProgramName(d.FullName), Safe = safe };
                }
            }
            foreach (CacheItem i in found.Values)
            {
                if (cancelled()) break;
                progress("Measuring " + i.Path);
                i.Size = Measure(new DirectoryInfo(i.Path), i.MinAgeHours);
            }
            return found.Values.Where(i => i.Size > 0).OrderByDescending(i => i.Size).ToList();
        }

        public static string ProgramName(string path)
        {
            string[] p = path.Split('\\');
            int a = Array.FindIndex(p, s => IC.Equals(s, "AppData"));
            if (a >= 0 && a + 2 < p.Length)
            {
                int i = a + 2;
                if (IC.Equals(p[i], "Packages") && i + 1 < p.Length) return p[i + 1].Split('_')[0];
                bool vendor = IC.Equals(p[i], "Google") || IC.Equals(p[i], "Microsoft") || IC.Equals(p[i], "Mozilla")
                    || IC.Equals(p[i], "BraveSoftware") || IC.Equals(p[i], "NVIDIA") || IC.Equals(p[i], "AMD");
                return vendor && i + 1 < p.Length - 1 ? p[i] + " " + p[i + 1] : p[i];
            }
            return p.Length > 1 ? p[p.Length - 2] : path;
        }

        static long Measure(DirectoryInfo root, int hours)
        {
            long total = 0;
            var stack = new Stack<DirectoryInfo>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                DirectoryInfo dir = stack.Pop();
                try { if (IsLink(dir) || IsProtected(dir.FullName)) continue; } catch (Exception) { continue; }
                FileSystemInfo[] kids = List(dir);
                if (kids == null) continue;
                foreach (FileSystemInfo k in kids)
                {
                    try
                    {
                        DirectoryInfo d = k as DirectoryInfo;
                        if (d != null) stack.Push(d);
                        else if (!IsLink(k) && OldEnough(k, hours)) total += ((FileInfo)k).Length;
                    }
                    catch (Exception) { }
                }
            }
            return total;
        }

        // Empties the folder but keeps the folder itself.
        public static CleanResult Clean(CacheItem item)
        {
            var r = new CleanResult();
            var root = new DirectoryInfo(item.Path);
            if (!root.Exists || root.Parent == null || IsLink(root)) { r.Skipped++; return r; }
            Empty(root, item.MinAgeHours, r);
            return r;
        }

        static void Empty(DirectoryInfo dir, int hours, CleanResult r)
        {
            if (IsProtected(dir.FullName)) return;
            FileSystemInfo[] kids = List(dir);
            if (kids == null) { r.Skipped++; return; }
            foreach (FileSystemInfo k in kids)
            {
                try
                {
                    if (IsLink(k)) continue;
                    bool old = OldEnough(k, hours);   // read before the contents change
                    DirectoryInfo d = k as DirectoryInfo;
                    if (d != null)
                    {
                        Empty(d, hours, r);
                        if (old && !IsProtected(d.FullName) && !d.EnumerateFileSystemInfos().Any()) d.Delete(false);
                    }
                    else if (old)
                    {
                        long size = ((FileInfo)k).Length;
                        if ((k.Attributes & FileAttributes.ReadOnly) != 0) k.Attributes = FileAttributes.Normal;
                        k.Delete();
                        r.FreedBytes += size;
                        r.Deleted++;
                    }
                }
                catch (Exception) { r.Skipped++; }
            }
        }

        public static string Pretty(long b)
        {
            if (b >= 1L << 30) return (b / (double)(1L << 30)).ToString("0.00") + " GB";
            if (b >= 1L << 20) return (b / (double)(1L << 20)).ToString("0.0") + " MB";
            return Math.Max(1, b / 1024) + " KB";
        }
    }

    // One line in the list.
    public class Row : INotifyPropertyChanged
    {
        public readonly CacheItem Item;
        readonly Action changed;
        bool ticked;
        public event PropertyChangedEventHandler PropertyChanged;

        public Row(CacheItem item, Action changed) { Item = item; this.changed = changed; ticked = item.Safe; }
        public string Program { get { return Item.Program; } }
        public string Folder { get { return Item.Path; } }
        public string Size { get { return Engine.Pretty(Item.Size); } }
        public bool Safe { get { return Item.Safe; } }
        public string Safety { get { return Item.Safe ? "Safe" : "Check first"; } }
        public string CleanTip { get { return "Clean only " + Item.Program; } }
        public bool Ticked
        {
            get { return ticked; }
            set
            {
                if (ticked == value) return;
                ticked = value;
                if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("Ticked"));
                changed();
            }
        }
    }

    public class MainWindow : Window
    {
        readonly FrameworkElement ui;
        readonly TextBlock headline, detail, empty, askTitle, askText, askWarn;
        readonly Button scan, clean, ticks, admin, theme, askYes, askNo;
        readonly RadioButton all, safe, review;
        readonly TextBox search;
        readonly ListBox list;
        readonly ProgressBar progress;
        readonly FrameworkElement ask;
        ObservableCollection<Row> rows = new ObservableCollection<Row>();
        BackgroundWorker worker;
        List<CacheItem> pending;
        bool filling, dark = true;
        public bool Busy { get { return worker != null; } }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr w, int attr, ref int value, int size);

        T Find<T>(string name) where T : class { return (T)ui.FindName(name); }

        public MainWindow() : this(true) { }

        public MainWindow(bool scanOnOpen)
        {
            Title = "Cache Cleaner";
            Width = 1080; Height = 740; MinWidth = 820; MinHeight = 520;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            FontSize = 14;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            SetResourceReference(BackgroundProperty, "Bg");
            SetResourceReference(ForegroundProperty, "Text");
            ApplyColors();

            ui = (FrameworkElement)XamlReader.Parse(Layout.Xaml);
            Content = ui;
            headline = Find<TextBlock>("Headline"); detail = Find<TextBlock>("Detail"); empty = Find<TextBlock>("Empty");
            scan = Find<Button>("Scan"); clean = Find<Button>("Clean"); ticks = Find<Button>("Ticks");
            admin = Find<Button>("Admin"); theme = Find<Button>("Theme");
            all = Find<RadioButton>("All"); safe = Find<RadioButton>("Safe"); review = Find<RadioButton>("Review");
            search = Find<TextBox>("Search"); list = Find<ListBox>("List"); progress = Find<ProgressBar>("Progress");
            ask = Find<FrameworkElement>("Ask"); askTitle = Find<TextBlock>("AskTitle"); askText = Find<TextBlock>("AskText");
            askWarn = Find<TextBlock>("AskWarn"); askYes = Find<Button>("AskYes"); askNo = Find<Button>("AskNo");

            scan.Click += delegate { if (Busy) worker.CancelAsync(); else StartScan(); };
            clean.Click += delegate { Confirm(Ticked()); };
            ticks.Click += delegate { ToggleTicks(); };
            theme.Click += delegate { dark = !dark; ApplyColors(); ShowThemeButton(); };
            admin.Click += delegate { Elevate(); };
            admin.Visibility = IsAdmin() ? Visibility.Collapsed : Visibility.Visible;
            search.TextChanged += delegate { Refilter(); };
            all.Checked += delegate { Refilter(); };
            safe.Checked += delegate { Refilter(); };
            review.Checked += delegate { Refilter(); };
            askNo.Click += delegate { CloseAsk(); };
            askYes.Click += delegate { List<CacheItem> t = pending; CloseAsk(); StartClean(t); };
            ask.KeyDown += (s, e) => { if (e.Key == Key.Escape) { CloseAsk(); e.Handled = true; } };

            // The row buttons and the right-click menu share the same two actions.
            list.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
            {
                var b = e.OriginalSource as Button;
                if (b != null && b.DataContext is Row) RowAction((string)b.Tag, (Row)b.DataContext);
            }));
            list.ContextMenu.AddHandler(MenuItem.ClickEvent, new RoutedEventHandler((s, e) =>
            {
                if (list.SelectedItem != null) RowAction((string)((MenuItem)e.OriginalSource).Tag, (Row)list.SelectedItem);
            }));
            list.ContextMenuOpening += (s, e) =>
            {
                if (Busy || list.SelectedItem == null) { e.Handled = true; return; }
                ((MenuItem)list.ContextMenu.Items[0]).Header = ((Row)list.SelectedItem).CleanTip;
            };
            list.KeyDown += (s, e) =>
            {
                var r = list.SelectedItem as Row;
                if (e.Key == Key.Space && r != null && e.OriginalSource is ListBoxItem) { r.Ticked = !r.Ticked; e.Handled = true; }
            };

            Find<TextBlock>("AboutText").Text = "Version " + About.Version + "  \u00B7  Created by " + About.Creator;
            var site = Find<Button>("Website");
            site.Content = new Uri(About.Website).Host;
            site.ToolTip = "Open " + About.Website;
            site.Click += delegate { Process.Start(About.Website); };

            ShowThemeButton();
            Show(new List<CacheItem>());
            SourceInitialized += delegate { ApplyColors(); };
            if (scanOnOpen) ContentRendered += delegate { StartScan(); };
        }

        void ApplyColors()
        {
            string[] names = { "Bg", "Panel", "Line", "Hover", "Text", "Muted", "Accent", "AccentHover", "Good", "GoodBg", "Warn", "WarnBg", "Thumb", "LinkText" };
            string[] c = dark
                ? new[] { "#14161A", "#1C1F25", "#2C3038", "#262A32", "#ECEEF1", "#9BA2AE", "#2F6FED", "#4A84F5", "#6FD39B", "#1B3327", "#F2B95F", "#3A2D17", "#4A505C", "#7DA7FF" }
                : new[] { "#F4F5F7", "#FFFFFF", "#DFE2E7", "#EEF0F4", "#1A1D22", "#5B6270", "#1F5FDB", "#184FBB", "#17693F", "#DDF3E6", "#8A5200", "#FCEBCB", "#B4BAC5", "#1F5FDB" };
            for (int i = 0; i < names.Length; i++)
            {
                var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c[i]));
                b.Freeze();
                Resources[names[i]] = b;
            }
            IntPtr h = new WindowInteropHelper(this).Handle;
            int on = dark ? 1 : 0;
            if (h != IntPtr.Zero) DwmSetWindowAttribute(h, 20, ref on, 4);   // title bar
        }

        void ShowThemeButton()
        {
            theme.Content = dark ? "\uE706" : "\uE708";   // sun, moon
            theme.ToolTip = dark ? "Switch to light theme" : "Switch to dark theme";
            System.Windows.Automation.AutomationProperties.SetName(theme, (string)theme.ToolTip);
        }

        static bool IsAdmin()
        {
            using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        void Elevate()
        {
            try
            {
                string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                Process.Start(new ProcessStartInfo(exe) { Verb = "runas", UseShellExecute = true });
                Close();
            }
            catch (Win32Exception) { }  // the user said no to the Windows prompt
        }

        void RowAction(string action, Row r)
        {
            if (Busy) return;
            if (action == "open") Process.Start("explorer.exe", "\"" + r.Item.Path + "\"");
            else Confirm(SameProgram(r));
        }

        // The chosen row plus the safe rows of the same program.
        List<CacheItem> SameProgram(Row picked)
        {
            return rows.Where(r => r == picked || (r.Safe && r.Program == picked.Program)).Select(r => r.Item).ToList();
        }

        List<CacheItem> Ticked() { return rows.Where(r => r.Ticked).Select(r => r.Item).ToList(); }

        // Unticks everything; when nothing is ticked, ticks the safe ones again.
        void ToggleTicks()
        {
            bool untick = rows.Any(r => r.Ticked);
            filling = true;
            foreach (Row r in rows) r.Ticked = !untick && r.Safe;
            filling = false;
            ShowTotal();
        }

        void Show(List<CacheItem> items)
        {
            rows = new ObservableCollection<Row>(items.OrderByDescending(i => i.Safe).ThenByDescending(i => i.Size)
                .Select(i => new Row(i, () => { if (!filling) ShowTotal(); })));
            ICollectionView view = CollectionViewSource.GetDefaultView(rows);
            view.Filter = o => Matches((Row)o);
            list.ItemsSource = view;
            ShowTotal();
            ShowEmpty();
        }

        bool Matches(Row r)
        {
            if (safe.IsChecked == true && !r.Safe) return false;
            if (review.IsChecked == true && r.Safe) return false;
            string q = search.Text.Trim();
            return q.Length == 0 || r.Program.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                || r.Folder.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        void Refilter()
        {
            if (list == null || list.ItemsSource == null) return;
            ((ICollectionView)list.ItemsSource).Refresh();
            ShowEmpty();
        }

        void ShowEmpty()
        {
            empty.Visibility = list.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            empty.Text = Busy ? "Looking for caches\u2026" : rows.Count == 0 ? "Nothing to show. Press Scan to look for caches." : "No caches match your search.";
        }

        void ShowTotal()
        {
            List<CacheItem> t = Ticked();
            int nSafe = rows.Count(r => r.Safe);
            all.Content = "All  " + rows.Count.ToString("N0");
            safe.Content = "Safe  " + nSafe.ToString("N0");
            review.Content = "Check first  " + (rows.Count - nSafe).ToString("N0");
            clean.IsEnabled = t.Count > 0 && !Busy;
            ticks.IsEnabled = rows.Count > 0 && !Busy;
            ticks.Content = t.Count > 0 || rows.Count == 0 ? "Untick all" : "Tick safe ones";
            if (Busy) return;
            headline.Text = t.Count == 0 ? "Nothing selected" : Engine.Pretty(t.Sum(i => i.Size)) + " ready to clean";
            detail.Text = t.Count.ToString("N0") + " of " + rows.Count.ToString("N0") + " caches selected";
        }

        void Run(string title, DoWorkEventHandler work, Action<object> done)
        {
            worker = new BackgroundWorker { WorkerReportsProgress = true, WorkerSupportsCancellation = true };
            worker.DoWork += work;
            worker.ProgressChanged += (s, e) => { detail.Text = (string)e.UserState; progress.Value = e.ProgressPercentage; };
            worker.RunWorkerCompleted += (s, e) =>
            {
                worker = null;
                scan.Content = "Scan"; scan.IsEnabled = true; list.IsEnabled = true;
                progress.IsIndeterminate = false;
                progress.Visibility = Visibility.Hidden;
                if (e.Error != null) { ShowTotal(); headline.Text = "Something went wrong"; detail.Text = e.Error.Message; }
                else done(e.Result);
                ShowEmpty();
            };
            headline.Text = title;
            detail.Text = "";
            progress.Value = 0;
            progress.Visibility = Visibility.Visible;
            list.IsEnabled = false;
            ShowTotal();
            worker.RunWorkerAsync();
        }

        void StartScan()
        {
            Show(new List<CacheItem>());
            Run("Scanning your drives\u2026", (s, e) =>
            {
                var w = (BackgroundWorker)s;
                var roots = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => d.RootDirectory.FullName).ToList();
                e.Result = Engine.Scan(roots, Engine.KnownLocations(), p => w.ReportProgress(0, p), () => w.CancellationPending);
            }, r => Show((List<CacheItem>)r));
            scan.Content = "Stop";
            progress.IsIndeterminate = true;
            ShowEmpty();
        }

        void Confirm(List<CacheItem> t)
        {
            int nReview = t.Count(i => !i.Safe);
            pending = t;
            askTitle.Text = "Clean " + Engine.Pretty(t.Sum(i => i.Size)) + "?";
            askText.Text = "This permanently deletes the contents of " + t.Count.ToString("N0") + (t.Count == 1 ? " folder" : " folders")
                + " and can't be undone. Close your browsers and other programs first, because files in use are skipped.";
            askWarn.Text = nReview.ToString("N0") + (nReview == 1 ? " of these is" : " of these are") + " marked \"Check first\" and may hold downloads or your own data.";
            askWarn.Visibility = nReview > 0 ? Visibility.Visible : Visibility.Collapsed;
            ask.Visibility = Visibility.Visible;
            askNo.Focus();
        }

        void CloseAsk() { pending = null; ask.Visibility = Visibility.Collapsed; list.Focus(); }

        void StartClean(List<CacheItem> t)
        {
            Run("Cleaning\u2026", (s, e) =>
            {
                var total = new CleanResult();
                for (int n = 0; n < t.Count; n++)
                {
                    ((BackgroundWorker)s).ReportProgress(n * 100 / t.Count, t[n].Path);
                    CleanResult r = Engine.Clean(t[n]);
                    total.FreedBytes += r.FreedBytes; total.Deleted += r.Deleted; total.Skipped += r.Skipped;
                }
                e.Result = total;
            }, o =>
            {
                var r = (CleanResult)o;
                var gone = new HashSet<CacheItem>(t);
                foreach (Row x in rows.Where(x => gone.Contains(x.Item)).ToList()) rows.Remove(x);
                ShowTotal();
                headline.Text = r.Deleted == 0 ? "Nothing was cleaned" : Engine.Pretty(r.FreedBytes) + " cleaned";
                detail.Text = r.Deleted.ToString("N0") + " files deleted" + (r.Skipped == 0 ? "" : ", " + r.Skipped.ToString("N0") + " skipped (in use, or need administrator rights)");
            });
            scan.IsEnabled = false;
        }
    }

    static class Layout
    {
        public const string Xaml = @"
<Grid xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Grid.Resources>
    <FontFamily x:Key='Icons'>Segoe Fluent Icons, Segoe MDL2 Assets</FontFamily>

    <Style TargetType='Button'>
      <Setter Property='Foreground' Value='{DynamicResource Text}'/>
      <Setter Property='Background' Value='{DynamicResource Panel}'/>
      <Setter Property='BorderBrush' Value='{DynamicResource Line}'/>
      <Setter Property='Padding' Value='18,0'/>
      <Setter Property='Height' Value='38'/>
      <Setter Property='Cursor' Value='Hand'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'><Setter.Value>
        <ControlTemplate TargetType='Button'>
          <Border x:Name='B' CornerRadius='6' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='1' Padding='{TemplateBinding Padding}'>
            <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Background' Value='{DynamicResource Hover}'/></Trigger>
            <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='B' Property='BorderBrush' Value='{DynamicResource Text}'/></Trigger>
            <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.45'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value></Setter>
    </Style>

    <Style x:Key='Primary' TargetType='Button' BasedOn='{StaticResource {x:Type Button}}'>
      <Setter Property='Foreground' Value='White'/>
      <Setter Property='FontWeight' Value='SemiBold'/>
      <Setter Property='Template'><Setter.Value>
        <ControlTemplate TargetType='Button'>
          <Border x:Name='B' CornerRadius='6' Background='{DynamicResource Accent}' BorderBrush='Transparent' BorderThickness='1' Padding='{TemplateBinding Padding}'>
            <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Background' Value='{DynamicResource AccentHover}'/></Trigger>
            <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='B' Property='BorderBrush' Value='{DynamicResource Text}'/></Trigger>
            <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.45'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value></Setter>
    </Style>

    <Style x:Key='Icon' TargetType='Button' BasedOn='{StaticResource {x:Type Button}}'>
      <Setter Property='FontFamily' Value='{StaticResource Icons}'/>
      <Setter Property='FontSize' Value='15'/>
      <Setter Property='Background' Value='Transparent'/>
      <Setter Property='BorderBrush' Value='Transparent'/>
      <Setter Property='Foreground' Value='{DynamicResource Muted}'/>
      <Setter Property='Padding' Value='0'/>
      <Setter Property='Width' Value='34'/>
      <Setter Property='Height' Value='34'/>
    </Style>

    <Style x:Key='Link' TargetType='Button'>
      <Setter Property='Foreground' Value='{DynamicResource LinkText}'/>
      <Setter Property='FontSize' Value='12'/>
      <Setter Property='Cursor' Value='Hand'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'><Setter.Value>
        <ControlTemplate TargetType='Button'>
          <Border Background='Transparent' Padding='0,3'><TextBlock x:Name='T' Text='{TemplateBinding Content}'/></Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='T' Property='TextDecorations' Value='Underline'/></Trigger>
            <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='T' Property='TextDecorations' Value='Underline'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value></Setter>
    </Style>

    <Style TargetType='RadioButton'>
      <Setter Property='Foreground' Value='{DynamicResource Muted}'/>
      <Setter Property='Cursor' Value='Hand'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'><Setter.Value>
        <ControlTemplate TargetType='RadioButton'>
          <Border x:Name='B' CornerRadius='6' Background='Transparent' BorderBrush='Transparent' BorderThickness='1' Padding='14,0' Height='34' Margin='0,0,4,0'>
            <ContentPresenter VerticalAlignment='Center'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Background' Value='{DynamicResource Hover}'/></Trigger>
            <Trigger Property='IsChecked' Value='True'>
              <Setter TargetName='B' Property='Background' Value='{DynamicResource Hover}'/>
              <Setter Property='Foreground' Value='{DynamicResource Text}'/>
            </Trigger>
            <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='B' Property='BorderBrush' Value='{DynamicResource Text}'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value></Setter>
    </Style>

    <Style TargetType='CheckBox'>
      <Setter Property='Cursor' Value='Hand'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'><Setter.Value>
        <ControlTemplate TargetType='CheckBox'>
          <Border Background='Transparent' Padding='16,16,12,16'>
            <Border x:Name='B' Width='20' Height='20' CornerRadius='4' BorderThickness='1.5' BorderBrush='{DynamicResource Muted}' Background='Transparent'>
              <TextBlock x:Name='C' Text='&#xE73E;' FontFamily='{StaticResource Icons}' FontSize='12' Foreground='White' HorizontalAlignment='Center' VerticalAlignment='Center' Visibility='Hidden'/>
            </Border>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsChecked' Value='True'>
              <Setter TargetName='B' Property='Background' Value='{DynamicResource Accent}'/>
              <Setter TargetName='B' Property='BorderBrush' Value='{DynamicResource Accent}'/>
              <Setter TargetName='C' Property='Visibility' Value='Visible'/>
            </Trigger>
            <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='B' Property='BorderBrush' Value='{DynamicResource Text}'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value></Setter>
    </Style>

    <Style x:Key='PageButton' TargetType='RepeatButton'>
      <Setter Property='Focusable' Value='False'/>
      <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='RepeatButton'><Border Background='Transparent'/></ControlTemplate></Setter.Value></Setter>
    </Style>
    <Style TargetType='ScrollBar'>
      <Setter Property='Width' Value='14'/>
      <Setter Property='Template'><Setter.Value>
        <ControlTemplate TargetType='ScrollBar'>
          <Track x:Name='PART_Track' IsDirectionReversed='True'>
            <Track.DecreaseRepeatButton><RepeatButton Style='{StaticResource PageButton}' Command='ScrollBar.PageUpCommand'/></Track.DecreaseRepeatButton>
            <Track.IncreaseRepeatButton><RepeatButton Style='{StaticResource PageButton}' Command='ScrollBar.PageDownCommand'/></Track.IncreaseRepeatButton>
            <Track.Thumb><Thumb MinHeight='36'><Thumb.Template>
              <ControlTemplate TargetType='Thumb'><Border Background='Transparent'><Border Margin='4,3' CornerRadius='3' Background='{DynamicResource Thumb}'/></Border></ControlTemplate>
            </Thumb.Template></Thumb></Track.Thumb>
          </Track>
        </ControlTemplate>
      </Setter.Value></Setter>
    </Style>

    <Style TargetType='ToolTip'>
      <Setter Property='Template'><Setter.Value>
        <ControlTemplate TargetType='ToolTip'>
          <Border Background='{DynamicResource Panel}' BorderBrush='{DynamicResource Line}' BorderThickness='1' CornerRadius='4' Padding='10,6'>
            <ContentPresenter TextElement.Foreground='{DynamicResource Text}' TextElement.FontFamily='Segoe UI' TextElement.FontSize='12'/>
          </Border>
        </ControlTemplate>
      </Setter.Value></Setter>
    </Style>

    <Style TargetType='ContextMenu'>
      <Setter Property='Template'><Setter.Value>
        <ControlTemplate TargetType='ContextMenu'>
          <Border Background='{DynamicResource Panel}' BorderBrush='{DynamicResource Line}' BorderThickness='1' CornerRadius='6' Padding='4'><StackPanel IsItemsHost='True'/></Border>
        </ControlTemplate>
      </Setter.Value></Setter>
    </Style>
    <Style TargetType='MenuItem'>
      <Setter Property='Foreground' Value='{DynamicResource Text}'/>
      <Setter Property='Template'><Setter.Value>
        <ControlTemplate TargetType='MenuItem'>
          <Border x:Name='B' Background='Transparent' CornerRadius='4' Padding='12,8'><ContentPresenter ContentSource='Header'/></Border>
          <ControlTemplate.Triggers><Trigger Property='IsHighlighted' Value='True'><Setter TargetName='B' Property='Background' Value='{DynamicResource Hover}'/></Trigger></ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value></Setter>
    </Style>

    <Style x:Key='RowStyle' TargetType='ListBoxItem'>
      <Setter Property='HorizontalContentAlignment' Value='Stretch'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'><Setter.Value>
        <ControlTemplate TargetType='ListBoxItem'>
          <Border x:Name='B' Background='Transparent' BorderBrush='{DynamicResource Line}' BorderThickness='0,0,0,1'>
            <Grid Height='58'>
              <Grid.ColumnDefinitions>
                <ColumnDefinition Width='Auto'/><ColumnDefinition Width='*'/><ColumnDefinition Width='80'/><ColumnDefinition Width='110'/><ColumnDefinition Width='100'/>
              </Grid.ColumnDefinitions>
              <CheckBox IsChecked='{Binding Ticked}' VerticalAlignment='Center' AutomationProperties.Name='{Binding Folder}'/>
              <StackPanel Grid.Column='1' VerticalAlignment='Center' Margin='0,0,16,0'>
                <TextBlock Text='{Binding Program}' FontWeight='SemiBold' TextTrimming='CharacterEllipsis'/>
                <TextBlock Text='{Binding Folder}' ToolTip='{Binding Folder}' FontSize='12' Margin='0,2,0,0' Foreground='{DynamicResource Muted}' TextTrimming='CharacterEllipsis'/>
              </StackPanel>
              <StackPanel x:Name='Actions' Grid.Column='2' Orientation='Horizontal' VerticalAlignment='Center' Opacity='0'>
                <Button Style='{StaticResource Icon}' Tag='open' Content='&#xE838;' ToolTip='Open folder' AutomationProperties.Name='Open folder'/>
                <Button Style='{StaticResource Icon}' Tag='clean' Content='&#xE74D;' ToolTip='{Binding CleanTip}' AutomationProperties.Name='{Binding CleanTip}'/>
              </StackPanel>
              <Border x:Name='Pill' Grid.Column='3' CornerRadius='10' Padding='10,3' HorizontalAlignment='Center' VerticalAlignment='Center' Background='{DynamicResource WarnBg}'>
                <TextBlock x:Name='PillText' Text='{Binding Safety}' FontSize='12' Foreground='{DynamicResource Warn}'/>
              </Border>
              <TextBlock Grid.Column='4' Text='{Binding Size}' HorizontalAlignment='Right' VerticalAlignment='Center' Margin='0,0,18,0' FontWeight='SemiBold'/>
            </Grid>
          </Border>
          <ControlTemplate.Triggers>
            <DataTrigger Binding='{Binding Safe}' Value='True'>
              <Setter TargetName='Pill' Property='Background' Value='{DynamicResource GoodBg}'/>
              <Setter TargetName='PillText' Property='Foreground' Value='{DynamicResource Good}'/>
            </DataTrigger>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Background' Value='{DynamicResource Hover}'/><Setter TargetName='Actions' Property='Opacity' Value='1'/></Trigger>
            <Trigger Property='IsSelected' Value='True'><Setter TargetName='B' Property='Background' Value='{DynamicResource Hover}'/><Setter TargetName='Actions' Property='Opacity' Value='1'/></Trigger>
            <Trigger Property='IsKeyboardFocusWithin' Value='True'><Setter TargetName='Actions' Property='Opacity' Value='1'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value></Setter>
    </Style>
  </Grid.Resources>

  <Grid Margin='28,22,28,14'>
    <Grid.RowDefinitions><RowDefinition Height='Auto'/><RowDefinition Height='Auto'/><RowDefinition Height='Auto'/><RowDefinition Height='*'/><RowDefinition Height='Auto'/></Grid.RowDefinitions>

    <DockPanel>
      <Button x:Name='Theme' DockPanel.Dock='Right' Style='{StaticResource Icon}' Margin='8,0,0,0'/>
      <Button x:Name='Admin' DockPanel.Dock='Right' Height='34' Padding='14,0' FontSize='13' ToolTip='Needed to clean Windows temporary and update files'>Restart as administrator</Button>
      <Border Width='34' Height='34' CornerRadius='8' Background='{DynamicResource Accent}'>
        <TextBlock Text='&#xEA99;' FontFamily='{StaticResource Icons}' FontSize='18' Foreground='White' HorizontalAlignment='Center' VerticalAlignment='Center'/>
      </Border>
      <TextBlock Text='Cache Cleaner' FontSize='17' FontWeight='SemiBold' VerticalAlignment='Center' Margin='12,0,0,0'/>
    </DockPanel>

    <Border Grid.Row='1' Margin='0,20,0,20' Background='{DynamicResource Panel}' BorderBrush='{DynamicResource Line}' BorderThickness='1' CornerRadius='10'>
      <Grid>
        <DockPanel Margin='24,22'>
          <Button x:Name='Clean' DockPanel.Dock='Right' Style='{StaticResource Primary}' Height='42' Padding='26,0' Margin='10,0,0,0'>Clean cache</Button>
          <Button x:Name='Scan' DockPanel.Dock='Right' Height='42' Padding='22,0' Margin='24,0,0,0'>Scan</Button>
          <StackPanel VerticalAlignment='Center'>
            <TextBlock x:Name='Headline' FontSize='28' FontWeight='SemiBold' TextTrimming='CharacterEllipsis'/>
            <TextBlock x:Name='Detail' Margin='0,4,0,0' Foreground='{DynamicResource Muted}' TextTrimming='CharacterEllipsis'/>
          </StackPanel>
        </DockPanel>
        <ProgressBar x:Name='Progress' VerticalAlignment='Bottom' Height='3' Margin='10,0' BorderThickness='0' Visibility='Hidden' Background='{DynamicResource Line}' Foreground='{DynamicResource Accent}'/>
      </Grid>
    </Border>

    <DockPanel Grid.Row='2' Margin='0,0,0,12'>
      <Button x:Name='Ticks' DockPanel.Dock='Right' Height='34' Width='130' Padding='0' FontSize='13' Margin='10,0,0,0'/>
      <Border DockPanel.Dock='Right' Width='250' Height='34' CornerRadius='6' Background='{DynamicResource Panel}' BorderBrush='{DynamicResource Line}' BorderThickness='1'>
        <DockPanel>
          <TextBlock Text='&#xE721;' FontFamily='{StaticResource Icons}' FontSize='13' Foreground='{DynamicResource Muted}' VerticalAlignment='Center' Margin='11,0,6,0'/>
          <Grid>
            <TextBlock Text='Search programs or folders' FontSize='13' Foreground='{DynamicResource Muted}' VerticalAlignment='Center' Margin='2,0,0,0' IsHitTestVisible='False'>
              <TextBlock.Style><Style TargetType='TextBlock'><Setter Property='Visibility' Value='Collapsed'/>
                <Style.Triggers><DataTrigger Binding='{Binding Text, ElementName=Search}' Value=''><Setter Property='Visibility' Value='Visible'/></DataTrigger></Style.Triggers></Style></TextBlock.Style>
            </TextBlock>
            <TextBox x:Name='Search' FontSize='13' Background='Transparent' BorderThickness='0' Foreground='{DynamicResource Text}' CaretBrush='{DynamicResource Text}' VerticalContentAlignment='Center' AutomationProperties.Name='Search programs or folders'/>
          </Grid>
        </DockPanel>
      </Border>
      <StackPanel Orientation='Horizontal'>
        <RadioButton x:Name='All' IsChecked='True'/><RadioButton x:Name='Safe'/><RadioButton x:Name='Review'/>
      </StackPanel>
    </DockPanel>

    <Border Grid.Row='3' Background='{DynamicResource Panel}' BorderBrush='{DynamicResource Line}' BorderThickness='1' CornerRadius='10' Padding='1,4'>
      <Grid>
        <ListBox x:Name='List' ItemContainerStyle='{StaticResource RowStyle}' Foreground='{DynamicResource Text}'
                 VirtualizingPanel.IsVirtualizing='True' VirtualizingPanel.VirtualizationMode='Recycling' VirtualizingPanel.ScrollUnit='Pixel'>
          <ListBox.Template><ControlTemplate TargetType='ListBox'>
            <ScrollViewer Focusable='False' HorizontalScrollBarVisibility='Disabled' VerticalScrollBarVisibility='Auto' CanContentScroll='True'><ItemsPresenter/></ScrollViewer>
          </ControlTemplate></ListBox.Template>
          <ListBox.ContextMenu><ContextMenu><MenuItem Tag='clean' Header='Clean'/><MenuItem Tag='open' Header='Open folder'/></ContextMenu></ListBox.ContextMenu>
        </ListBox>
        <TextBlock x:Name='Empty' HorizontalAlignment='Center' VerticalAlignment='Center' Foreground='{DynamicResource Muted}'/>
      </Grid>
    </Border>

    <DockPanel Grid.Row='4' Margin='2,12,2,0'>
      <Button x:Name='Website' DockPanel.Dock='Right' Style='{StaticResource Link}'/>
      <TextBlock x:Name='AboutText' FontSize='12' Foreground='{DynamicResource Muted}' VerticalAlignment='Center'/>
    </DockPanel>
  </Grid>

  <Grid x:Name='Ask' Background='#A0000000' Visibility='Collapsed' KeyboardNavigation.TabNavigation='Cycle'>
    <Border Width='460' VerticalAlignment='Center' Background='{DynamicResource Panel}' BorderBrush='{DynamicResource Line}' BorderThickness='1' CornerRadius='12' Padding='28,26'>
      <StackPanel>
        <TextBlock x:Name='AskTitle' FontSize='21' FontWeight='SemiBold'/>
        <TextBlock x:Name='AskText' TextWrapping='Wrap' LineHeight='21' Margin='0,10,0,0' Foreground='{DynamicResource Muted}'/>
        <TextBlock x:Name='AskWarn' TextWrapping='Wrap' LineHeight='21' Margin='0,12,0,0' Foreground='{DynamicResource Warn}'/>
        <StackPanel Orientation='Horizontal' HorizontalAlignment='Right' Margin='0,24,0,0'>
          <Button x:Name='AskNo'>Cancel</Button>
          <Button x:Name='AskYes' Style='{StaticResource Primary}' Margin='10,0,0,0'>Clean</Button>
        </StackPanel>
      </StackPanel>
    </Border>
  </Grid>
</Grid>";
    }

    static class Program
    {
        [STAThread]
        static void Main() { new Application().Run(new MainWindow()); }
    }
}
