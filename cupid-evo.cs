// cupid-evo: Ctrl+Alt+P shows a list of every installed app. Type to narrow it, Enter opens, Esc hides.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

class AppEntry
{
    public string Name, Id, Label;
    public override string ToString() { return Label; }
}

static class Apps
{
    // The same Windows folder Get-StartApps reads: Start menu apps and Store apps together.
    public static List<AppEntry> Load()
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
        var found = new List<AppEntry>();
        foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items())
            found.Add(new AppEntry { Name = (string)item.Name, Id = (string)item.Path });

        var apps = found.GroupBy(a => a.Name + "\t" + a.Id).Select(g => g.First())
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var sameName in apps.GroupBy(a => a.Name))
            foreach (var app in sameName)
                app.Label = sameName.Count() > 1 ? app.Name + "  (" + app.Id + ")" : app.Name;
        return apps;
    }

    public static void Open(AppEntry app)
    {
        using (Process.Start(new ProcessStartInfo("shell:AppsFolder\\" + app.Id) { UseShellExecute = true })) { }
    }

    public static List<AppEntry> Search(IEnumerable<AppEntry> apps, string text)
    {
        text = text.Trim();
        if (text == "") return apps.ToList();
        // OrderBy keeps the alphabetical order inside each rank.
        return apps.Select(a => new { App = a, Rank = Rank(a.Name, text) })
            .Where(x => x.Rank < NoMatch).OrderBy(x => x.Rank).Select(x => x.App).ToList();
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
            && find("zzz") == "";
    }
}

class Picker : Window
{
    const string Shortcut = "Ctrl+Alt+P";
    const int HotkeyId = 1, WmHotkey = 0x0312;
    const uint CtrlAltNoRepeat = 0x4003, KeyP = 0x50;

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    readonly TextBox search = new TextBox { FontSize = 20, Padding = new Thickness(10), BorderThickness = new Thickness(0) };
    readonly ListBox list = new ListBox { FontSize = 15, BorderThickness = new Thickness(0) };
    readonly TextBlock status = new TextBlock { Margin = new Thickness(12, 8, 12, 8), TextWrapping = TextWrapping.Wrap };
    readonly IntPtr handle;
    List<AppEntry> apps = new List<AppEntry>();
    string message = "Loading apps...";
    bool loading;

    public Picker()
    {
        Title = "cupid-evo";
        Width = 560;
        Height = 560;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        BorderThickness = new Thickness(1);
        BorderBrush = Brushes.Gray;

        System.Windows.Automation.AutomationProperties.SetName(search, "Search apps");
        System.Windows.Automation.AutomationProperties.SetName(list, "Apps");
        // The keyboard stays in the search box; the stock row style fades the selected row when the list has no focus.
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.PaddingProperty, new Thickness(12, 5, 12, 5));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Control.BackgroundProperty, SystemColors.HighlightBrush));
        selected.Setters.Add(new Setter(Control.ForegroundProperty, SystemColors.HighlightTextBrush));
        var row = new Style(typeof(ListBoxItem));
        row.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent)); // keeps the whole row clickable
        row.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(ListBoxItem)) { VisualTree = border }));
        row.Triggers.Add(selected);
        list.ItemContainerStyle = row;
        var layout = new DockPanel();
        DockPanel.SetDock(search, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        layout.Children.Add(search);
        layout.Children.Add(status);
        layout.Children.Add(list);
        Content = layout;

        search.TextChanged += delegate { Refilter(null); };
        list.MouseDoubleClick += delegate { OpenSelected(); };
        PreviewKeyDown += OnKey;
        Closing += (s, e) => { e.Cancel = true; Hide(); };

        handle = new WindowInteropHelper(this).EnsureHandle();
        HwndSource.FromHwnd(handle).AddHook(OnMessage);
    }

    public bool TakeShortcut() { return RegisterHotKey(handle, HotkeyId, CtrlAltNoRepeat, KeyP); }
    public void ReleaseShortcut() { UnregisterHotKey(handle, HotkeyId); }

    IntPtr OnMessage(IntPtr window, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            // Not IsActive: it can be true while another program's window is in front, and the press would hide the list.
            if (IsVisible && GetForegroundWindow() == handle) Hide(); else ShowPicker();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void ShowPicker()
    {
        search.Clear();
        Refilter(null);
        Show();
        Topmost = true; // brings it above other windows without pinning it there
        Topmost = false;
        Activate();
        search.Focus();
        Reload();
    }

    // Reading the apps takes about a second, so the window shows first and the list catches up.
    void Reload()
    {
        if (loading) return;
        loading = true;
        var thread = new Thread(() =>
        {
            List<AppEntry> fresh = null;
            string error = null;
            try { fresh = Apps.Load(); } catch (Exception e) { error = e.Message; }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                loading = false;
                if (fresh != null) apps = fresh;
                message = error == null ? null : "Could not read the app list: " + error;
                Refilter(list.SelectedItem as AppEntry);
            }));
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
    }

    void Refilter(AppEntry keep)
    {
        var shown = Apps.Search(apps, search.Text);
        list.ItemsSource = shown;
        int index = keep == null ? 0 : Math.Max(0, shown.FindIndex(a => a.Id == keep.Id && a.Name == keep.Name));
        Select(index);
        status.Text = (message ?? shown.Count + " of " + apps.Count + " apps") +
            "\ncupid-evo is running. " + Shortcut + " shows this list, Enter opens, Esc hides. Quit from the tray icon.";
    }

    void Select(int index)
    {
        if (list.Items.Count == 0) return;
        list.SelectedIndex = Math.Max(0, Math.Min(list.Items.Count - 1, index));
        list.ScrollIntoView(list.SelectedItem);
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Hide();
        else if (e.Key == Key.Enter) OpenSelected();
        else if (e.Key == Key.Down) Select(list.SelectedIndex + 1);
        else if (e.Key == Key.Up) Select(list.SelectedIndex - 1);
        else return;
        e.Handled = true;
    }

    void OpenSelected()
    {
        var app = list.SelectedItem as AppEntry;
        if (app == null) return;
        try
        {
            Apps.Open(app);
            Hide();
        }
        catch (Exception e)
        {
            MessageBox.Show(this, "Could not open " + app.Label + ".\n" + e.Message, "cupid-evo");
        }
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--test")) return Apps.SelfTest() ? 0 : 1;

        bool first;
        using (var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\cupid-evo-show", out first))
        {
            if (!first)
            {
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
                tray.Text = "cupid-evo is running (Ctrl+Alt+P)";
                tray.ContextMenu = new Forms.ContextMenu(new[]
                {
                    new Forms.MenuItem("Show apps", delegate { picker.ShowPicker(); }),
                    new Forms.MenuItem("Quit", delegate { app.Shutdown(); })
                });
                tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) picker.ShowPicker(); };
                tray.Visible = true;

                ThreadPool.RegisterWaitForSingleObject(showSignal,
                    delegate { app.Dispatcher.BeginInvoke(new Action(picker.ShowPicker)); }, null, -1, false);
                app.Dispatcher.BeginInvoke(new Action(picker.ShowPicker));
                app.Run();
                tray.Visible = false;
            }
            picker.ReleaseShortcut();
            return 0;
        }
    }
}
