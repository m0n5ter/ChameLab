using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ChameLab.Plugins;
using CSJ2K;

namespace ChameLab.Services;

internal static class PluginImageDecoder
{
    public static Bitmap Decode(byte[] data)
    {
        var (width, height, jpeg2000) = PluginImage.Validate(data);
        try
        {
            if (!jpeg2000) return new Bitmap(new MemoryStream(data));
            var image = J2kImage.FromBytes(data);
            // CSJ2K exposes the decoded components in BGR order, matching Avalonia's BGRA buffer.
            var blue = image.GetComponent(0);
            var green = image.NumberOfComponents == 1 ? blue : image.GetComponent(1);
            var red = image.NumberOfComponents == 1 ? blue : image.GetComponent(2);
            if (red.Length != width * height) throw new InvalidDataException();
            var pixels = new int[red.Length];
            for (var i = 0; i < pixels.Length; i++)
                pixels[i] = unchecked((int)0xff000000) | (red[i] << 16) | (green[i] << 8) | blue[i];

            var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using var buffer = bitmap.Lock();
            for (var y = 0; y < height; y++)
                Marshal.Copy(pixels, y * width, buffer.Address + y * buffer.RowBytes, width);
            return bitmap;
        }
        catch (Exception ex)
        {
            throw new FormatException("Could not decode the plugin image.", ex);
        }
    }
}
