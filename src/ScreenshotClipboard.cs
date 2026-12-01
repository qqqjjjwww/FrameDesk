using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScreenStudio
{
    internal static class ScreenshotClipboard
    {
        private const string ScreenshotFormat = "FrameDesk.Screenshot";
        private static readonly uint marker = RegisterClipboardFormat(ScreenshotFormat);

        internal static void Copy(Bitmap image)
        {
            using (var png = new MemoryStream())
            using (var origin = new MemoryStream(new byte[] { 1 }))
            using (var localOnly = new MemoryStream(new byte[] { 1 }))
            {
                image.Save(png, ImageFormat.Png);
                png.Position = 0;
                var data = new DataObject();
                data.SetImage(image);
                data.SetData("PNG", false, png);
                data.SetData(ScreenshotFormat, false, origin);
                data.SetData("ExcludeClipboardContentFromMonitorProcessing", false, localOnly);
                Clipboard.SetDataObject(data, true, 10, 50);
            }
        }

        internal static async Task ClearPreviousAsync(IntPtr window, CancellationToken token)
        {
            if (marker == 0) throw new InvalidOperationException("无法识别取景台的剪贴板格式。");
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (!IsClipboardFormatAvailable(marker)) return;
                if (OpenClipboard(window))
                {
                    try
                    {
                        // Check ownership again under the clipboard lock. Another app may have copied since the first check.
                        if (!IsClipboardFormatAvailable(marker) || EmptyClipboard()) return;
                    }
                    finally { CloseClipboard(); }
                }
                if (attempt == 24)
                    throw new InvalidOperationException("剪贴板正被占用，尚未清除上一张截图。请稍后再按快捷键。");
                await Task.Delay(40, token);
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string format);
        [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr window);
        [DllImport("user32.dll")] private static extern bool EmptyClipboard();
        [DllImport("user32.dll")] private static extern bool CloseClipboard();
    }
}
