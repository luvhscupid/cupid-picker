// cupid-evo: a tap on the Windows key (or Ctrl+Alt+P) shows a list of every installed app. Type to narrow it, Enter opens, Esc hides.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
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

class AppEntry : INotifyPropertyChanged
{
    public string Name, Id, Target; // Target is what Windows opens
    public bool Shortcut;            // found by Everything; shown only while typing
    public string Label { get; set; }
    public ImageSource Icon { get; private set; }
    public event PropertyChangedEventHandler PropertyChanged;
    public override string ToString() { return Label; }

    public void SetIcon(ImageSource icon)
    {
        Icon = icon;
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
        const int iconOnly = 4;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            IShellItemImageFactory item;
            SHCreateItemFromParsingName(target, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out item);
            if (item.GetImage(new IconSize { Width = 64, Height = 64 }, iconOnly, out bitmap) != 0) return null;
            return ToImage(bitmap);
        }
        catch (Exception e)
        {
            if (e is COMException || e is IOException || e is ArgumentException || e is UnauthorizedAccessException) return null;
            throw;
        }
        finally { if (bitmap != IntPtr.Zero) DeleteObject(bitmap); }
    }

    public static ImageSource ToImage(IntPtr bitmap)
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
    public static readonly DependencyProperty PanelProperty = Constant("Panel", 0);
    public static readonly DependencyProperty TintProperty = Constant("Tint", 1);
    public static readonly DependencyProperty SizeProperty = Constant("Size", 2);

    static DependencyProperty Constant(string name, int register)
    {
        return DependencyProperty.Register(name, typeof(Point4D), typeof(GlassEffect),
            new UIPropertyMetadata(new Point4D(), PixelShaderConstantCallback(register)));
    }

    public GlassEffect(Size window)
    {
        PixelShader = new PixelShader();
        PixelShader.SetStreamSource(new MemoryStream(Compile()));
        SetValue(SizeProperty, new Point4D(window.Width, window.Height, 0, 0));
        foreach (var property in new[] { BehindProperty, PanelProperty, TintProperty, SizeProperty }) UpdateShaderValue(property);
    }

    static byte[] Compile()
    {
        byte[] source;
        using (var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("glass.hlsl")))
            source = System.Text.Encoding.ASCII.GetBytes(reader.ReadToEnd());
        IBlob code, errors;
        int result = D3DCompile(source, (IntPtr)source.Length, "glass.hlsl", IntPtr.Zero, IntPtr.Zero, "main", "ps_3_0", 0, 0, out code, out errors);
        if (result < 0)
            throw new InvalidOperationException(errors == null ? "Shader error " + result : Marshal.PtrToStringAnsi(errors.GetBufferPointer()));
        var bytes = new byte[(int)code.GetBufferSize()];
        Marshal.Copy(code.GetBufferPointer(), bytes, 0, bytes.Length);
        return bytes;
    }
}

