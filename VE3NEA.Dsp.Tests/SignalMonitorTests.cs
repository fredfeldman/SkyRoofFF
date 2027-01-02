using System.Collections.Concurrent;
using FluentAssertions;
using MathNet.Numerics;
using SkyRoof;
using Xunit;
using Xunit.Abstractions;

namespace VE3NEA.Dsp.Tests
{
  public class SignalMonitorTests(ITestOutputHelper output)
  {
    private const double LOW = SignalMonitor.LOW_HZ, HIGH = SignalMonitor.HIGH_HZ;
    private const int RATE = 2_000_000;
    private static readonly DateTime T0 = new(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);




    // ----------------------------------------------------------------------------------------------------
    //                                            scanner
    // ----------------------------------------------------------------------------------------------------
    // level: relative to the noise in 370 Hz. Width 0 is a carrier, otherwise the signal is a band of noise
    private record struct TestSignal(double Hz, double LevelDb, double WidthHz = 0);

    private static Complex32[] MakeSamples(double center, double seconds, params TestSignal[] signals)
    {
      var random = new Random(1);
      var samples = new Complex32[(int)(RATE * seconds)];
      for (int i = 0; i < samples.Length; i++) samples[i] = Gauss(random);

      foreach (var signal in signals)
      {
        double step = 2 * Math.PI * (signal.Hz - center) / RATE;
        double power = Math.Pow(10, signal.LevelDb / 10) * 2 / RATE * (signal.WidthHz == 0 ? 370 : signal.WidthHz);
        if (signal.WidthHz == 0)
          for (int i = 0; i < samples.Length; i++) samples[i] += Complex32.FromPolarCoordinates((float)Math.Sqrt(power), (float)(step * i % (2 * Math.PI)));
        else
        {
          // random symbols at the rate that is equal to the bandwidth
          int length = (int)(RATE / signal.WidthHz);
          Complex32 symbol = default;
          for (int i = 0; i < samples.Length; i++)
          {
            if (i % length == 0) symbol = Gauss(random) * (float)Math.Sqrt(power / 2);
            samples[i] += symbol * Complex32.FromPolarCoordinates(1, (float)(step * i % (2 * Math.PI)));
          }
        }
      }
      return samples;
    }

