// cupid-picker: a tap on the Windows key (or Ctrl+Alt+P) shows every installed app in a grid by category. Typing lists the matches, Enter opens, Esc hides.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

[assembly: AssemblyVersion("1.0.2")] // shown at the bottom right, and in the details of the .exe

class AppEntry : INotifyPropertyChanged
{
    public string Name, Id, Target; // Target is what Windows opens
    public string File = "";         // the program behind it; empty for Store apps
    public bool Shortcut;            // found by Everything; shown only while typing
    public bool Hidden;              // an uninstaller, manual or web link
    public string Category;          // where the rules put it
    public string Group { get; set; } // where the grid shows it
    public DateTime Installed;       // MinValue: not known
    public AppEntry Twin;            // the same app in the Newest or Pinned group; that one may have a twin too
    public bool Extra;               // is such a twin
    public string Label { get; set; }
    public ImageSource Icon { get; private set; }
    public event PropertyChangedEventHandler PropertyChanged;
    public override string ToString() { return Label; }

    public AppEntry Copy()
    {
        Twin = (AppEntry)MemberwiseClone();
        Twin.PropertyChanged = null;
        Twin.Extra = true;
        return Twin;
    }

    public void SetIcon(ImageSource icon)
    {
        Icon = icon;
        if (Twin != null) Twin.SetIcon(icon);
        if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("Icon"));
    }
}

static class Icons
{
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory { [PreserveSig] int GetImage(IconSize size, int flags, out IntPtr bitmap); }
    [StructLayout(LayoutKind.Sequential)] struct IconSize { public int Width, Height; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr context, [MarshalAs(UnmanagedType.LPStruct)] Guid type,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr handle);

    // Null when Windows has no icon for the app; the row then shows only its name.
    public static ImageSource Load(string target)
    {
        // An app without a large icon gets its small one in the middle of an empty frame; its real size fills the tile better.
        var large = Load(target, 96);
        if (large == null || Fills(large)) return large;
        return new[] { 48, 32 }.Select(size => Load(target, size)).FirstOrDefault(i => i != null && Fills(i)) ?? large;
    }

    static bool Fills(BitmapSource icon)
    {
        int width = icon.PixelWidth, height = icon.PixelHeight, edge = 1 + width / 24; // the frame is drawn along the edge
        var pixels = new byte[width * height * 4];
        new FormatConvertedBitmap(icon, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, width * 4, 0);
        int first = width, last = 0, highest = height, lowest = 0;
        for (int y = edge; y < height - edge; y++)
            for (int x = edge; x < width - edge; x++)
                if (pixels[(y * width + x) * 4 + 3] > 40)
                {
                    first = Math.Min(first, x); last = Math.Max(last, x);
                    highest = Math.Min(highest, y); lowest = Math.Max(lowest, y);
                }
        return Math.Max(last - first, lowest - highest) > width * 0.6;
    }

    static BitmapSource Load(string target, int size)
    {
        const int iconOnly = 4;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            IShellItemImageFactory item;
            SHCreateItemFromParsingName(target, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out item);
            if (item.GetImage(new IconSize { Width = size, Height = size }, iconOnly, out bitmap) != 0) return null;
            return ToImage(bitmap);
        }
        catch (Exception e)
        {
            if (e is COMException || e is IOException || e is ArgumentException || e is UnauthorizedAccessException) return null;
            throw;
        }
        finally { if (bitmap != IntPtr.Zero) DeleteObject(bitmap); }
    }

    public static BitmapSource ToImage(IntPtr bitmap)
    {
        var image = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        image.Freeze();
        return image;
    }
}

// One moving number that swings to its target. Speed is how fast it reacts; damping below 1 overshoots.
struct Spring
{
    public double Value, Velocity, Target;

    public void Step(double seconds, double speed, double damping)
    {
        for (double left = seconds; left > 0; left -= 0.002)
        {
            double dt = Math.Min(left, 0.002);
            Velocity += (speed * speed * (Target - Value) - 2 * damping * speed * Velocity) * dt;
            Value += Velocity * dt;
        }
    }

    public void Jump() { Value = Target; Velocity = 0; }
    public bool Resting { get { return Math.Abs(Target - Value) < 0.2 && Math.Abs(Velocity) < 4; } }
}

class GlassEffect : ShaderEffect
{
    [ComImport, Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IBlob { [PreserveSig] IntPtr GetBufferPointer(); [PreserveSig] IntPtr GetBufferSize(); }

    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
    static extern int D3DCompile(byte[] source, IntPtr length, string name, IntPtr defines, IntPtr include, string entry, string target,
        uint flags, uint effectFlags, out IBlob code, out IBlob errors);

    public static readonly DependencyProperty BehindProperty = RegisterPixelShaderSamplerProperty("Behind", typeof(GlassEffect), 1);
    public static readonly DependencyProperty PanelProperty = Constant(typeof(GlassEffect), "Panel", 0);
    public static readonly DependencyProperty TintProperty = Constant(typeof(GlassEffect), "Tint", 1);
    public static readonly DependencyProperty SizeProperty = Constant(typeof(GlassEffect), "Size", 2);

    public static DependencyProperty Constant(Type owner, string name, int register)
    {
        return DependencyProperty.Register(name, typeof(Point4D), owner,
            new UIPropertyMetadata(new Point4D(), PixelShaderConstantCallback(register)));
    }

    public GlassEffect()
    {
        PixelShader = Compile("glass.hlsl");
        foreach (var property in new[] { BehindProperty, PanelProperty, TintProperty, SizeProperty }) UpdateShaderValue(property);
    }

    public static PixelShader Compile(string file)
    {
        byte[] source;
        using (var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(file)))
            source = System.Text.Encoding.ASCII.GetBytes(reader.ReadToEnd());
        IBlob code, errors;
        int result = D3DCompile(source, (IntPtr)source.Length, file, IntPtr.Zero, IntPtr.Zero, "main", "ps_3_0", 0, 0, out code, out errors);
        if (result < 0)
            throw new InvalidOperationException(errors == null ? "Shader error " + result : Marshal.PtrToStringAnsi(errors.GetBufferPointer()));
        var bytes = new byte[(int)code.GetBufferSize()];
        Marshal.Copy(code.GetBufferPointer(), bytes, 0, bytes.Length);
        var shader = new PixelShader();
        shader.SetStreamSource(new MemoryStream(bytes));
        return shader;
    }
}

class FadeEffect : ShaderEffect
{
    public static readonly DependencyProperty AppsProperty = RegisterPixelShaderSamplerProperty("Apps", typeof(FadeEffect), 0);
    public static readonly DependencyProperty AreaProperty = GlassEffect.Constant(typeof(FadeEffect), "Area", 0);

    public FadeEffect()
    {
        PixelShader = GlassEffect.Compile("fade.hlsl");
        UpdateShaderValue(AppsProperty);
        UpdateShaderValue(AreaProperty);
    }
}

static class Apps
{
    // The same Windows folder Get-StartApps reads: Start menu apps and Store apps together.
    public static List<AppEntry> Load()
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
        var found = new List<AppEntry>();
        var shortcuts = StartMenuDates();
        foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items())
        {
            string name = item.Name, id = item.Path, file = item.ExtendedProperty("System.Link.TargetParsingPath") as string ?? "";
            found.Add(new AppEntry
            {
                Name = name, Id = id, Target = "shell:AppsFolder\\" + id, File = file,
                Category = Categories.Of(name, file, id), Hidden = Categories.IsClutter(name, file),
                Installed = InstalledOn(name, id, file, shortcuts)
            });
        }

        var apps = found.GroupBy(a => a.Name + "\t" + a.Id).Select(g => g.First())
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var sameName in apps.GroupBy(a => a.Name))
            foreach (var app in sameName)
                app.Label = sameName.Count() > 1 ? app.Name + "  (" + app.Id + ")" : app.Name;
        apps.AddRange(FindShortcuts(apps));
        return apps;
    }

    // When each Start menu shortcut was made, by name.
    static Dictionary<string, DateTime> StartMenuDates()
    {
        var dates = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var folders = new Stack<string>(new[] { Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu) });
        while (folders.Count > 0)
            try
            {
                var folder = new DirectoryInfo(folders.Pop());
                foreach (var file in folder.GetFiles())
                {
                    string name = System.IO.Path.GetFileNameWithoutExtension(file.Name);
                    if (!dates.ContainsKey(name) || file.CreationTime < dates[name]) dates[name] = file.CreationTime;
                }
                foreach (var inside in folder.GetDirectories()) folders.Push(inside.FullName);
            }
            catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException)) throw; } // a folder this account can't read
        return dates;
    }

    // Store apps: when their data folder was made. Others: the shortcut or the program's folder, whichever is older,
    // because an update can renew one of them.
    static DateTime InstalledOn(string name, string id, string file, Dictionary<string, DateTime> shortcuts)
    {
        int bang = id.IndexOf('!');
        string data = bang < 0 ? null : System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", id.Substring(0, bang));
        if (data != null && Directory.Exists(data)) return Directory.GetCreationTime(data);
        DateTime date;
        if (!shortcuts.TryGetValue(name, out date)) return DateTime.MinValue;
        if (!File.Exists(file)) return date;
        var folder = Directory.GetCreationTime(System.IO.Path.GetDirectoryName(file));
        return folder < date ? folder : date;
    }

    // Asks Everything for every shortcut on the PC that isn't an app already. What the user types is never passed on.
    // Without Everything, or with it not running, the list simply has no extra shortcuts.
    static List<AppEntry> FindShortcuts(List<AppEntry> apps)
    {
        const string query = "ext:lnk !\"\\Microsoft\\Windows\\Recent\\\" !\"\\$Recycle.Bin\\\" !\"C:\\Windows\\\" !\"C:\\Users\\Default\\\" " +
            "!\"\\WinSxS\\\" !\"\\AppData\\Local\\Temp\\\"";
        var command = new ProcessStartInfo("cmd.exe", "/d /c chcp 65001>nul & es.exe " + query + " 2>nul")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            WorkingDirectory = Environment.SystemDirectory
        };
        string output;
        using (var process = Process.Start(command))
        {
            output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) return new List<AppEntry>();
        }

        var known = new HashSet<string>(apps.Select(a => a.Name), StringComparer.CurrentCultureIgnoreCase);
        var shortcuts = new List<AppEntry>();
        foreach (var path in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).OrderBy(p => p, StringComparer.CurrentCultureIgnoreCase))
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(path);
            string label = name + "  (" + System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) + ")";
            if (known.Contains(name) || !known.Add(label)) continue;
            shortcuts.Add(new AppEntry { Name = name, Id = path, Target = path, Label = label, Shortcut = true, Hidden = Categories.IsClutter(name, path) });
        }
        return shortcuts;
    }

    public static void Open(AppEntry app)
    {
        using (Process.Start(new ProcessStartInfo(app.Target) { UseShellExecute = true })) { }
    }

    public const string Pinned = "Pinned", Newest = "Newest";
    public static bool FillsItself(string group) { return group == Pinned || group == Newest; }
    const int NewestCount = 7; // one line at the standard size

    // What the grid shows: the newest apps, then group by group, the user's own order first, then alphabetical.
    public static List<AppEntry> Home(IEnumerable<AppEntry> apps, bool showHidden, Arrangement order, IEnumerable<string> pins = null)
    {
        foreach (var app in apps) app.Twin = null;
        var shown = apps.Where(a => !a.Shortcut && (showHidden || !a.Hidden)).ToList();
        foreach (var app in shown) app.Group = order.GroupOf(app);
        var newest = shown.Where(a => a.Installed != DateTime.MinValue).OrderByDescending(a => a.Installed).Take(NewestCount).Select(a => a.Copy()).ToList();
        foreach (var app in newest) app.Group = Newest;
        // A pinned shortcut that only Everything knows shows here too.
        var pinned = (pins ?? new string[0]).Select(id => apps.FirstOrDefault(a => a.Id == id && (showHidden || !a.Hidden))).Where(a => a != null).Select(a => a.Copy()).ToList();
        foreach (var app in pinned) app.Group = Pinned;
        return pinned.Concat(newest).Concat(shown.OrderBy(a => Categories.Order(a.Group)).ThenBy(a => order.PlaceOf(a))).ToList();
    }

    public static List<AppEntry> Search(IEnumerable<AppEntry> apps, string text, History history)
    {
        text = text.Trim();
        var now = DateTime.UtcNow;
        // OrderBy keeps the alphabetical order inside each rank.
        return apps.Select(a => new { App = a, Rank = Rank(a.Name, text), Score = history.Score(a.Id, now) })
            .Where(x => x.Rank < NoMatch)
            .OrderBy(x => x.Score >= History.Favorite && x.Rank >= 1 && x.Rank <= 3 ? 1 : x.Rank)
            .ThenByDescending(x => x.Score).ThenBy(x => x.App.Shortcut).Select(x => x.App).ToList();
    }

    const int NoMatch = 9;

    // 0 whole name, 1 start of name, 2 start of a word, 3 first letters ("vsc"), 4 anywhere, 9 no match.
    // Several typed words may match separately; the weakest one counts.
    static int Rank(string name, string text)
    {
        int whole = RankOne(name, text);
        var parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 2 ? whole : Math.Min(whole, parts.Max(p => RankOne(name, p)));
    }

    static int RankOne(string name, string text)
    {
        const StringComparison any = StringComparison.CurrentCultureIgnoreCase;
        if (name.Equals(text, any)) return 0;
        if (name.StartsWith(text, any)) return 1;
        var words = name.Split(" -_.,:()[]&+/".ToCharArray(), StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(w => w.StartsWith(text, any))) return 2;
        if (string.Concat(words.Select(w => w[0])).StartsWith(text, any)) return 3;
        return name.IndexOf(text, any) >= 0 ? 4 : NoMatch;
    }

    static bool ShortcutsOnlyWhenTyping()
    {
        var both = new[] { new AppEntry { Name = "Game", Id = "1", Shortcut = true }, new AppEntry { Name = "Games", Id = "2" }, new AppEntry { Name = "Gamma", Id = "3" } };
        return Home(both, false, new Arrangement(null)).Count == 2 && string.Join("|", Search(both, "ga", new History(null)).Select(a => a.Name)) == "Games|Gamma|Game";
    }

    static bool NewestFirst()
    {
        var day = new DateTime(2026, 1, 1);
        var apps = Enumerable.Range(0, 9).Select(i => new AppEntry { Name = "a" + i, Id = "a" + i, Category = "Work", Installed = day.AddDays(i) }).ToList();
        apps.Add(new AppEntry { Name = "manual", Id = "m", Category = "Work", Installed = day.AddDays(20), Hidden = true });
        apps.Add(new AppEntry { Name = "unknown", Id = "u", Category = "Work" });
        var home = Home(apps, false, new Arrangement(null));
        return string.Concat(home.Take(7).Select(a => a.Name)) == "a8a7a6a5a4a3a2" && home.Take(7).All(a => a.Group == Newest)
            && home.Count == 17 && home.Skip(7).All(a => a.Group == "Work");
    }

    static bool Favorites()
    {
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cupid-picker-test-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var apps = new[] { "Calculator", "Calendar", "Google Chrome", "Synchro" }.Select(n => new AppEntry { Name = n, Id = n }).ToList();
            var now = DateTime.UtcNow;
            var history = new History(file);
            Func<string, string> find = t => string.Join("|", Search(apps, t, history).Select(a => a.Name));
            history.Add("Calendar", now.AddDays(-20));
            bool once = find("c") == "Calendar|Calculator|Google Chrome|Synchro"; // equal matches: one launch is enough
            history.Add("Google Chrome", now.AddDays(-2));
            history.Add("Google Chrome", now.AddDays(-1));
            bool two = find("c") == "Calendar|Calculator|Google Chrome|Synchro";
            history.Add("Google Chrome", now);
            bool three = find("c") == "Google Chrome|Calendar|Calculator|Synchro" && find("calculator") == "Calculator";
            for (int i = 0; i < 4; i++) history.Add("Calculator", now);
            bool changed = find("c").StartsWith("Calculator|Google Chrome|");
            for (int i = 0; i < 9; i++) history.Add("Uninstalled", now);
            history = new History(file); // as after a restart
            bool kept = find("c") == "Calculator|Google Chrome|Calendar|Synchro" && history.Favorites(now).Last() == "Uninstalled" && !File.Exists(file + ".bad");
            File.AppendAllText(file, "damaged\n");
            history = new History(file);
            return once && two && three && changed && kept && find("c").StartsWith("Calculator|Google Chrome|") && File.Exists(file + ".bad");
        }
        finally { File.Delete(file); File.Delete(file + ".bad"); }
    }

    static bool GridSteps()
    {
        var sizes = new[] { 9, 2, 7 }; // lines of 7, 2 | 2 | 7
        Func<int, int, int> step = (from, lines) => TileGrid.Step(sizes, 7, from, lines);
        return step(0, 1) == 7 && step(5, 1) == 8 && step(8, 1) == 10 && step(10, 1) == 12 && step(17, -1) == 10
            && step(9, -1) == 7 && step(3, -1) == 3 && step(17, 1) == 17
            && TileGrid.Step(sizes, 4, 1, 1) == 5 && TileGrid.Step(sizes, 4, 5, 1) == 8;
    }

    static bool LoneTaps()
    {
        const uint win = 0x5B, e = 0x45, l = 0x4C;
        var keys = new LoneTap();
        bool tap = !keys.Key(win, true, 0, false) && !keys.Key(win, true, 500, false) && keys.Key(win, false, 550, false);
        bool second = !keys.Key(win, true, 600, false) && keys.Key(win, false, 650, false);
        bool withE = !keys.Key(win, true, 1000, false) && !keys.Key(e, true, 1050, false) && !keys.Key(e, false, 1090, false) && !keys.Key(win, false, 1100, false);
        bool withCtrl = !keys.Key(win, true, 2000, true) && !keys.Key(win, false, 2050, true);
        // Win+L locks the PC before the release is seen; the first tap after unlocking must still count.
        keys.Key(win, true, 3000, false);
        keys.Key(l, true, 3050, false);
        bool afterLock = !keys.Key(win, true, 60000, false) && keys.Key(win, false, 60050, false);
        return tap && second && withE && withCtrl && afterLock;
    }

    static bool SpringSettles()
    {
        var spring = new Spring { Target = 100 };
        double highest = 0;
        for (int frame = 0; frame < 60; frame++) { spring.Step(1 / 60.0, 26.4, 0.49); highest = Math.Max(highest, spring.Value); }
        return spring.Resting && highest > 110 && highest < 120;
    }

    public static bool SelfTest()
    {
        var apps = new[] { "Archive Chrome", "Calculator", "Google Chrome", "Synchro", "Visual Studio Code" }
            .Select(n => new AppEntry { Name = n, Id = n }).ToList();
        Func<string, string> find = t => string.Join("|", Search(apps, t, new History(null)).Select(a => a.Name));
        return find("c") == "Calculator|Archive Chrome|Google Chrome|Visual Studio Code|Synchro"
            && find("chro") == "Archive Chrome|Google Chrome|Synchro"
            && find("google chrome") == "Google Chrome"
            && find("code vis") == "Visual Studio Code"
            && find("vsc") == "Visual Studio Code"
            && find("zzz") == ""
            && ShortcutsOnlyWhenTyping() && NewestFirst() && Favorites() && Store.SelfTest() && Settings.SelfTest() && Arrangement.SelfTest() && Pins.SelfTest() && ShellMenu.SelfTest() && Categories.SelfTest() && GridSteps() && LoneTaps() && SpringSettles();
    }
}

