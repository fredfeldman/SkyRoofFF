using System.IO;
using System.Windows.Media.Imaging;
using WpfPixelFormats = System.Windows.Media.PixelFormats;

namespace SkyRoof
{
  /// <summary>Makes pictures of the received channels</summary>
  internal static class LrptPicture
  {
    /// <summary>The channels and, if there are the right ones, the color picture, which is the first</summary>
    internal static List<int> GetPictures(LrptReport report)
    {
      var pictures = report.Channels.Select(channel => channel.Number).ToList();
      if (GetColorChannels(report) != null) pictures.Insert(0, LrptImageInfo.COLOR);
      return pictures;
    }

    // Red, green and blue. Channel 1 is visible light, 2 is near infrared, in which the plants are bright, 3 is short wave
    // infrared, in which the snow is dark. The rest is thermal infrared
    private static int[]? GetColorChannels(LrptReport report)
    {
      bool Has(int number) => report.Channels.Any(channel => channel.Number == number);
      if (!Has(1) || !Has(2)) return null;
      return Has(3) ? [3, 2, 1] : [2, 2, 1];
    }

    internal static string Describe(int channel, LrptReport report) => channel switch
    {
      LrptImageInfo.COLOR => $"false colors, channels {string.Join(", ", GetColorChannels(report) ?? [])}",
      1 => "visible light, 0.5-0.7 \u00B5m",
      2 => "near infrared, 0.7-1.1 \u00B5m",
      3 => "short wave infrared, 1.6-1.8 \u00B5m",
      4 => "thermal infrared, 3.5-4.1 \u00B5m",
      5 => "thermal infrared, 10.5-11.5 \u00B5m",
      _ => "thermal infrared, 11.5-12.5 \u00B5m"
    };

    // all pictures of the pass have the same size
    internal static int GetHeight(LrptReport report) =>
      LrptImageDecoder.STRIP_LINES * report.Channels.Select(channel => channel.Strips.Count).DefaultIfEmpty().Max();

    internal static BitmapSource Render(LrptReport report, int number, bool turned)
    {
      const int width = LrptImageDecoder.WIDTH;
      int height = Math.Max(1, GetHeight(report));
      int[] numbers = number == LrptImageInfo.COLOR ? GetColorChannels(report)! : [number];
      int count = numbers.Length;

      var pixels = new byte[count * width * height];
      for (int i = 0; i < count; i++)
      {
        var strips = report.Channels.First(channel => channel.Number == numbers[i]).Strips;
        for (int k = 0; k < strips.Count; k++)
        {
          if (strips[k] is not { } strip) continue;
          int start = k * strip.Length;
          for (int n = 0; n < strip.Length; n++)
          {
            int pixel = turned ? width * height - 1 - start - n : start + n;
            pixels[count * pixel + i] = strip[n];
          }
        }
      }

      var format = count == 1 ? WpfPixelFormats.Gray8 : WpfPixelFormats.Rgb24;
      var bitmap = BitmapSource.Create(width, height, 96, 96, format, null, pixels, count * width);
      bitmap.Freeze();
      return bitmap;
    }

    internal static void SavePng(BitmapSource bitmap, string path)
    {
      var encoder = new PngBitmapEncoder();
      encoder.Frames.Add(BitmapFrame.Create(bitmap));
      using var stream = File.Create(path);
      encoder.Save(stream);
    }
  }
}
