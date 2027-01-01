using MathNet.Numerics;
using VE3NEA;

namespace SkyRoof
{
  /// <summary>What has been received of the pass so far. The receiver makes a new one for each update</summary>
  public record LrptReport
  {
    public DateTime StartUtc { get; init; }
    public DateTime LastUtc { get; init; }
    public bool IsLocked { get; init; }
    public double SnrDb { get; init; }
    public double BestSnrDb { get; init; }
    public double OffsetHz { get; init; }
    public int FrameCount { get; init; }
    public int BadFrameCount { get; init; }
    public int CorrectedBytes { get; init; }
    public IReadOnlyList<LrptChannel> Channels { get; init; } = [];
  }




  /// <summary>
  /// Receives the pictures of the Meteor satellites. The signal is wider than the output of the slicer, so it is taken
  /// directly from the SDR. The Doppler correction is that of the slicer.
  /// </summary>
  public unsafe class LrptReceiver : ThreadedProcessor<Complex32>
  {
    private const float STOPBAND_REJECTION_DB = 60;
    private const double SIGNAL_BANDWIDTH = 130_000;
    private const double REPORT_SECONDS = 2;

    private readonly RampedMixer Mixer;
    private readonly int DecimationFactor;
    private readonly double OutputRate;
    private NativeLiquidDsp.msresamp2_crcf* Decimator;
    private readonly FifoBuffer<Complex32> InputBuffer = new();
    private Complex32[] Output = [];

    private readonly LrptDemodulator Demodulator;
    private readonly LrptDeframer Deframer = new();
    private readonly LrptImageDecoder ImageDecoder = new();
    private SlicerTarget? Target;
    private LrptReport Report = new();
    private double SecondsSinceReport;
    private int ReportedFrames;

    /// <summary>There are new parts of the pictures</summary>
    public event Action<LrptReport>? ReportUpdated;
    /// <summary>The reception is over. Sent only if something has been received</summary>
    public event Action<LrptReport>? ReportCompleted;

    /// <summary>The sampling rate of the SDR is high enough for the signal</summary>
    public static bool IsRateSupported(double samplingRate) => samplingRate >= LrptDemodulator.MIN_SAMPLING_RATE;

    public double SamplingRate { get; }

    public LrptReceiver(double samplingRate)
    {
      SamplingRate = samplingRate;
      Mixer = new RampedMixer(samplingRate);

      int stageCount = (int)Math.Floor(Math.Log2(samplingRate / LrptDemodulator.MIN_SAMPLING_RATE));
      DecimationFactor = 1 << stageCount;
      OutputRate = samplingRate / DecimationFactor;
      if (stageCount > 0) Decimator = NativeLiquidDsp.msresamp2_crcf_create(NativeLiquidDsp.LiquidResampType.LIQUID_RESAMP_DECIM,
        (uint)stageCount, (float)Math.Min(0.45, SIGNAL_BANDWIDTH / 2 / OutputRate), 0, STOPBAND_REJECTION_DB);

      Demodulator = new LrptDemodulator(OutputRate);
      Demodulator.SymbolReceived += Deframer.AddSymbol;
      Deframer.FrameReceived += ImageDecoder.AddFrame;
    }

    /// <summary>Where the signal is, relative to the center frequency of the SDR</summary>
    public void SetTarget(SlicerTarget? target)
    {
      if (target == null || ReferenceEquals(target, Target)) return;
      Target = target;
      Mixer.SetTarget(target.OffsetHz, target.RateHzPerSec);
    }

    protected override void Process(DataEventArgs<Complex32> args)
    {
      fixed (Complex32* pData = args.Data) Mixer.MixDown(pData, args.Count);
      ReadOnlySpan<Complex32> samples = Decimator == null ? args.Data.AsSpan(0, args.Count) : Decimate(args);
      Demodulator.Process(samples);

      SecondsSinceReport += samples.Length / OutputRate;
      if (SecondsSinceReport < REPORT_SECONDS) return;
      SecondsSinceReport = 0;
      if (Deframer.FrameCount == ReportedFrames) return;

      UpdateReport(args.Utc);
      ReportUpdated?.Invoke(Report);
    }

    private ReadOnlySpan<Complex32> Decimate(DataEventArgs<Complex32> args)
    {
      InputBuffer.Append(args.Data, args.Count);
      int count = InputBuffer.Count / DecimationFactor;
      if (Output.Length < count) Output = new Complex32[count];

      fixed (Complex32* pInput = InputBuffer.Data)
      fixed (Complex32* pOutput = Output)
        for (int i = 0; i < count; i++)
          NativeLiquidDsp.msresamp2_crcf_execute(Decimator, pInput + i * DecimationFactor, out pOutput[i]);

      InputBuffer.Dump(count * DecimationFactor);
      return Output.AsSpan(0, count);
    }

    private void UpdateReport(DateTime utc)
    {
      ReportedFrames = Deframer.FrameCount;
      Report = new LrptReport
      {
        StartUtc = Report.FrameCount == 0 ? utc : Report.StartUtc,
        LastUtc = utc,
        IsLocked = Demodulator.IsLocked,
        SnrDb = Demodulator.SnrDb,
        BestSnrDb = Report.FrameCount == 0 ? Demodulator.SnrDb : Math.Max(Report.BestSnrDb, Demodulator.SnrDb),
        OffsetHz = Demodulator.OffsetHz,
        FrameCount = Deframer.FrameCount,
        BadFrameCount = Deframer.BadFrameCount,
        CorrectedBytes = Deframer.CorrectedBytes,
        Channels = ImageDecoder.GetChannels()
      };
    }

    public override void Dispose()
    {
      // stops the thread
      base.Dispose();

      if (Deframer.FrameCount > ReportedFrames) UpdateReport(DateTime.UtcNow);
      if (Report.FrameCount > 0) ReportCompleted?.Invoke(Report);
      Report = new();
      ReportedFrames = Deframer.FrameCount;

      Mixer.Dispose();
      if (Decimator != null) NativeLiquidDsp.msresamp2_crcf_destroy(Decimator);
      Decimator = null;
    }
  }
}
