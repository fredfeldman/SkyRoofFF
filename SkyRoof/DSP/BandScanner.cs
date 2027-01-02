using MathNet.Numerics;
using VE3NEA;

namespace SkyRoof
{
  /// <summary>A signal found in the spectrum of one second</summary>
  /// <param name="FrequencyHz">The center of the power of the signal</param>
  /// <param name="LevelDb">The highest level relative to the noise, in dB</param>
  public record struct BandSignal(double FrequencyHz, double BandwidthHz, double LevelDb);

  /// <summary>Finds once a second all signals between two frequencies in the whole bandwidth of the SDR</summary>
  public class BandScanner : ThreadedProcessor<Complex32>
  {
    private const double TARGET_BIN_HZ = 122;
    // the carriers, and the signals as wide as the voice or wider
    private const double NARROW_HZ = 370, WIDE_HZ = 4000;
    // the signals that are closer to each other than this are one signal
    private const double MAX_GAP_HZ = 1500;
    private const double MIN_POWER_RATIO = 1.7;
    // the noise is not the same on all frequencies. The wide signals must fit in the window with enough space around
    private const double NOISE_STEP_HZ = 50_000, NOISE_WINDOW_HZ = 400_000;
    private const double NOISE_PERCENTILE = 0.25;
    // after the SDR is retuned, the samples of the previous frequency are still coming
    private const double SETTLING_SECONDS = 0.5;

    private readonly double SampleRate, BinHz;
    private readonly int FftSize, BlocksPerUpdate;
    private readonly Fft<Complex32> Fft;
    private readonly float[] Window;
    private readonly Complex32[] Buffer;
    private readonly double[] Power;
    private int SampleCount, BlockCount;
    private long SamplesToSkip;
    private double CurrentCenter;
    private double centerFrequency;

    public readonly double LowHz, HighHz, UsableBandwidth;

    /// <summary>The frequency of the SDR, may be changed from any thread</summary>
    public double CenterFrequency { get => Volatile.Read(ref centerFrequency); set => Volatile.Write(ref centerFrequency, value); }
    public double MinLevelDb = 5;

    /// <summary>Called in the thread of the scanner, the array is empty if there are no signals</summary>
    public event Action<DateTime, BandSignal[]>? Scanned;

    public BandScanner(double sampleRate, double usableBandwidth, double lowHz, double highHz)
    {
      SampleRate = sampleRate;
      UsableBandwidth = Math.Min(usableBandwidth, sampleRate);
      (LowHz, HighHz) = (lowHz, highHz);

      FftSize = 1 << Math.Max(8, (int)Math.Round(Math.Log2(sampleRate / TARGET_BIN_HZ)));
      BinHz = sampleRate / FftSize;
      BlocksPerUpdate = Math.Max(1, (int)Math.Round(BinHz));

      Fft = new(FftSize);
      Window = MathNet.Numerics.Window.Blackman(FftSize).Select(w => (float)w).ToArray();
      Buffer = new Complex32[FftSize];
      Power = new double[FftSize];
    }

    public override void Dispose()
    {
      base.Dispose();
      Fft.Dispose();
    }

    /// <summary>The part of the band that the SDR receives, Low is not below High if there is none</summary>
    public static (double Low, double High) GetCoverage(double center, double usableBandwidth, double lowHz, double highHz) =>
      (Math.Max(lowHz, center - usableBandwidth / 2), Math.Min(highHz, center + usableBandwidth / 2));

    protected override void Process(DataEventArgs<Complex32> args)
    {
      double center = CenterFrequency;
      if (center != CurrentCenter)
      {
        CurrentCenter = center;
        SampleCount = BlockCount = 0;
        SamplesToSkip = (long)(SampleRate * SETTLING_SECONDS);
      }

      if (SamplesToSkip > 0) { SamplesToSkip -= args.Count; return; }

      int position = 0;
      while (position < args.Count)
      {
        int count = Math.Min(FftSize - SampleCount, args.Count - position);
        Array.Copy(args.Data, position, Buffer, SampleCount, count);
        position += count;
        SampleCount += count;
        if (SampleCount < FftSize) break;

        SampleCount = 0;
        AddBlock();
        if (++BlockCount < BlocksPerUpdate) continue;

        BlockCount = 0;
        var signals = FindSignals();
        if (signals != null) Scanned?.Invoke(args.Utc, signals);
      }
    }

    private void AddBlock()
    {
      for (int i = 0; i < FftSize; i++) Fft.InputData[i] = Buffer[i] * Window[i];
      Fft.Execute();

      if (BlockCount == 0) Array.Clear(Power);
      int half = FftSize / 2;
      // in the order of the frequency
      for (int i = 0; i < FftSize; i++) Power[i] += Fft.OutputData[(i + half) % FftSize].MagnitudeSquared;
    }

    private double BinToHz(double bin) => CurrentCenter + (bin - FftSize / 2) * BinHz;
    private int HzToBin(double hz) => (int)Math.Round((hz - CurrentCenter) / BinHz) + FftSize / 2;