// The small text files cupid-picker keeps. Without them it still works, so trouble with a file never stops it.
static class Store
{
    public static string[] Read(string file)
    {
        try { return file != null && File.Exists(file) ? File.ReadAllLines(file) : new string[0]; }
        catch (Exception e) { if (!IsFileTrouble(e)) throw; return new string[0]; }
    }

    public static bool Write(string file, IEnumerable<string> lines)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file));
            // Written beside it first, so a crash can't leave half a file.
            File.WriteAllLines(file + ".new", lines);
            if (File.Exists(file)) File.Replace(file + ".new", file, null); else File.Move(file + ".new", file);
            return true;
        }
        catch (Exception e) { if (!IsFileTrouble(e)) throw; return false; }
    }

    public static void KeepDamaged(string file)
    {
        try { File.Copy(file, file + ".bad", true); }
        catch (Exception e) { if (!IsFileTrouble(e)) throw; }
    }

    // The folder to use. Up to 1.0.1 the program was called cupid-evo: its files are copied once, and left where they were.
    public static string Folder(string folder, string old)
    {
        if (Directory.Exists(folder) || !Directory.Exists(old)) return folder;
        try
        {
            // Under another name first, so a crash can't leave half the files.
            string half = folder + ".new";
            Directory.CreateDirectory(half);
            foreach (var file in Directory.GetFiles(old)) File.Copy(file, System.IO.Path.Combine(half, System.IO.Path.GetFileName(file)), true);
            Directory.Move(half, folder);
            return folder;
        }
        catch (Exception e) { if (!IsFileTrouble(e)) throw; return old; }
    }

    public static bool SelfTest()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cupid-picker-test-" + Guid.NewGuid().ToString("N"));
        string old = root + "\\old", folder = root + "\\new";
        try
        {
            bool fresh = Folder(folder, old) == folder && !Directory.Exists(folder);
            Directory.CreateDirectory(old);
            File.WriteAllText(old + "\\pins.txt", "a");
            bool copied = Folder(folder, old) == folder && File.ReadAllText(folder + "\\pins.txt") == "a" && File.Exists(old + "\\pins.txt");
            File.WriteAllText(folder + "\\pins.txt", "b");
            return fresh && copied && Folder(folder, old) == folder && File.ReadAllText(folder + "\\pins.txt") == "b";
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    static bool IsFileTrouble(Exception e) { return e is IOException || e is UnauthorizedAccessException; }
}

// In percent, as the sliders show them; "big" is the button beside them, 0 or 1.
class Settings
{
    static readonly string[] names = { "size", "smooth", "speed", "clear", "big" };
    static readonly double[] lowest = { 70, 0, 50, 0, 0 }, highest = { 170, 100, 200, 60, 1 };
    public static readonly double[] Standard = { 100, 27, 100, 34, 0 };

    readonly string file;
    public readonly double[] Values = (double[])Standard.Clone();

    public Settings(string file)
    {
        this.file = file;
        foreach (var line in Store.Read(file))
        {
            var parts = line.Split('=');
            int at = Array.IndexOf(names, parts[0]);
            double value;
            if (at >= 0 && parts.Length == 2 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && value >= lowest[at] && value <= highest[at]) Values[at] = value;
        }
    }

    public bool Big { get { return Values[4] >= 0.5; } set { Values[4] = value ? 1 : 0; } }
    // The size of the apps in the grid. As designed: icons of 46, 7 in a line.
    public double Scale { get { return Values[0] / 100; } }
    public int Columns(double width) { return (int)Math.Round(7 / Scale * width / Picker.PanelWidth); }
    public double Damping { get { return 0.3 + 0.7 * Values[1] / 100; } } // 1: no bounce at all
    public double Speed { get { return Values[2] / 100; } }
    public double Tint { get { return 1 - Values[3] / 100; } }                                // behind text
    public double RimTint { get { return 1 - Math.Min(1, Values[3] / 100 * 0.56 / 0.34); } } // 44% where the text has 66%, as designed

    public bool Save()
    {
        return Store.Write(file, names.Select((name, i) => name + "=" + Values[i].ToString(CultureInfo.InvariantCulture)));
    }

    public static bool SelfTest()
    {
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cupid-picker-test-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var fresh = new Settings(file);
            bool designed = !fresh.Big && fresh.Scale == 1 && fresh.Columns(620) == 7 && fresh.Columns(900) == 10 && fresh.Speed == 1 && Math.Abs(fresh.Damping - 0.49) < 0.002
                && Math.Abs(fresh.Tint - 0.66) < 0.001 && Math.Abs(fresh.RimTint - 0.44) < 0.001;
            fresh.Values[0] = 125;
            fresh.Values[3] = 12.5;
            fresh.Big = true;
            bool saved = fresh.Columns(620) == 6 && fresh.Save() && new Settings(file).Values.SequenceEqual(fresh.Values);
            File.WriteAllText(file, "size=4000\nspeed=x\nnonsense");
            return designed && saved && new Settings(file).Values.SequenceEqual(Standard);
        }
        finally { File.Delete(file); }
    }
}

