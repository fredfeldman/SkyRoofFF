using MathNet.Numerics;
using MathNet.Numerics.IntegralTransforms;

namespace SkyRoof
{
  /// <summary>
  /// Demodulates the LRPT downlink of the Meteor-M2 satellites, offset QPSK at 72000 symbols per second.
  /// <para>The square of an offset QPSK signal has two spectral lines, at twice the carrier frequency plus and minus the
  /// symbol rate. The sum of their phases gives the phase of the carrier, the difference gives that of the symbol clock.
  /// The lines are found with an FFT and then followed by two phase locked loops, no decisions are needed.</para>
  /// </summary>
  public class LrptDemodulator
  {
    public const int BAUD = 72000;
    /// <summary>The sampling rate must be higher than this, the signal is 115 kHz wide</summary>
    public const double MIN_SAMPLING_RATE = 180_000;

    private const double ROLL_OFF = 0.6;
    private const int FILTER_SYMBOLS = 8;
    // the correction of the Doppler shift and of the SDR clock may be this much off
    private const double MAX_OFFSET_HZ = 6000;
    private const int SEARCH_SIZE = 65536;
    // both lines must be this many times stronger than the noise around them
    private const double MIN_LINE_POWER = 14;
    private const double MAX_TRACKING_ERROR_HZ = 40;
    private const int LOOP_SAMPLES = 256;
    private const double CARRIER_LOOP_HZ = 15, CLOCK_LOOP_HZ = 4;

    private readonly double SamplingRate;
    private readonly float[] Taps;
    private readonly Complex32[] Delay;
    private int DelayPos;

    private readonly Complex32[] SearchBuffer = new Complex32[SEARCH_SIZE];
    private readonly Complex32[] Squares = new Complex32[SEARCH_SIZE];
    private readonly float[] Window = MathNet.Numerics.Window.Hann(SEARCH_SIZE).Select(v => (float)v).ToArray();
    private int SearchCount;

    // the loops. The phases are in radians, the frequencies in radians per sample
    private double CarrierPhase, CarrierStep, ClockPhase, ClockStep;
    private System.Numerics.Complex UpperLine, LowerLine;
    private double LineLevel;
    private int LoopCount;
    // the correction of the clock phase is spread over the time to the next one. A step could move the phase back over
    // the place where the symbol is taken, and there would be one symbol too many
    private double ClockCorrection;

    private readonly Complex32[] Last = new Complex32[4];
    private float InPhase;
    private double SoftMean, SoftPower;

    /// <summary>The signal is present and followed</summary>
    public bool IsLocked { get; private set; }
    /// <summary>The difference between the received and expected frequencies</summary>
    public double OffsetHz => CarrierStep * SamplingRate / (2 * Math.PI);
    /// <summary>Signal to noise ratio in the symbol bandwidth</summary>
    public double SnrDb { get; private set; }

    /// <summary>The in-phase and quadrature parts of a symbol, about +1 or -1 each. It is not known which one is which,
    /// nor what their signs are</summary>
    public event Action<float, float>? SymbolReceived;

    public LrptDemodulator(double samplingRate)
    {
      if (samplingRate < MIN_SAMPLING_RATE) throw new ArgumentException($"Sampling rate {samplingRate} is too low for LRPT");
      SamplingRate = samplingRate;
      Taps = MakeRootRaisedCosine(samplingRate / BAUD, ROLL_OFF, FILTER_SYMBOLS);
      Delay = new Complex32[2 * Taps.Length];
    }

