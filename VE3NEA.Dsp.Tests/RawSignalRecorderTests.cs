using System.Runtime.InteropServices;
using FluentAssertions;
using MathNet.Numerics;
using Newtonsoft.Json.Linq;
using SkyRoof;
using Xunit;

namespace VE3NEA.Dsp.Tests
{
  public class RawSignalRecorderTests : IDisposable
  {
    private const int RATE = 4_000_000;
    private const int BLOCK = 131_072;
    private static readonly DateTime T0 = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly string BaseName = Path.Combine(Path.GetTempPath(), $"SkyRoofRawTest-{Guid.NewGuid():N}.raw");

    public void Dispose()
    {
      File.Delete(BaseName + RawSignalRecorder.DATA_EXTENSION);
      File.Delete(BaseName + RawSignalRecorder.META_EXTENSION);
    }

    [Fact]
    public void AllSamples_AreSaved()
    {
      var expected = new List<Complex32>();
      bool finished = false;

      var recorder = new RawSignalRecorder(BaseName, RATE, "SDR", "SAT");
      recorder.Finished += (s, e) => finished = true;
      // the buffer is reused, and the last block is not full, same as in SoapySdrStream
      var args = new DataEventArgs<Complex32> { Data = new Complex32[BLOCK] };
      for (int i = 0; i < 20; i++)
      {
        args.Count = i == 19 ? 1000 : BLOCK;
        for (int k = 0; k < BLOCK; k++) args.Data[k] = new(i + k * 1e-6f, -k);
        expected.AddRange(args.Data.Take(args.Count));
        args.Utc = T0.AddSeconds((double)expected.Count / RATE);
        recorder.AddSamples(args, 137_900_000);
      }
      recorder.Dispose();
      recorder.AddSamples(args, 137_900_000);

      finished.Should().BeTrue();
      recorder.Error.Should().BeNull();
      recorder.SamplesDropped.Should().Be(0);
      recorder.SamplesWritten.Should().Be(expected.Count);

      var bytes = File.ReadAllBytes(BaseName + RawSignalRecorder.DATA_EXTENSION);
      MemoryMarshal.Cast<byte, Complex32>(bytes).SequenceEqual(CollectionsMarshal.AsSpan(expected)).Should().BeTrue();

      var meta = ReadMetadata();
      ((string)meta["global"]!["core:datatype"]!).Should().Be("cf32_le");
      ((double)meta["global"]!["core:sample_rate"]!).Should().Be(RATE);
      meta["captures"]!.Should().HaveCount(1);
      ((double)meta["captures"]![0]!["core:frequency"]!).Should().Be(137_900_000);
      File.ReadAllText(BaseName + RawSignalRecorder.META_EXTENSION).Should().Contain("2027-01-01T12:00:00.000Z");
    }

    [Fact]
    public void RetuningAndGap_StartNewSegments()
    {
      using (var recorder = new RawSignalRecorder(BaseName, RATE, "SDR", "SAT"))
      {
        Add(recorder, 0, 100e6);
        Add(recorder, 1, 100e6);
        Add(recorder, 2, 145e6);
        // the SDR was restarted
        Add(recorder, 500, 145e6);
        Add(recorder, 501, 145e6);
      }

      var captures = ReadMetadata()["captures"]!;
      captures.Select(c => (long)c["core:sample_start"]!).Should().Equal(0, 2 * BLOCK, 3 * BLOCK);
      captures.Select(c => (double)c["core:frequency"]!).Should().Equal(100e6, 145e6, 145e6);
    }

    private static void Add(RawSignalRecorder recorder, int index, double frequency)
    {
      var utc = T0.AddSeconds((index + 1.0) * BLOCK / RATE);
      recorder.AddSamples(new() { Data = new Complex32[BLOCK], Count = BLOCK, Utc = utc }, frequency);
    }

    private JObject ReadMetadata() => JObject.Parse(File.ReadAllText(BaseName + RawSignalRecorder.META_EXTENSION));
  }
}