// Windows' own right-click menu for an app, with one entry added for pinning.
class ShellMenu
{
    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr context, [MarshalAs(UnmanagedType.LPStruct)] Guid handler, [MarshalAs(UnmanagedType.LPStruct)] Guid type,
            [MarshalAs(UnmanagedType.IUnknown)] out object found);
    }

    [ComImport, Guid("000214e4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint at, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref Command command);
        [PreserveSig] int GetCommandString(IntPtr id, uint kind, IntPtr reserved, [MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder text, uint length);
    }

    // Repeats the methods it inherits; that is how .NET counts them.
    [ComImport, Guid("bcfce0a0-ec17-11d0-8d10-00a0c90f2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint at, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref Command command);
        [PreserveSig] int GetCommandString(IntPtr id, uint kind, IntPtr reserved, [MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder text, uint length);
        [PreserveSig] int HandleMenuMsg(int msg, IntPtr wParam, IntPtr lParam);
        [PreserveSig] int HandleMenuMsg2(int msg, IntPtr wParam, IntPtr lParam, out IntPtr result);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Command
    {
        public int Size, Mask;
        public IntPtr Window, Verb, Parameters, Directory;
        public int Show, HotKey;
        public IntPtr Icon, Title, VerbW, ParametersW, DirectoryW, TitleW;
        public int X, Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr context, [MarshalAs(UnmanagedType.LPStruct)] Guid type,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool SHObjectProperties(IntPtr window, uint kind, string name, string page);
    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] static extern int GetMenuItemCount(IntPtr menu);
    [DllImport("user32.dll")] static extern uint GetMenuItemID(IntPtr menu, int at);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool InsertMenu(IntPtr menu, int at, uint flags, IntPtr id, string text);
    [DllImport("user32.dll")] static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr area);
    [DllImport("user32.dll")] public static extern bool EndMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMenuItemInfo(IntPtr menu, int at, bool byPosition, ref Entry entry);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetMenuItemInfo(IntPtr menu, int at, bool byPosition, ref Entry entry);
    // Not documented, but the only way to get the dark menus Explorer has. Windows before 2018 lacks them, and keeps light menus.
    [DllImport("uxtheme.dll", EntryPoint = "#135")] static extern int SetPreferredAppMode(int mode);
    [DllImport("uxtheme.dll", EntryPoint = "#136")] static extern void FlushMenuThemes();

    [StructLayout(LayoutKind.Sequential)]
    struct Entry
    {
        public int Size, Mask, Type, State, Id;
        public IntPtr Submenu, Checked, Unchecked, Data, Text;
        public int TextLength;
        public IntPtr Icon;
    }

    delegate bool EachWindow(IntPtr window, IntPtr data);
    [StructLayout(LayoutKind.Sequential)] struct Area { public int Left, Top, Right, Bottom; }
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, EachWindow each, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int length);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Area area);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr window, int what);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr window, int what, int value);
    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr window, uint key, byte opacity, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int what, ref int value, int size);

    // Makes the open menu and its submenus slightly see-through, with corners as round as Explorer's. Where they are on the screen.
    public static List<Rect> SeeThrough()
    {
        const int extendedStyle = -20, layered = 0x80000, corners = 33;
        var places = new List<Rect>();
        EnumThreadWindows(GetCurrentThreadId(), (window, data) =>
        {
            var name = new System.Text.StringBuilder(20);
            GetClassName(window, name, 20);
            Area area;
            if (name.ToString() != "#32768" || !IsWindowVisible(window) || !GetWindowRect(window, out area)) return true;
            int style = GetWindowLong(window, extendedStyle), round = 2;
            if ((style & layered) == 0) SetWindowLong(window, extendedStyle, style | layered);
            SetLayeredWindowAttributes(window, 0, 215, 2);
            DwmSetWindowAttribute(window, corners, ref round, 4); // Windows 10 has no round corners and says no
            places.Add(new Rect(area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top));
            return true;
        }, IntPtr.Zero);
        return places;
    }

    // Menus are dark when Windows' apps are.
    public static void FollowTheme()
    {
        const int asWindows = 1;
        try { SetPreferredAppMode(asWindows); FlushMenuThemes(); }
        catch (EntryPointNotFoundException) { }
    }

    public const string Pin = "cupid-picker pin", Properties = "properties";
    const int PinId = 1, PropertiesId = 2, First = 10, Last = 0x7FFF;
    const uint ByPosition = 0x400;
    const int Separator = 0x800;

    readonly AppEntry app;
    readonly IntPtr menu = CreatePopupMenu();
    readonly List<IntPtr> bitmaps = new List<IntPtr>();
    readonly IContextMenu shell; // null when Windows has no menu for the app
    int chosen, x, y;

    public ShellMenu(AppEntry app, bool pinned, bool more)
    {
        this.app = app;
        IShellItem item;
        object found;
        if (SHCreateItemFromParsingName(app.Target, IntPtr.Zero, typeof(IShellItem).GUID, out item) == 0
            && item.BindToHandler(IntPtr.Zero, new Guid("3981e225-f559-11d3-8e3a-00c04f6837d5"), typeof(IContextMenu).GUID, out found) == 0)
        {
            shell = (IContextMenu)found;
            shell.QueryContextMenu(menu, 0, First, Last, more ? 0x100u : 0); // more: the entries Windows shows only with Shift held
        }
        // Windows leaves Properties out of the menu of an installed app.
        if (System.IO.File.Exists(app.File) && !Verbs().Contains(Properties, StringComparer.OrdinalIgnoreCase))
        {
            InsertMenu(menu, -1, ByPosition | (uint)Separator, IntPtr.Zero, null);
            InsertMenu(menu, -1, ByPosition, (IntPtr)PropertiesId, "P&roperties");
        }
        InsertMenu(menu, PlaceForPin(), ByPosition, (IntPtr)PinId, pinned ? "Unpin from cupid-picker" : "Pin to cupid-picker");
        DressUp(pinned);
    }

    // After Windows' own pin entries; without those, at the end of the part above "Create shortcut".
    int PlaceForPin()
    {
        var names = Enumerable.Range(0, GetMenuItemCount(menu)).Select(i => GetMenuItemID(menu, i)).Select(id => id >= First && id <= Last ? VerbOf((int)id).ToLowerInvariant() : "").ToList();
        int pin = names.FindLastIndex(n => n == "startpin" || n == "startunpin" || n == "taskbarpin" || n == "taskbarunpin");
        if (pin >= 0) return pin + 1;
        int link = names.IndexOf("link");
        if (link < 0) return names.Count;
        var before = new Entry { Size = Marshal.SizeOf(typeof(Entry)), Mask = 0x100 }; // Windows numbers its separators too, so only the type tells
        return link > 0 && GetMenuItemInfo(menu, link - 1, true, ref before) && (before.Type & Separator) != 0 ? link - 1 : link;
    }

    // Rows as roomy as Explorer's: a row is as high as its icon, so every icon gets the same see-through edge above and below.
    void DressUp(bool pinned)
    {
        const int typeAndIcon = 0x100 | 0x80, iconOnly = 0x80, separator = 0x800, lastBuiltIn = 11; // 1 to 11 and -1 stand for icons Windows draws itself
        int wide = Forms.SystemInformation.SmallIconSize.Width, tall = wide * 18 / 16;
        for (int i = 0; i < GetMenuItemCount(menu); i++)
        {
            var entry = new Entry { Size = Marshal.SizeOf(typeof(Entry)), Mask = typeAndIcon };
            if (!GetMenuItemInfo(menu, i, true, ref entry) || (entry.Type & separator) != 0) continue;
            long icon = entry.Icon.ToInt64();
            if (icon == -1 || icon > 0 && icon <= lastBuiltIn) continue;
            using (var picture = new System.Drawing.Bitmap(wide, tall, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            {
                if (GetMenuItemID(menu, i) == PinId) DrawPin(picture, pinned);
                else if (icon != 0 && !Copy(entry.Icon, picture)) continue;
                var padded = picture.GetHbitmap(System.Drawing.Color.FromArgb(0));
                bitmaps.Add(padded);
                entry.Mask = iconOnly;
                entry.Icon = padded;
                SetMenuItemInfo(menu, i, true, ref entry);
            }
        }
    }

    static void DrawPin(System.Drawing.Bitmap to, bool pinned)
    {
        bool light = !0.Equals(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1));
        using (var canvas = System.Drawing.Graphics.FromImage(to))
        using (var font = new System.Drawing.Font("Segoe Fluent Icons", to.Width * 0.9f, System.Drawing.GraphicsUnit.Pixel))
        using (var middle = new System.Drawing.StringFormat(System.Drawing.StringFormat.GenericTypographic) { Alignment = System.Drawing.StringAlignment.Center, LineAlignment = System.Drawing.StringAlignment.Center })
        {
            canvas.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            canvas.DrawString(pinned ? "\uE77A" : "\uE718", font, light ? System.Drawing.Brushes.Black : System.Drawing.Brushes.White, new System.Drawing.RectangleF(0, 0, to.Width, to.Height), middle);
        }
    }

    // False for an icon of another size or without transparency; Windows then draws it as it is.
    static bool Copy(IntPtr icon, System.Drawing.Bitmap to)
    {
        BitmapSource from;
        try { from = Icons.ToImage(icon); } catch (Exception e) { if (e is COMException || e is ArgumentException) return false; throw; }
        if (from.PixelWidth != to.Width || from.PixelHeight > to.Height || from.Format.BitsPerPixel != 32) return false;
        int stride = from.PixelWidth * 4, above = (to.Height - from.PixelHeight) / 2;
        var pixels = new byte[stride * from.PixelHeight];
        from.CopyPixels(pixels, stride, 0);
        if (!pixels.Where((b, i) => i % 4 == 3).Any(alpha => alpha != 0)) return false;
        var area = to.LockBits(new System.Drawing.Rectangle(0, above, to.Width, from.PixelHeight), System.Drawing.Imaging.ImageLockMode.WriteOnly, to.PixelFormat);
        for (int y = 0; y < from.PixelHeight; y++) Marshal.Copy(pixels, y * stride, area.Scan0 + y * area.Stride, stride);
        to.UnlockBits(area);
        return true;
    }

    // Waits for the user. What was chosen, or null.
    public string Show(IntPtr window, int x, int y)
    {
        const uint returnChoice = 0x100, rightButtonToo = 2, noFading = 0x4000; // fading in would end solid, then jump to see-through
        this.x = x; this.y = y;
        chosen = TrackPopupMenuEx(menu, returnChoice | rightButtonToo | noFading, x, y, window, IntPtr.Zero);
        return chosen == 0 ? null : VerbOf(chosen);
    }

    string VerbOf(int id)
    {
        if (id == PinId) return Pin;
        if (id == PropertiesId) return Properties;
        var text = new System.Text.StringBuilder(260);
        return shell.GetCommandString((IntPtr)(id - First), 4, IntPtr.Zero, text, 260) == 0 ? text.ToString() : ""; // not every entry has a name
    }

    public List<string> Verbs()
    {
        return Enumerable.Range(0, GetMenuItemCount(menu)).Select(i => GetMenuItemID(menu, i))
            .Where(id => id == PinId || id == PropertiesId || id >= First && id <= Last).Select(id => VerbOf((int)id)).ToList();
    }

    // Does what was chosen. False when Windows could not.
    public bool Run(IntPtr window)
    {
        if (chosen == PropertiesId) return SHObjectProperties(window, 2, app.File, null);
        const int unicode = 0x4000, hasPlace = 0x20000000, cancelled = unchecked((int)0x800704C7);
        var verb = (IntPtr)(chosen - First);
        var command = new Command { Size = Marshal.SizeOf(typeof(Command)), Mask = unicode | hasPlace, Window = window, Verb = verb, VerbW = verb, Show = 1, X = x, Y = y };
        int result = shell.InvokeCommand(ref command);
        return result >= 0 || result == cancelled;
    }

    // Some entries draw themselves or fill their submenu when it opens.
    public bool OnMessage(int msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        const int drawItem = 0x2B, measureItem = 0x2C, openingMenu = 0x117, menuLetter = 0x120;
        result = IntPtr.Zero;
        var drawn = shell as IContextMenu3;
        return drawn != null && (msg == openingMenu || msg == menuLetter || (msg == drawItem || msg == measureItem) && wParam == IntPtr.Zero)
            && drawn.HandleMenuMsg2(msg, wParam, lParam, out result) == 0;
    }

    public void Close()
    {
        DestroyMenu(menu);
        foreach (var bitmap in bitmaps) Icons.DeleteObject(bitmap);
    }

    // Builds a menu without showing it.
    public static bool SelfTest()
    {
        string regedit = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "regedit.exe");
        var file = new ShellMenu(new AppEntry { Target = regedit, File = regedit }, false, false);
        var gone = new ShellMenu(new AppEntry { Target = @"shell:AppsFolder\No.Such.App" }, false, false);
        var verbs = file.Verbs();
        bool passed = verbs.IndexOf(Pin) > 0 && verbs.Count(v => v == Pin) == 1 && verbs.Contains("runas", StringComparer.OrdinalIgnoreCase)
            && verbs.Count(v => v.Equals(Properties, StringComparison.OrdinalIgnoreCase)) == 1 && gone.Verbs().SequenceEqual(new[] { Pin });
        file.Close();
        gone.Close();
        return passed;
    }
}

// The apps the user pinned, in the order they were pinned. One that is uninstalled keeps its pin for when it comes back.
class Pins
{
    readonly string file;
    public readonly List<string> Ids;

    public Pins(string file) { this.file = file; Ids = Store.Read(file).Where(id => id != "").Distinct().ToList(); }

    // False when it could not be saved; it counts until cupid-picker stops.
    public bool Toggle(string id)
    {
        if (!Ids.Remove(id)) Ids.Add(id);
        return Store.Write(file, Ids);
    }

    public static bool SelfTest()
    {
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cupid-picker-test-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var apps = "abc".Select(c => new AppEntry { Name = c.ToString(), Id = c.ToString(), Category = "Work" }).ToList();
            apps[0].Installed = new DateTime(2026, 1, 1);
            apps[2].Shortcut = true;
            Func<string> show = () => string.Join(" ", Apps.Home(apps, false, new Arrangement(null), new Pins(file).Ids).Select(a => a.Group[0] + a.Name));
            bool none = show() == "Na Wa Wb";
            bool saved = new Pins(file).Toggle("c") && new Pins(file).Toggle("gone") && new Pins(file).Toggle("a");
            bool shown = show() == "Pc Pa Na Wa Wb"; // and the shortcut stays out of the other groups
            int told = 0;
            foreach (var app in Apps.Home(apps, false, new Arrangement(null), new Pins(file).Ids).Where(a => a.Id == "a")) app.PropertyChanged += delegate { told++; };
            apps[0].SetIcon(null);
            return none && saved && shown && told == 3 && new Pins(file).Toggle("c") && show() == "Pa Na Wa Wb";
        }
        finally { File.Delete(file); }
    }
}

// The user's own order. Only groups that were dragged into are listed; the others keep following the rules.
class Arrangement
{
    readonly string file;
    readonly List<KeyValuePair<string, string>> places = new List<KeyValuePair<string, string>>(); // app, group; in order

    public Arrangement(string file)
    {
        this.file = file;
        foreach (var line in Store.Read(file))
        {
            var parts = line.Split(new[] { '\t' }, 2);
            if (parts.Length == 2 && Categories.Order(parts[0]) >= 0) places.Add(new KeyValuePair<string, string>(parts[1], parts[0]));
        }
    }

    public string GroupOf(AppEntry app)
    {
        int at = places.FindIndex(p => p.Key == app.Id);
        return at < 0 ? app.Category : places[at].Value;
    }

    // Apps installed since then come last in their group.
    public int PlaceOf(AppEntry app)
    {
        int at = places.FindIndex(p => p.Key == app.Id);
        return at < 0 ? int.MaxValue : at;
    }

    // Puts these apps in this group, in this order.
    public void Set(string group, List<string> ids)
    {
        places.RemoveAll(p => ids.Contains(p.Key));
        places.InsertRange(0, ids.Select(id => new KeyValuePair<string, string>(id, group)));
    }

    public bool Save() { return Store.Write(file, places.Select(p => p.Value + "\t" + p.Key)); }

    public static bool SelfTest()
    {
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cupid-picker-test-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var apps = "abcd".Select(c => new AppEntry { Name = c.ToString(), Id = c.ToString(), Category = c == 'd' ? "Games" : "Work" }).ToList();
            var order = new Arrangement(file);
            Func<Arrangement, string> show = o => string.Join(" ", Apps.Home(apps, false, o).Select(a => a.Group[0] + a.Name));
            bool plain = show(order) == "Wa Wb Wc Gd";
            order.Set("Work", new List<string> { "c", "a", "b" });
            order.Set("Games", new List<string> { "a", "d" });
            bool moved = show(order) == "Wc Wb Ga Gd", unsaved = show(new Arrangement(file)) == "Wa Wb Wc Gd";
            order.Save();
            apps.Insert(0, new AppEntry { Name = "New", Id = "n", Category = "Work" });
            bool added = show(new Arrangement(file)) == "Wc Wb WNew Ga Gd";
            File.AppendAllText(file, "No such group\tb\nnonsense");
            return plain && moved && unsaved && added && show(new Arrangement(file)) == "Wc Wb WNew Ga Gd";
        }
        finally { File.Delete(file); }
    }
}