    private static Complex32 Gauss(Random random)
    {
      double r = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())), a = 2 * Math.PI * random.NextDouble();
      return new((float)(r * Math.Cos(a)), (float)(r * Math.Sin(a)));
    }

    private static List<BandSignal[]> Scan(double center, Complex32[] samples, double usable = 1_800_000)
    {
      var results = new BlockingCollection<BandSignal[]>();
      using var scanner = new BandScanner(RATE, usable, LOW, HIGH) { CenterFrequency = center };
      scanner.Scanned += (utc, signals) => results.Add(signals);

      // the first half a second is skipped
      int expected = (int)((double)samples.Length / RATE - 0.6);
      var list = new List<BandSignal[]>();
      const int BLOCK = 65536;
      for (int i = 0; i + BLOCK <= samples.Length; i += BLOCK)
      {
        scanner.StartProcessing(new DataEventArgs<Complex32> { Data = samples[i..(i + BLOCK)], Count = BLOCK, Utc = T0 });
        Thread.Sleep(5);
      }
      while (list.Count < expected && results.TryTake(out var signals, 5000)) list.Add(signals);
      return list;
    }

    [Fact]
    public void Noise_HasNoSignals()
    {
      var found = Scan(137_500_000, MakeSamples(137_500_000, 5));
      found.Count.Should().BeGreaterThan(2);
      found.Should().OnlyContain(signals => signals.Length == 0);
    }

    [Fact]
    public void Signals_AreFoundAndMeasured()
    {
      TestSignal[] expected = [new(137_100_000, 8, 72_000), new(137_300_000, 20), new(137_460_000, 12, 4_800), new(137_475_000, 9), new(137_900_000, 30)];
      var found = Scan(137_500_000, MakeSamples(137_500_000, 5, expected));
      found.Count.Should().BeGreaterThan(2);

      foreach (var signals in found)
      {
        foreach (var s in signals) output.WriteLine($"{s.FrequencyHz:F0}  {s.BandwidthHz:F0} Hz  {s.LevelDb:F1} dB");
        signals.Should().HaveCount(expected.Length);
        for (int i = 0; i < expected.Length; i++)
        {
          signals[i].FrequencyHz.Should().BeApproximately(expected[i].Hz, expected[i].WidthHz > 10_000 ? 1500 : 250);
          if (expected[i].WidthHz == 0) signals[i].LevelDb.Should().BeApproximately(expected[i].LevelDb, 2);
        }
        signals[0].BandwidthHz.Should().BeInRange(50_000, 200_000);
        signals[1].BandwidthHz.Should().BeLessThan(1500);
      }
    }

    // only a part of such a signal is above the threshold, and every second it is another part
    [Theory]
    [InlineData(4.5)]
    [InlineData(6)]
    [InlineData(12)]
    public void WeakModulatedSignal_IsCentered(double level)
    {
      var found = Scan(137_500_000, MakeSamples(137_500_000, 9, new TestSignal(137_663_000, level, 4_800))).Where(s => s.Length > 0).Select(s => s[0]).ToArray();
      output.WriteLine(string.Join("  ", found.Select(s => $"{s.FrequencyHz - 137_663_000:F0} ({s.BandwidthHz:F0})")));
      found.Length.Should().BeGreaterThan(3);
      found.Should().OnlyContain(s => Math.Abs(s.FrequencyHz - 137_663_000) < 350);
    }

    [Fact]
    public void SignalsOutsideOfTheBand_AreIgnored()
    {
      Scan(137_500_000, MakeSamples(137_500_000, 3, new TestSignal(136_900_000, 30), new(138_200_000, 30)))
        .Should().NotBeEmpty().And.OnlyContain(signals => signals.Length == 0);

      // the SDR receives something else
      Scan(145_500_000, MakeSamples(145_500_000, 3, new TestSignal(145_400_000, 30))).Should().BeEmpty();
      BandScanner.GetCoverage(137_000_000, 1_000_000, LOW, HIGH).Should().Be((LOW, 137_500_000));
    }




    // ----------------------------------------------------------------------------------------------------
    //                                            tracker
    // ----------------------------------------------------------------------------------------------------
    [Fact]
    public void Tracker_FollowsSignals()
    {
      var tracker = new SignalTracker();
      for (int t = 0; t < 100; t++)
      {
        var found = new List<BandSignal> { new(137_500_000 - 30 * t, 300, 20), new(137_510_000, 300, 10) };
        // a click
        if (t == 50) found.Add(new(137_800_000, 300, 10));
        // fading
        if (t is > 60 and < 75) found.RemoveAt(0);
        tracker.Add(T0.AddSeconds(t), found);
      }

      tracker.Signals.Should().HaveCount(2).And.OnlyContain(s => s.IsActive);
      tracker.Signals.First().FrequencyHz.Should().Be(137_500_000 - 30 * 99);
      tracker.Signals.First().Samples.Should().HaveCount(86);

      for (int t = 100; t < 140; t++) tracker.Add(T0.AddSeconds(t), []);
      tracker.Signals.Should().HaveCount(2).And.OnlyContain(s => !s.IsActive);
    }




    // ----------------------------------------------------------------------------------------------------
    //                                           classifier
    // ----------------------------------------------------------------------------------------------------
    // passes right overhead and to the side, at the height of 750 km
    private class TestPass(string name, double culminationSeconds, double distanceKm, params long[] frequencies)
    {
      private const double SPEED = 7.0;
      public readonly SatnogsDbSatellite Satellite = new()
      {
        name = name,
        Transmitters = frequencies.Select(f => new SatnogsDbTransmitter { downlink_low = f, description = "TX", alive = true }).ToList()
      };

      public double? GetFactor(DateTime utc)
      {
        double x = SPEED * ((utc - T0).TotalSeconds - culminationSeconds);
        if (Math.Abs(x) > 2800) return null;
        return SPEED * x / Math.Sqrt(x * x + distanceKm * distanceKm) / SdrConst.SPEED_OF_LIGHT;
      }
    }

    private static SignalAnalysis Analyze(Func<double, double> frequency, int seconds, double noiseHz, params TestPass[] passes)
    {
      var random = new Random(5);
      var classifier = new SignalClassifier((satellite, utc) => passes.First(p => p.Satellite == satellite).GetFactor(utc));
      var satellites = passes.Select(p => p.Satellite).ToArray();

      TrackedSignal? signal = null;
      for (int t = 0; t < seconds; t++)
      {
        var found = new BandSignal(frequency(t) + noiseHz * Gauss(random).Real, 5000, 15);
        if (signal == null) signal = new(T0, found);
        else signal.Add(T0.AddSeconds(t), found);
        if (t % 5 == 0) signal.Analysis = classifier.Analyze(signal, satellites);
      }
      return signal!.Analysis;
    }

    private static Func<double, double> SignalOf(TestPass pass, double nominal) => t => nominal * (1 - pass.GetFactor(T0.AddSeconds(t))!.Value);

    [Theory]
    [InlineData(200, 10)]
    [InlineData(200, 150)]
    [InlineData(60, 50)]
    [InlineData(350, 50)]
    public void KnownSatellite_IsFound(double culmination, double noiseHz)
    {
      var right = new TestPass("RIGHT", culmination, 900, 137_460_000, 137_713_000);
      // the same frequency, but another time
      var wrong = new TestPass("WRONG", culmination + 200, 1200, 137_460_000);
      var analysis = Analyze(SignalOf(right, 137_460_400), 240, noiseHz, wrong, right);

      output.WriteLine($"{analysis.Motion} {analysis.Identity} {analysis.Satellite?.name} {analysis.NominalHz:F0} error {analysis.ErrorHz:F0} change {analysis.ChangeHz:F0}");
      analysis.Identity.Should().Be(SignalIdentity.Known);
      analysis.Motion.Should().Be(SignalMotion.Doppler);
      analysis.Satellite!.name.Should().Be("RIGHT");
      analysis.Transmitter!.downlink_low.Should().Be(137_460_000);
      analysis.NominalHz.Should().BeApproximately(137_460_400, 150);
      analysis.ChangeHz.Should().BeLessThan(-300);
    }

    [Fact]
    public void SatelliteOnUnlistedFrequency_IsFound()
    {
      var right = new TestPass("RIGHT", 150, 900, 137_460_000);
      var wrong = new TestPass("WRONG", 350, 1500, 137_663_000);
      var analysis = Analyze(SignalOf(right, 137_663_000 + 8000), 300, 50, wrong, right);
      analysis.Identity.Should().Be(SignalIdentity.Unlisted);
      analysis.Satellite!.name.Should().Be("RIGHT");
      analysis.Transmitter.Should().BeNull();
    }

    [Fact]
    public void UnknownSatellite_IsNotNamed()
    {
      var unknown = new TestPass("UNKNOWN", 150, 900);
      var other = new TestPass("OTHER", 380, 1500, 137_460_000);
      var analysis = Analyze(SignalOf(unknown, 137_460_000), 300, 50, other);
      analysis.Motion.Should().Be(SignalMotion.Doppler);
      analysis.Identity.Should().Be(SignalIdentity.Unknown);
      analysis.Satellite.Should().BeNull();
    }

    [Fact]
    public void SatelliteWithWrongStart_IsFound()
    {
      // the first 30 seconds are measured too low, as when the signal is fading in
      var pass = new TestPass("SAT", 200, 900, 137_663_000);
      var signal = SignalOf(pass, 137_663_000);
      var analysis = Analyze(t => signal(t) - (t < 30 ? 1000 : 0), 180, 50, pass);
      analysis.Identity.Should().Be(SignalIdentity.Known);
      analysis.NominalHz.Should().BeApproximately(137_663_000, 150);
    }

    [Fact]
    public void LocalSignal_IsNotSatellite()
    {
      // a satellite with this frequency is above the horizon
      var pass = new TestPass("SAT", 120, 900, 137_460_000);
      var analysis = Analyze(t => 137_460_000, 240, 30, pass);
      analysis.Motion.Should().Be(SignalMotion.Steady);
      analysis.Identity.Should().Be(SignalIdentity.Unknown);

      analysis = Analyze(t => 137_460_000 + 5 * t, 240, 30, pass);
      analysis.Motion.Should().Be(SignalMotion.Drifting);
      analysis.Identity.Should().Be(SignalIdentity.Unknown);
    }

    [Fact]
    public void ShortSignal_IsNotCertain()
    {
      var pass = new TestPass("SAT", 1, 900, 137_460_000);
      var analysis = Analyze(SignalOf(pass, 137_460_000), 8, 30, pass);
      analysis.Motion.Should().Be(SignalMotion.Unknown);
      analysis.Identity.Should().Be(SignalIdentity.Possible);
    }
  }
}
