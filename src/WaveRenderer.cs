using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;

namespace RigolWaveStream
{
    /// <summary>
    /// Draws the oscilloscope-like live view and returns it as a JPEG frame.
    /// The raw DS1000E waveform bytes are vertical screen codes: 125 is the
    /// centre of the eight-division graticule and 25 codes equal one division.
    /// </summary>
    public sealed class WaveRenderer
    {
        private static readonly Color Background = Color.FromArgb(8, 10, 12);
        private static readonly Color GridColor = Color.FromArgb(28, 54, 48);
        private static readonly Color GridCenterColor = Color.FromArgb(46, 92, 78);
        private static readonly Color Ch1Color = Color.FromArgb(255, 226, 74);
        private static readonly Color Ch2Color = Color.FromArgb(76, 190, 255);
        private static readonly Color TextColor = Color.FromArgb(220, 230, 226);
        private static readonly Color MutedTextColor = Color.FromArgb(135, 150, 145);

        private readonly int _width;
        private readonly int _height;
        private readonly int _port;
        private readonly ImageCodecInfo _jpegCodec;
        private readonly Font _titleFont;
        private readonly Font _infoFont;
        private readonly Font _smallFont;
        private readonly Font _overlayFont;

        public WaveRenderer(int width, int height, int port)
        {
            _width = Math.Max(480, width);
            _height = Math.Max(300, height);
            _port = port;
            _jpegCodec = FindJpegCodec();
            _titleFont = new Font("Segoe UI", 16f, FontStyle.Bold, GraphicsUnit.Pixel);
            _infoFont = new Font("Consolas", 13.5f, FontStyle.Regular, GraphicsUnit.Pixel);
            _smallFont = new Font("Consolas", 11f, FontStyle.Regular, GraphicsUnit.Pixel);
            _overlayFont = new Font("Consolas", 19f, FontStyle.Bold, GraphicsUnit.Pixel);
        }

        public byte[] Render(WaveFrame frame)
        {
            using (var bitmap = new Bitmap(_width, _height, PixelFormat.Format24bppRgb))
            using (var g = Graphics.FromImage(bitmap))
            {
                g.Clear(Background);
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

                int left = Math.Max(58, _width / 16);
                int right = 24;
                int top = 66;
                int bottom = 42;
                var plot = new RectangleF(left, top, _width - left - right, _height - top - bottom);

                DrawHeader(g, frame, plot);
                DrawGrid(g, plot);

                if (frame.Connected)
                {
                    DrawChannel(g, frame.Ch2, Ch2Color, plot);
                    DrawChannel(g, frame.Ch1, Ch1Color, plot);
                    DrawChannelLabels(g, frame, plot);
                    if (frame.Paused)
                    {
                        DrawPausedBanner(g, plot);
                    }
                }
                else
                {
                    DrawOffline(g, frame, plot);
                }

                DrawFooter(g);
                return EncodeJpeg(bitmap);
            }
        }

        private void DrawHeader(Graphics g, WaveFrame frame, RectangleF plot)
        {
            string model = string.IsNullOrEmpty(frame.Model) ? "Rigol" : frame.Model;
            string title = model.ToUpperInvariant() + "  waveform stream";
            if (!string.IsNullOrEmpty(frame.Serial))
            {
                title += "   SN " + frame.Serial;
            }

            using (var brush = new SolidBrush(TextColor))
            {
                g.DrawString(title, _titleFont, brush, plot.Left, 9);
            }

            string info;
            if (!frame.Connected)
            {
                info = "DISCONNECTED";
            }
            else
            {
                string ch1 = frame.Ch1 != null && frame.Ch1.Enabled
                    ? "CH1 " + FormatUnit(frame.Ch1.VoltsPerDiv, "V/div")
                    : "CH1 OFF";
                string ch2 = frame.Ch2 != null && frame.Ch2.Enabled
                    ? "CH2 " + FormatUnit(frame.Ch2.VoltsPerDiv, "V/div")
                    : "CH2 OFF";
                info = string.Format(CultureInfo.InvariantCulture,
                    "{0}   {1}   {2}   {3} pts   {4:0.0} fps",
                    ch1, ch2, FormatUnit(frame.TimebaseSecPerDiv, "s/div"), frame.Points, frame.Fps);
            }

            using (var brush = new SolidBrush(MutedTextColor))
            {
                g.DrawString(info, _infoFont, brush, plot.Left, 34);
            }
        }

        private void DrawGrid(Graphics g, RectangleF plot)
        {
            using (var pen = new Pen(GridColor, 1f))
            using (var centerPen = new Pen(GridCenterColor, 1f))
            {
                for (int i = 1; i < 12; i++)
                {
                    float x = plot.Left + plot.Width * i / 12f;
                    g.DrawLine(i == 6 ? centerPen : pen, x, plot.Top, x, plot.Bottom);
                }

                for (int i = 1; i < 8; i++)
                {
                    float y = plot.Top + plot.Height * i / 8f;
                    g.DrawLine(i == 4 ? centerPen : pen, plot.Left, y, plot.Right, y);
                }

                using (var border = new Pen(Color.FromArgb(70, 100, 92), 1f))
                {
                    g.DrawRectangle(border, plot.Left, plot.Top, plot.Width, plot.Height);
                }
            }
        }