// Which apps were opened here, and how often lately. Never what was typed. It stays in one small file on this PC.
class History
{
    // Each launch counts 1 and is worth half after a week, so old habits fade.
    const double HalfLifeDays = 7;
    // About three launches in a few days: from here an app also passes better name matches, but never a whole name.
    public const double Favorite = 2.5;

    class Use { public double Score; public DateTime Last; }

    readonly string file; // null: nothing is read or kept
    readonly Dictionary<string, Use> uses = new Dictionary<string, Use>();

    public History(string file)
    {
        this.file = file;
        bool damaged = false;
        foreach (var line in Store.Read(file))
        {
            var parts = line.Split(new[] { '\t' }, 3); // score, time of the last launch, app
            double score;
            DateTime last;
            if (parts.Length == 3 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out score)
                && DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out last))
                uses[parts[2]] = new Use { Score = score, Last = last };
            else damaged = true;
        }
        if (damaged) Store.KeepDamaged(file);
    }

    public double Score(string id, DateTime now)
    {
        Use use;
        return uses.TryGetValue(id, out use) ? use.Score * Math.Pow(0.5, Math.Max(0, (now - use.Last).TotalDays) / HalfLifeDays) : 0;
    }

    // From the least to the most used.
    public List<string> Favorites(DateTime now) { return uses.Keys.OrderBy(id => Score(id, now)).ToList(); }

    public void Add(string id, DateTime now)
    {
        uses[id] = new Use { Score = Score(id, now) + 1, Last = now };
        // Forgets apps not opened for months, uninstalled ones too.
        foreach (var old in uses.Keys.Where(k => Score(k, now) < 0.001).ToList()) uses.Remove(old);
        if (file == null) return;
        Store.Write(file, uses.Select(u => string.Join("\t",
            u.Value.Score.ToString("R", CultureInfo.InvariantCulture), u.Value.Last.ToString("o", CultureInfo.InvariantCulture), u.Key)));
    }
}

// The groups, rules and clutter of the original design. categories.txt holds one group per line, in the order shown.
static class Categories
{
    const string Other = "Other";
    static readonly List<string> names = new List<string>();
    static readonly List<KeyValuePair<string, string>> rules = new List<KeyValuePair<string, string>>(); // start of an app's name, category

    static Categories()
    {
        using (var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("categories.txt")))
            for (string line; (line = reader.ReadLine()) != null;)
            {
                int colon = line.IndexOf(':');
                if (colon < 0) continue;
                names.Add(line.Substring(0, colon));
                foreach (var app in line.Substring(colon + 1).Split(',')) rules.Add(new KeyValuePair<string, string>(app.Trim(), names.Last()));
            }
        names.Add(Other);
    }

    public static IEnumerable<string> All { get { return names; } }
    public static int Order(string category) { return names.IndexOf(category); }

    // The longest rule wins, so "Windows Performance" can differ from "Windows".
    public static string Of(string name, string file, string id)
    {
        const StringComparison any = StringComparison.OrdinalIgnoreCase;
        var rule = rules.Where(r => name.Equals(r.Key, any) || name.StartsWith(r.Key + " ", any)).OrderByDescending(r => r.Key.Length).FirstOrDefault();
        if (rule.Value != null) return rule.Value;
        if (file.StartsWith("steam://", any) || new[] { @"\Steam\", @"\steamapps\", @"\Epic Games\" }.Any(f => file.IndexOf(f, any) >= 0)) return "Games";
        // Store apps carry their publisher's code; other programs name their maker, except .msc tools and the like.
        if (id.IndexOf("_8wekyb3d8bbwe!", any) >= 0) return "Microsoft";
        string maker = File.Exists(file) ? FileVersionInfo.GetVersionInfo(file).CompanyName : null;
        bool known = !string.IsNullOrWhiteSpace(maker), microsoft = known && maker.IndexOf("Microsoft", any) >= 0;
        if (file.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", any)) return !known || microsoft ? "Windows tools" : Other;
        return microsoft ? "Microsoft" : Other;
    }

    public static bool IsClutter(string name, string file)
    {
        const StringComparison any = StringComparison.OrdinalIgnoreCase;
        return name.StartsWith("uninstall", any) || name.Split(' ')[0].Equals("remove", any)
            || new[] { ".chm", ".html", ".htm", ".url", ".txt", ".pdf" }.Any(e => file.EndsWith(e, any))
            || file.StartsWith("http://", any) || file.StartsWith("https://", any);
    }

    public static bool SelfTest()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Func<string, string, string> of = (name, file) => Of(name, file, "");
        return of("Google Chrome", "") == "Internet" && of("WhatsApp", "") == "Chat" && of("Notion", "") == "Work" && of("Figma", "") == "Creative"
            && of("Git Bash", "") == "Developer" && of("VLC media player", "") == "Music and video" && of("Calculator", "") == "Windows tools"
            && new[] { "Microsoft Edge", "Excel", "Paint", "Visual Studio 2022", "XBOX", "Windows Performance Analyzer" }.All(n => of(n, "") == "Microsoft")
            && Of("New", "", "Microsoft.New_8wekyb3d8bbwe!App") == "Microsoft" && of("Some Tool", windows + @"\system32\charmap.exe") == "Windows tools"
            && of("Some Game", "steam://rungameid/1") == "Games" && of("Some Game", @"D:\Lib\steamapps\common\a.exe") == "Games"
            && of("Wordless", "") == Other && Order(Other) == names.Count - 1
            && IsClutter("Uninstall Node.js", "") && IsClutter("Remove it", "") && IsClutter("Manual", @"C:\a\b.PDF") && IsClutter("Site", "https://a.b/")
            && !IsClutter("Revo Uninstaller", @"C:\a.exe") && !IsClutter("Help Scout", "") && !IsClutter("Some Game", "steam://rungameid/1");
    }
}

static class TileGrid
{
    // The item one line up (-1) or down (1), in the same column or the last one of a shorter line. Each group starts a new line.
    public static int Step(IEnumerable<int> groupSizes, int columns, int index, int lines)
    {
        var starts = new List<int>();
        int total = 0;
        foreach (int size in groupSizes)
        {
            for (int at = 0; at < size; at += columns) starts.Add(total + at);
            total += size;
        }
        int line = starts.FindLastIndex(s => s <= index), next = line + lines;
        if (line < 0 || next < 0 || next >= starts.Count) return index;
        int end = next + 1 < starts.Count ? starts[next + 1] : total;
        return Math.Min(starts[next] + index - starts[line], end - 1);
    }
}

// Tells a tap on the Windows key alone from the same key used in a combination.
class LoneTap
{
    bool held, alone;
    uint lastDown;

    // True when this key event is the release that ends a lone tap. Time is in milliseconds.
    public bool Key(uint key, bool down, uint time, bool otherModifier)
    {
        bool win = key == 0x5B || key == 0x5C;
        if (!win)
        {
            if (down) alone = false;
            return false;
        }
        if (down)
        {
            // A held key repeats at least once a second; after a longer gap its release was missed.
            if (!held || time - lastDown > 1100) alone = !otherModifier;
            held = true;
            lastDown = time;
            return false;
        }
        bool tapped = held && alone;
        held = alone = false;
        return tapped;
    }
}

// Watches the Windows key. Nothing is stored, and every key except the release of a lone tap passes through untouched.
class WindowsKey
{
    public const uint MaskKey = 0xE8; // a code no keyboard uses
    static readonly IntPtr mine = (IntPtr)0x45564F; // marks the keys sent below, so the hook lets them pass

    delegate IntPtr HookProc(int code, IntPtr message, ref KeyInfo info);
    [StructLayout(LayoutKind.Sequential)] struct KeyInfo { public uint Key, Scan, Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] struct KeyInput { public ushort Key, Scan; public uint Flags, Time; public IntPtr Extra; public long Unused; }
    [StructLayout(LayoutKind.Sequential)] struct Input { public IntPtr Type; public KeyInput Key; } // IntPtr: 4 bytes plus padding on 64-bit

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int kind, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, ref KeyInfo info);
    [DllImport("user32.dll")] static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr window);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);

    public static long Pressed; // when the picker's key was last pressed; a Stopwatch time, 0 when used
    public volatile bool Enabled = true;
    readonly IntPtr window;
    readonly HookProc proc;
    readonly LoneTap taps = new LoneTap();
    Dispatcher dispatcher;
    IntPtr hook;

    public WindowsKey(IntPtr window)
    {
        this.window = window;
        proc = OnKey;
        // Its own thread: Windows drops a hook that answers slowly, and drawing must not delay typing.
        var thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest };
        thread.Start();
    }

    void Run()
    {
        dispatcher = Dispatcher.CurrentDispatcher;
        Install();
        // Windows can drop a hook without saying so, for example during sleep.
        var renew = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        renew.Tick += delegate { if (!IsDown(0x5B) && !IsDown(0x5C)) Install(); };
        renew.Start();
        Dispatcher.Run();
    }

    void Install()
    {
        const int keyboard = 13;
        var old = hook;
        hook = SetWindowsHookEx(keyboard, proc, GetModuleHandle(null), 0);
        if (old != IntPtr.Zero) UnhookWindowsHookEx(old);
    }

    static bool IsDown(int key) { return GetAsyncKeyState(key) < 0; }

    IntPtr OnKey(int code, IntPtr message, ref KeyInfo info)
    {
        const uint released = 0x80;
        if (code >= 0 && info.Extra != mine)
        {
            bool down = (info.Flags & released) == 0;
            if (down && info.Key == Picker.KeyP) Interlocked.Exchange(ref Pressed, Stopwatch.GetTimestamp());
            bool modifier = IsDown(0x10) || IsDown(0x11) || IsDown(0x12); // Shift, Ctrl, Alt
            if (taps.Key(info.Key, down, info.Time, modifier) && Enabled && !IsHungAppWindow(window))
            {
                Interlocked.Exchange(ref Pressed, Stopwatch.GetTimestamp());
                ushort key = (ushort)info.Key;
                dispatcher.BeginInvoke(new Action(() => FinishTap(key))); // after this call returns, or the order is lost
                return (IntPtr)1;
            }
        }
        return CallNextHookEx(hook, code, message, ref info);
    }

    // The mask key makes this a combination, so Start stays closed. It is also a registered shortcut
    // of the picker, and only a registered shortcut gives a program the right to come to the front.
    static void FinishTap(ushort winKey)
    {
        const uint up = 2, extended = 1;
        var inputs = new[] { Press((ushort)MaskKey, 0), Press((ushort)MaskKey, up), Press(winKey, up | extended) };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Input)));
    }

    static Input Press(ushort key, uint flags)
    {
        return new Input { Type = (IntPtr)1, Key = new KeyInput { Key = key, Flags = flags, Extra = mine } };
    }
}

// The highlight under the chosen item of a list. Its front edge is quicker than its back edge, so it stretches like a drop.
class Droplet
{
    readonly ListBox list;
    readonly Border drop;
    Spring left, top, right, bottom;

    public Droplet(ListBox list, Border drop) { this.list = list; this.drop = drop; }

    // For when its list jumps to another place: it stays where it was and glides after it.
    public void Shift(Vector by) { left.Value += by.X; right.Value += by.X; top.Value += by.Y; bottom.Value += by.Y; }

    // True when it has arrived.
    public bool Move(double seconds)
    {
        var item = list.SelectedItem == null ? null : (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem);
        if (item == null || !item.IsVisible) { drop.Visibility = Visibility.Hidden; return true; }
        var shape = (FrameworkElement)VisualTreeHelper.GetChild(item, 0);
        var layer = (Visual)drop.Parent;
        var area = (Visual)VisualTreeHelper.GetParent(layer); // holds the list too
        var at = PlaceIn(area, shape) - PlaceIn(area, layer);
        left.Target = at.X;
        right.Target = at.X + shape.ActualWidth;
        top.Target = at.Y;
        bottom.Target = at.Y + shape.ActualHeight;
        if (drop.Visibility != Visibility.Visible || !SystemParameters.ClientAreaAnimation) { left.Jump(); right.Jump(); top.Jump(); bottom.Jump(); }
        drop.Visibility = Visibility.Visible;

        Stretch(ref left, ref right, seconds);
        Stretch(ref top, ref bottom, seconds);
        Canvas.SetLeft(drop, left.Value);
        Canvas.SetTop(drop, top.Value);
        drop.Width = Math.Max(8, right.Value - left.Value);
        drop.Height = Math.Max(8, bottom.Value - top.Value);
        return left.Resting && right.Resting && top.Resting && bottom.Resting;
    }

    // Same as TranslatePoint, which takes 1 ms per call inside the blurred lists: too long for every frame.
    public static Point PlaceIn(Visual area, Visual of)
    {
        var at = new Point();
        for (; of != area; of = (Visual)VisualTreeHelper.GetParent(of))
        {
            var moved = VisualTreeHelper.GetTransform(of);
            if (moved != null) at = moved.Value.Transform(at);
            at += VisualTreeHelper.GetOffset(of);
        }
        return at;
    }

    static void Stretch(ref Spring low, ref Spring high, double seconds)
    {
        bool up = low.Target > low.Value;
        double front = 26.4 * Math.Sqrt(1.7), back = 26.4 * Math.Sqrt(0.6);
        low.Step(seconds, up ? back : front, 0.8);
        high.Step(seconds, up ? front : back, 0.8);
    }
}

