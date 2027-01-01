using MathNet.Numerics;
using SkyRoof;
using VE3NEA.SkyTlm.Deframing;

namespace VE3NEA.Dsp.Tests
{
  // Makes the signal of a Meteor satellite, from the picture to the samples. It is written after the same documents as the
  // receiver, so it does not prove that they are understood correctly. The recorded signals are for that
  internal class LrptSignal(int seed = 1)
  {
    public const int QUALITY = 80;
    private readonly Random Random = new(seed);

    // a picture that is not the same anywhere
    public static byte GetPixel(int channel, int x, int y) =>
      (byte)(128 + 50 * Math.Sin(x / 31d + channel) + 50 * Math.Cos((y + x / 9d) / 17d));

    public static byte[] MakePackets(int[] channels, int stripCount, int startMilliseconds = 3600_000)
    {
      var data = new List<byte>();
      int sequence = 0;
      for (int strip = 0; strip < stripCount; strip++)
        foreach (int channel in channels)
          for (int packet = 0; packet < 14; packet++)
          {
            int block = 14 * packet;
            int milliseconds = (int)((startMilliseconds + strip * 8 / 6.5 * 1000) % 86400_000);
            byte[] body = [0, 0, (byte)(milliseconds >> 24), (byte)(milliseconds >> 16), (byte)(milliseconds >> 8), (byte)milliseconds, 0, 0,
              (byte)block, 0, 0, 0xFF, 0xF0, QUALITY, .. Compress(channel, 8 * block, 8 * strip)];
            int apid = 63 + channel, length = body.Length - 1;
            data.AddRange([(byte)(8 | (apid >> 8)), (byte)apid, (byte)(0xC0 | (sequence >> 8)), (byte)sequence, (byte)(length >> 8), (byte)length]);
            data.AddRange(body);
            sequence = (sequence + 1) & 0x3FFF;
          }
      return data.ToArray();
    }

    private static byte[] Compress(int channel, int left, int top)
    {
      var bits = new List<int>();
      void Add(int value, int count) { for (int i = count - 1; i >= 0; i--) bits.Add((value >> i) & 1); }
      void AddValue(int value, int size) => Add(value < 0 ? value + (1 << size) - 1 : value, size);
      static int GetSize(int value) => 32 - int.LeadingZeroCount(Math.Abs(value));

      var quantization = LrptJpeg.MakeQuantization(QUALITY);
      int dc = 0;
      for (int block = 0; block < 14; block++)
      {
        var values = new int[64];
        for (int v = 0; v < 8; v++)
          for (int u = 0; u < 8; u++)
          {
            double sum = 0;
            for (int y = 0; y < 8; y++)
              for (int x = 0; x < 8; x++)
                sum += (GetPixel(channel, left + 8 * block + x, top + y) - 128) * Math.Cos((2 * x + 1) * u * Math.PI / 16) * Math.Cos((2 * y + 1) * v * Math.PI / 16);
            sum *= (u == 0 ? Math.Sqrt(0.125) : 0.5) * (v == 0 ? Math.Sqrt(0.125) : 0.5);
            values[8 * v + u] = (int)Math.Round(sum / quantization[8 * v + u]);
          }

        int size = GetSize(values[0] - dc);
        Add(LrptJpeg.DcCodes[(byte)size].Code, LrptJpeg.DcCodes[(byte)size].Length);
        AddValue(values[0] - dc, size);
        dc = values[0];

        int run = 0, last = 63;
        while (last > 0 && values[LrptJpeg.ZigZag[last]] == 0) last--;
        for (int i = 1; i <= last; i++)
        {
          int value = values[LrptJpeg.ZigZag[i]];
          if (value == 0) { run++; continue; }
          for (; run > 15; run -= 16) Add(LrptJpeg.AcCodes[0xF0].Code, LrptJpeg.AcCodes[0xF0].Length);
          size = GetSize(value);
          var code = LrptJpeg.AcCodes[(byte)((run << 4) | size)];
          Add(code.Code, code.Length);
          AddValue(value, size);
          run = 0;
        }
        if (last < 63) Add(LrptJpeg.AcCodes[0].Code, LrptJpeg.AcCodes[0].Length);
      }

      while (bits.Count % 8 != 0) bits.Add(1);
      return bits.Chunk(8).Select(b => (byte)b.Aggregate((a, c) => (a << 1) | c)).ToArray();
    }

    // the transfer frames, without the synchronization word and the check symbols
    public static List<byte[]> MakeFrames(byte[] packets, int firstCounter = 0xFFFFFE)
    {
      const int size = LrptDeframer.DATA_BYTES - 10;
      // where the packets start
      var starts = new List<int>();
      for (int i = 0; i < packets.Length; i += 7 + (packets[i + 4] << 8) + packets[i + 5]) starts.Add(i);

      var frames = new List<byte[]>();
      for (int n = 0; (n + 1) * size <= packets.Length; n++)
      {
        int start = starts.FirstOrDefault(s => s >= n * size && s < (n + 1) * size, -1);
        int pointer = start < 0 ? 0x7FF : start - n * size;
        int counter = (firstCounter + n) & 0xFFFFFF;
        frames.Add([0x40, 5, (byte)(counter >> 16), (byte)(counter >> 8), (byte)counter, 0, 0, 0, (byte)(pointer >> 8), (byte)pointer,
          .. packets.AsSpan(n * size, size)]);
      }
      return frames;
    }