        private void DrawChannel(Graphics g, WaveChannel channel, Color color, RectangleF plot)
        {
            if (channel == null || !channel.Enabled || channel.Raw == null || channel.Raw.Length < 2)
            {
                return;
            }

            byte[] raw = channel.Raw;
            int stride = Math.Max(1, raw.Length / 6000);
            int count = (raw.Length + stride - 1) / stride;
            if (count < 2)
            {
                return;
            }

            var points = new PointF[count];
            float centerY = plot.Top + plot.Height / 2f;
            float codesPerPixel = plot.Height / 200f;
            for (int i = 0; i < count; i++)
            {
                int source = i * stride;
                float x = plot.Left + plot.Width * i / (count - 1f);
                float y = centerY + (raw[source] - 125f) * codesPerPixel;
                if (y < plot.Top) y = plot.Top;
                if (y > plot.Bottom) y = plot.Bottom;
                points[i] = new PointF(x, y);
            }

            var oldMode = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(color, 2f))
            {
                pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, points);
            }
            g.SmoothingMode = oldMode;
        }

        private void DrawChannelLabels(Graphics g, WaveFrame frame, RectangleF plot)
        {
            using (var brush1 = new SolidBrush(Ch1Color))
            using (var brush2 = new SolidBrush(Ch2Color))
            {
                if (frame.Ch1 != null && frame.Ch1.Enabled)
                {
                    g.DrawString("CH1", _smallFont, brush1, plot.Left + 8, plot.Top + 7);
                }
                if (frame.Ch2 != null && frame.Ch2.Enabled)
                {
                    g.DrawString("CH2", _smallFont, brush2, plot.Left + 48, plot.Top + 7);
                }
            }
        }

        private void DrawOffline(Graphics g, WaveFrame frame, RectangleF plot)
        {
            using (var brush = new SolidBrush(TextColor))
            {
                const string title = "NO SCOPE DATA";
                var size = g.MeasureString(title, _overlayFont);
                g.DrawString(title, _overlayFont, brush,
                    plot.Left + (plot.Width - size.Width) / 2f,
                    plot.Top + plot.Height / 2f - 28);
            }

            if (!string.IsNullOrEmpty(frame.Error))
            {
                using (var brush = new SolidBrush(MutedTextColor))
                using (var format = new StringFormat { Alignment = StringAlignment.Center })
                {
                    var rect = new RectangleF(plot.Left + 20, plot.Top + plot.Height / 2f + 2,
                        plot.Width - 40, 70);
                    g.DrawString(frame.Error, _smallFont, brush, rect, format);
                }
            }
        }

        private void DrawPausedBanner(Graphics g, RectangleF plot)
        {
            const string text = "PAUSED · FRONT PANEL RELEASED";
            SizeF size = g.MeasureString(text, _overlayFont);
            var banner = new RectangleF(
                plot.Left + (plot.Width - size.Width) / 2f - 18,
                plot.Top + 16,
                size.Width + 36,
                size.Height + 12);

            using (var background = new SolidBrush(Color.FromArgb(215, 12, 15, 17)))
            using (var border = new Pen(Color.FromArgb(255, 216, 74), 2f))
            {
                g.FillRectangle(background, banner);
                g.DrawRectangle(border, banner.X, banner.Y, banner.Width, banner.Height);
            }

            using (var brush = new SolidBrush(Color.FromArgb(255, 232, 160)))
            {
                g.DrawString(text, _overlayFont, brush, banner.Left + 18, banner.Top + 6);
            }
        }

        private void DrawFooter(Graphics g)
        {
            string footer = string.Format(CultureInfo.InvariantCulture,
                "http://127.0.0.1:{0}/   |   MJPEG /stream.mjpeg   |   JSON /frame.json", _port);
            using (var brush = new SolidBrush(MutedTextColor))
            {
                g.DrawString(footer, _smallFont, brush, 18, _height - 26);
            }
        }

        private byte[] EncodeJpeg(Bitmap bitmap)
        {
            using (var ms = new MemoryStream())
            using (var parameters = new EncoderParameters(1))
            {
                parameters.Param[0] = new EncoderParameter(Encoder.Quality, 85L);
                bitmap.Save(ms, _jpegCodec, parameters);
                return ms.ToArray();
            }
        }

        private static ImageCodecInfo FindJpegCodec()
        {
            foreach (ImageCodecInfo codec in ImageCodecInfo.GetImageEncoders())
            {
                if (string.Equals(codec.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    return codec;
                }
            }
            throw new InvalidOperationException("No JPEG encoder is available.");
        }

        private static string FormatUnit(double value, string unit)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return "--";
            }
            if (value == 0)
            {
                return "0 " + unit;
            }

            double abs = Math.Abs(value);
            int exponent = (int)Math.Floor(Math.Log10(abs) / 3.0) * 3;
            if (exponent < -12) exponent = -12;
            if (exponent > 9) exponent = 9;

            string prefix;
            switch (exponent)
            {
                case -12: prefix = "p"; break;
                case -9: prefix = "n"; break;
                case -6: prefix = "\u00B5"; break;
                case -3: prefix = "m"; break;
                case 0: prefix = ""; break;
                case 3: prefix = "k"; break;
                case 6: prefix = "M"; break;
                case 9: prefix = "G"; break;
                default: prefix = ""; break;
            }

            double scaled = value / Math.Pow(10, exponent);
            return scaled.ToString("0.###", CultureInfo.InvariantCulture) + " " + prefix + unit;
        }
    }
}