class Picker : Window
{
    const string Shortcut = "Ctrl+Alt+P";
    const int HotkeyId = 1, WindowsKeyId = 2, WmHotkey = 0x0312;
    const uint CtrlAltNoRepeat = 0x4003, WinNoRepeat = 0x4008;
    public const uint KeyP = 0x50;

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("dwmapi.dll")] static extern int DwmFlush();

    // Sizes from the original design. The see-through margin leaves room for the bounce and the shadow.
    public const double PanelWidth = 620;
    const double FullHeight = 560, BigWidth = 900, BigHeight = 740, BarHeight = 60, RowHeight = 56, ListEdge = 4, StatusHeight = 32;
    const double MarginSide = 60, MarginTop = 30, MarginBottom = 100;
    const double Away = -20000, FadeTop = 40, FadeBottom = 64;

    readonly TextBox search;
    readonly History history;
    Settings settings;
    readonly string settingsFile;
    readonly string orderFile;
    readonly FrameworkElement ask, marker;
    readonly Image ghost;
    Arrangement order;
    readonly Pins pins;
    ShellMenu menu; // open now
    readonly Grid scene = new Grid();
    readonly Canvas frost = new Canvas { IsHitTestVisible = false }; // blurs the picker under the see-through menu
    List<Rect> frosted = new List<Rect>();
    bool unsaved, dragging;
    AppEntry grabbed;     // pressed or being dragged
    Point pressedAt;
    string dropGroup;     // null: letting go here changes nothing
    int dropIndex, waitingChip;
    double waited;
    readonly FrameworkElement sheet, cover; // the settings, and what keeps clicks off the grid behind them
    readonly ScaleTransform sheetScale;
    readonly Slider[] sliders;
    readonly TextBlock[] values;
    bool setting, filling, resizing;
    readonly Button grow;
    readonly FrameworkElement tileArea, rowArea; // the lists, blurred at the top and bottom
    readonly FadeEffect fade;
    Spring ghostX, ghostY;
    AppEntry landing; // let go, and still gliding to its place
    readonly ListBox rows, tiles, chips;
    readonly Droplet[] droplets;
    readonly TextBlock status, version, hint;
    readonly FrameworkElement content, home;
    readonly Rectangle glass = new Rectangle();
    readonly RectangleGeometry shape = new RectangleGeometry();
    readonly GlassEffect effect;
    readonly IntPtr handle;
    readonly Dictionary<string, ImageSource> icons = new Dictionary<string, ImageSource>(); // locked: the loading threads share it

    ListBox list; // the one on screen: tiles until something is typed, then rows
    List<AppEntry> apps = new List<AppEntry>();
    IList<CollectionViewGroup> groups = new List<CollectionViewGroup>();
    int hiddenMatches, pinned = -1; // pinned: the chip clicked last, until the user scrolls or moves on
    string message = "Loading apps... ", shownBy = Shortcut;
    bool loading, open, typed, moving, stale;
    long started;       // when this opening was asked for, a Stopwatch time
    int framesToTime;   // 0: timed
    double took;        // seconds until the grid was on screen; 0: not known yet
    bool? lightLook; // the colours in use; null: none yet, or high contrast
    double panelWidth = PanelWidth, fullHeight = FullHeight, height = FullHeight;
    TimeSpan lastFrame;
    Point lastMouse;
    Spring left, top, right, bottom, glide;

    public Picker(History history, string settingsFile, string orderFile, string pinsFile)
    {
        pins = new Pins(pinsFile);
        this.orderFile = orderFile;
        order = new Arrangement(orderFile);
        this.history = history;
        this.settingsFile = settingsFile;
        settings = new Settings(settingsFile);
        Title = "cupid-picker";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;

        using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("picker.xaml"))
            content = (FrameworkElement)XamlReader.Load(xaml);
        System.Windows.Documents.TextElement.SetFontFamily(content, Font());
        search = (TextBox)content.FindName("Search");
        rows = (ListBox)content.FindName("List");
        list = tiles = (ListBox)content.FindName("Tiles");
        chips = (ListBox)content.FindName("Chips");
        home = (FrameworkElement)content.FindName("Home");
        droplets = new[] { new Droplet(rows, (Border)content.FindName("Droplet")), new Droplet(tiles, (Border)content.FindName("TileDroplet")),
            new Droplet(chips, (Border)content.FindName("ChipDroplet")) };
        status = (TextBlock)content.FindName("Status");
        version = (TextBlock)content.FindName("Version");
        version.Text = "cupid-picker " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
        hint = (TextBlock)content.FindName("Hint");
        tileArea = (FrameworkElement)content.FindName("TileArea");
        rowArea = (FrameworkElement)content.FindName("RowArea");
        grow = (Button)content.FindName("Grow");
        grow.Click += delegate { Resize(); };

        if (RenderCapability.IsPixelShaderVersionSupported(3, 0)) { effect = new GlassEffect(); fade = new FadeEffect(); }
        var clipped = new Canvas { Clip = shape };
        clipped.Children.Add(content);
        scene.Children.Add(glass);
        scene.Children.Add(clipped);
        var root = new Grid();
        root.Children.Add(scene);
        root.Children.Add(frost);
        Content = root;

        // Windows' word suggestions would cover the box and swallow the first Esc.
        // shortcut: this also turns off Chinese, Japanese and Korean typing here, revisit if app names need it.
        InputMethod.SetIsInputMethodEnabled(search, false);
        ask = (FrameworkElement)content.FindName("Ask");
        marker = (FrameworkElement)content.FindName("Marker");
        ghost = (Image)content.FindName("Ghost");
        ((Button)content.FindName("SaveOrder")).Click += delegate { SaveOrder(); };
        ((Button)content.FindName("DropOrder")).Click += delegate { ForgetOrder(); };
        ((Button)content.FindName("Gear")).Click += delegate { if (setting) CancelSettings(); else ShowSettings(); };
        ((Button)content.FindName("ApplySettings")).Click += delegate { ApplySettings(); };
        ((Button)content.FindName("ResetSettings")).Click += delegate { FillSliders(Settings.Standard); UseSliders(); };
        ((Button)content.FindName("CancelSettings")).Click += delegate { CancelSettings(); };
        sheet = (FrameworkElement)content.FindName("Settings");
        sheetScale = (ScaleTransform)content.FindName("SettingsScale");
        cover = (FrameworkElement)content.FindName("Cover");
        var names = new[] { "Size", "Smooth", "Speed", "Clear" }; // the order of Settings.Values
        sliders = names.Select(n => (Slider)content.FindName(n)).ToArray();
        values = names.Select(n => (TextBlock)content.FindName(n + "Text")).ToArray();
        foreach (var slider in sliders) slider.ValueChanged += delegate { if (setting && !filling) UseSliders(); };
        // Smoothness and speed show in the opening, so it plays again when one is let go.
        foreach (var slider in new[] { sliders[1], sliders[2] })
            slider.AddHandler(System.Windows.Controls.Primitives.Thumb.DragCompletedEvent,
                new System.Windows.Controls.Primitives.DragCompletedEventHandler(delegate { if (setting) Replay(); }));
        search.TextChanged += delegate { typed = true; Refilter(null); };
        // A list that holds the mouse scrolls by itself, so the area around it holds it instead.
        home.PreviewMouseMove += (s, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed && !dragging) grabbed = null;
            if (grabbed != null && !dragging && (e.GetPosition(tiles) - pressedAt).Length > 6) StartDrag();
        };
        home.PreviewMouseLeftButtonUp += (s, e) => { if (dragging) { FinishDrag(); e.Handled = true; } };
        home.LostMouseCapture += (s, e) => { if (e.OriginalSource == home) StopDrag(); };
        foreach (var each in new[] { rows, tiles })
        {
            each.PreviewMouseLeftButtonDown += (s, e) =>
            {
                var row = RowUnder(e.OriginalSource);
                grabbed = row == null ? null : (AppEntry)row.Content;
                pressedAt = e.GetPosition(tiles);
            };
            each.PreviewMouseMove += OnListMouseMove;
            each.PreviewMouseRightButtonUp += (s, e) =>
            {
                var row = RowUnder(e.OriginalSource);
                if (row == null || dragging) return;
                row.IsSelected = true;
                e.Handled = true;
                var at = Forms.Cursor.Position;
                // After this click is dealt with: the menu waits for the user.
                Dispatcher.BeginInvoke(new Action(() => ShowMenu(at.X, at.Y)));
            };
            each.PreviewMouseLeftButtonUp += (s, e) =>
            {
                var row = RowUnder(e.OriginalSource);
                bool same = row != null && row.Content == grabbed; // not after a drag stopped with Esc
                grabbed = null;
                if (!same) return;
                row.IsSelected = true;
                OpenSelected();
            };
            each.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(delegate { MarkChip(); StartMoving(); }));
        }
        tiles.PreviewMouseWheel += delegate { pinned = -1; };
        tiles.PreviewMouseLeftButtonDown += delegate { pinned = -1; }; // the scroll bar
        chips.PreviewMouseLeftButtonDown += (s, e) =>
        {
            var chip = RowUnder(e.OriginalSource);
            if (chip != null) GoToGroup(chips.ItemContainerGenerator.IndexFromContainer(chip));
            e.Handled = true; // the search box keeps the keyboard
        };
        chips.PreviewMouseWheel += (s, e) => { ViewerOf(chips).ScrollToHorizontalOffset(ViewerOf(chips).HorizontalOffset - e.Delta); e.Handled = true; };
        chips.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(delegate { StartMoving(); }));
        PreviewKeyDown += OnKey;
        // The glass holds a still picture, so it closes when the user moves on to another window.
        Deactivated += delegate { if (GetForegroundWindow() != handle) HidePicker(); };
        Closing += (s, e) => { e.Cancel = true; HidePicker(); };

        handle = new WindowInteropHelper(this).EnsureHandle();
        // Keeps each list as a finished picture. Without it the blurred edges draw every app again whenever the highlight moves.
        double scale = HwndSource.FromHwnd(handle).CompositionTarget.TransformToDevice.M11;
        foreach (var each in new[] { rows, tiles }) each.CacheMode = new BitmapCache(scale) { SnapsToDevicePixels = true };
        HwndSource.FromHwnd(handle).AddHook(OnMessage);
    }

    // Inter from the fonts folder beside the program, not installed in Windows; Windows' own font when it is missing.
    static FontFamily Font()
    {
        return new FontFamily(new Uri(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fonts") + "\\"), "./#Inter, Segoe UI Variable Text, Segoe UI");
    }

    public bool TakeShortcut() { return RegisterHotKey(handle, HotkeyId, CtrlAltNoRepeat, KeyP); }
    // Null if another program already uses the same trick; Ctrl+Alt+P works either way.
    public WindowsKey TakeWindowsKey()
    {
        if (!RegisterHotKey(handle, WindowsKeyId, WinNoRepeat, WindowsKey.MaskKey)) return null;
        shownBy = "Windows key or " + Shortcut;
        return new WindowsKey(handle);
    }

    public void ReleaseShortcuts() { UnregisterHotKey(handle, HotkeyId); UnregisterHotKey(handle, WindowsKeyId); }

    IntPtr OnMessage(IntPtr window, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            // Not IsActive: it can be true while another program's window is in front, and the press would hide the list.
            long pressed = Interlocked.Exchange(ref WindowsKey.Pressed, 0), now = Stopwatch.GetTimestamp();
            if (open && GetForegroundWindow() == handle) HidePicker();
            else ShowPicker(now - pressed < 5 * Stopwatch.Frequency ? pressed : now); // older: the key watcher missed this press
            handled = true;
        }
        const int menuWaits = 0x121; // sent each time an open menu has nothing more to do
        if (menu != null && msg == menuWaits && glass.Effect != null) Frost(ShellMenu.SeeThrough());
        IntPtr result;
        if (menu != null && menu.OnMessage(msg, wParam, lParam, out result)) { handled = true; return result; }
        return IntPtr.Zero;
    }

    public void ShowPicker() { ShowPicker(Stopwatch.GetTimestamp()); }

    void ShowPicker(long since)
    {
        started = since;
        took = 0;
        framesToTime = 2;
        if (open && GetForegroundWindow() != handle)
        {
            // Open but left behind other windows: start over, so the glass gets a new picture.
            open = false;
            Hide();
            DwmFlush(); // waits until the window is really off the screen
        }
        if (!open && Left == Away) Hide(); // still warming up
        if (unsaved) ForgetOrder();
        search.Clear();
        typed = false;
        Refilter(null);
        if (!open)
        {
            open = true;
            // Still closing: turn around with the picture already held, so the glass never photographs itself.
            if (!IsVisible)
            {
                PrepareLook();
                StartHalfOpen();
            }
            StartMoving();
        }
        Show();
        Topmost = true; // brings it above other windows without pinning it there
        Topmost = false;
        Activate();
        search.Focus();
        RaiseTiles();
        if (apps.Count == 0) Reload(); else stale = true; // read again once the opening is over, so it stays smooth
    }

    // Draws the picker once where nobody sees it: building the grid takes a third of a second, too long for a key press.
    // It closes by itself, like any picker that isn't open.
    void WarmUp()
    {
        if (open || IsVisible) return;
        PrepareLook();
        StartHalfOpen();
        Left = Away;
        ShowActivated = false;
        Show();
        ShowActivated = true;
    }

    void HidePicker()
    {
        if (!open) return;
        StopDrag();
        open = false;
        if (menu != null) ShellMenu.EndMenu();
        CancelSettings();
        StartMoving();
    }

    // Puts the window on the screen with the mouse, then picks colours and photographs what is behind.
    void PrepareLook()
    {
        var toUnits = HwndSource.FromHwnd(handle).CompositionTarget.TransformFromDevice;
        var area = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
        // The window always has room for the big size: growing it while it shows would flicker, and the picture behind must reach that far.
        Width = glass.Width = Math.Max(PanelWidth, Math.Min(BigWidth, area.Width * toUnits.M11 - 40)) + 2 * MarginSide;
        Height = glass.Height = Math.Max(FullHeight, Math.Min(BigHeight, area.Height * toUnits.M22 - 40)) + MarginTop + MarginBottom;
        Left = (area.Left + area.Width / 2.0) * toUnits.M11 - Width / 2;
        Top = (area.Top + area.Height / 2.0) * toUnits.M22 - (Height - MarginTop - MarginBottom) / 2 - MarginTop;
        UseSize();
        UseSettings();

        bool contrast = SystemParameters.HighContrast;
        tileArea.Effect = rowArea.Effect = contrast ? null : fade;
        bool light = WindowsSetting("AppsUseLightTheme");
        Color tint = light ? Color.FromRgb(247, 251, 255) : Color.FromRgb(13, 23, 33);
        if (contrast || lightLook != light) // setting them again would draw every tile again
        {
            content.Resources["Text"] = contrast ? SystemColors.WindowTextBrush
                : new SolidColorBrush(light ? Color.FromRgb(13, 29, 38) : Colors.White);
            content.Resources["Drop"] = new SolidColorBrush(Color.FromArgb((byte)(light ? 120 : 30), 255, 255, 255));
            content.Resources["Sheet"] = contrast ? SystemColors.WindowBrush : new SolidColorBrush(Color.FromArgb(242, tint.R, tint.G, tint.B));
            content.Resources["DropRim"] = contrast ? SystemColors.HighlightBrush
                : new SolidColorBrush(light ? Color.FromArgb(60, 13, 29, 38) : Color.FromArgb(70, 255, 255, 255));
            lightLook = contrast ? (bool?)null : light;
        }

        if (effect == null || contrast || !WindowsSetting("EnableTransparency"))
        {
            glass.Effect = null;
            glass.Clip = shape;
            glass.Fill = contrast ? SystemColors.WindowBrush : new SolidColorBrush(tint);
            return;
        }
        glass.Clip = null;
        glass.Fill = Brushes.White; // replaced by the shader
        effect.SetValue(GlassEffect.TintProperty, new Point4D(tint.R / 255.0, tint.G / 255.0, tint.B / 255.0, light ? 1 : 0));
        effect.SetValue(GlassEffect.BehindProperty, new ImageBrush(Photograph(toUnits)));
        glass.Effect = effect;
    }

    void UseSettings()
    {
        double icon = 46 * settings.Scale, corner = 13 * settings.Scale;
        if (!icon.Equals(content.Resources["IconSize"])) // setting them again would lay out every tile again
        {
            content.Resources["IconSize"] = icon;
            content.Resources["IconShape"] = new RectangleGeometry(new Rect(0, 0, icon, icon), corner, corner);
            content.Resources["TileText"] = Math.Max(10.5, Math.Min(14, 12 * settings.Scale));
        }
        if (!Columns.Equals(content.Resources["Columns"]))
        {
            var before = TilePlaces();
            content.Resources["Columns"] = Columns;
            tiles.UpdateLayout();
            if (setting) SlideTiles(before, null);
        }
        if (effect != null) effect.SetValue(GlassEffect.SizeProperty, new Point4D(Width, Height, settings.RimTint, settings.Tint));
        for (int i = 0; i < values.Length; i++) values[i].Text = Math.Round(settings.Values[i]) + "%";
        StartMoving();
    }

    int Columns { get { return settings.Columns(panelWidth); } }
    double PanelLeft { get { return (Width - panelWidth) / 2; } }
    double PanelTop { get { return MarginTop + (Height - MarginTop - MarginBottom - fullHeight) / 2; } }

    void UseSize()
    {
        panelWidth = settings.Big ? Width - 2 * MarginSide : PanelWidth;
        fullHeight = settings.Big ? Height - MarginTop - MarginBottom : FullHeight;
        content.Width = panelWidth;
        UseHeight();
        Canvas.SetLeft(content, PanelLeft);
        Canvas.SetTop(content, PanelTop);
        grow.Content = settings.Big ? "\uE73F" : "\uE740";
        grow.ToolTip = settings.Big ? "Normal size (F11)" : "Bigger (F11)";
        System.Windows.Automation.AutomationProperties.SetName(grow, settings.Big ? "Normal size" : "Bigger");
    }

    void UseHeight()
    {
        height = list == rows ? Math.Min(fullHeight, BarHeight + RowHeight * rows.Items.Count + ListEdge + StatusHeight) : fullHeight;
        content.Height = height;
    }

    // Between the normal and the big size. Everything takes its new place at once and slides there from the old one.
    void Resize()
    {
        if (!open) return;
        StopDrag();
        CancelSettings();
        settings.Big = !settings.Big;
        bool saved = settings.Save();

        var parts = new[] { hint, search, (FrameworkElement)content.FindName("Corner"), chips, rows, status, version, ask };
        var places = parts.Select(p => p.TranslatePoint(new Point(), this)).ToArray();
        var corner = new Point(PanelLeft, PanelTop);
        var before = TilePlaces();
        int group = chips.SelectedIndex;
        bool scrolled = group >= 0 && list == tiles && ViewerOf(tiles).VerticalOffset > 0;
        double heading = scrolled ? GroupTop(group) : 0;

        UseSize();
        UseSettings();
        UpdateLayout();
        if (scrolled) // the same category stays in view
        {
            pinned = -1;
            ViewerOf(tiles).ScrollToVerticalOffset(Math.Max(0, ViewerOf(tiles).VerticalOffset + GroupTop(group) - heading));
            UpdateLayout();
        }
        resizing = true;
        if (SystemParameters.ClientAreaAnimation)
        {
            for (int i = 0; i < parts.Length; i++) Slide(parts[i], places[i] - parts[i].TranslatePoint(new Point(), this));
            foreach (var droplet in droplets) droplet.Shift(corner - new Point(PanelLeft, PanelTop));
            SlideTiles(before, null);
        }
        if (!saved) status.Text = "Could not save the size. It counts until cupid-picker stops.";
        StartMoving();
    }

    // An edge goes soft only while more apps follow beyond it.
    void FadeEdges()
    {
        if (fade == null || VisualTreeHelper.GetChildrenCount(list) == 0) return;
        var viewer = ViewerOf(list);
        var area = list == rows ? rowArea : tileArea;
        double above = Math.Min(1, viewer.VerticalOffset / FadeTop), below = Math.Max(0, Math.Min(1, (viewer.ScrollableHeight - viewer.VerticalOffset) / FadeBottom));
        fade.SetValue(FadeEffect.AreaProperty, new Point4D(Math.Max(1, area.ActualWidth), Math.Max(1, area.ActualHeight), above, below));
    }

    void FillSliders(double[] from)
    {
        filling = true;
        for (int i = 0; i < sliders.Length; i++) sliders[i].Value = from[i];
        filling = false;
    }

    void UseSliders()
    {
        for (int i = 0; i < sliders.Length; i++) settings.Values[i] = sliders[i].Value;
        UseSettings();
    }

    void Replay()
    {
        typed = false;
        StartHalfOpen();
        RaiseTiles();
        StartMoving();
    }

    public void ShowSettings()
    {
        if (setting) return;
        if (!open) ShowPicker();
        StopDrag();
        search.Clear();
        setting = true;
        FillSliders(settings.Values);
        cover.Visibility = sheet.Visibility = Visibility.Visible;
        Pop(1, 380, new BackEase { Amplitude = 0.35 });
        sliders[0].Focus();
    }

    void ApplySettings()
    {
        bool saved = settings.Save();
        CloseSettings();
        if (!saved) status.Text = "Could not save the settings. They count until cupid-picker stops.";
    }

    void CancelSettings()
    {
        if (!setting) return;
        settings = new Settings(settingsFile);
        if (open) UseSettings();
        CloseSettings();
    }

    void CloseSettings()
    {
        setting = false;
        cover.Visibility = Visibility.Hidden;
        Pop(0, 240, new CubicEase { EasingMode = EasingMode.EaseInOut });
        search.Focus();
    }

    // The settings grow out of the gear and go back into it.
    void Pop(double to, double milliseconds, EasingFunctionBase ease)
    {
        var time = TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? milliseconds / settings.Speed : 0);
        var size = new DoubleAnimation(to, time) { EasingFunction = ease }; // from wherever it is, so it can turn around halfway
        var clear = new DoubleAnimation(to, time) { EasingFunction = new CubicEase { EasingMode = to == 1 ? EasingMode.EaseOut : EasingMode.EaseIn } };
        clear.Completed += delegate { if (!setting) sheet.Visibility = Visibility.Hidden; };
        sheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, size);
        sheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, size);
        sheet.BeginAnimation(OpacityProperty, clear);
    }

    static bool WindowsSetting(string name)
    {
        return !0.Equals(Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", name, 1));
    }

    ImageSource Photograph(Matrix toUnits)
    {
        using (var picture = new System.Drawing.Bitmap((int)Math.Round(Width / toUnits.M11), (int)Math.Round(Height / toUnits.M22),
            System.Drawing.Imaging.PixelFormat.Format32bppRgb))
        {
            using (var canvas = System.Drawing.Graphics.FromImage(picture))
            {
                try { canvas.CopyFromScreen((int)Math.Round(Left / toUnits.M11), (int)Math.Round(Top / toUnits.M22), 0, 0, picture.Size); }
                catch (Win32Exception) { canvas.Clear(System.Drawing.Color.Gray); } // no picture of a locked or protected screen
            }
            IntPtr bitmap = picture.GetHbitmap();
            try { return Icons.ToImage(bitmap); } finally { Icons.DeleteObject(bitmap); }
        }
    }

    void AimAtBar()
    {
        left.Target = Width / 2 - 40;
        right.Target = Width / 2 + 40;
        top.Target = bottom.Target = PanelTop + BarHeight / 2;
    }

    // The opening starts with the first apps already in view and grows from there.
    void StartHalfOpen()
    {
        left.Target = PanelLeft + 30;
        right.Target = PanelLeft + panelWidth - 30;
        top.Target = PanelTop + 15;
        bottom.Target = PanelTop + fullHeight / 2;
        left.Jump(); top.Jump(); right.Jump(); bottom.Jump();
        Draw();
    }

    void StartMoving()
    {
        if (moving) return;
        moving = true;
        lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    void StopMoving()
    {
        moving = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    void OnFrame(object sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == lastFrame) return;
        double seconds = lastFrame == TimeSpan.Zero ? 0 : Math.Min(0.05, (now - lastFrame).TotalSeconds);
        lastFrame = now;
        // The second frame comes once the first, with the grid in it, has been handed to the screen.
        if (open && apps.Count > 0 && framesToTime > 0 && --framesToTime == 0)
        {
            took = (double)(Stopwatch.GetTimestamp() - started) / Stopwatch.Frequency;
            ShowStatus();
        }
        double real = seconds;
        seconds *= settings.Speed;

        if (open)
        {
            left.Target = PanelLeft;
            right.Target = PanelLeft + panelWidth;
            top.Target = PanelTop;
            bottom.Target = PanelTop + height;
        }
        else AimAtBar();

        double speed = open ? 26.4 : 33, damping = open ? settings.Damping : 0.9;
        if (open && resizing) { speed = 18; damping = Math.Max(0.85, damping); } // in step with what slides inside
        left.Step(seconds, speed, damping);
        right.Step(seconds, speed, damping);
        top.Step(seconds, speed, damping);
        bottom.Step(seconds, speed, typed ? Math.Max(0.9, damping) : damping); // no bounce while typing, so no row is cut off
        if (!SystemParameters.ClientAreaAnimation)
        {
            left.Jump(); right.Jump(); top.Jump(); bottom.Jump();
        }
        if (dragging) DragStep(real);
        bool restsInside = Glide(seconds) & MoveGhost(seconds) && !dragging;
        foreach (var droplet in droplets) restsInside &= droplet.Move(seconds);
        Draw();
        FadeEdges();

        if (!open && bottom.Value - top.Value < 3)
        {
            StopMoving();
            Land();
            Hide();
            if (effect != null) effect.ClearValue(GlassEffect.BehindProperty); // don't keep a picture of the screen
            if (stale) Reload();
        }
        else if (open && left.Resting && right.Resting && top.Resting && bottom.Resting && restsInside)
        {
            resizing = false;
            StopMoving();
            if (stale) Reload();
        }
    }

    void Draw()
    {
        double width = Math.Max(0, right.Value - left.Value), tall = Math.Max(0, bottom.Value - top.Value);
        if (effect != null)
            effect.SetValue(GlassEffect.PanelProperty, new Point4D(left.Value, top.Value, left.Value + width, top.Value + tall));
        shape.Rect = new Rect(left.Value, top.Value, width, tall);
        shape.RadiusX = shape.RadiusY = Math.Min(30, Math.Min(width, tall) / 2);
        content.Opacity = Math.Max(0, Math.Min(1, (width / PanelWidth - 0.35) / 0.5));
    }

    static ScrollViewer ViewerOf(ListBox of) { return (ScrollViewer)VisualTreeHelper.GetChild(VisualTreeHelper.GetChild(of, 0), 0); }

    // Scrolls the grid to the chip that was clicked. True when it is there.
    bool Glide(double seconds)
    {
        if (pinned < 0 || glide.Resting) return true;
        glide.Step(seconds, 26.4, 1);
        if (glide.Resting || !SystemParameters.ClientAreaAnimation) glide.Jump();
        ViewerOf(tiles).ScrollToVerticalOffset(glide.Value);
        return false;
    }

    void StartDrag()
    {
        dragging = true;
        waitingChip = -1;
        ghost.Source = grabbed.Icon;
        landing = null;
        PlaceGhost(grabbed);
        ghostX.Jump(); ghostY.Jump();
        ghost.Visibility = Visibility.Visible;
        // Empty categories join at the end of the row, so an app can be dropped on them too.
        chips.ItemsSource = groups.Select(g => new { Name = (string)g.Name })
            .Concat(Categories.All.Where(c => groups.All(g => (string)g.Name != c)).Select(c => new { Name = c })).ToList();
        MarkChip();
        Fade(grabbed, 0.3);
        home.CaptureMouse();
        StartMoving();
    }

    // Aims the dragged icon at an app's own icon. False when that isn't on the screen.
    bool PlaceGhost(AppEntry app)
    {
        var tile = tiles.ItemContainerGenerator.ContainerFromItem(app) as FrameworkElement;
        if (tile == null || !tile.IsVisible) return false;
        var at = tile.TranslatePoint(new Point(tile.ActualWidth / 2 - ghost.Width / 2, 11), content);
        ghostX.Target = at.X;
        ghostY.Target = at.Y;
        double top = tiles.TranslatePoint(new Point(), content).Y;
        return at.Y > top - ghost.Width && at.Y < top + tiles.ActualHeight;
    }

    // The dragged icon glides after the mouse, and into its place when it is let go. True when it has nothing left to do.
    bool MoveGhost(double seconds)
    {
        if (landing != null && !PlaceGhost(landing)) Land();
        if (!dragging && landing == null) return true;
        ghostX.Step(seconds, dragging ? 60 : 30, dragging ? 1 : Math.Max(0.7, settings.Damping));
        ghostY.Step(seconds, dragging ? 60 : 30, dragging ? 1 : Math.Max(0.7, settings.Damping));
        if (!SystemParameters.ClientAreaAnimation) { ghostX.Jump(); ghostY.Jump(); }
        Canvas.SetLeft(ghost, ghostX.Value);
        Canvas.SetTop(ghost, ghostY.Value);
        if (landing != null && ghostX.Resting && ghostY.Resting) Land();
        return !dragging && landing == null;
    }

    void Land()
    {
        if (landing != null) Fade(landing, 1);
        landing = null;
        if (!dragging) ghost.Visibility = Visibility.Hidden;
    }

    void Fade(AppEntry app, double opacity)
    {
        var tile = tiles.ItemContainerGenerator.ContainerFromItem(app) as FrameworkElement;
        if (tile == null) return;
        tile.BeginAnimation(OpacityProperty, null); // the opening animation still holds it
        tile.Opacity = opacity;
    }

    void StopDrag()
    {
        if (!dragging) return;
        dragging = false;
        marker.Visibility = Visibility.Hidden;
        landing = grabbed;
        grabbed = null;
        home.ReleaseMouseCapture();
        pinned = -1;
        chips.ItemsSource = groups;
        MarkChip();
        StartMoving();
    }

    static bool Inside(FrameworkElement area, Point at) { return at.X >= 0 && at.Y >= 0 && at.X < area.ActualWidth && at.Y < area.ActualHeight; }

    // Runs on every picture while an app is dragged, so scrolling goes on under a still mouse.
    void DragStep(double seconds)
    {
        const double edge = 28, perSecond = 700, wait = 0.35;
        var at = Mouse.GetPosition(content);
        ghostX.Target = at.X - ghost.Width / 2;
        ghostY.Target = at.Y - ghost.Width / 2;
        marker.Visibility = Visibility.Hidden;
        dropGroup = null;

        at = Mouse.GetPosition(chips);
        if (Inside(chips, at))
        {
            int way = at.X < edge ? -1 : at.X > chips.ActualWidth - edge ? 1 : 0;
            if (way != 0) ViewerOf(chips).ScrollToHorizontalOffset(ViewerOf(chips).HorizontalOffset + way * perSecond / 2 * seconds);
            var chip = RowUnder(chips.InputHitTest(at));
            int index = chip == null ? -1 : chips.ItemContainerGenerator.IndexFromContainer(chip);
            waited = index == waitingChip ? waited + seconds : 0;
            waitingChip = index;
            if (index < 0) return;
            dropGroup = ((dynamic)chip.Content).Name;
            if (Apps.FillsItself(dropGroup)) dropGroup = null;
            dropIndex = int.MaxValue;
            if (waited > wait && index < groups.Count && pinned != index) GoToGroup(index);
            return;
        }
        waitingChip = -1;

        at = Mouse.GetPosition(tiles);
        if (!Inside(tiles, at)) return;
        int scroll = at.Y < edge ? -1 : at.Y > tiles.ActualHeight - edge ? 1 : 0;
        if (scroll != 0)
        {
            pinned = -1;
            ViewerOf(tiles).ScrollToVerticalOffset(ViewerOf(tiles).VerticalOffset + scroll * perSecond * seconds);
        }
        var tile = RowUnder(tiles.InputHitTest(at));
        int group;
        bool after = true;
        if (tile != null)
        {
            group = groups.ToList().FindIndex(g => g.Items.Contains(tile.Content));
            after = at.X > tile.TranslatePoint(new Point(tile.ActualWidth / 2, 0), tiles).X;
            dropIndex = groups[group].Items.IndexOf(tile.Content) + (after ? 1 : 0);
        }
        else // beside the last app of a group, or on its heading
        {
            group = Math.Max(0, Enumerable.Range(0, groups.Count).LastOrDefault(i => GroupTop(i) <= at.Y));
            dropIndex = groups[group].ItemCount;
            tile = (ListBoxItem)tiles.ItemContainerGenerator.ContainerFromItem(groups[group].Items.Last());
        }
        if (Apps.FillsItself((string)groups[group].Name)) return;
        dropGroup = (string)groups[group].Name;
        var side = tile.TranslatePoint(new Point(after ? tile.ActualWidth : 0, 10), content);
        double top = tiles.TranslatePoint(new Point(), content).Y;
        double tall = tile.ActualHeight - 22;
        if (side.Y < top || side.Y + tall > top + tiles.ActualHeight) return; // its line would lie outside the grid
        Canvas.SetLeft(marker, side.X - 1.5);
        Canvas.SetTop(marker, side.Y);
        marker.Height = tall;
        marker.Visibility = Visibility.Visible;
    }

    void FinishDrag()
    {
        DragStep(0);
        var app = tiles.Items.Cast<AppEntry>().Last(a => a.Id == grabbed.Id && a.Name == grabbed.Name); // not its copy among the newest
        string to = dropGroup;
        bool onChip = dropIndex == int.MaxValue;
        StopDrag();
        if (to == null) return;
        var target = groups.FirstOrDefault(g => (string)g.Name == to);
        var before = target == null ? new List<AppEntry>() : target.Items.Cast<AppEntry>().ToList();
        int old = before.IndexOf(app), index = Math.Min(dropIndex, before.Count);
        var now = before.ToList();
        now.Insert(index, app);
        if (old >= 0) now.RemoveAt(old < index ? old : old + 1);
        if (now.SequenceEqual(before)) return;

        order.Set(to, now.Select(a => a.Id).ToList());
        unsaved = true;
        ShowOrder(app, !onChip);
    }

    void ShowOrder(AppEntry select, bool stay)
    {
        double offset = ViewerOf(tiles).VerticalOffset;
        var before = TilePlaces();
        bool dropped = landing != null;
        tiles.SelectedItem = select;
        FillGrid();
        tiles.UpdateLayout();
        if (stay) ViewerOf(tiles).ScrollToVerticalOffset(offset);
        else Select(tiles.SelectedIndex);
        tiles.UpdateLayout();
        if (dropped) { landing = select; Fade(select, 0); }
        SlideTiles(before, dropped ? select : null);
        StartMoving();
    }

    void ShowMenu(int x, int y)
    {
        var app = list.SelectedItem as AppEntry;
        if (app == null || !open || dragging || menu != null) return;
        ShellMenu.FollowTheme();
        menu = new ShellMenu(app, pins.Ids.Contains(app.Id), Keyboard.Modifiers == ModifierKeys.Shift);
        try
        {
            string verb = menu.Show(handle, x, y);
            if (verb == null) return;
            if (verb == ShellMenu.Pin) { TogglePin(app); return; }
            if (!menu.Run(handle)) { status.Text = "Windows could not do that for " + app.Label + "."; return; }
            HidePicker();
            if (new[] { "open", "runas", "OpenNewWindow" }.Contains(verb, StringComparer.OrdinalIgnoreCase)) history.Add(app.Id, DateTime.UtcNow);
        }
        finally
        {
            menu.Close();
            menu = null;
            Frost(new List<Rect>());
        }
    }

    // The see-through menu would show sharp icons and text behind its own; blurred, they read as frosted glass.
    // shortcut: a menu that reaches past this window shows what is there unblurred, revisit if that looks messy.
    void Frost(List<Rect> places)
    {
        if (places.SequenceEqual(frosted)) return;
        frosted = places;
        frost.Children.Clear();
        const double blur = 24;
        var room = new Rect(0, 0, Width, Height);
        foreach (var place in places)
        {
            var spot = Rect.Intersect(new Rect(PointFromScreen(place.TopLeft), PointFromScreen(place.BottomRight)), room);
            if (spot.IsEmpty) continue;
            var patch = new Grid { Width = Width, Height = Height, Effect = new BlurEffect { Radius = blur } };
            // Only as much as the blur reaches; the photo of the screen lies below, for where the picker itself is see-through.
            var wide = Rect.Intersect(Rect.Inflate(spot, blur, blur), room);
            patch.Children.Add(new Rectangle { Fill = (Brush)effect.GetValue(GlassEffect.BehindProperty) });
            patch.Children.Add(new Rectangle { Fill = new VisualBrush(scene) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = room, Stretch = Stretch.Fill } });
            foreach (UIElement layer in patch.Children) layer.Clip = new RectangleGeometry(wide);
            frost.Children.Add(new Canvas { Width = Width, Height = Height, Clip = new RectangleGeometry(spot, 8, 8), Children = { patch } });
        }
    }

    // From the keyboard: at the chosen app.
    void ShowMenu()
    {
        var tile = list.SelectedItem == null ? null : list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem) as FrameworkElement;
        if (tile == null) return;
        var at = tile.PointToScreen(new Point(Math.Min(40, tile.ActualWidth / 2), tile.ActualHeight / 2));
        ShowMenu((int)at.X, (int)at.Y);
    }

    void TogglePin(AppEntry app)
    {
        if (app == null) return;
        bool saved = pins.Toggle(app.Id), pinned = pins.Ids.Contains(app.Id);
        if (list == rows) FillGrid();
        else
        {
            var viewer = ViewerOf(tiles);
            double offset = viewer.VerticalOffset, extent = viewer.ExtentHeight;
            ShowOrder(app, true);
            // Everything moved by the line that came or went at the top. At the very top it stays there, so the pin is seen.
            if (offset > 0) viewer.ScrollToVerticalOffset(Math.Max(0, offset + viewer.ExtentHeight - extent));
        }
        if (!unsaved || !saved) status.Text = !saved ? "Could not save the pins. They count until cupid-picker stops."
            : app.Label + (pinned ? " is pinned." : " is no longer pinned.");
    }

    static string KeyOf(AppEntry app) { return (app.Extra ? app.Group : "") + "\t" + app.Name + "\t" + app.Id; }

    Dictionary<string, Point> TilePlaces()
    {
        var places = new Dictionary<string, Point>();
        foreach (AppEntry app in tiles.Items)
        {
            var tile = tiles.ItemContainerGenerator.ContainerFromItem(app) as FrameworkElement;
            if (tile != null) places[KeyOf(app)] = tile.TranslatePoint(new Point(), this);
        }
        return places;
    }

    // Apps that got another place slide there from the old one.
    void SlideTiles(Dictionary<string, Point> before, AppEntry except)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var after = TilePlaces();
        foreach (AppEntry app in tiles.Items)
        {
            string key = KeyOf(app);
            Point old, now;
            if (app == except || !before.TryGetValue(key, out old) || !after.TryGetValue(key, out now)) continue;
            bool seen = Math.Max(old.Y, now.Y) > 0 && Math.Min(old.Y, now.Y) < Height;
            if (!seen || (old - now).Length < 1) continue;
            Slide((FrameworkElement)tiles.ItemContainerGenerator.ContainerFromItem(app), old - now);
        }
    }

    void Slide(FrameworkElement part, Vector from)
    {
        var time = TimeSpan.FromMilliseconds(320 / settings.Speed);
        var shift = new TranslateTransform();
        part.RenderTransform = shift;
        shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from.X, 0, time) { EasingFunction = new CubicEase() });
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(from.Y, 0, time) { EasingFunction = new CubicEase() });
    }

    void SaveOrder()
    {
        if (!unsaved) return;
        bool saved = order.Save();
        if (saved) unsaved = false;
        ShowStatus();
        if (!saved) status.Text = "Could not save the order. Try again?";
    }

    // Back to the order saved last.
    void ForgetOrder()
    {
        order = new Arrangement(orderFile);
        unsaved = false;
        if (open && list == tiles) ShowOrder((AppEntry)tiles.SelectedItem, true); else FillGrid();
    }

    double GroupTop(int index)
    {
        return Droplet.PlaceIn(tiles, (Visual)tiles.ItemContainerGenerator.ContainerFromItem(groups[index])).Y;
    }

    void GoToGroup(int index)
    {
        var viewer = ViewerOf(tiles);
        pinned = index;
        glide = new Spring { Value = viewer.VerticalOffset, Target = Math.Max(0, Math.Min(viewer.ScrollableHeight, viewer.VerticalOffset + GroupTop(index) - (FadeTop - 8))) };
        chips.SelectedIndex = index;
        chips.ScrollIntoView(chips.SelectedItem);
        tiles.SelectedIndex = groups.Take(index).Sum(g => g.ItemCount);
        StartMoving();
    }

    // Marks the chip of the group in view.
    void MarkChip()
    {
        if (pinned >= 0 || list != tiles || groups.Count == 0) return;
        var viewer = ViewerOf(tiles);
        int at = 0;
        while (at + 1 < groups.Count && GroupTop(at + 1) <= 40) at++;
        if (viewer.VerticalOffset > 0 && viewer.VerticalOffset >= viewer.ScrollableHeight - 4) at = groups.Count - 1;
        if (chips.SelectedIndex == at) return;
        chips.SelectedIndex = at;
        chips.ScrollIntoView(chips.SelectedItem);
    }

    // Tiles rise into place one after another when the grid opens.
    void RaiseTiles()
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        tiles.UpdateLayout();
        for (int i = 0; i < tiles.Items.Count; i++)
        {
            var tile = (FrameworkElement)tiles.ItemContainerGenerator.ContainerFromItem(tiles.Items[i]);
            if (tile == null || Droplet.PlaceIn(tiles, tile).Y > tiles.ActualHeight) return; // the rest is out of view
            var start = TimeSpan.FromMilliseconds(4 * Math.Min(i, 24) / settings.Speed);
            var end = start + TimeSpan.FromMilliseconds(240 / settings.Speed);
            double bounce = 0.4 * (1 - settings.Damping) / 0.51; // as designed at the standard smoothness
            var shift = new TranslateTransform();
            var size = new ScaleTransform();
            tile.RenderTransformOrigin = new Point(0.5, 0.5);
            tile.RenderTransform = new TransformGroup { Children = { size, shift } };
            shift.BeginAnimation(TranslateTransform.YProperty, Rise(14, 0, start, end, new BackEase { Amplitude = bounce }));
            size.BeginAnimation(ScaleTransform.ScaleXProperty, Rise(0.9, 1, start, end, new BackEase { Amplitude = bounce }));
            size.BeginAnimation(ScaleTransform.ScaleYProperty, Rise(0.9, 1, start, end, new BackEase { Amplitude = bounce }));
        }
    }

    static AnimationTimeline Rise(double from, double to, TimeSpan start, TimeSpan end, EasingFunctionBase ease)
    {
        var steps = new DoubleAnimationUsingKeyFrames();
        steps.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        steps.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(start)));
        steps.KeyFrames.Add(new EasingDoubleKeyFrame(to, KeyTime.FromTimeSpan(end), ease));
        return steps;
    }

    // Reading the apps takes about a second, so it happens in the background and the list catches up.
    public void Reload()
    {
        if (loading) return;
        loading = true;
        stale = false;
        var favorites = history.Favorites(DateTime.UtcNow);
        var thread = new Thread(() =>
        {
            List<AppEntry> fresh = null;
            string error = null;
            try { fresh = Apps.Load(); } catch (Exception e) { error = e.Message; }
            if (fresh != null)
                foreach (var app in fresh)
                    if (icons.ContainsKey(app.Id)) app.SetIcon(icons[app.Id]);
            Dispatcher.BeginInvoke(new Action(() => UseApps(fresh, error)));
            var missing = new Queue<AppEntry>((fresh ?? new List<AppEntry>()).Where(a => !icons.ContainsKey(a.Id))
                .OrderByDescending(a => favorites.IndexOf(a.Id)).ThenBy(a => a.Hidden || a.Shortcut)); // the most used first, then the rest of the grid
            bool any = missing.Count > 0;
            var helpers = Enumerable.Range(0, any ? 4 : 0).Select(n => new Thread(() => LoadIcons(missing)) { IsBackground = true }).ToList();
            foreach (var helper in helpers) { helper.SetApartmentState(ApartmentState.STA); helper.Start(); }
            foreach (var helper in helpers) helper.Join();
            Dispatcher.BeginInvoke(new Action(() => { loading = false; if (any) WarmUp(); }));
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
    }

    void LoadIcons(Queue<AppEntry> missing)
    {
        while (true)
        {
            AppEntry app;
            lock (missing) { if (missing.Count == 0) return; app = missing.Dequeue(); }
            var icon = Icons.Load(app.Target);
            lock (icons) icons[app.Id] = icon;
            Dispatcher.BeginInvoke(new Action(() => app.SetIcon(icon)));
        }
    }

    void UseApps(List<AppEntry> fresh, string error)
    {
        message = error == null ? null : "Could not read the app list: " + error + " ";
        // Usually nothing changed; leaving the list alone keeps the opening smooth.
        if (fresh == null || fresh.Select(a => a.Id + a.Name).SequenceEqual(apps.Select(a => a.Id + a.Name))) { ShowStatus(); return; }
        bool firstTime = apps.Count == 0;
        apps = fresh;
        FillGrid();
        if (firstTime) RaiseTiles();
        WarmUp();
    }

    bool showHidden;
    public bool ShowHidden { get { return showHidden; } set { showHidden = value; FillGrid(); } }

    void FillGrid()
    {
        StopDrag();
        Land();
        var keep = list.SelectedItem as AppEntry;
        var view = new ListCollectionView(Apps.Home(apps, showHidden, order, pins.Ids));
        view.GroupDescriptions.Add(new PropertyGroupDescription("Group"));
        tiles.ItemsSource = view;
        chips.ItemsSource = groups = view.Groups.Cast<CollectionViewGroup>().ToList();
        chips.SelectedIndex = 0;
        Refilter(keep);
    }

    void Refilter(AppEntry keep)
    {
        StopDrag();
        bool typing = search.Text.Trim() != "";
        if (typing) CancelSettings();
        var found = typing ? Apps.Search(apps, search.Text, history) : new List<AppEntry>();
        var shown = found.Where(a => showHidden || !a.Hidden).ToList();
        hiddenMatches = found.Count - shown.Count;
        rows.ItemsSource = shown;
        list = typing ? rows : tiles;
        // Hidden, not collapsed: the grid stays laid out, so clearing the text brings it back at once.
        rowArea.Visibility = typing ? Visibility.Visible : Visibility.Hidden;
        home.Visibility = typing ? Visibility.Hidden : Visibility.Visible;
        pinned = -1;
        Select(keep == null ? 0 : Math.Max(0, list.Items.Cast<AppEntry>().ToList().FindIndex(a => a.Id == keep.Id && a.Name == keep.Name && a.Group == keep.Group)));
        hint.Visibility = search.Text == "" ? Visibility.Visible : Visibility.Hidden;
        resizing = false;
        UseHeight();
        ShowStatus();
        StartMoving();
    }

    int Counted() { return list.Items.Cast<AppEntry>().Count(a => !a.Extra); }

    void ShowStatus()
    {
        ask.Visibility = unsaved ? Visibility.Visible : Visibility.Hidden;
        version.Visibility = unsaved ? Visibility.Hidden : Visibility.Visible; // the buttons take its place
        if (unsaved) { status.Text = "Save the new order?"; return; }
        if (message == null && list == tiles)
        {
            status.Text = "Loaded " + Counted() + (Counted() == 1 ? " app" : " apps") +
                (took == 0 ? "" : " in " + took.ToString("0.00000", CultureInfo.InvariantCulture) + "s, ESC to close.");
            return;
        }
        status.Text = message ?? (list.Items.Count == 0 ? "No app matches" : Counted() + (Counted() == 1 ? " app" : " apps")) +
            (hiddenMatches > 0 ? ", " + hiddenMatches + " hidden. " : ". ") +
            "cupid-picker is running: " + shownBy + " shows it, right-click for more, Esc hides.";
    }

    void Select(int index)
    {
        if (list.Items.Count == 0) return;
        list.SelectedIndex = Math.Max(0, Math.Min(list.Items.Count - 1, index));
        pinned = -1;
        if (list == rows) { rows.ScrollIntoView(rows.SelectedItem); rows.UpdateLayout(); }
        var tile = list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem) as FrameworkElement;
        double above = FadeTop + (list == tiles ? 40 : 0); // 40: the heading above it
        if (tile == null) list.ScrollIntoView(list.SelectedItem);
        else tile.BringIntoView(new Rect(0, -above, tile.ActualWidth, above + tile.ActualHeight + FadeBottom)); // clear of the blurred edges
        StartMoving();
    }

    void Step(int columns, int lines)
    {
        Select(list == rows ? rows.SelectedIndex + lines
            : lines == 0 ? tiles.SelectedIndex + columns : TileGrid.Step(groups.Select(g => g.ItemCount), Columns, tiles.SelectedIndex, lines));
    }

    static ListBoxItem RowUnder(object source)
    {
        var at = source as DependencyObject;
        while (at is Visual && !(at is ListBoxItem)) at = VisualTreeHelper.GetParent(at);
        return at as ListBoxItem;
    }

    void OnListMouseMove(object sender, MouseEventArgs e)
    {
        // Windows also reports a move when rows slide under a still mouse; only a real one may change the choice.
        var at = e.GetPosition(this);
        bool moved = at != lastMouse && !dragging;
        lastMouse = at;
        var row = RowUnder(e.OriginalSource);
        if (!moved || row == null || row.IsSelected) return;
        row.IsSelected = true;
        StartMoving();
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        if (dragging) { if (e.Key == Key.Escape) StopDrag(); }
        else if (setting)
        {
            if (e.Key == Key.Escape) CancelSettings();
            else if (e.Key == Key.Enter && !(Keyboard.FocusedElement is Button)) ApplySettings();
            else return; // Tab and the arrows work the sliders
        }
        else if (e.Key == Key.Escape) HidePicker();
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) SaveOrder();
        else if (e.Key == Key.F11) Resize();
        else if (e.Key == Key.P && Keyboard.Modifiers == ModifierKeys.Control) TogglePin(list.SelectedItem as AppEntry);
        else if (e.Key == Key.Apps || e.Key == Key.System && e.SystemKey == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift) ShowMenu();
        else if (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control) ShowSettings();
        else if (e.Key == Key.Enter) OpenSelected();
        else if (e.Key == Key.Down) Step(0, 1);
        else if (e.Key == Key.Up) Step(0, -1);
        else if (e.Key == Key.Right && list == tiles) Step(1, 0);
        else if (e.Key == Key.Left && list == tiles) Step(-1, 0);
        else return;
        e.Handled = true;
    }

    void OpenSelected()
    {
        var app = list.SelectedItem as AppEntry;
        if (app == null || !open) return;
        try
        {
            Apps.Open(app);
            HidePicker();
            history.Add(app.Id, DateTime.UtcNow);
        }
        catch (Exception e)
        {
            status.Text = "Could not open " + app.Label + ": " + e.Message;
        }
    }
}