    //----------------------------------------------------------------------------------------------
    //                                       find signals
    //----------------------------------------------------------------------------------------------
    // null if it is not possible to tell if there are signals
    private BandSignal[]? FindSignals()
    {
      var (low, high) = GetCoverage(CurrentCenter, UsableBandwidth, LowHz, HighHz);
      if (high <= low) return null;

      int first = Math.Max(0, HzToBin(low)), last = Math.Min(FftSize - 1, HzToBin(high));
      var noise = EstimateNoise(first, last);
      if (noise == null) return null;

      // relative to the noise
      int count = last - first + 1;
      var level = new double[count];
      for (int i = 0; i < count; i++) level[i] = Power[first + i] / noise[i];

      var sums = new double[count + 1];
      for (int i = 0; i < count; i++) sums[i + 1] = sums[i] + level[i];
      var narrow = Smooth(sums, NARROW_HZ);
      var wide = Smooth(sums, WIDE_HZ);
      double threshold = Math.Pow(10, MinLevelDb / 10);

      var regions = new List<(int Start, int End)>();
      int maxGap = (int)Math.Round(MAX_GAP_HZ / BinHz);
      int start = -1, end = -1;
      for (int i = 0; i <= count; i++)
      {
        bool isSignal = i < count && (narrow[i] >= threshold || wide[i] >= threshold);
        if (isSignal)
        {
          if (start < 0) start = i;
          end = i;
        }
        else if (start >= 0 && (i == count || i - end > maxGap))
        {
          regions.Add((start, end));
          start = -1;
        }
      }

      var signals = new BandSignal[regions.Count];
      for (int i = 0; i < signals.Length; i++)
      {
        // up to the next signal
        int min = i == 0 ? 0 : (regions[i - 1].End + regions[i].Start) / 2;
        int max = i == signals.Length - 1 ? count - 1 : (regions[i].End + regions[i + 1].Start) / 2;
        signals[i] = Measure(level, narrow, regions[i].Start, regions[i].End, min, max, first);
      }
      return signals;
    }

    private double[] Smooth(double[] sums, double widthHz)
    {
      int half = Math.Max(0, (int)Math.Round((widthHz / BinHz - 1) / 2));
      int count = sums.Length - 1;
      var result = new double[count];
      for (int i = 0; i < count; i++)
      {
        int from = Math.Max(0, i - half), to = Math.Min(count, i + half + 1);
        result[i] = (sums[to] - sums[from]) / (to - from);
      }
      return result;
    }

    private BandSignal Measure(double[] level, double[] narrow, int start, int end, int min, int max, int firstBin)
    {
      double peak = 0;
      for (int i = start; i <= end; i++) peak = Math.Max(peak, narrow[i]);

      // the edges of a modulated signal are weaker than the threshold
      int margin = (int)Math.Round(MAX_GAP_HZ / BinHz / 2);
      int from = Math.Max(min, start - margin), to = Math.Min(max, end + margin);
      var (total, center) = FindCenter(level, from, to);

      // only a part of a weak modulated signal is above the threshold, its center is not that of the signal. Look at
      // the whole width, but only if there is more power in it: for a carrier, that would only add noise
      int halfWidth = (int)Math.Round(WIDE_HZ / BinHz);
      if (to - from < 2 * halfWidth)
      {
        double middle = center;
        int wideFrom = from, wideTo = to;
        double wideTotal = total;
        for (int pass = 0; pass < 3; pass++)
        {
          wideFrom = Math.Max(min, (int)middle - halfWidth);
          wideTo = Math.Min(max, (int)middle + halfWidth);
          (wideTotal, middle) = FindCenter(level, wideFrom, wideTo);
        }

        if (wideTotal > MIN_POWER_RATIO * total) (start, end, total, center) = (wideFrom, wideTo, wideTotal, middle);
        else (start, end) = (from, to);
      }
      else (start, end) = (from, to);

      // 95% of the power
      int low = start, high = end;
      double sum = 0;
      for (int i = start; i <= end; i++)
      {
        sum += level[i] - 1;
        if (sum < total * 0.025) low = i + 1;
        if (sum >= total * 0.975) { high = i; break; }
      }

      return new(BinToHz(firstBin + center), Math.Max(1, high - low + 1) * BinHz, 10 * Math.Log10(Math.Max(1e-3, peak)));
    }

    private static (double Total, double Center) FindCenter(double[] level, int from, int to)
    {
      double total = 0, moment = 0;
      for (int i = from; i <= to; i++)
      {
        // some of these are negative, otherwise the noise would move the center
        double excess = level[i] - 1;
        total += excess;
        moment += excess * i;
      }
      return (total, total > 0 ? Math.Clamp(moment / total, from, to) : (from + to) / 2d);
    }

    // for every bin. The average of the noise, but found from the part of the spectrum that has no signals
    private double[]? EstimateNoise(int first, int last)
    {
      int usableFirst = Math.Max(0, HzToBin(CurrentCenter - UsableBandwidth / 2));
      int usableLast = Math.Min(FftSize - 1, HzToBin(CurrentCenter + UsableBandwidth / 2));
      int halfWindow = (int)(NOISE_WINDOW_HZ / BinHz / 2);
      int stepCount = Math.Max(1, (int)Math.Ceiling((last - first) * BinHz / NOISE_STEP_HZ));

      var points = new double[stepCount + 1];
      for (int p = 0; p <= stepCount; p++)
      {
        int middle = first + (int)((long)(last - first) * p / stepCount);
        int from = Math.Max(usableFirst, middle - halfWindow), to = Math.Min(usableLast, middle + halfWindow);
        var sorted = Power.AsSpan(from, to - from + 1).ToArray();
        Array.Sort(sorted);
        points[p] = sorted[(int)(sorted.Length * NOISE_PERCENTILE)];
        if (!(points[p] > 0) || double.IsInfinity(points[p])) return null;
      }

      // the percentile is below the average, the power of the noise has the gamma distribution
      double correction = 1 - 0.674 / Math.Sqrt(BlocksPerUpdate);

      var noise = new double[last - first + 1];
      for (int i = 0; i < noise.Length; i++)
      {
        double position = noise.Length == 1 ? 0 : (double)i * stepCount / (noise.Length - 1);
        int p = Math.Min((int)position, stepCount - 1);
        noise[i] = (points[p] + (points[p + 1] - points[p]) * (position - p)) / correction;
      }
      return noise;
    }
  }
}
