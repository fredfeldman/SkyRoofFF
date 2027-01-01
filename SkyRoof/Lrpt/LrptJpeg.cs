namespace SkyRoof
{
  /// <summary>The compression of the Meteor pictures: grayscale JPEG blocks without any JPEG headers</summary>
  public static class LrptJpeg
  {
    public const int SIZE = 8;

    /// <summary>The position of each coefficient in the block, in the order in which they are sent</summary>
    public static readonly byte[] ZigZag =
    [
      0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
      35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
    ];

    // the tables K.1, K.3 and K.5 of the JPEG standard
    private static readonly byte[] StandardQuantization =
    [
      16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
      18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99
    ];
    private static readonly byte[] DcLengths = [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] DcValues = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    private static readonly byte[] AcLengths = [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7D];
    private static readonly byte[] AcValues = Convert.FromHexString(
      "01020300041105122131410613516107227114328191A1082342B1C11552D1F02433627282090A161718191A25262728292A3435363738393A" +
      "434445464748494A535455565758595A636465666768696A737475767778797A838485868788898A92939495969798999AA2A3A4A5A6A7A8A9AA" +
      "B2B3B4B5B6B7B8B9BAC2C3C4C5C6C7C8C9CAD2D3D4D5D6D7D8D9DAE1E2E3E4E5E6E7E8E9EAF1F2F3F4F5F6F7F8F9FA");

    /// <summary>The code and its length for each value</summary>
    public static readonly IReadOnlyDictionary<byte, (int Code, int Length)> DcCodes = MakeCodes(DcLengths, DcValues);
    public static readonly IReadOnlyDictionary<byte, (int Code, int Length)> AcCodes = MakeCodes(AcLengths, AcValues);

    // indexed by the next 16 bits. The length is 0 if there is no such code
    private static readonly (byte Value, byte Length)[] DcTable = MakeTable(DcCodes), AcTable = MakeTable(AcCodes);
    private static readonly float[,] Cosines = MakeCosines();

    private static Dictionary<byte, (int, int)> MakeCodes(byte[] lengths, byte[] values)
    {
      var codes = new Dictionary<byte, (int, int)>();
      int code = 0, index = 0;
      for (int length = 1; length <= 16; length++, code <<= 1)
        for (int i = 0; i < lengths[length - 1]; i++) codes[values[index++]] = (code++, length);
      return codes;
    }

    private static (byte, byte)[] MakeTable(IReadOnlyDictionary<byte, (int Code, int Length)> codes)
    {
      var table = new (byte, byte)[65536];
      foreach (var (value, (code, length)) in codes)
        Array.Fill(table, (value, (byte)length), code << (16 - length), 1 << (16 - length));
      return table;
    }

    private static float[,] MakeCosines()
    {
      var cosines = new float[SIZE, SIZE];
      for (int x = 0; x < SIZE; x++)
        for (int u = 0; u < SIZE; u++)
          cosines[x, u] = (float)(Math.Cos((2 * x + 1) * u * Math.PI / 16) * (u == 0 ? Math.Sqrt(0.125) : 0.5));
      return cosines;
    }

    public static int[] MakeQuantization(int quality)
    {
      double scale = quality < 50 ? 5000d / quality : 200 - 2 * quality;
      return StandardQuantization.Select(value => Math.Max(1, (int)Math.Round(value * scale / 100, MidpointRounding.AwayFromZero))).ToArray();
    }

    /// <summary>Decodes the blocks that follow each other from left to right. Returns how many of them were good</summary>
    public static int Decode(ReadOnlySpan<byte> data, int quality, byte[] pixels, int width, int left, int blockCount)
    {
      var quantization = MakeQuantization(quality);
      var coefficients = new float[SIZE * SIZE];
      int position = 0, dc = 0;

      for (int block = 0; block < blockCount; block++)
      {
        Array.Clear(coefficients);

        var (size, length) = DcTable[Peek(data, position)];
        if (length == 0) return block;
        position += length;
        dc += ReadValue(data, ref position, size);
        coefficients[0] = dc * quantization[0];

        for (int i = 1; i < coefficients.Length; i++)
        {
          (byte value, length) = AcTable[Peek(data, position)];
          if (length == 0) return block;
          position += length;
          // the rest of the block is zero
          if (value == 0) break;
          i += value >> 4;
          if (i >= coefficients.Length) return block;
          coefficients[ZigZag[i]] = ReadValue(data, ref position, value & 15) * quantization[ZigZag[i]];
        }

        if (position > 8 * data.Length) return block;
        InverseTransform(coefficients, pixels, width, left + block * SIZE);
      }
      return blockCount;
    }

    private static int Peek(ReadOnlySpan<byte> data, int position)
    {
      int index = position >> 3, bits = 0;
      for (int i = 0; i < 3; i++) bits = (bits << 8) | (index + i < data.Length ? data[index + i] : 0);
      return (bits >> (8 - (position & 7))) & 0xFFFF;
    }

    private static int ReadValue(ReadOnlySpan<byte> data, ref int position, int size)
    {
      if (size == 0) return 0;
      int value = Peek(data, position) >> (16 - size);
      position += size;
      // the values that start with 0 are negative
      return value >= 1 << (size - 1) ? value : value - (1 << size) + 1;
    }

    private static void InverseTransform(float[] coefficients, byte[] pixels, int width, int left)
    {
      Span<float> rows = stackalloc float[SIZE * SIZE];
      for (int v = 0; v < SIZE; v++)
        for (int x = 0; x < SIZE; x++)
        {
          float sum = 0;
          for (int u = 0; u < SIZE; u++) sum += coefficients[v * SIZE + u] * Cosines[x, u];
          rows[v * SIZE + x] = sum;
        }

      for (int y = 0; y < SIZE; y++)
        for (int x = 0; x < SIZE; x++)
        {
          float sum = 128;
          for (int v = 0; v < SIZE; v++) sum += rows[v * SIZE + x] * Cosines[y, v];
          pixels[y * width + left + x] = (byte)Math.Clamp((int)MathF.Round(sum), 0, 255);
        }
    }
  }
}
