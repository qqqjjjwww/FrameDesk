// Windows integration test. Compile with src/*.cs except ScreenCapture.cs and use /main:FreshCaptureTests.
// The substitute screen, desktop, clipboard and temporary folder keep the test away from the user's captures.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ScreenStudio;

namespace ScreenStudio
{
    public static class ScreenCapture
    {
        internal static volatile int DesktopColor;
        public static Bitmap Grab(Rectangle region, bool includeCursor)
        {
            var image = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(image)) g.Clear(Color.FromArgb(DesktopColor));
            return image;
        }
    }
}

internal static class FreshCaptureTests
{
    static readonly Color Amber = Color.FromArgb(226, 145, 33), Blue = Color.FromArgb(31, 96, 207);
    const BindingFlags Fields = BindingFlags.NonPublic | BindingFlags.Instance;
    static MainForm app;

    static void Require(bool value, string explanation) { if (!value) throw new Exception(explanation); }

    static Form FindForm(string name)
    {
        return Application.OpenForms.Cast<Form>().FirstOrDefault(f => f.Visible && f.GetType().Name == name);
    }

    static async Task WaitFor(Func<bool> condition, string explanation)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.ElapsedMilliseconds > 12000)
                throw new Exception(explanation + ". Windows: " + String.Join(", ", Application.OpenForms.Cast<Form>()
                    .Select(f => f.GetType().Name + " visible=" + f.Visible + " modal=" + f.Modal + " result=" + f.DialogResult))
                    + ". States: " + String.Join(", ", new[] {"capturing","changingRecording","activeCapture","nextCapture"}
                    .Select(n => n+"="+typeof(MainForm).GetField(n, Fields).GetValue(app))));
            await Task.Delay(30);
        }
    }

    static async Task<Form> NextWindow(string type, Form previous = null)
    {
        Form result = null;
        await WaitFor(delegate {
            result = FindForm(type);
            return result != null && result != previous;
        }, "Missing fresh " + type);
        return result;
    }

    static void Hotkey(Keys key)
    {
        Console.WriteLine("Press " + key + " from " + string.Join(", ", Application.OpenForms.Cast<Form>().Where(f=>f.Visible).Select(f=>f.GetType().Name)));
        Require(PostMessage(app.Handle, 0x0312, (IntPtr)(key == Keys.F1 ? 11 : 12), (IntPtr)((int)key << 16)), "Hotkey dispatch");
    }

    static void Drag(Control target, Point from, Point to)
    {
        foreach (int msg in new[] { 0x201, 0x200, 0x202 })
        {
            Point p = msg == 0x201 ? from : to;
            SendMessage(target.Handle, msg, (IntPtr)(msg == 0x202 ? 0 : 1), (IntPtr)((p.Y << 16) | (p.X & 0xffff)));
        }
    }

    static void SelectRegion(Form picker) { Drag(picker, new Point(70, 75), new Point(267, 206)); }

    static IEnumerable<Control> Children(Control root)
    {
        foreach (Control c in root.Controls)
        {
            yield return c;
            foreach (Control child in Children(c)) yield return child;
        }
    }

    static async Task CopyEditor()
    {
        Form editor = await NextWindow("EditorWindow");
        Children(editor).OfType<Button>().Single(b => b.AccessibleName == "完成并复制").PerformClick();
        await WaitFor(() => FindForm("EditorWindow") == null && Clipboard.ContainsImage(), "Editor did not copy");
    }

    static async Task Cancel(Form form)
    {
        Require(PostMessage(form.Handle, 0x100, (IntPtr)(int)Keys.Escape, (IntPtr)1), "Esc dispatch");
        await WaitFor(() => !form.Visible && app.Visible, "Esc did not end capture");
    }

    static void CheckImage(Color expected)
    {
        var data = Clipboard.GetDataObject();
        Require(data != null && data.GetDataPresent("PNG", false), "Missing PNG");
        using (var stream = (Stream)data.GetData("PNG", false))
        using (var image = new Bitmap(stream))
        {
            for (int y = 0; y < image.Height; y++)
                for (int x = 0; x < image.Width; x++)
                    Require(image.GetPixel(x,y).ToArgb() == expected.ToArgb(), "Obsolete pixels or annotations");
        }
    }

    static async Task Run()
    {
        Clipboard.SetText("independent text");
        ScreenCapture.DesktopColor = Amber.ToArgb();
        Hotkey(Keys.F1);
        Form first = await NextWindow("RegionPicker");
        ScreenCapture.DesktopColor = Blue.ToArgb();
        Hotkey(Keys.F1);
        Form fresh = await NextWindow("RegionPicker", first);
        Require(Clipboard.GetText() == "independent text", "Unrelated text was removed");
        SelectRegion(fresh);
        await CopyEditor();
        CheckImage(Blue);
        Console.WriteLine("PASS F1 replaces the frozen selection with current pixels");

        Hotkey(Keys.F1);
        Form picker = await NextWindow("RegionPicker");
        Require(!Clipboard.ContainsImage(), "Old screenshot survived the new F1");
        await Cancel(picker);
        Require(!Clipboard.ContainsImage(), "Esc restored the previous screenshot");

        using (var foreign = new Bitmap(8, 8))
        using (var marker = new MemoryStream(new byte[] { 1 }))
        {
            using (var g = Graphics.FromImage(foreign)) g.Clear(Color.Gold);
            var other = new DataObject();
            other.SetImage(foreign);
            other.SetData("ExcludeClipboardContentFromMonitorProcessing", false, marker);
            Clipboard.SetDataObject(other, true);
        }
        Hotkey(Keys.F1);
        await Cancel(await NextWindow("RegionPicker"));
        using (var foreign = new Bitmap(Clipboard.GetImage()))
            Require(foreign.GetPixel(2, 2).ToArgb() == Color.Gold.ToArgb(), "Unrelated private image cleared");
        Console.WriteLine("PASS canceled captures remove only FrameDesk screenshots");

        Hotkey(Keys.F1);
        SelectRegion(await NextWindow("RegionPicker"));
        Form oldEditor = await NextWindow("EditorWindow");
        Control canvas = Children(oldEditor).Single(c => c.GetType().Name == "EditorCanvas");
        Drag(canvas, new Point(canvas.Width/2-30, canvas.Height/2-20), new Point(canvas.Width/2+30, canvas.Height/2+20));
        ScreenCapture.DesktopColor = Amber.ToArgb();
        Hotkey(Keys.F1);
        SelectRegion(await NextWindow("RegionPicker"));
        Require(!oldEditor.Visible, "Old editor remained visible");
        await CopyEditor();
        CheckImage(Amber);
        Console.WriteLine("PASS abandoned annotations cannot enter the next screenshot");

        // Set recording preferences in memory to avoid accessing the microphone or writing user preferences.
        typeof(MainForm).GetField("useMicrophone", Fields).SetValue(app, false);
        typeof(MainForm).GetField("videoRegion", Fields).SetValue(app, true);
        typeof(MainForm).GetField("useAttachment", Fields).SetValue(app, true);
        Hotkey(Keys.F2);
        picker = await NextWindow("RegionPicker");
        Require(!Clipboard.ContainsImage(), "Old screenshot survived the new F2");
        await Cancel(picker);
        Require(!Clipboard.ContainsImage(), "Canceling F2 restored an old screenshot");

        Hotkey(Keys.F1);
        SelectRegion(await NextWindow("RegionPicker"));
        await NextWindow("EditorWindow");
        Hotkey(Keys.F2);
        picker = await NextWindow("RegionPicker");
        ScreenCapture.DesktopColor = Blue.ToArgb();
        Hotkey(Keys.F2);
        fresh = await NextWindow("RegionPicker", picker);
        SelectRegion(fresh);
        await WaitFor(() => ((Stopwatch)typeof(MainForm).GetField("elapsed", Fields).GetValue(app)).ElapsedMilliseconds >= 300,
                      "Recording never started");
        Hotkey(Keys.F2);
        await WaitFor(() => Clipboard.ContainsFileDropList(), "Stopped recording did not publish an MP4");
        string movie = Clipboard.GetFileDropList().Cast<string>().Single();
        Require(File.Exists(movie) && new FileInfo(movie).Length > 100, "Missing test recording");
        Console.WriteLine("PASS F2 starts from current pixels and stops normally. Synthetic MP4 " + movie);

        Children(app).OfType<Button>().Single(b => b.Text == "截图").PerformClick();
        Children(app).OfType<Button>().Single(b => b.Text == "滚动截图").PerformClick();
        Hotkey(Keys.F1);
        SelectRegion(await NextWindow("RegionPicker"));
        await NextWindow("ScrollPanel");
        Hotkey(Keys.F1);
        picker = await NextWindow("RegionPicker");
        Require(FindForm("ScrollPanel") == null, "Old scroll session remained active");
        await Cancel(picker);
        Console.WriteLine("PASS a new hotkey discards the previous scroll session");
    }

    [STAThread] static int Main()
    {
        IntPtr station = CreateWindowStation("FrameDeskFresh_" + Guid.NewGuid().ToString("N"), 0, 0xf037f, IntPtr.Zero);
        Require(station != IntPtr.Zero && SetProcessWindowStation(station), "Private clipboard unavailable");
        IntPtr desk = CreateDesktop("FreshTest", IntPtr.Zero, IntPtr.Zero, 0, 0xf01ff, IntPtr.Zero);
        Require(desk != IntPtr.Zero, "Private desktop unavailable");
        string temp = Path.Combine(Path.GetTempPath(), "FrameDeskFreshTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        Environment.SetEnvironmentVariable("TEMP", temp);
        Environment.SetEnvironmentVariable("TMP", temp);
        int result = 1;
        var thread = new Thread(delegate() {
            Require(SetThreadDesktop(desk), "Private desktop switch failed");
            // WinForms rejects ShowDialog on a non-visible window station even when it has a message loop.
            if (!SystemInformation.UserInteractive)
                typeof(SystemInformation).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
                    .Single(f => f.FieldType == typeof(bool) && f.Name.IndexOf("userInteractive", StringComparison.OrdinalIgnoreCase) >= 0)
                    .SetValue(null, true);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (app = new MainForm())
            {
                app.Shown += async delegate {
                    await Task.Yield();
                    try { await Run(); result = 0; }
                    catch (Exception ex) { Console.Error.WriteLine(ex); }
                    finally {
                        foreach (Form f in Application.OpenForms.Cast<Form>().Where(f => f.Modal).ToArray())
                            f.DialogResult = DialogResult.Cancel;
                        Application.ExitThread();
                    }
                };
                Application.Run(app);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        return result;
    }

    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern IntPtr CreateWindowStation(string name,uint flags,uint access,IntPtr attributes);
    [DllImport("user32.dll")] static extern bool SetProcessWindowStation(IntPtr station);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern IntPtr CreateDesktop(string name,IntPtr device,IntPtr mode,uint flags,uint access,IntPtr attributes);
    [DllImport("user32.dll")] static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window,int msg,IntPtr wp,IntPtr lp);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window,int msg,IntPtr wp,IntPtr lp);
}