    // the code symbols, +1 or -1
    public static float[] Encode(IEnumerable<byte[]> frames, bool differential = true)
    {
      var symbols = new List<float>();
      int state = 0, last = 0;
      foreach (var frame in frames)
      {
        var coded = new byte[LrptDeframer.FRAME_BYTES - 4];
        frame.CopyTo(coded, 0);
        for (int i = 0; i < 4; i++)
        {
          var check = GetCheckSymbols(Enumerable.Range(0, 223).Select(k => frame[4 * k + i]).ToArray());
          for (int k = 0; k < 32; k++) coded[4 * (223 + k) + i] = check[k];
        }
        CcsdsScrambler.XorSequenceInPlace(coded);

        foreach (byte value in (byte[])[0x1A, 0xCF, 0xFC, 0x1D, .. coded])
          for (int i = 7; i >= 0; i--)
          {
            int bit = (value >> i) & 1;
            if (differential) bit = last ^= bit;
            state = ((state << 1) | bit) & 0x7F;
            symbols.Add((int.PopCount(state & 0x4F) & 1) * 2 - 1);
            symbols.Add((int.PopCount(state & 0x6D) & 1) * 2 - 1);
          }
      }
      return symbols.ToArray();
    }

    // the CCSDS code in the conventional basis: x^8 + x^7 + x^2 + x + 1, the roots are a^(11 * (112 + i))
    private static byte[] GetCheckSymbols(byte[] data)
    {
      var exp = new int[255];
      var log = new int[256];
      for (int i = 0, x = 1; i < 255; i++) { exp[i] = x; log[x] = i; x <<= 1; if (x > 255) x ^= 0x187; }
      int Multiply(int a, int b) => a == 0 || b == 0 ? 0 : exp[(log[a] + log[b]) % 255];

      var generator = new int[33];
      generator[0] = 1;
      for (int i = 0; i < 32; i++)
      {
        int root = exp[11 * (112 + i) % 255];
        for (int k = i + 1; k > 0; k--) generator[k] = generator[k - 1] ^ Multiply(generator[k], root);
        generator[0] = Multiply(generator[0], root);
      }

      var check = new int[32];
      foreach (byte value in data)
      {
        int feedback = value ^ check[0];
        for (int k = 0; k < 31; k++) check[k] = check[k + 1] ^ Multiply(feedback, generator[31 - k]);
        check[31] = Multiply(feedback, generator[0]);
      }
      return check.Select(c => (byte)c).ToArray();
    }

    /// <param name="esN0Db">the energy of an offset QPSK symbol, which has two bits of the code, over the noise density</param>
    public Complex32[] Modulate(float[] symbols, double rate, double offsetHz = 0, double hzPerSecond = 0, double esN0Db = 100, double phase = 0.4, double clockPpm = 0)
    {
      double samplesPerSymbol = rate / (LrptDemodulator.BAUD * (1 + clockPpm * 1e-6));
      const int resolution = 64, reach = 8;
      // the pulse with the energy of 1
      var pulse = LrptDemodulator.MakeRootRaisedCosine(resolution, 0.6, reach);
      double scale = resolution / Math.Sqrt(samplesPerSymbol);
      int half = pulse.Length / 2;

      var output = new Complex32[(int)(symbols.Length / 2 * samplesPerSymbol)];
      double sigma = Math.Sqrt(Math.Pow(10, -esN0Db / 10));
      Parallel.For(0, output.Length, n =>
      {
        double re = 0, im = 0;
        double t = n / samplesPerSymbol;
        for (int k = Math.Max(0, (int)t - reach); k <= Math.Min(symbols.Length / 2 - 1, (int)t + reach + 1); k++)
        {
          int i = (int)Math.Round((t - k) * resolution) + half, q = (int)Math.Round((t - k - 0.5) * resolution) + half;
          if (i >= 0 && i < pulse.Length) re += symbols[2 * k] * pulse[i];
          if (q >= 0 && q < pulse.Length) im += symbols[2 * k + 1] * pulse[q];
        }
        double seconds = n / rate;
        double angle = phase + 2 * Math.PI * (offsetHz + hzPerSecond * seconds / 2) * seconds;
        output[n] = new Complex32((float)(re * scale), (float)(im * scale)) * Complex32.FromPolarCoordinates(1, (float)(angle % (2 * Math.PI)));
      });

      // each symbol has two pulses with the energy of 1
      for (int n = 0; n < output.Length; n++) output[n] += new Complex32((float)(sigma * Gauss()), (float)(sigma * Gauss()));
      return output;
    }

    public double Gauss() => Math.Sqrt(-2 * Math.Log(1 - Random.NextDouble())) * Math.Cos(2 * Math.PI * Random.NextDouble());
  }
}
