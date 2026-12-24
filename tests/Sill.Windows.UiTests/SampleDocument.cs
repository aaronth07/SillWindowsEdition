using System.Buffers;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Sill.Windows.Viewer;

namespace Sill.Windows.UiTests;

// A self-contained remote document for inspecting real text, gradients and window edges.
// Nothing from an installed app, a user document or the desktop enters the fixture.
internal static class SampleDocument
{
    internal const int Width = 1680, Height = 1050;

    internal static ViewerVideoFrame Frame(int page)
    {
        using var image = Draw(page, Width, Height);
        var pixels = image.LockBits(new(0, 0, Width, Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[] data = ArrayPool<byte>.Shared.Rent(Width * Height * 4);
        try { Marshal.Copy(pixels.Scan0, data, 0, Width * Height * 4); }
        finally { image.UnlockBits(pixels); }
        return new(data, bgra: new(Width, Height, TopDown: true));
    }

    internal static byte[] Thumbnail(int page)
    {
        using var image = Draw(page, 352, 220);
        using var stream = new MemoryStream();
        image.Save(stream, ImageFormat.Jpeg);
        return stream.ToArray();
    }

    private static Bitmap Draw(int page, int width, int height)
    {
        var image = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(image);
        g.ScaleTransform(width / 840f, height / 525f);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.FromArgb(254, 253, 249));
        static Color Ink(int rgb) => Color.FromArgb(unchecked((int)0xff000000) | rgb);
        void Box(int x, int y, int w, int h, int rgb)
        {
            using var fill = new SolidBrush(Ink(rgb));
            g.FillRectangle(fill, x, y, w, h);
        }
        void Dot(float x, float y, float radius, int rgb)
        {
            using var fill = new SolidBrush(Ink(rgb));
            g.FillEllipse(fill, x - radius, y - radius, radius * 2, radius * 2);
        }
        void Text(string text, int x, int y, int size = 14, int rgb = 0x343c43, string family = "Segoe UI")
        {
            using var font = new Font(family, size, FontStyle.Regular, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(Ink(rgb));
            g.DrawString(text, font, brush, x, y, StringFormat.GenericTypographic);
        }
        void Shape(int color, params Point[] points)
        {
            using var brush = new SolidBrush(Ink(color));
            g.FillPolygon(brush, points);
        }
        void Inlet()
        {
            var state = g.Save();
            g.SetClip(new Rectangle(0, 0, 582, 198));
            using var sky = new LinearGradientBrush(new Rectangle(0, 0, 582, 128), Ink(0x83bace), Ink(0xfde6bd), 90f);
            using var sea = new LinearGradientBrush(new Rectangle(0, 112, 582, 88), Ink(0x8fd1c9), Ink(0x4899a2), 90f);
            g.FillRectangle(sky, 0, 0, 582, 122);
            Dot(372, 74, 32, 0xffedbc);
            Shape(0x8fb2b7, new(0, 51), new(68, 67), new(96, 53), new(158, 93), new(216, 79), new(246, 91),
                new(287, 85), new(336, 104), new(440, 85), new(508, 59), new(586, 65), new(586, 121), new(0, 121));
            Shape(0x528696, new(0, 32), new(73, 64), new(108, 95), new(201, 105), new(219, 116), new(0, 118));
            Shape(0x64949a, new(582, 47), new(557, 54), new(519, 75), new(494, 78), new(471, 97), new(381, 116), new(582, 114));
            g.FillRectangle(sea, 0, 115, 582, 85);
            var random = new Random(11);
            for (int i = 0; i < 160; i++)
            {
                int x = random.Next(582), y = random.Next(118, 199);
                Box(x, y, random.Next(3, 41), 1, Math.Abs(x - 352) < 58 ? 0xe4dfb7 : 0x89c6c6);
            }
            Shape(0x2a606a, new(0, 63), new(60, 75), new(72, 91), new(107, 103), new(129, 125), new(0, 135));
            Shape(0x17464b, new(582, 86), new(540, 91), new(498, 119), new(489, 126), new(440, 137), new(582, 137));
            for (int i = 0; i < 160; i++)
            {
                int x = random.Next(582);
                if (x > 108 && x < 492) continue;
                int y = x < 108 ? 70 + x / 2 : 98 + (582 - x) / 3;
                Shape(0x23555a, new(x - 4, y), new(x, y - random.Next(8, 31)), new(x + 5, y));
            }
            Shape(0xf9f5df, new(331, 103), new(331, 151), new(304, 151));
            Shape(0xe86b42, new(335, 112), new(355, 151), new(335, 151));
            Shape(0x254455, new(301, 155), new(357, 155), new(350, 161), new(309, 161));
            Shape(0x1a454d, new(0, 123), new(49, 132), new(71, 156), new(143, 169), new(174, 200), new(0, 200));
            Shape(0x142e39, new(0, 140), new(39, 159), new(92, 184), new(203, 200), new(0, 200));
            Shape(0x214f56, new(582, 154), new(545, 175), new(511, 176), new(469, 199), new(582, 199));
            g.Restore(state);
        }
        if (page == 2)
        {
            g.ScaleTransform(840f / 582, 525f / 198);
            Inlet();
            return image;
        }
        Box(0, 0, 173, 525, 0xe9ece9);
        Box(172, 0, 1, 525, 0xd2d6d5);
        Box(173, 0, 668, 46, 0xf8f8f6);
        Box(173, 46, 668, 1, 0xe3e4e1);
        Dot(19, 23, 6, 0xfd6059); Dot(39, 23, 6, 0xfdbd33); Dot(59, 23, 6, 0x27c841);
        Text("\uE700", 138, 16, 15, 0x57636c, "Segoe Fluent Icons");
        Text("\uE76B", 192, 16, 14, 0x455058, "Segoe Fluent Icons");
        Text("\uE76C", 221, 16, 14, 0x979b9a, "Segoe Fluent Icons");
        Text("Coast journal", 453, 13, 14, 0x3a4245, "Segoe UI Semibold");
        Text("\uE721", 716, 16, 15, 0x535c61, "Segoe Fluent Icons");
        Text("\uE72D", 758, 16, 15, 0x535c61, "Segoe Fluent Icons");
        Text("\uE712", 800, 16, 15, 0x535c61, "Segoe Fluent Icons");
        Text("Notebook", 18, 64, 13, 0x647172, "Segoe UI Semibold");
        string[] pages = ["Harbor walk", "Ferry times", "Packing list", "Field sketches", "Birds of the bay"];
        for (int i = 0; i < pages.Length; i++)
        {
            int top = 91 + 34 * i;
            if (page == i) Box(9, top - 4, 154, 30, 0xc9dddc);
            Text("\uE8A5", 20, top + 4, 14, 0x416967, "Segoe Fluent Icons");
            Text(pages[i], 43, top, 14, 0x254744);
        }
        Text("Add a page", 43, 488, 14, 0x46605d);
        Text("\uE710", 19, 492, 14, 0x46605d, "Segoe Fluent Icons");
        Text(pages[page], 215, 73, 33, 0x263e40, "Georgia");
        Text("Saturday, June 14", 216, 119, 14, 0x66716e);
        if (page == 1)
        {
            string[] stops = ["Old Pier", "North Quay", "Harbor Island", "South Point", "Old Pier"];
            for (int i = 0; i < stops.Length; i++)
            {
                int y = 175 + i * 55;
                Box(216, y, 582, 1, 0xd7dedb);
                Dot(231, y + 27, 5, 0x377674);
                Text(stops[i], 249, y + 14, 17);
                Text($"{8 + i}:15 am", 696, y + 14, 17);
            }
            return image;
        }
        g.TranslateTransform(216, 161);
        Inlet();
        g.TranslateTransform(-216, -161);
        Text("Take the path past the old lighthouse at low tide. The steps near the", 216, 381, 17, 0x314044, "Georgia");
        Text("boathouse lead down to a quiet beach with a view across the inlet.", 216, 408, 17, 0x314044, "Georgia");
        Text("Catch the last ferry from North Quay before sunset.", 216, 451, 17, 0x314044, "Georgia");
        return image;
    }
}