// The entry in this Windows account's own startup list, the one Task Manager and Settings show.
static class StartWithWindows
{
    public const string Quietly = "--startup";
    const string Name = "cupid-picker";
    const string Run = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run";
    const string Switches = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    static string Command { get { return "\"" + Assembly.GetExecutingAssembly().Location + "\" " + Quietly; } }

    public static bool Enabled
    {
        get
        {
            // Task Manager and Settings keep their own switch beside the entry; an odd first byte means off.
            var off = Registry.GetValue(Switches, Name, null) as byte[];
            return Command.Equals(Registry.GetValue(Run, Name, null) as string, StringComparison.OrdinalIgnoreCase)
                && (off == null || off.Length == 0 || off[0] % 2 == 0);
        }
        set
        {
            if (value) Registry.SetValue(Run, Name, Command);
            else Forget(Run, Name);
            Forget(Switches, Name);
        }
    }

    // Up to 1.0.1 the program was called cupid-evo. Its entry for this folder becomes ours, so only one copy starts.
    public static void TakeOver()
    {
        const string old = "cupid-evo";
        string command = "\"" + System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, old + ".exe") + "\" " + Quietly;
        try
        {
            if (!command.Equals(Registry.GetValue(Run, old, null) as string, StringComparison.OrdinalIgnoreCase)) return;
            var off = Registry.GetValue(Switches, old, null) as byte[];
            if (off == null || off.Length == 0 || off[0] % 2 == 0) Enabled = true;
            Forget(Run, old);
            Forget(Switches, old);
        }
        catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException || e is System.Security.SecurityException)) throw; }
    }

    static void Forget(string key, string name)
    {
        using (var open = Registry.CurrentUser.OpenSubKey(key.Substring(key.IndexOf('\\') + 1), true))
            if (open != null) open.DeleteValue(name, false);
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--test")) return Apps.SelfTest() ? 0 : 1;

        bool quiet = args.Contains(StartWithWindows.Quietly);
        bool first;
        using (var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\cupid-picker-show", out first))
        {
            if (!first)
            {
                if (quiet) return 0;
                // Already running: ask that copy to show its list.
                AllowSetForegroundWindow(-1);
                showSignal.Set();
                return 0;
            }

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            // --data <folder> keeps the launches, settings and order elsewhere, for testing.
            int other = Array.IndexOf(args, "--data") + 1;
            bool elsewhere = other > 0 && other < args.Length;
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string data = elsewhere ? args[other] : Store.Folder(System.IO.Path.Combine(local, "cupid-picker"), System.IO.Path.Combine(local, "cupid-evo"));
            var picker = new Picker(new History(System.IO.Path.Combine(data, "launches.txt")), System.IO.Path.Combine(data, "settings.txt"),
                System.IO.Path.Combine(data, "order.txt"), System.IO.Path.Combine(data, "pins.txt"));
            if (!picker.TakeShortcut())
            {
                MessageBox.Show("Ctrl+Alt+P is already used by another program, so cupid-picker can't start.", "cupid-picker");
                return 1;
            }

            if (!elsewhere) StartWithWindows.TakeOver();
            ShellMenu.FollowTheme(); // the tray menu too
            using (var tray = new Forms.NotifyIcon())
            {
                tray.Icon = System.Drawing.SystemIcons.Application;
                tray.Text = "cupid-picker is running";
                var windowsKey = picker.TakeWindowsKey();
                var useKey = new Forms.MenuItem("Use the Windows key") { Checked = windowsKey != null, Enabled = windowsKey != null };
                useKey.Click += delegate { windowsKey.Enabled = useKey.Checked = !useKey.Checked; };
                var showHidden = new Forms.MenuItem("Show hidden entries (uninstallers, manuals, links)");
                showHidden.Click += delegate { picker.ShowHidden = showHidden.Checked = !showHidden.Checked; };
                var startUp = new Forms.MenuItem("Start with Windows");
                startUp.Click += delegate
                {
                    try { StartWithWindows.Enabled = !startUp.Checked; }
                    catch (Exception e) { MessageBox.Show("Could not change it: " + e.Message, "cupid-picker"); }
                };
                tray.ContextMenu = new Forms.ContextMenu(new[]
                {
                    new Forms.MenuItem("Show apps", delegate { picker.ShowPicker(); }),
                    new Forms.MenuItem("Settings...", delegate { picker.ShowSettings(); }),
                    useKey,
                    showHidden,
                    startUp,
                    new Forms.MenuItem("Quit", delegate { app.Shutdown(); })
                });
                tray.ContextMenu.Popup += delegate { startUp.Checked = StartWithWindows.Enabled; };
                tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) picker.ShowPicker(); };
                tray.Visible = true;

                ThreadPool.RegisterWaitForSingleObject(showSignal,
                    delegate { app.Dispatcher.BeginInvoke(new Action(picker.ShowPicker)); }, null, -1, false);
                // Started by Windows: stay out of the way, but have the apps ready for the first press.
                app.Dispatcher.BeginInvoke(quiet ? new Action(picker.Reload) : picker.ShowPicker);
                app.Run();
                tray.Visible = false;
            }
            picker.ReleaseShortcuts();
            return 0;
        }
    }
}