static class Apps
{
    // The same Windows folder Get-StartApps reads: Start menu apps and Store apps together.
    public static List<AppEntry> Load()
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
        var found = new List<AppEntry>();
        foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items())
            found.Add(new AppEntry { Name = (string)item.Name, Id = (string)item.Path, Target = "shell:AppsFolder\\" + item.Path });

        var apps = found.GroupBy(a => a.Name + "\t" + a.Id).Select(g => g.First())
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var sameName in apps.GroupBy(a => a.Name))
            foreach (var app in sameName)
                app.Label = sameName.Count() > 1 ? app.Name + "  (" + app.Id + ")" : app.Name;
        apps.AddRange(FindShortcuts(apps));
        return apps;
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
            if (known.Contains(name) || name.StartsWith("uninstall", StringComparison.OrdinalIgnoreCase) || !known.Add(label)) continue;
            shortcuts.Add(new AppEntry { Name = name, Id = path, Target = path, Label = label, Shortcut = true });
        }
        return shortcuts;
    }

    public static void Open(AppEntry app)
    {
        using (Process.Start(new ProcessStartInfo(app.Target) { UseShellExecute = true })) { }
    }

    public static List<AppEntry> Search(IEnumerable<AppEntry> apps, string text)
    {
        text = text.Trim();
        if (text == "") return apps.Where(a => !a.Shortcut).ToList();
        // OrderBy keeps the alphabetical order inside each rank.
        return apps.Select(a => new { App = a, Rank = Rank(a.Name, text) })
            .Where(x => x.Rank < NoMatch).OrderBy(x => x.Rank).ThenBy(x => x.App.Shortcut).Select(x => x.App).ToList();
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
        var both = new[] { new AppEntry { Name = "Game", Shortcut = true }, new AppEntry { Name = "Games" }, new AppEntry { Name = "Gamma" } };
        return Search(both, "").Count == 2 && string.Join("|", Search(both, "ga").Select(a => a.Name)) == "Games|Gamma|Game";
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
            .Select(n => new AppEntry { Name = n }).ToList();
        Func<string, string> find = t => string.Join("|", Search(apps, t).Select(a => a.Name));
        return find("") == string.Join("|", apps.Select(a => a.Name))
            && find("c") == "Calculator|Archive Chrome|Google Chrome|Visual Studio Code|Synchro"
            && find("chro") == "Archive Chrome|Google Chrome|Synchro"
            && find("google chrome") == "Google Chrome"
            && find("code vis") == "Visual Studio Code"
            && find("vsc") == "Visual Studio Code"
            && find("zzz") == ""
            && ShortcutsOnlyWhenTyping() && LoneTaps() && SpringSettles();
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
            bool modifier = IsDown(0x10) || IsDown(0x11) || IsDown(0x12); // Shift, Ctrl, Alt
            if (taps.Key(info.Key, (info.Flags & released) == 0, info.Time, modifier) && Enabled && !IsHungAppWindow(window))
            {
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

class Picker : Window
{
    const string Shortcut = "Ctrl+Alt+P";
    const int HotkeyId = 1, WindowsKeyId = 2, WmHotkey = 0x0312;
    const uint CtrlAltNoRepeat = 0x4003, WinNoRepeat = 0x4008, KeyP = 0x50;

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("dwmapi.dll")] static extern int DwmFlush();

    // Sizes from the original design. The see-through margin leaves room for the bounce and the shadow.
    const double PanelWidth = 620, FullHeight = 560, BarHeight = 60, RowHeight = 56, ListEdge = 4, StatusHeight = 32;
    const double MarginSide = 60, MarginTop = 30, MarginBottom = 100;
    const double PourDelay = 0.17;

    readonly TextBox search;
    readonly ListBox list;
    readonly TextBlock status, hint;
    readonly Border droplet;
    readonly Canvas track;
    readonly FrameworkElement content;
    readonly Rectangle glass = new Rectangle();
    readonly RectangleGeometry shape = new RectangleGeometry();
    readonly GlassEffect effect;
    readonly IntPtr handle;
    readonly Dictionary<string, ImageSource> icons = new Dictionary<string, ImageSource>(); // used by the loading thread only

    List<AppEntry> apps = new List<AppEntry>();
    string message = "Loading apps... ", shownBy = Shortcut;
    bool loading, open, typed, moving;
    double height = FullHeight, sinceOpen;
    TimeSpan lastFrame;
    Point lastMouse;
    Spring left, top, right, bottom, dropTop, dropBottom;

    public Picker()
    {
        Title = "cupid-evo";
        Width = PanelWidth + 2 * MarginSide;
        Height = FullHeight + MarginTop + MarginBottom;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;

        using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("picker.xaml"))
            content = (FrameworkElement)XamlReader.Load(xaml);
        search = (TextBox)content.FindName("Search");
        list = (ListBox)content.FindName("List");
        status = (TextBlock)content.FindName("Status");
        hint = (TextBlock)content.FindName("Hint");
        droplet = (Border)content.FindName("Droplet");
        track = (Canvas)content.FindName("Track");
        content.Width = PanelWidth;
        Canvas.SetLeft(content, MarginSide);
        Canvas.SetTop(content, MarginTop);

        glass.Width = Width;
        glass.Height = Height;
        if (RenderCapability.IsPixelShaderVersionSupported(3, 0)) effect = new GlassEffect(new Size(Width, Height));
        var clipped = new Canvas { Clip = shape };
        clipped.Children.Add(content);
        var root = new Grid();
        root.Children.Add(glass);
        root.Children.Add(clipped);
        Content = root;

        // Windows' word suggestions would cover the box and swallow the first Esc.
        // shortcut: this also turns off Chinese, Japanese and Korean typing here, revisit if app names need it.
        InputMethod.SetIsInputMethodEnabled(search, false);
        search.TextChanged += delegate { typed = true; Refilter(null); };
        list.PreviewMouseMove += OnListMouseMove;
        list.PreviewMouseLeftButtonUp += (s, e) => { if (RowUnder(e.OriginalSource) != null) OpenSelected(); };
        list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(delegate { StartMoving(); }));
        PreviewKeyDown += OnKey;
        // The glass holds a still picture, so it closes when the user moves on to another window.
        Deactivated += delegate { if (GetForegroundWindow() != handle) HidePicker(); };
        Closing += (s, e) => { e.Cancel = true; HidePicker(); };

        handle = new WindowInteropHelper(this).EnsureHandle();
        HwndSource.FromHwnd(handle).AddHook(OnMessage);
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
            if (open && GetForegroundWindow() == handle) HidePicker(); else ShowPicker();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void ShowPicker()
    {
        if (open && GetForegroundWindow() != handle)
        {
            // Open but left behind other windows: start over, so the glass gets a new picture.
            open = false;
            Hide();
            DwmFlush(); // waits until the window is really off the screen
        }
        search.Clear();
        typed = false;
        Refilter(null);
        if (!open)
        {
            open = true;
            sinceOpen = 0;
            // Still closing: turn around with the picture already held, so the glass never photographs itself.
            if (!IsVisible)
            {
                PrepareLook();
                AimAtBar();
                left.Jump(); top.Jump(); right.Jump(); bottom.Jump();
                Draw();
            }
            StartMoving();
        }
        Show();
        Topmost = true; // brings it above other windows without pinning it there
        Topmost = false;
        Activate();
        search.Focus();
        RaiseRows();
        Reload();
    }

    void HidePicker()
    {
        if (!open) return;
        open = false;
        StartMoving();
    }

    // Puts the window on the screen with the mouse, then picks colours and photographs what is behind.
    void PrepareLook()
    {
        var toUnits = HwndSource.FromHwnd(handle).CompositionTarget.TransformFromDevice;
        var area = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
        Left = (area.Left + area.Width / 2.0) * toUnits.M11 - Width / 2;
        Top = (area.Top + area.Height / 2.0) * toUnits.M22 - FullHeight / 2 - MarginTop;

        bool contrast = SystemParameters.HighContrast;
        bool light = WindowsSetting("AppsUseLightTheme");
        Color tint = light ? Color.FromRgb(247, 251, 255) : Color.FromRgb(13, 23, 33);
        content.Resources["Text"] = contrast ? SystemColors.WindowTextBrush
            : new SolidColorBrush(light ? Color.FromRgb(13, 29, 38) : Colors.White);
        content.Resources["Drop"] = new SolidColorBrush(Color.FromArgb((byte)(light ? 120 : 30), 255, 255, 255));
        content.Resources["DropRim"] = contrast ? SystemColors.HighlightBrush
            : new SolidColorBrush(light ? Color.FromArgb(60, 13, 29, 38) : Color.FromArgb(70, 255, 255, 255));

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
        left.Target = MarginSide + PanelWidth / 2 - 40;
        right.Target = MarginSide + PanelWidth / 2 + 40;
        top.Target = bottom.Target = MarginTop + BarHeight / 2;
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
        sinceOpen += seconds;

        // Opening: a small bar widens to the search bar, then the rest pours down.
        if (open)
        {
            left.Target = MarginSide;
            right.Target = MarginSide + PanelWidth;
            top.Target = MarginTop;
            bottom.Target = MarginTop + (sinceOpen < PourDelay ? BarHeight : height);
        }
        else AimAtBar();

        double speed = open ? 26.4 : 33, damping = open ? 0.49 : 0.9;
        left.Step(seconds, speed, damping);
        right.Step(seconds, speed, damping);
        top.Step(seconds, speed, damping);
        bottom.Step(seconds, speed, typed ? 0.9 : damping); // no bounce while typing, so no row is cut off
        if (!SystemParameters.ClientAreaAnimation)
        {
            sinceOpen = PourDelay;
            if (open) bottom.Target = MarginTop + height;
            left.Jump(); right.Jump(); top.Jump(); bottom.Jump();
        }
        bool dropletRests = MoveDroplet(seconds);
        Draw();

        if (!open && bottom.Value - top.Value < 3)
        {
            StopMoving();
            Hide();
            if (effect != null) effect.ClearValue(GlassEffect.BehindProperty); // don't keep a picture of the screen
        }
        else if (open && sinceOpen >= PourDelay && left.Resting && right.Resting && top.Resting && bottom.Resting && dropletRests)
            StopMoving();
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

    // The highlight's front edge is quicker than its back edge, so it stretches like a drop.
    bool MoveDroplet(double seconds)
    {
        var row = list.SelectedItem == null ? null : (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem);
        if (row == null || !row.IsVisible) { droplet.Visibility = Visibility.Hidden; return true; }
        double at = ((UIElement)VisualTreeHelper.GetChild(row, 0)).TranslatePoint(new Point(), track).Y;
        bool fresh = droplet.Visibility != Visibility.Visible;
        dropTop.Target = at;
        dropBottom.Target = at + RowHeight;
        if (fresh || !SystemParameters.ClientAreaAnimation) { dropTop.Jump(); dropBottom.Jump(); }
        droplet.Visibility = Visibility.Visible;

        bool down = dropTop.Target > dropTop.Value;
        double front = 26.4 * Math.Sqrt(1.7), back = 26.4 * Math.Sqrt(0.6);
        dropTop.Step(seconds, down ? back : front, 0.8);
        dropBottom.Step(seconds, down ? front : back, 0.8);
        Canvas.SetTop(droplet, dropTop.Value);
        droplet.Height = Math.Max(8, dropBottom.Value - dropTop.Value);
        return dropTop.Resting && dropBottom.Resting;
    }

    // Rows rise into place one after another when the list opens.
    void RaiseRows()
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        list.UpdateLayout();
        for (int i = 0; i < 10; i++)
        {
            var row = list.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement;
            if (row == null) return;
            var start = TimeSpan.FromMilliseconds(60 + 14 * i);
            var end = start + TimeSpan.FromMilliseconds(420);
            var shift = new TranslateTransform();
            row.RenderTransform = shift;
            shift.BeginAnimation(TranslateTransform.YProperty, Rise(14, 0, start, end, new BackEase { Amplitude = 0.4 }));
            row.BeginAnimation(OpacityProperty, Rise(0, 1, start, end, new CubicEase()));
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

    // Reading the apps takes about a second, so the window shows first and the list catches up.
    public void Reload()
    {
        if (loading) return;
        loading = true;
        var thread = new Thread(() =>
        {
            List<AppEntry> fresh = null;
            string error = null;
            try { fresh = Apps.Load(); } catch (Exception e) { error = e.Message; }
            if (fresh != null)
                foreach (var app in fresh)
                    if (icons.ContainsKey(app.Id)) app.SetIcon(icons[app.Id]);
            Dispatcher.BeginInvoke(new Action(() => UseApps(fresh, error)));
            if (fresh != null)
                foreach (var app in fresh)
                    if (!icons.ContainsKey(app.Id))
                    {
                        var icon = icons[app.Id] = Icons.Load(app.Target);
                        var ready = app;
                        Dispatcher.BeginInvoke(new Action(() => ready.SetIcon(icon)));
                    }
            Dispatcher.BeginInvoke(new Action(() => loading = false));
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
    }

    void UseApps(List<AppEntry> fresh, string error)
    {
        message = error == null ? null : "Could not read the app list: " + error + " ";
        // Usually nothing changed; leaving the list alone keeps the opening smooth.
        if (fresh == null || fresh.Select(a => a.Id + a.Name).SequenceEqual(apps.Select(a => a.Id + a.Name))) { ShowStatus(); return; }
        bool firstTime = apps.Count == 0;
        apps = fresh;
        Refilter(list.SelectedItem as AppEntry);
        if (firstTime) RaiseRows();
    }

    void Refilter(AppEntry keep)
    {
        var shown = Apps.Search(apps, search.Text);
        list.ItemsSource = shown;
        int index = keep == null ? 0 : Math.Max(0, shown.FindIndex(a => a.Id == keep.Id && a.Name == keep.Name));
        Select(index);
        hint.Visibility = search.Text == "" ? Visibility.Visible : Visibility.Hidden;
        height = search.Text == "" ? FullHeight : Math.Min(FullHeight, BarHeight + RowHeight * shown.Count + ListEdge + StatusHeight);
        content.Height = height;
        ShowStatus();
        StartMoving();
    }

    void ShowStatus()
    {
        status.Text = message ?? (list.Items.Count == 0 ? "No app matches. " : list.Items.Count + (list.Items.Count == 1 ? " app. " : " apps. ")) +
            "cupid-evo is running: " + shownBy + " shows it, Enter opens, Esc hides.";
    }

    void Select(int index)
    {
        if (list.Items.Count == 0) return;
        list.SelectedIndex = Math.Max(0, Math.Min(list.Items.Count - 1, index));
        list.ScrollIntoView(list.SelectedItem);
        StartMoving();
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
        bool moved = at != lastMouse;
        lastMouse = at;
        var row = RowUnder(e.OriginalSource);
        if (!moved || row == null || row.IsSelected) return;
        row.IsSelected = true;
        StartMoving();
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) HidePicker();
        else if (e.Key == Key.Enter) OpenSelected();
        else if (e.Key == Key.Down) Select(list.SelectedIndex + 1);
        else if (e.Key == Key.Up) Select(list.SelectedIndex - 1);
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
    const string Name = "cupid-evo";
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
            else Forget(Run);
            Forget(Switches);
        }
    }

    static void Forget(string key)
    {
        using (var open = Registry.CurrentUser.OpenSubKey(key.Substring(key.IndexOf('\\') + 1), true))
            if (open != null) open.DeleteValue(Name, false);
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
        using (var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\cupid-evo-show", out first))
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
            var picker = new Picker();
            if (!picker.TakeShortcut())
            {
                MessageBox.Show("Ctrl+Alt+P is already used by another program, so cupid-evo can't start.", "cupid-evo");
                return 1;
            }

            using (var tray = new Forms.NotifyIcon())
            {
                tray.Icon = System.Drawing.SystemIcons.Application;
                tray.Text = "cupid-evo is running";
                var windowsKey = picker.TakeWindowsKey();
                var useKey = new Forms.MenuItem("Use the Windows key") { Checked = windowsKey != null, Enabled = windowsKey != null };
                useKey.Click += delegate { windowsKey.Enabled = useKey.Checked = !useKey.Checked; };
                var startUp = new Forms.MenuItem("Start with Windows");
                startUp.Click += delegate
                {
                    try { StartWithWindows.Enabled = !startUp.Checked; }
                    catch (Exception e) { MessageBox.Show("Could not change it: " + e.Message, "cupid-evo"); }
                };
                tray.ContextMenu = new Forms.ContextMenu(new[]
                {
                    new Forms.MenuItem("Show apps", delegate { picker.ShowPicker(); }),
                    useKey,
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
