using FluentAssertions;
using MathNet.Numerics;
using SkyRoof;
using Xunit;
using Xunit.Abstractions;

namespace VE3NEA.Dsp.Tests
{
  public class LrptTests(ITestOutputHelper output)
  {
    private static readonly int[] Channels = [1, 2, 4];
    private const double Rate = 250_000;

    // each strip of the picture is about 2 frames
    private static readonly List<byte[]> Frames = LrptSignal.MakeFrames(LrptSignal.MakePackets(Channels, 12));

    private static void CheckPictures(IReadOnlyList<LrptChannel> channels, int stripCount)
    {
      channels.Select(c => c.Number).Should().Equal(Channels);
      foreach (var channel in channels)
      {
        channel.Strips.Count.Should().BeGreaterThanOrEqualTo(stripCount);
        for (int y = 0; y < 8 * stripCount; y++)
          for (int x = 0; x < LrptImageDecoder.WIDTH; x++)
            Math.Abs(channel.Strips[y / 8]![(y % 8) * LrptImageDecoder.WIDTH + x] - LrptSignal.GetPixel(channel.Number, x, y)).Should().BeLessThan(12);
      }
    }

    [Fact]
    public void Pictures_AreDecodedFromFrames()
    {
      var decoder = new LrptImageDecoder();
      foreach (var frame in Frames) decoder.AddFrame(frame);
      CheckPictures(decoder.GetChannels(), 11);
    }

    [Fact]
    public void LostFrame_LeavesGapInPlace()
    {
      var decoder = new LrptImageDecoder();
      for (int i = 0; i < Frames.Count; i++) if (i != 5) decoder.AddFrame(Frames[i]);
      var channel = decoder.GetChannels().Last();
      // the strips after the gap are where they should be
      for (int x = 0; x < 100; x++) Math.Abs(channel.Strips[10]![x] - LrptSignal.GetPixel(4, x, 80)).Should().BeLessThan(12);
    }

    [Fact]
    public void Midnight_DoesNotBreakPicture()
    {
      var decoder = new LrptImageDecoder();
      foreach (var frame in LrptSignal.MakeFrames(LrptSignal.MakePackets(Channels, 12, 86400_000 - 5000))) decoder.AddFrame(frame);
      CheckPictures(decoder.GetChannels(), 11);
    }

    // everything that the demodulator does not know about the phase of the signal
    [Theory]
    [InlineData(0, 1, 1, true)]
    [InlineData(0, -1, -1, true)]
    [InlineData(0, 1, -1, true)]
    [InlineData(1, 1, 1, true)]
    [InlineData(1, -1, 1, true)]
    [InlineData(0, -1, -1, false)]
    [InlineData(1, 1, -1, false)]
    public void Frames_AreFoundInSymbols(int shift, int firstSign, int secondSign, bool differential)
    {
      var symbols = new float[shift].Concat(LrptSignal.Encode(Frames, differential)).ToArray();
      var received = new List<byte[]>();
      var deframer = new LrptDeframer();
      deframer.FrameReceived += received.Add;
      for (int i = 0; i + 1 < symbols.Length; i += 2) deframer.AddSymbol(firstSign * symbols[i], secondSign * symbols[i + 1]);

      received.Count.Should().BeGreaterThanOrEqualTo(Frames.Count - 2);
      deframer.BadFrameCount.Should().Be(0);
      received.Should().OnlyContain(frame => Frames.Any(f => f.SequenceEqual(frame)));
    }

    [Theory]
    [InlineData(250_000, 0, 0, 0, 20, 0.95)]
    [InlineData(250_000, 1500, 0, 1.6, 8, 0.9)]
    [InlineData(250_000, -4000, 5, 3, 6, 0.85)]
    [InlineData(300_000, 700, -5, 5, 5, 0.85)]
    [InlineData(192_000, -300, 2, 0.8, 7, 0.85)]
    public void Signal_IsDecoded(double rate, double offsetHz, double hzPerSecond, double phase, double esN0Db, double share)
    {
      var signal = new LrptSignal();
      var samples = signal.Modulate(LrptSignal.Encode(Frames), rate, offsetHz, hzPerSecond, esN0Db, phase, 8);
      var demodulator = new LrptDemodulator(rate);
      var deframer = new LrptDeframer();
      demodulator.SymbolReceived += deframer.AddSymbol;
      demodulator.Process(samples);

      output.WriteLine($"{deframer.FrameCount} of {Frames.Count} frames, {deframer.BadFrameCount} bad, {deframer.CorrectedBytes} bytes corrected, " +
        $"{deframer.ErrorRate:P1} symbols, SNR {demodulator.SnrDb:F1} dB, offset {demodulator.OffsetHz:F0} Hz");
      // the search takes a quarter of a second, that is up to 3 frames
      deframer.FrameCount.Should().BeGreaterThanOrEqualTo((int)(share * Frames.Count) - 3);
      demodulator.OffsetHz.Should().BeApproximately(offsetHz + hzPerSecond * samples.Length / rate, 15);
    }

    [Fact]
    public void NoiseAndCarrier_AreNotSignals()
    {
      var signal = new LrptSignal();
      var samples = Enumerable.Range(0, 1_000_000).Select(n => new Complex32((float)signal.Gauss(), (float)signal.Gauss())).ToArray();
      var demodulator = new LrptDemodulator(Rate);
      demodulator.Process(samples);
      demodulator.IsLocked.Should().BeFalse();
      for (int n = 0; n < samples.Length; n++) samples[n] += Complex32.FromPolarCoordinates(3, 0.02f * n % (2 * MathF.PI));
      demodulator.Process(samples);
      demodulator.IsLocked.Should().BeFalse();
    }

    // the whole way from the SDR, at its sampling rate
    [Fact]
    public void Receiver_MakesPictures()
    {
      const double sdrRate = 2_000_000, target = 190_000;
      var samples = new LrptSignal().Modulate(LrptSignal.Encode(Frames), sdrRate, target + 400, 0, 18);
      LrptReport? report = null, last = null;
      using (var receiver = new LrptReceiver(sdrRate))
      {
        receiver.ReportUpdated += r => report = r;
        receiver.ReportCompleted += r => last = r;
        receiver.SetTarget(new SlicerTarget(target, 0));
        for (int i = 0; i < samples.Length; i += 65536)
        {
          var block = samples.AsSpan(i, Math.Min(65536, samples.Length - i)).ToArray();
          receiver.StartProcessing(new DataEventArgs<Complex32> { Data = block, Count = block.Length, Utc = DateTime.UtcNow });
        }
        for (int i = 0; i < 200 && (report?.FrameCount ?? 0) < Frames.Count - 12; i++) Thread.Sleep(100);
      }
      output.WriteLine($"{last?.FrameCount} of {Frames.Count} frames, offset {last?.OffsetHz:F0} Hz, SNR {last?.SnrDb:F1} dB");
      report.Should().NotBeNull();
      last!.Channels.Select(c => c.Number).Should().Equal(Channels);
      last.OffsetHz.Should().BeApproximately(400, 15);
    }
  }
}
