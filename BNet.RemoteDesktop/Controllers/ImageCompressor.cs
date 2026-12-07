using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;

namespace BNet.RemoteDesktop.Controllers
{
    /// <summary>
    /// Optimized JPEG compressor for remote desktop streaming.
    /// </summary>
    public class ImageCompressor
    {
        private static readonly ImageCodecInfo JpegCodec = FindJpegCodec();

        private static ImageCodecInfo FindJpegCodec()
        {
            foreach (ImageCodecInfo codec in ImageCodecInfo.GetImageEncoders())
                if (codec.MimeType == "image/jpeg") return codec;
            return null;
        }

        private static EncoderParameters MakeEncoderParams(long quality)
        {
            var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(Encoder.Quality, quality);
            return ep;
        }

        public void CompressInto(
            Bitmap bmp,
            Stream destination,
            long quality = 30L,
            double scale = 0.8)
        {
            if (bmp == null || destination == null) return;

            quality = Math.Max(1L, Math.Min(100L, quality));
            scale = Math.Max(0.1, Math.Min(1.0, scale));

            int w = Math.Max(1, (int)Math.Round(bmp.Width * scale));
            int h = Math.Max(1, (int)Math.Round(bmp.Height * scale));

            using (EncoderParameters ep = MakeEncoderParams(quality))
            {
                if (Math.Abs(scale - 1.0) < 0.001 && w == bmp.Width && h == bmp.Height)
                {
                    bmp.Save(destination, JpegCodec, ep);
                }
                else
                {
                    using (Bitmap resized = ResizeImage(bmp, w, h))
                    {
                        resized.Save(destination, JpegCodec, ep);
                    }
                }
            }
        }

        public Task<MemoryStream> CompressImage(
            Bitmap bmp,
            long quality = 30L,
            double scale = 0.8)
        {
            quality = Math.Max(1L, Math.Min(100L, quality));
            scale = Math.Max(0.1, Math.Min(1.0, scale));

            int w = Math.Max(1, (int)Math.Round(bmp.Width * scale));
            int h = Math.Max(1, (int)Math.Round(bmp.Height * scale));

            var ms = new MemoryStream(Math.Max(4096, w * h / 5));
            CompressInto(bmp, ms, quality, scale);
            ms.Position = 0;
            return Task.FromResult(ms);
        }

        private static Bitmap ResizeImage(Bitmap source, int width, int height)
        {
            var destination = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(destination))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.SmoothingMode = SmoothingMode.None;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.CompositingQuality = CompositingQuality.HighSpeed;
                g.DrawImage(source, 0, 0, width, height);
            }
            return destination;
        }
    }
}