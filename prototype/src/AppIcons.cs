// AppIcons.cs -- the KeyFlow logo embedded into the executable (assets/keyflow.ico).
//
// The icon ships inside both binaries twice:
//   * /win32icon  -> the icon Windows shows in Explorer / taskbar / Alt-Tab;
//   * /resource   -> the same .ico as a manifest resource, so the tray icon can use the
//                    proper multi-size artwork (16..256 px) instead of a drawn 16x16 bitmap.
using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace KeyFlow
{
    public static class AppIcons
    {
        private const string ResourceName = "keyflow.ico";

        /// <summary>Load the embedded logo, sized for the requested target (small = tray).</summary>
        public static Icon Load(Size size)
        {
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream s = asm.GetManifestResourceStream(ResourceName))
                {
                    if (s != null) return new Icon(s, size);
                }
            }
            catch (Exception ex) { Logger.Error("icon-resource", ex); }

            try
            {
                Icon exe = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (exe != null) return new Icon(exe, size);
            }
            catch (Exception ex) { Logger.Error("icon-exe", ex); }

            return Fallback(size);
        }

        /// <summary>Old drawn placeholder, used only when both the resource and the exe icon fail.</summary>
        private static Icon Fallback(Size size)
        {
            int side = size.Width > 0 ? size.Width : 16;
            Bitmap bmp = new Bitmap(side, side);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (Brush bg = new SolidBrush(Color.FromArgb(255, 46, 84, 160)))
                    g.FillRectangle(bg, 0, 0, side, side);
                using (Brush fg = new SolidBrush(Color.White))
                using (Font f = new Font("Segoe UI", Math.Max(7f, side * 0.47f), FontStyle.Bold, GraphicsUnit.Pixel))
                    g.DrawString("KF", f, fg, -0.5f, side * 0.15f);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }
}
