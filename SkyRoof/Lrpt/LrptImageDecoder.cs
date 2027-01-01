namespace SkyRoof
{
  /// <summary>The picture of one spectral channel. It gets longer while the satellite passes</summary>
  public class LrptChannel(int number)
  {
    /// <summary>1 to 6</summary>
    public int Number { get; } = number;
    /// <summary>The strips of 8 lines, one byte per pixel. Null if nothing has been received of the strip</summary>
    public List<byte[]?> Strips { get; } = new();
    public int BlockCount { get; internal set; }

    internal LrptChannel Copy()
    {
      // only the last strips still change
      const int growing = 4;
      var copy = new LrptChannel(Number) { BlockCount = BlockCount };
      copy.Strips.AddRange(Strips.Select((strip, i) => i < Strips.Count - growing ? strip : (byte[]?)strip?.Clone()));
      return copy;
    }
  }




  /// <summary>
  /// Takes the CCSDS packets out of the transfer frames, and decodes the pictures of the MSU-MR scanner in them. A packet has
  /// 14 blocks of 8 x 8 pixels, compressed as in JPEG, with the Huffman tables of the standard. Each packet is decoded
  /// independently of the others, so a lost one leaves a gap of 112 x 8 pixels.
  /// </summary>
  public class LrptImageDecoder
  {
    public const int WIDTH = 1568;
    public const int STRIP_LINES = 8;
    public const int BLOCKS_PER_PACKET = 14;
    public const int FIRST_APID = 64;
    public const int CHANNEL_COUNT = 6;
    /// <summary>The scanner makes 6.5 lines per second</summary>
    public const double STRIP_SECONDS = STRIP_LINES / 6.5;

    private const int FILL_CHANNEL = 63;
    private const int NO_PACKET = 0x7FF;
    private const int PACKET_HEADER = 6, TIME_BYTES = 8, IMAGE_HEADER = 6;
    // about 20 minutes, longer than any pass
    private const int MAX_STRIPS = 1000;
    private const double SECONDS_PER_DAY = 86400;

    private readonly Dictionary<int, VirtualChannel> VirtualChannels = new();
    private readonly SortedDictionary<int, LrptChannel> Images = new();
    private double? FirstSeconds;

    public int PacketCount { get; private set; }

    private class VirtualChannel
    {
      public int LastCounter = -1;
      // the packet that continues in the next frame
      public readonly List<byte> Data = new();
      public bool InSync;
    }

    public IReadOnlyList<LrptChannel> GetChannels() => Images.Values.Select(channel => channel.Copy()).ToList();

    public void AddFrame(byte[] frame)
    {
      int channelId = frame[1] & 0x3F;
      if (channelId == FILL_CHANNEL) return;
      if (!VirtualChannels.TryGetValue(channelId, out var channel)) VirtualChannels[channelId] = channel = new();

      int counter = (frame[2] << 16) | (frame[3] << 8) | frame[4];
      bool isNext = counter == ((channel.LastCounter + 1) & 0xFFFFFF);
      channel.LastCounter = counter;
      if (!isNext) channel.InSync = false;

      // 6 bytes of the frame header, 2 bytes of the insert zone, then the position of the first packet
      int firstPacket = ((frame[8] & 7) << 8) | frame[9];
      var data = frame.AsSpan(10);

      if (!channel.InSync)
      {
        channel.Data.Clear();
        if (firstPacket >= data.Length) return;
        data = data[firstPacket..];
        channel.InSync = true;
      }
      else if (firstPacket != NO_PACKET && firstPacket < data.Length)
      {
        // the packets are read by their length, check that this leads to the same place
        channel.Data.AddRange(data[..firstPacket]);
        ReadPackets(channel.Data);
        channel.Data.Clear();
        data = data[firstPacket..];
      }

      channel.Data.AddRange(data);
      ReadPackets(channel.Data);
    }

    private void ReadPackets(List<byte> data)
    {
      int start = 0;
      while (data.Count - start >= PACKET_HEADER)
      {
        int length = PACKET_HEADER + 1 + ((data[start + 4] << 8) | data[start + 5]);
        if (data.Count - start < length) break;
        ReadPacket(data.GetRange(start, length).ToArray());
        start += length;
      }
      data.RemoveRange(0, start);
    }

    private void ReadPacket(byte[] packet)
    {
      PacketCount++;
      int number = (((packet[0] & 7) << 8) | packet[1]) - FIRST_APID + 1;
      if (number < 1 || number > CHANNEL_COUNT) return;
      const int dataStart = PACKET_HEADER + TIME_BYTES + IMAGE_HEADER;
      if (packet.Length <= dataStart) return;

      int block = packet[PACKET_HEADER + TIME_BYTES];
      int quality = packet[dataStart - 1];
      if (block % BLOCKS_PER_PACKET != 0 || (block + BLOCKS_PER_PACKET) * 8 > WIDTH) return;
      if (quality < 1 || quality > 100) return;

      int strip = GetStrip(packet);
      if (strip < 0) return;

      if (!Images.TryGetValue(number, out var channel)) Images[number] = channel = new(number);
      while (channel.Strips.Count <= strip) channel.Strips.Add(null);
      var pixels = channel.Strips[strip] ??= new byte[WIDTH * STRIP_LINES];
      channel.BlockCount += LrptJpeg.Decode(packet.AsSpan(dataStart), quality, pixels, WIDTH, 8 * block, BLOCKS_PER_PACKET);
    }

    // All channels are scanned at once, the time of the packet tells to which strip it belongs
    private int GetStrip(byte[] packet)
    {
      long milliseconds = ((long)packet[8] << 24) | ((long)packet[9] << 16) | ((long)packet[10] << 8) | packet[11];
      double seconds = milliseconds / 1000d;
      FirstSeconds ??= seconds;

      double elapsed = seconds - FirstSeconds.Value;
      if (elapsed < -SECONDS_PER_DAY / 2) elapsed += SECONDS_PER_DAY;
      int strip = (int)Math.Round(elapsed / STRIP_SECONDS);
      return strip < MAX_STRIPS ? strip : -1;
    }
  }
}