    public static float[] MakeRootRaisedCosine(double samplesPerSymbol, double rollOff, int symbols)
    {
      int half = (int)Math.Ceiling(symbols * samplesPerSymbol);
      var taps = new float[2 * half + 1];
      for (int i = 0; i < taps.Length; i++)
      {
        double t = (i - half) / samplesPerSymbol;
        double x = 4 * rollOff * t;
        double value;
        if (Math.Abs(t) < 1e-9) value = 1 - rollOff + 4 * rollOff / Math.PI;
        else if (Math.Abs(Math.Abs(x) - 1) < 1e-6)
          value = rollOff / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * rollOff))
            + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * rollOff)));
        else value = (Math.Sin(Math.PI * t * (1 - rollOff)) + x * Math.Cos(Math.PI * t * (1 + rollOff)))
            / (Math.PI * t * (1 - x * x));
        taps[i] = (float)(value / samplesPerSymbol);
      }
      return taps;
    }

    public void Process(ReadOnlySpan<Complex32> samples)
    {
      foreach (var sample in samples)
      {
        var filtered = Filter(sample);
        SearchBuffer[SearchCount++] = filtered;
        if (SearchCount == SEARCH_SIZE)
        {
          SearchCount = 0;
          FindSignal();
        }
        if (IsLocked) Track(filtered);
      }
    }

    private Complex32 Filter(Complex32 sample)
    {
      int n = Taps.Length;
      if (--DelayPos < 0) DelayPos = n - 1;
      // two copies, so that the samples are always in one piece
      Delay[DelayPos] = Delay[DelayPos + n] = sample;

      var values = System.Runtime.InteropServices.MemoryMarshal.Cast<Complex32, float>(Delay.AsSpan(DelayPos, n));
      float re = 0, im = 0;
      for (int i = 0; i < n; i++)
      {
        re += Taps[i] * values[2 * i];
        im += Taps[i] * values[2 * i + 1];
      }
      return new Complex32(re, im);
    }




    //----------------------------------------------------------------------------------------------
    //                                       search
    //----------------------------------------------------------------------------------------------
    private void FindSignal()
    {
      for (int i = 0; i < SEARCH_SIZE; i++) Squares[i] = SearchBuffer[i] * SearchBuffer[i] * Window[i];
      Fourier.Forward(Squares, FourierOptions.NoScaling);

      double binHz = SamplingRate / SEARCH_SIZE;
      int maxBin = (int)(2 * MAX_OFFSET_HZ / binHz);
      double noise = (MeanPower(BAUD / binHz, maxBin) + MeanPower(-BAUD / binHz, maxBin)) / 2;
      if (noise == 0) { IsLocked = false; return; }

      double best = 0;
      int bestBin = 0;
      for (int bin = -maxBin; bin <= maxBin; bin++)
      {
        double power = Math.Min(LinePower(bin + BAUD / binHz), LinePower(bin - BAUD / binHz));
        if (power > best) (best, bestBin) = (power, bin);
      }

      if (best < MIN_LINE_POWER * noise) { IsLocked = false; return; }

      // the loops do not find the signal again by themselves when they have lost it
      double foundHz = bestBin * binHz / 2;
      if (IsLocked && Math.Abs(foundHz - OffsetHz) < MAX_TRACKING_ERROR_HZ) return;

      CarrierStep = 2 * Math.PI * foundHz / SamplingRate;
      ClockStep = 2 * Math.PI * BAUD / SamplingRate;
      LineLevel = 0;
      UpperLine = LowerLine = 0;
      LoopCount = 0;
      ClockCorrection = 0;
      IsLocked = true;
    }

    // the line may be between two bins
    private double LinePower(double bin)
    {
      int n = (int)Math.Floor(bin);
      return Math.Max(Power(n), Power(n + 1));
    }

    private double MeanPower(double centerBin, int width)
    {
      double sum = 0;
      for (int i = -width; i <= width; i++) sum += Power((int)centerBin + i);
      return sum / (2 * width + 1);
    }

    private double Power(int bin) => Squares[(bin + SEARCH_SIZE) % SEARCH_SIZE].MagnitudeSquared;




    //----------------------------------------------------------------------------------------------
    //                                       tracking
    //----------------------------------------------------------------------------------------------
    private void Track(Complex32 sample)
    {
      var (sin, cos) = Math.SinCos(CarrierPhase);
      var value = sample * new Complex32((float)cos, (float)-sin);

      var square = value * value;
      var (clockSin, clockCos) = Math.SinCos(ClockPhase);
      var clock = new System.Numerics.Complex(clockCos, clockSin);
      var wide = new System.Numerics.Complex(square.Real, square.Imaginary);
      UpperLine += wide * System.Numerics.Complex.Conjugate(clock);
      LowerLine += wide * clock;
      if (++LoopCount == LOOP_SAMPLES) UpdateLoops();

      Last[0] = Last[1]; Last[1] = Last[2]; Last[2] = Last[3]; Last[3] = value;

      double step = ClockStep + ClockCorrection;
      double nextPhase = ClockPhase + step;
      // the in-phase symbol is where the clock phase is zero, the quadrature one where it is pi
      if (ClockPhase < Math.PI && nextPhase >= Math.PI)
        AddQuadrature(Interpolate((float)((Math.PI - ClockPhase) / step)).Imaginary);
      else if (nextPhase >= 2 * Math.PI)
        InPhase = Interpolate((float)((2 * Math.PI - ClockPhase) / step)).Real;

      ClockPhase = nextPhase >= 2 * Math.PI ? nextPhase - 2 * Math.PI : nextPhase;
      CarrierPhase = Math.IEEERemainder(CarrierPhase + CarrierStep, 2 * Math.PI);
    }

    // The value between the two middle samples of the last four. It is two samples late, see UpdateLoops
    private Complex32 Interpolate(float x)
    {
      float a = -x * (x - 1) * (x - 2) / 6, b = (x + 1) * (x - 1) * (x - 2) / 2;
      float c = -(x + 1) * x * (x - 2) / 2, d = (x + 1) * x * (x - 1) / 6;
      return Last[0] * a + Last[1] * b + Last[2] * c + Last[3] * d;
    }

    private void UpdateLoops()
    {
      LoopCount = 0;
      double level = (UpperLine.Magnitude + LowerLine.Magnitude) / 2;
      LineLevel = LineLevel == 0 ? level : LineLevel + 0.05 * (level - LineLevel);

      // the symbols are taken from the samples that are two sampling periods old
      var delay = System.Numerics.Complex.FromPolarCoordinates(1, 2 * ClockStep);
      double upper = 0, lower = 0;
      if (LineLevel > 0)
      {
        upper = Math.Clamp((UpperLine * System.Numerics.Complex.Conjugate(delay)).Imaginary / LineLevel, -1, 1);
        lower = Math.Clamp((LowerLine * delay).Imaginary / LineLevel, -1, 1);
      }
      UpperLine = LowerLine = 0;

      CarrierPhase += Correct((upper + lower) / 4, CARRIER_LOOP_HZ, ref CarrierStep);
      ClockCorrection = Correct((upper - lower) / 2, CLOCK_LOOP_HZ, ref ClockStep) / LOOP_SAMPLES;

      // the clocks of the satellite and of the SDR are much better than that
      double nominal = 2 * Math.PI * BAUD / SamplingRate;
      ClockStep = Math.Clamp(ClockStep, nominal * (1 - 2e-4), nominal * (1 + 2e-4));
    }

    // second order loop with the damping of 0.7. Returns the correction of the phase
    private double Correct(double error, double bandwidthHz, ref double step)
    {
      double w = bandwidthHz * LOOP_SAMPLES / SamplingRate / 0.53;
      step += w * w * error / LOOP_SAMPLES;
      return 1.4 * w * error;
    }

    private void AddQuadrature(float quadrature)
    {
      // the level of the signal, and how much it varies
      double power = (InPhase * InPhase + quadrature * quadrature) / 2;
      double mean = (Math.Abs(InPhase) + Math.Abs(quadrature)) / 2;
      const double rate = 1e-3;
      SoftMean += (mean - SoftMean) * (SoftMean == 0 ? 1 : rate);
      SoftPower += (power - SoftPower) * (SoftPower == 0 ? 1 : rate);
      if (SoftMean <= 0) return;

      double noise = Math.Max(SoftPower - SoftMean * SoftMean, 1e-3 * SoftPower);
      SnrDb = 10 * Math.Log10(SoftMean * SoftMean / noise);

      SymbolReceived?.Invoke((float)(InPhase / SoftMean), (float)(quadrature / SoftMean));
    }
  }
}
