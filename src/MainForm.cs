using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace ScreenStudio
{
    internal sealed class MainForm : Form
    {
        private const int PhotoKey = 11, VideoKey = 12, FrameRate = 20;
        private const int DesignWidth = 656, DesignHeight = 537;
        private float zoom = 1;
        private Point contentOrigin;
        private readonly StudioButton photoTab, videoTab, whole, area, scroll, pointer, microphone, action, retry, skinButton;
        private readonly ContextMenuStrip skinMenu;
        private SkinMenuItem selectedSkin;
        private readonly Panel outputChoices;
        private readonly OutputChoice attachment, memoryOnly;
        private const string IdleTrayStatus = "取景台 · 单击打开，悬停可退出";
        private readonly TrayIcon tray;
        private readonly ContextMenuStrip trayMenu;
        private readonly Timer clock = new Timer();
        private readonly Timer dismissCopyNotice = new Timer();
        private readonly Timer attachmentCleanup = new Timer();
        private readonly CaptureRegionGuide captureGuide = new CaptureRegionGuide();
        private readonly RecordingPanel recordingPanel;
        private readonly Stopwatch elapsed = new Stopwatch();
        private bool videoMode, photoRegion = true, scrollPhoto, videoRegion, includePointer;
        private bool useAttachment = ReadPreference("ChatAttachment"), recordAsAttachment, pendingAsAttachment;
        private bool useMicrophone = ReadPreference("RecordMicrophone"), recordWithMicrophone;
        private bool keysStarted, photoRegistered, videoRegistered, capturing, changingRecording, stoppingSoon, closing;
        private bool hiddenToTray, exitRequested, choosingRecordingRegion, finishingRecording;
        private enum CaptureRequest { None, Photo, Video }
        private CaptureRequest nextCapture;
        private CancellationTokenSource activeCapture;
        private ShortcutFallback fallback;
        private bool PhotoAvailable { get { return photoRegistered || (fallback != null && fallback.Installed); } }
        private bool VideoAvailable { get { return videoRegistered || (fallback != null && fallback.Installed); } }
        private FormWindowState stateBeforeRecording;
        private IntPtr returnAfterRecording;
        private VideoRecorder recorder;
        private string clipState = "", notice = "";
        private Bitmap pendingImage;
        private byte[] pendingVideo;
        private string pendingDetail, pendingName, pendingAttachmentPath;
        private readonly Icon appIcon;

        internal MainForm()
        {
            Text = "取景台";
            AccessibleName = "取景台 · 桌面截图与录屏";
            appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Icon = appIcon;
            StudioSkin.Current = StudioSkin.Find(ReadPreferenceValue("Skin", null) as string);
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = StudioSkin.Current.Paper;
            DoubleBuffered = true;
            using (Graphics g = CreateGraphics())
                ClientSize = new Size((int)Math.Round(DesignWidth * g.DpiX / 96f),
                                      (int)Math.Round(DesignHeight * g.DpiY / 96f));

            photoTab = Make(ButtonKind.Tab, "截图", "photo", delegate { SelectMode(false); });
            videoTab = Make(ButtonKind.Tab, "录屏", "video", delegate { SelectMode(true); });
            skinButton = Make(ButtonKind.Skin, "皮肤", "palette", ShowSkinMenu);
            skinButton.AccessibleRole = AccessibleRole.ButtonDropDown;
            skinButton.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyCode == Keys.Down) { e.SuppressKeyPress = true; ShowSkinMenu(); }
            };
            skinMenu = new ContextMenuStrip {
                AccessibleName = "选择皮肤", ShowImageMargin = false, ShowCheckMargin = false,
                AutoSize = false, BackColor = Color.White
            };
            foreach (StudioSkin skin in StudioSkin.All)
            {
                var item = new SkinMenuItem(skin);
                item.Click += delegate(object sender, EventArgs e) {
                    StudioSkin choice = ((SkinMenuItem)sender).Skin;
                    if (choice != StudioSkin.Current) { ApplySkin(choice); SavePreferenceValue("Skin", choice.Id, RegistryValueKind.String); }
                };
                skinMenu.Items.Add(item);
            }
            whole = Make(ButtonKind.Scope, "全屏", "screen", delegate { SetRegion(false); });
            area = Make(ButtonKind.Scope, "框选区域", "region", delegate { SetRegion(true); });
            scroll = Make(ButtonKind.Scope, "滚动截图", "scroll", delegate { SetRegion(true, true); });
            whole.Detail = "鼠标所在屏幕";
            area.Detail = "可跨屏框选";
            scroll.Detail = "上下滚动拼接";
            whole.Surface = area.Surface = scroll.Surface = Color.White;
            pointer = Make(ButtonKind.Switch, "显示鼠标指针", "cursor",
                delegate { includePointer = !includePointer; RefreshState(); });
            pointer.Surface = Color.White;
            microphone = Make(ButtonKind.Switch, "录制麦克风", "microphone", delegate {
                if (recorder != null || changingRecording) return;
                useMicrophone = !useMicrophone;
                SavePreference("RecordMicrophone", useMicrophone);
                RefreshState();
            });
            microphone.Surface = Color.White;
            outputChoices = new Panel { AccessibleName = "录屏完成后", AccessibleRole = AccessibleRole.Grouping,
                                        BackColor = Color.White, TabStop = false };
            Controls.Add(outputChoices);
            attachment = AddOutputChoice("复制为聊天附件", "可粘贴到 i讯飞，取景台运行时清理超过 24 小时的临时 MP4。", true);
            memoryOnly = AddOutputChoice("仅在内存中复制", "在支持的应用中粘贴，粘贴前请保持取景台运行。", false);
            action = Make(ButtonKind.Primary, "", "photo", delegate { RunMode(videoMode); });
            retry = Make(ButtonKind.Link, "重试复制", "", async delegate
            {
                if (pendingVideo != null) await PublishVideoAsync(); else PublishPending();
            });
            retry.Visible = false;

            trayMenu = new ContextMenuStrip();
            ToolStripItem openItem = trayMenu.Items.Add("打开取景台", null, delegate { OpenFromTray(); });
            ToolStripItem stopItem = trayMenu.Items.Add("停止录屏并复制", null, delegate { RequestRecordingStop(); });
            ToolStripItem exitItem = trayMenu.Items.Add("退出取景台", null, delegate { RequestTrayExit(); });
            trayMenu.Opening += delegate
            {
                openItem.Enabled = !capturing && recorder == null && !changingRecording && !exitRequested;
                stopItem.Available = recorder != null || changingRecording;
                exitItem.Text = TrayExitCaption();
            };
            tray = new TrayIcon(appIcon, trayMenu, delegate {
                if (recorder != null || changingRecording) RequestRecordingStop(); else OpenFromTray();
            }, RequestTrayExit, TrayExitCaption);
            recordingPanel = new RecordingPanel(RequestRecordingStop);
            dismissCopyNotice.Interval = 2300;
            dismissCopyNotice.Tick += delegate { DismissCopyNotice(); };
            attachmentCleanup.Interval = 60 * 60 * 1000;
            attachmentCleanup.Tick += delegate { CleanAttachments(); };
            clock.Interval = 250;
            clock.Tick += delegate
            {
                tray.SetStatus("取景台 · " + (recordWithMicrophone ? "录屏及麦克风" : "无声录屏") + " " + Duration(elapsed.Elapsed) + " · 单击停止");
                recordingPanel.UpdateElapsed(elapsed.Elapsed);
                if (Visible) Invalidate();
            };
            ApplySkin(StudioSkin.Current);
            Arrange();
            RefreshState();
        }

        private void ShowSkinMenu()
        {
            float dpi = Math.Max(1f, GetDpiForWindow(skinButton.Handle) / 96f);
            foreach (SkinMenuItem item in skinMenu.Items) item.SizeForDpi(dpi);
            // The native menu normally measures only the item text, excluding our thumbnail and check.
            skinMenu.Size = new Size(selectedSkin.Width + skinMenu.Padding.Horizontal,
                                     selectedSkin.Height * skinMenu.Items.Count + skinMenu.Padding.Vertical);
            skinMenu.Show(skinButton, new Point(skinButton.Width, skinButton.Height), ToolStripDropDownDirection.BelowLeft);
            selectedSkin.Select();
        }

        private void ApplySkin(StudioSkin skin)
        {
            StudioSkin.Current = skin;
            foreach (SkinMenuItem item in skinMenu.Items)
            {
                item.Checked = item.Skin == skin;
                if (item.Checked) selectedSkin = item;
            }
            BackColor = action.Surface = skinButton.Surface = skin.Paper;
            photoTab.Surface = videoTab.Surface = skin.Rail;
            retry.Surface = videoMode ? skin.Paper : skin.Note;
            skinButton.AccessibleDescription = "当前皮肤为" + skin.Name + "，点击切换";
            tray.ApplySkin();
            recordingPanel.ApplySkin();
            Invalidate(true);
        }

        private StudioButton Make(ButtonKind kind, string text, string glyph, Action click)
        {
            StudioButton b = new StudioButton(kind, text, glyph);
            b.Click += delegate { click(); };
            Controls.Add(b);
            return b;
        }

        private OutputChoice AddOutputChoice(string title, string detail, bool asAttachment)
        {
            var choice = new OutputChoice(title, detail);
            choice.CheckedChanged += delegate
            {
                if (!choice.Checked || useAttachment == asAttachment) return;
                useAttachment = asAttachment;
                SavePreference("ChatAttachment", useAttachment);
                RefreshState();
            };
            outputChoices.Controls.Add(choice);
            return choice;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            tray.Start(IdleTrayStatus);
            FitToDisplay(GetDpiForWindow(Handle), Screen.FromHandle(Handle).WorkingArea, Bounds);
            keysStarted = true;
            RegisterKeys();
            CleanAttachments();
            attachmentCleanup.Start();
        }

        private static bool ReadPreference(string name)
        {
            object choice = ReadPreferenceValue(name, 1);
            return choice != null && (!(choice is int) || (int)choice != 0);
        }

        private const string PreferencesPath = @"HKEY_CURRENT_USER\Software\FrameDesk";
        private static object ReadPreferenceValue(string name, object fallback)
        {
            try
            {
                return Registry.GetValue(PreferencesPath, name, fallback) ?? fallback;
            }
            catch (SecurityException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (IOException) { return null; }
        }

        private static void SavePreference(string name, bool value)
        {
            SavePreferenceValue(name, value ? 1 : 0, RegistryValueKind.DWord);
        }

        private static void SavePreferenceValue(string name, object value, RegistryValueKind kind)
        {
            try
            {
                Registry.SetValue(PreferencesPath, name, value, kind);
            }
            catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        private void CleanAttachments()
        {
            string pending = pendingAttachmentPath;
            Task.Run(delegate { VideoAttachmentStore.CleanExpired(pending); });
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (keysStarted && !closing) RegisterKeys();
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keys)
        {
            // A focused window can receive an ordinary keydown when the system does not dispatch a global hotkey.
            if (!closing && keys == Keys.F2 && (message.Msg == 0x0100 || message.Msg == 0x0104))
            {
                if ((message.LParam.ToInt64() & 0x40000000L) == 0) RunMode(true);
                return true;
            }
            return base.ProcessCmdKey(ref message, keys);
        }

        private void RegisterKeys()
        {
            const uint noRepeat = 0x4000;
            if (fallback != null) { fallback.Dispose(); fallback = null; }
            if (!photoRegistered) photoRegistered = RegisterHotKey(Handle, PhotoKey, noRepeat, (uint)Keys.F1);
            if (!videoRegistered) videoRegistered = RegisterHotKey(Handle, VideoKey, noRepeat, (uint)Keys.F2);
            if (!photoRegistered || !videoRegistered)
                fallback = new ShortcutFallback(Handle, !photoRegistered, !videoRegistered);
            if (PhotoAvailable && VideoAvailable) notice = "";
            else
            {
                string keys = !PhotoAvailable && !VideoAvailable ? "F1、F2" : (!PhotoAvailable ? "F1" : "F2");
                notice = keys + " 快捷键不可用。可用界面按钮操作。";
            }
            RefreshState();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (fallback != null) { fallback.Dispose(); fallback = null; }
            if (photoRegistered) UnregisterHotKey(Handle, PhotoKey);
            if (videoRegistered) UnregisterHotKey(Handle, VideoKey);
            photoRegistered = videoRegistered = false;
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x007E && !closing && captureGuide != null) // WM_DISPLAYCHANGE
            {
                base.WndProc(ref m);
                BeginInvoke((Action)captureGuide.Refresh);
                return;
            }
            if (m.Msg == 0x0312 && !closing)
            {
                int id = m.WParam.ToInt32();
                if (id == PhotoKey || id == VideoKey) RunMode(id == VideoKey);
                return;
            }
            if (m.Msg == Program.ActivateMessage && !closing)
            {
                OpenFromTray();
                return;
            }
            if (m.Msg == 0x02E0 && photoTab != null)
            {
                Rectangle bounds = RectangleFromNative(m.LParam);
                base.WndProc(ref m);
                FitToDisplay((uint)(m.WParam.ToInt64() & 0xffff), Screen.FromRectangle(bounds).WorkingArea, bounds);
                return;
            }
            if (m.Msg == 0x0112 && (m.WParam.ToInt64() & 0xfff0) == 0xf120 && // SC_RESTORE
                WindowState == FormWindowState.Maximized)
            {
                Rectangle normal = RestoreBounds;
                base.WndProc(ref m);
                // WinForms can add the primary screen's frame thickness on a secondary monitor.
                if (WindowState == FormWindowState.Normal && Location == normal.Location && Size != normal.Size)
                    Size = normal.Size;
                return;
            }
            base.WndProc(ref m);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Edges { internal int Left, Top, Right, Bottom; }
        private static Rectangle RectangleFromNative(IntPtr p)
        {
            Edges e = (Edges)Marshal.PtrToStructure(p, typeof(Edges));
            return Rectangle.FromLTRB(e.Left, e.Top, e.Right, e.Bottom);
        }

        protected override void OnResizeEnd(EventArgs e)
        {
            base.OnResizeEnd(e);
            FitToDisplay(GetDpiForWindow(Handle), Screen.FromHandle(Handle).WorkingArea, Bounds);
        }

        private void FitToDisplay(uint dpi, Rectangle workArea, Rectangle requested)
        {
            if (dpi == 0 || WindowState == FormWindowState.Minimized) return;
            int chromeWidth = Width - ClientSize.Width, chromeHeight = Height - ClientSize.Height;
            float availableWidth = (workArea.Width - chromeWidth) / (float)DesignWidth;
            float availableHeight = (workArea.Height - chromeHeight) / (float)DesignHeight;
            float scale = Math.Min(.85f * dpi / 96f, Math.Min(availableWidth, availableHeight));
            if (scale <= 0) return;
            MinimumSize = new Size((int)Math.Round(DesignWidth * scale) + chromeWidth,
                                   (int)Math.Round(DesignHeight * scale) + chromeHeight);
            if (WindowState != FormWindowState.Normal) return;
            int w = Math.Min(workArea.Width, Math.Max(MinimumSize.Width, requested.Width));
            int h = Math.Min(workArea.Height, Math.Max(MinimumSize.Height, requested.Height));
            Bounds = new Rectangle(Math.Max(workArea.Left, Math.Min(requested.X, workArea.Right - w)),
                                   Math.Max(workArea.Top, Math.Min(requested.Y, workArea.Bottom - h)), w, h);
        }

        protected override void OnClientSizeChanged(EventArgs e)
        {
            base.OnClientSizeChanged(e);
            if (retry != null && WindowState != FormWindowState.Minimized) Arrange();
        }

        private void Place(StudioButton b, int x, int y, int w, int h)
        {
            b.Zoom = zoom;
            b.Bounds = ScaledBounds(x, y, w, h);
        }

        private Rectangle ScaledBounds(int x, int y, int w, int h)
        {
            return new Rectangle(contentOrigin.X + (int)Math.Round(x * zoom), contentOrigin.Y + (int)Math.Round(y * zoom),
                                 (int)Math.Round(w * zoom), (int)Math.Round(h * zoom));
        }

        private void Arrange()
        {
            if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
            zoom = Math.Min(ClientSize.Width / (float)DesignWidth, ClientSize.Height / (float)DesignHeight);
            contentOrigin = new Point((ClientSize.Width - (int)Math.Round(DesignWidth * zoom)) / 2,
                                      (ClientSize.Height - (int)Math.Round(DesignHeight * zoom)) / 2);
            SuspendLayout();
            Place(photoTab, 32, 108, 96, 28);
            Place(videoTab, 130, 108, 96, 28);
            Place(skinButton, 545, 105, 87, 34);
            int scopeY = videoMode ? 185 : 197, scopeHeight = videoMode ? 56 : 77;
            Place(whole, 40, scopeY, videoMode ? 282 : 184, scopeHeight);
            Place(area, videoMode ? 334 : 236, scopeY, videoMode ? 282 : 184, scopeHeight);
            Place(scroll, 432, scopeY, 184, scopeHeight);
            Place(pointer, 40, videoMode ? 253 : 288, videoMode ? 275 : 576, 34);
            Place(microphone, 341, 253, 275, 34);
            outputChoices.Bounds = ScaledBounds(40, 340, 576, 80);
            int choiceHeight = (int)Math.Round(38 * zoom);
            attachment.Zoom = memoryOnly.Zoom = zoom;
            attachment.Bounds = new Rectangle(0, 0, outputChoices.ClientSize.Width, choiceHeight);
            memoryOnly.Bounds = new Rectangle(0, outputChoices.ClientSize.Height - choiceHeight, outputChoices.ClientSize.Width, choiceHeight);
            Place(action, 24, videoMode ? 439 : 351, 608, 55);
            Place(retry, 529, videoMode ? 498 : 449, 87, 28);
            ResumeLayout();
            Invalidate(true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            StudioSkin skin = StudioSkin.Current;
            g.TranslateTransform(contentOrigin.X, contentOrigin.Y);
            Art.Init(g, zoom);
            if (selectedSkin != null)
                Art.DrawCover(g, new Rectangle(24, 16, 608, 78), selectedSkin.Skin, selectedSkin.Sticker, false);
            Art.Label(g, "FrameDesk", 45, 23, 145, 19, 13, skin.Accent, true, StringAlignment.Near);
            Art.Label(g, "取景台", 43, 40, 107, 44, 30, skin.Ink, true, StringAlignment.Near);
            bool active = recorder != null;
            string state = active ? "录屏中" : (notice.Length > 0 ? "快捷键冲突" : "就绪");
            float pill = active ? 74 : (notice.Length > 0 ? 96 : 60);
            Color signal = active || notice.Length > 0 ? skin.Accent : skin.Success;
            Art.Box(g, 157, 53, pill, 24, 12, active || notice.Length > 0 ? skin.Note : skin.SuccessFill, Color.Transparent);
            Art.Dot(g, signal, 167, 62, 6);
            Art.Label(g, state, 177, 53, pill-26, 24, 12, signal, true, StringAlignment.Center);

            Art.Box(g, 24, 104, 210, 36, 18, skin.Rail, skin.Line);
            string format = videoMode ? (useMicrophone ? "MP4 · 麦克风已开启" : "MP4 · 麦克风已关闭") : "PNG · 支持标注";
            Art.Label(g, notice.Length > 0 ? notice : format, 242, 104, 290, 36, 12.5f,
                      notice.Length > 0 ? skin.Accent : skin.Muted, false, StringAlignment.Far);

            Art.Box(g, 24, 151, 608, videoMode ? 145 : 185, 16, Color.White, skin.Line);
            Art.Label(g, "捕获范围", 40, videoMode ? 154 : 160, 155, 29, 16, skin.Ink, true, StringAlignment.Near);
            using (Pen rule = new Pen(skin.Line))
                g.DrawLine(rule, 42, videoMode ? 247 : 281, 614, videoMode ? 247 : 281);

            if (videoMode)
            {
                Art.Box(g, 24, 307, 608, 122, 16, Color.White, skin.Line);
                Art.Label(g, "录屏完成后", 40, 310, 180, 29, 16, skin.Ink, true, StringAlignment.Near);
                Art.Icon(g, useAttachment && clipState.Length == 0 ? "clip" : "clipboard", 28, 503, 18, skin.Muted);
                string message = clipState.Length > 0 ? clipState :
                    (useAttachment ? "停止录屏后，按 Ctrl + V 粘贴 MP4 附件。" : "停止录屏后，在支持的应用中按 Ctrl + V 粘贴。");
                Art.Label(g, message, 52, 496, retry.Visible ? 468 : 564, 31, 12.5f, skin.Muted, false, StringAlignment.Near);
            }
            else
            {
                Art.Box(g, 24, 421, 608, 86, 16, skin.Note, skin.NoteLine);
                Art.Box(g, 40, 445, 38, 38, 12, Color.FromArgb(205, Color.White), Color.Transparent);
                Art.Icon(g, "clipboard", 48, 453, 22, skin.NoteInk);
                Art.Label(g, "剪贴板", 90, 436, 152, 26, 15, skin.Ink, true, StringAlignment.Near);
                string message = clipState.Length > 0 ? clipState : (scrollPhoto ?
                    "框选后可以向上或向下滚动，完成后标注并复制长图。" : "完成标注后按 Enter 复制，再到需要的位置按 Ctrl + V 粘贴。");
                Art.Label(g, message, 90, 465, retry.Visible ? 431 : 524, 25, 13, skin.Muted, false, StringAlignment.Near);
            }
        }

        private void SelectMode(bool video)
        {
            if (videoMode != video)
            {
                videoMode = video;
                retry.Surface = video ? StudioSkin.Current.Paper : StudioSkin.Current.Note;
                Arrange();
            }
            RefreshState();
        }
        private void SetRegion(bool value, bool scrolling = false)
        {
            if (videoMode) videoRegion = value;
            else { photoRegion = value; scrollPhoto = scrolling; }
            RefreshState();
        }
        private void RefreshState()
        {
            bool region = videoMode ? videoRegion : photoRegion;
            photoTab.Selected = !videoMode; videoTab.Selected = videoMode;
            photoTab.AccessibleDescription = videoMode ? "切换到截图" : "已选中截图";
            videoTab.AccessibleDescription = videoMode ? "已选中录屏" : "切换到录屏";
            bool scrolling = !videoMode && scrollPhoto;
            whole.Selected = !region; area.Selected = region && !scrolling;
            scroll.Visible = !videoMode;
            scroll.Selected = scrolling;
            scroll.AccessibleDescription = scrolling ? "已选中，向上或向下滚动拼接长图" : "框选可滚动区域并拼接长图";
            pointer.Selected = includePointer;
            pointer.AccessibleDescription = includePointer ? "已开启" : "已关闭";
            microphone.Visible = videoMode;
            microphone.Enabled = recorder == null && !changingRecording;
            microphone.Selected = useMicrophone;
            microphone.AccessibleDescription = useMicrophone ? "已开启，录制 Windows 默认麦克风" : "已关闭，录制无声视频";
            outputChoices.Visible = videoMode;
            attachment.Checked = useAttachment;
            memoryOnly.Checked = !useAttachment;
            whole.AccessibleDescription = whole.Selected ? "已选中" : "选择全屏";
            area.AccessibleDescription = area.Selected ? "已选中" : "选择区域";
            action.Text = videoMode ? (recorder == null ? "开始录屏" : "停止录屏并复制") :
                (scrolling ? "开始滚动截图" : (region ? "开始框选截图" : "开始全屏截图"));
            action.Glyph = videoMode ? "video" : (scrolling ? "scroll" : "photo");
            action.Detail = videoMode ? (VideoAvailable ? "F2 开始 / 停止" : "使用此按钮") :
                (PhotoAvailable ? "F1" : "使用此按钮");
            Invalidate(true);
        }

        private void RunMode(bool video)
        {
            if (closing || exitRequested) return;
            if (skinMenu.Visible) skinMenu.Close();
            tray.Dismiss();
            if (trayMenu.Visible) trayMenu.Close();
            if (video && !finishingRecording && !choosingRecordingRegion && (recorder != null || changingRecording))
            {
                nextCapture = CaptureRequest.None;
                if (!changingRecording || capturing) CancelActiveCapture();
                RequestRecordingStop();
                return;
            }
            nextCapture = video ? CaptureRequest.Video : CaptureRequest.Photo;
            if (activeCapture != null && (!changingRecording || choosingRecordingRegion || capturing))
                CancelActiveCapture();
            ProcessCaptureRequests();
        }

        private void CancelActiveCapture()
        {
            var previous = activeCapture;
            if (previous == null) return;
            previous.Cancel();
            if (activeCapture != previous) return;
            foreach (Form form in Application.OpenForms)
                if (form.Modal) { form.DialogResult = DialogResult.Cancel; break; }
            ScrollCaptureSession.CancelActive();
        }

        private async void ProcessCaptureRequests()
        {
            if (activeCapture != null || nextCapture == CaptureRequest.None) return;
            // Unwind the old modal windows and release their snapshots before sampling the desktop again.
            while (nextCapture != CaptureRequest.None && !changingRecording && !exitRequested && !closing)
            {
                CaptureRequest request = nextCapture;
                nextCapture = CaptureRequest.None;
                using (var current = new CancellationTokenSource())
                {
                    activeCapture = current;
                    try
                    {
                        ClearPending();
                        clipState = "";
                        DismissCopyNotice();
                        SelectMode(request == CaptureRequest.Video);
                        await ScreenshotClipboard.ClearPreviousAsync(Handle, current.Token);
                        current.Token.ThrowIfCancellationRequested();
                        if (closing || exitRequested) break;
                        if (request == CaptureRequest.Photo) await CapturePhoto(current.Token);
                        else await BeginRecording(current.Token);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { ShowError("无法开始新捕获", ex); }
                    finally { activeCapture = null; }
                }
            }
            FinishTrayExitWhenReady();
        }

        private void DismissCopyNotice()
        {
            if (!dismissCopyNotice.Enabled) return;
            dismissCopyNotice.Stop();
            recordingPanel.Hide();
        }

        private void RequestRecordingStop()
        {
            if (closing) return;
            if (changingRecording) stoppingSoon = true;
            else if (recorder != null) EndRecording();
        }

        private async Task CapturePhoto(CancellationToken token)
        {
            capturing = true;
            bool duringRecording = recorder != null;
            FormWindowState stateBeforePhoto = WindowState;
            IntPtr previousWindow = GetForegroundWindow();
            Rectangle captureBounds = Screen.FromPoint(Cursor.Position).Bounds;
            try
            {
                captureGuide.SetTakingPhoto(true);
                Hide();
                await Task.Delay(160, token);
                token.ThrowIfCancellationRequested();
                if (closing || exitRequested) return;
                DwmFlush();
                Bitmap image;
                bool scrolling = photoRegion && scrollPhoto;
                if (photoRegion)
                {
                    Rectangle? selected;
                    image = RegionPicker.PickPhoto(includePointer, true, ref scrolling, out selected);
                    if (!selected.HasValue) return;
                    captureBounds = selected.Value;
                    if (scrolling)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            captureGuide.SetScrolling(captureBounds);
                            image = await ScrollCaptureSession.CaptureAsync(captureBounds, includePointer);
                        }
                        finally { captureGuide.SetScrolling(null); }
                    }
                }
                else image = ScreenCapture.Grab(captureBounds, includePointer);
                using (Bitmap original = image)
                {
                    if (closing || exitRequested || token.IsCancellationRequested || original == null) return;
                    Bitmap edited = AnnotationEditor.Edit(original, null, scrolling, captureBounds);
                    if (edited == null) return;
                    if (token.IsCancellationRequested || closing || exitRequested) { edited.Dispose(); return; }
                    ClearPending();
                    pendingImage = edited;
                    pendingDetail = "截图已复制  ·  " + edited.Width + " × " + edited.Height + " 像素";
                    PublishPending();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("截图未完成", ex); }
            finally
            {
                capturing = false;
                captureGuide.SetTakingPhoto(false);
                if (!closing && nextCapture == CaptureRequest.None && recorder == null && !changingRecording)
                    RestoreWindow(duringRecording ? stateBeforeRecording : stateBeforePhoto,
                                  duringRecording ? returnAfterRecording : previousWindow);
            }
        }

        private async Task BeginRecording(CancellationToken token)
        {
            changingRecording = true;
            recordAsAttachment = useAttachment;
            recordWithMicrophone = useMicrophone;
            RefreshState();
            stoppingSoon = false;
            stateBeforeRecording = WindowState;
            returnAfterRecording = GetForegroundWindow();
            Rectangle full = Screen.FromPoint(Cursor.Position).Bounds;
            try
            {
                Hide();
                Rectangle region = full;
                if (videoRegion)
                {
                    choosingRecordingRegion = true;
                    await Task.Delay(160, token);
                    token.ThrowIfCancellationRequested();
                    if (closing || exitRequested) return;
                    DwmFlush();
                    Rectangle? picked = RegionPicker.Pick();
                    choosingRecordingRegion = false;
                    if (!picked.HasValue || token.IsCancellationRequested) return;
                    region = picked.Value;
                }
                captureGuide.SetRecording(region, videoRegion);
                bool panelDuringCapture = recordingPanel.TryShowFor(region, recordWithMicrophone);
                tray.SetStatus("取景台 · 正在准备录屏");
                if (!panelDuringCapture)
                {
                    // This display cannot exclude the panel. Show the acknowledgement before recording its first frame.
                    recordingPanel.ShowPreparationNotice();
                    await Task.Delay(850);
                    recordingPanel.Hide();
                }
                else await Task.Delay(100);
                if (closing || exitRequested) { captureGuide.SetRecording(null); return; }
                DwmFlush();
                VideoRecorder current = new VideoRecorder(region, FrameRate, includePointer, recordWithMicrophone);
                recorder = current;
                current.Failed += delegate(Exception ex)
                {
                    if (closing || !IsHandleCreated) return;
                    try
                    {
                        BeginInvoke((Action)delegate
                        {
                            if (closing || recorder != current) return;
                            if (changingRecording) stoppingSoon = true; else EndRecording();
                        });
                    }
                    catch (InvalidOperationException) { }
                };
                await Task.Run((Action)current.Start);
                if (closing || recorder != current) return;
                elapsed.Restart();
                recordingPanel.UpdateElapsed(TimeSpan.Zero);
                tray.SetStatus("取景台 · " + (recordWithMicrophone ? "正在录制麦克风" : "无声录屏") + " · 按 F2 停止");
                if (!panelDuringCapture)
                    tray.ShowRecordingNotice();
                clock.Start();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                captureGuide.SetRecording(null);
                if (recorder != null) { recorder.Dispose(); recorder = null; }
                recordingPanel.Hide();
                ShowError("无法开始录屏", ex);
            }
            finally
            {
                choosingRecordingRegion = false;
                changingRecording = false;
                if (!closing && recorder == null)
                {
                    tray.SetStatus(IdleTrayStatus);
                    recordingPanel.Hide();
                    if (nextCapture == CaptureRequest.None) RestoreWindow(stateBeforeRecording, returnAfterRecording);
                }
                if (!closing && recorder != null && stoppingSoon) EndRecording();
            }
        }

        private async void EndRecording()
        {
            if (changingRecording || recorder == null) return;
            finishingRecording = changingRecording = true;
            VideoRecorder current = recorder;
            clock.Stop();
            elapsed.Stop();
            recordingPanel.ShowFinishing();
            tray.SetStatus("取景台 · 正在复制录屏");
            try
            {
                byte[] bytes;
                try { bytes = await Task.Run((Func<byte[]>)current.Stop); }
                finally { captureGuide.SetRecording(null); }
                if (closing) return;
                StageVideo(bytes);
                if (await PublishVideoAsync())
                {
                    recordingPanel.ShowCopied(elapsed.Elapsed);
                    dismissCopyNotice.Start();
                }
                if (current.MicrophoneError != null)
                    ShowError("麦克风录音中断，录屏已提前结束", current.MicrophoneError);
            }
            catch (Exception ex) { ShowError("录屏未完成", ex); }
            finally
            {
                current.Dispose();
                recorder = null;
                finishingRecording = changingRecording = false;
                tray.SetStatus(IdleTrayStatus);
                if (!dismissCopyNotice.Enabled) recordingPanel.Hide();
                if (!closing && !capturing && nextCapture == CaptureRequest.None)
                    RestoreWindow(stateBeforeRecording, returnAfterRecording);
                ProcessCaptureRequests();
                FinishTrayExitWhenReady();
            }
        }

        private static string Duration(TimeSpan value)
        {
            return value.TotalHours >= 1 ? value.ToString(@"h\:mm\:ss") : value.ToString(@"mm\:ss");
        }

        private void StageVideo(byte[] bytes)
        {
            ClearPending();
            pendingVideo = bytes;
            pendingAsAttachment = recordAsAttachment;
            pendingName = "录屏_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".mp4";
            pendingDetail = "录屏已复制  ·  " + Duration(elapsed.Elapsed) + "  ·  " +
                (bytes.Length / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB" +
                (pendingAsAttachment ? "  ·  可粘贴为 MP4 附件" : "");
        }

        private async Task<bool> PublishVideoAsync()
        {
            byte[] video = pendingVideo;
            if (video == null) return false;
            if (!pendingAsAttachment || File.Exists(pendingAttachmentPath)) return PublishPending();
            retry.Enabled = false;
            string name = pendingName;
            try
            {
                string path = await Task.Run(delegate { return VideoAttachmentStore.Create(video, name); });
                if (closing || !Object.ReferenceEquals(pendingVideo, video))
                {
                    VideoAttachmentStore.RemoveUnpublished(path);
                    return false;
                }
                pendingAttachmentPath = path;
                return PublishPending();
            }
            catch (Exception ex)
            {
                if (Object.ReferenceEquals(pendingVideo, video) && !closing) ReportCopyFailure(ex);
                return false;
            }
            finally { if (!IsDisposed) retry.Enabled = true; }
        }

        private bool PublishPending()
        {
            try
            {
                if (pendingImage != null)
                {
                    ScreenshotClipboard.Copy(pendingImage);
                }
                else if (pendingVideo != null)
                {
                    if (pendingAsAttachment && !File.Exists(pendingAttachmentPath))
                        pendingAttachmentPath = VideoAttachmentStore.Create(pendingVideo, pendingName);
                    string name = pendingAttachmentPath == null ? pendingName : Path.GetFileName(pendingAttachmentPath);
                    VideoClipboard.Copy(pendingVideo, name, pendingAttachmentPath);
                    // The receiving app may read this attachment asynchronously, after the clipboard changes.
                    pendingAttachmentPath = null;
                }
                else return false;
                clipState = pendingDetail;
                ClearPending();
                Invalidate();
                return true;
            }
            catch (Exception ex)
            {
                ReportCopyFailure(ex);
                return false;
            }
        }

        private void ReportCopyFailure(Exception ex)
        {
            clipState = "复制失败，内容已保留，可重试。";
            retry.Visible = true;
            ShowError("复制到剪贴板失败", ex);
            Invalidate();
        }

        private void ClearPending()
        {
            if (pendingImage != null) pendingImage.Dispose();
            if (pendingAttachmentPath != null) VideoAttachmentStore.RemoveUnpublished(pendingAttachmentPath);
            pendingAttachmentPath = null;
            pendingImage = null; pendingVideo = null;
            pendingName = pendingDetail = null;
            retry.Visible = false;
        }

        private void ShowError(string title, Exception ex)
        {
            if (!closing) MessageBox.Show(ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void RestoreWindow(FormWindowState state, IntPtr previousWindow = default(IntPtr))
        {
            if (exitRequested) return;
            if (!hiddenToTray)
            {
                if (WindowState != state) WindowState = state;
                if (!Visible) Show();
                if (previousWindow != IntPtr.Zero && previousWindow != Handle && IsWindowVisible(previousWindow))
                    SetForegroundWindow(previousWindow);
                else if (state != FormWindowState.Minimized) Activate();
            }
            if (!PhotoAvailable || !VideoAvailable) RegisterKeys();
            RefreshState();
        }

        private void OpenFromTray()
        {
            if (closing || exitRequested || capturing || changingRecording || recorder != null) return;
            tray.Dismiss();
            hiddenToTray = false;
            if (WindowState == FormWindowState.Minimized) ShowWindow(Handle, 9); // SW_RESTORE
            RestoreWindow(WindowState);
        }

        private string TrayExitCaption()
        {
            if (capturing) return "取消截图并退出";
            return recorder != null || changingRecording ? "结束录屏并退出" : "退出取景台";
        }

        private void RequestTrayExit()
        {
            if (closing || exitRequested) return;
            exitRequested = true;
            nextCapture = CaptureRequest.None;
            if (!changingRecording || choosingRecordingRegion || capturing) CancelActiveCapture();
            if (recorder != null || changingRecording) RequestRecordingStop();
            FinishTrayExitWhenReady();
        }

        private void FinishTrayExitWhenReady()
        {
            if (!exitRequested || closing || activeCapture != null || capturing || changingRecording || recorder != null) return;
            // Let the tray's click/notification handler return before disposing its window.
            BeginInvoke((Action)delegate { if (exitRequested && !closing) Close(); });
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                if (!exitRequested)
                {
                    e.Cancel = true;
                    hiddenToTray = true;
                    tray.Dismiss();
                    Hide();
                    return;
                }
                if (capturing || changingRecording || recorder != null) { e.Cancel = true; return; }
                if ((pendingVideo != null || pendingImage != null) && !PublishPending())
                {
                    e.Cancel = true;
                    exitRequested = false;
                    OpenFromTray();
                    return;
                }
            }
            closing = true;
            clock.Stop();
            if (recorder != null)
            {
                try { elapsed.Stop(); StageVideo(recorder.Stop()); PublishPending(); }
                catch (Exception ex) { Debug.WriteLine(ex); }
                finally { recorder.Dispose(); recorder = null; captureGuide.SetRecording(null); }
            }
            try { VideoClipboard.FlushOwned(); }
            catch (ExternalException ex)
            {
                if (e.CloseReason == CloseReason.UserClosing)
                {
                    closing = false;
                    exitRequested = false;
                    e.Cancel = true;
                    OpenFromTray();
                    ShowError("剪贴板正在使用", ex);
                    return;
                }
                Debug.WriteLine(ex);
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                clock.Dispose();
                dismissCopyNotice.Dispose();
                attachmentCleanup.Dispose();
                captureGuide.Dispose();
                if (pendingAttachmentPath != null) VideoAttachmentStore.RemoveUnpublished(pendingAttachmentPath);
                if (recordingPanel != null) recordingPanel.Dispose();
                if (tray != null) tray.Dispose();
                if (trayMenu != null) trayMenu.Dispose();
                if (pendingImage != null) pendingImage.Dispose();
                if (appIcon != null) appIcon.Dispose();
                if (skinMenu != null) skinMenu.Dispose();
            }
            base.Dispose(disposing);
        }

        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr window, int id);
        [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    }
}
