using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace Puls
{
    internal static class Icons
    {
        internal static readonly Color Green = Color.FromArgb(83, 229, 182);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);

        private static Bitmap Mark(int size, Color tone)
        {
            var b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(b))
            using (var ink = new SolidBrush(tone))
            using (var pen = new Pen(Color.FromArgb(10, 36, 40), size <= 24 ? 2.2f : 1.8f))
            using (var shape = new GraphicsPath())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform(size / 20f, size / 20f);
                shape.AddArc(0.5f, 0.5f, 10, 10, 180, 90);
                shape.AddArc(9.5f, 0.5f, 10, 10, 270, 90);
                shape.AddArc(9.5f, 9.5f, 10, 10, 0, 90);
                shape.AddArc(0.5f, 9.5f, 10, 10, 90, 90);
                shape.CloseFigure();
                g.FillPath(ink, shape);
                pen.LineJoin = LineJoin.Round;
                pen.StartCap = pen.EndCap = LineCap.Round;
                g.DrawLines(pen, new[] { new PointF(3, 10.5f), new PointF(6, 10.5f),
                    new PointF(8.5f, 4.8f), new PointF(11.5f, 15.1f), new PointF(14, 9.5f), new PointF(17, 9.5f) });
            }
            return b;
        }

        internal static Icon Tray(Color tone)
        {
            using (var b = Mark(32, tone))
            {
                var handle = b.GetHicon();
                try { using (var icon = Icon.FromHandle(handle)) return (Icon)icon.Clone(); }
                finally { DestroyIcon(handle); }
            }
        }

#if ICONBUILDER
        public static void Main(string[] args)
        {
            int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
            using (var output = new BinaryWriter(File.Create(args[0])))
            {
                output.Write((short)0);
                output.Write((short)1);
                output.Write((short)sizes.Length);
                int offset = 6 + sizes.Length * 16;
                foreach (int size in sizes)
                using (var buffer = new MemoryStream())
                using (var bmp = Mark(size, Green))
                {
                    bmp.Save(buffer, ImageFormat.Png);
                    output.Write((byte)size);
                    output.Write((byte)size);
                    output.Write((short)0);
                    output.Write((short)1);
                    output.Write((short)32);
                    output.Write((int)buffer.Length);
                    output.Write(offset);
                    long next = output.BaseStream.Position;
                    output.BaseStream.Position = offset;
                    output.Write(buffer.ToArray());
                    offset += (int)buffer.Length;
                    output.BaseStream.Position = next;
                }
            }
        }
#endif
    }
}
