using MathNet.Numerics;
using Serilog;
using VE3NEA;

namespace SkyRoof
{
  /// <summary>
  /// Finds all signals between 137 and 138 MHz, no matter which satellite is selected, and tells what they are.
  /// All methods except ProcessSamples are called in the thread of the user interface.
  /// </summary>
  public class SignalMonitor
  {
    public const double LOW_HZ = 137_000_000, HIGH_HZ = 138_000_000;
    public const double CENTER_HZ = (LOW_HZ + HIGH_HZ) / 2;

    private const int SECONDS_PER_ANALYSIS = 5;
    // a satellite may be received slightly below the horizon
    private const double MIN_ELEVATION = -1.5;
    private static readonly TimeSpan VisibilityPeriod = TimeSpan.FromSeconds(30);

    private readonly Context ctx;
    private readonly SignalTracker Tracker = new();
    private readonly SignalClassifier Classifier;
    private readonly object ScannerLock = new();
    private BandScanner? Scanner;
    private double ScannerRate;

    private SatnogsDbSatellite[] VisibleSatellites = [];
    private DateTime VisibilityUtc;
    private int TickCount;

    /// <summary>In the order of the start time</summary>
    public IEnumerable<TrackedSignal> Signals => Tracker.Signals;
    public event Action? Changed;

    public SignalMonitor(Context ctx)
    {
      this.ctx = ctx;
      Classifier = new(GetDopplerFactor);
    }

    private SignalMonitorSettings Settings => ctx.Settings.SignalMonitor;

    public void Clear()
    {
      Tracker.Clear();
      Changed?.Invoke();
    }




    //----------------------------------------------------------------------------------------------
    //                                         scanner
    //----------------------------------------------------------------------------------------------
    /// <summary>Called once a second. Starts and stops the scanner when the settings or the SDR change</summary>
    public void Tick()
    {
      var sdr = ctx.Sdr;
      bool isNeeded = Settings.Enabled && sdr?.IsRunning() == true;

      if (Scanner != null && (!isNeeded || ScannerRate != sdr!.Info.SampleRate || Scanner.UsableBandwidth != GetUsableBandwidth(sdr)))
        StopScanner();
      if (isNeeded && Scanner == null) StartScanner(sdr!);
      if (Scanner != null) Scanner.MinLevelDb = Math.Max(3, Settings.MinSignalDb);

      // the signals do not end by themselves when nothing comes from the scanner
      if (Scanner == null || !IsInRange) Advance(DateTime.UtcNow, []);
    }

    private static double GetUsableBandwidth(SoapySdrDevice sdr) => Math.Min(sdr.Info.MaxBandwidth, sdr.Info.SampleRate);

    private void StartScanner(SoapySdrDevice sdr)
    {
      ScannerRate = sdr.Info.SampleRate;
      BandScanner scanner = null!;
      // the first time it may take a while to prepare the FFT
      WaitBox.Run(() => scanner = new(ScannerRate, GetUsableBandwidth(sdr), LOW_HZ, HIGH_HZ));
      scanner.CenterFrequency = ctx.FrequencyControl.GetSdrRfCenter();
      scanner.Scanned += Scanner_Scanned;
      lock (ScannerLock) Scanner = scanner;
      Log.Information("Signal monitor started");
    }

    internal void StopScanner()
    {
      var scanner = Scanner;
      if (scanner == null) return;

      // ProcessSamples may be using it in another thread
      lock (ScannerLock) Scanner = null;
      scanner.Scanned -= Scanner_Scanned;
      scanner.Dispose();
      Log.Information("Signal monitor stopped");
    }

    // called from the thread of the SDR
    public void ProcessSamples(DataEventArgs<Complex32> e)
    {
      lock (ScannerLock)
      {
        if (Scanner == null) return;
        Scanner.CenterFrequency = ctx.FrequencyControl.GetSdrRfCenter();
        Scanner.StartProcessing(e);
      }
    }

    // called from the thread of the scanner
    private void Scanner_Scanned(DateTime utc, BandSignal[] signals)
    {
      ctx.MainWindow.Dispatcher.BeginInvoke(() => Advance(utc, signals));
    }

    private bool IsInRange => Coverage is var (low, high) && high > low;

    /// <summary>The part of the band that is received now</summary>
    public (double Low, double High) Coverage => ctx.Sdr == null ? (0, 0) :
      BandScanner.GetCoverage(ctx.FrequencyControl.GetSdrRfCenter(), GetUsableBandwidth(ctx.Sdr), LOW_HZ, HIGH_HZ);

    public string GetStatus()
    {
      if (!Settings.Enabled) return "Off";
      if (ctx.Sdr?.IsRunning() != true) return "The SDR is not running";

      var (low, high) = Coverage;
      if (high <= low) return "The SDR is tuned to another band";
      string range = low <= LOW_HZ && high >= HIGH_HZ ? "" : $"{low / 1e6:F3} - {high / 1e6:F3} MHz only, ";
      int count = Signals.Count(s => s.IsActive);
      return $"Monitoring, {range}signals now: {count}";
    }

    public bool CanTune => ctx.Sdr?.IsRunning() == true && !ctx.Settings.Transverter.SdrOffsetEnabled &&
      ctx.Sdr.IsFrequencySupported(CENTER_HZ);

    /// <summary>Moves the SDR to the middle of the band. The satellite is not tracked after that</summary>
    public void TuneSdr()
    {
      if (!CanTune) return;

      ctx.FrequencyControl.SetTerrestrialFrequency(CENTER_HZ);
      // the SDR is not moved if it receives this frequency already, but the ends of the band may be missing
      if (Coverage is var (low, high) && (low > LOW_HZ || high < HIGH_HZ))
      {
        ctx.Sdr!.Frequency = CENTER_HZ;
        // the slicer has to follow
        ctx.FrequencyControl.SetTerrestrialFrequency(CENTER_HZ);
      }
      ctx.WaterfallPanel?.SetCenterFrequency(CENTER_HZ);
    }




    //----------------------------------------------------------------------------------------------
    //                                         analysis
    //----------------------------------------------------------------------------------------------
    private void Advance(DateTime utc, BandSignal[] found)
    {
      Tracker.Add(utc, found);

      // not all in the same second
      int second = ++TickCount % SECONDS_PER_ANALYSIS;
      var signals = Tracker.Signals.Where(s => s.IsActive).Where((s, index) => s.Analysis == SignalAnalysis.None || index % SECONDS_PER_ANALYSIS == second).ToArray();
      if (signals.Length > 0)
      {
        FindVisibleSatellites(utc);
        foreach (var signal in signals) Analyze(signal);
      }

      Changed?.Invoke();
    }

    private void Analyze(TrackedSignal signal)
    {
      signal.Analysis = Classifier.Analyze(signal, VisibleSatellites);

      // the satellite is gone, and this is the next one on the same frequency
      if (signal.Analysis.IsVerified && GetDopplerFactor(signal.Analysis.Satellite!, signal.LastUtc) == null) signal.IsActive = false;
    }

    private void FindVisibleSatellites(DateTime utc)
    {
      if ((utc - VisibilityUtc).Duration() < VisibilityPeriod) return;
      VisibilityUtc = utc;
      VisibleSatellites = ctx.SatnogsDb.Satellites
        .Where(satellite => satellite.Tle != null && satellite.IsAlive() && GetDopplerFactor(satellite, utc) != null).ToArray();
    }

    private double? GetDopplerFactor(SatnogsDbSatellite satellite, DateTime utc)
    {
      var observation = ctx.SdrPasses.ObserveSatellite(satellite, utc);
      return observation == null || observation.Elevation.Degrees < MIN_ELEVATION ? null : observation.RangeRate / SdrConst.SPEED_OF_LIGHT;
    }

    /// <summary>A signal exactly in the middle of the SDR bandwidth may come from the SDR itself</summary>
    public bool IsSdrCenter(TrackedSignal signal) => signal.BandwidthHz < 1000 && ctx.Sdr != null &&
      Math.Abs(signal.FrequencyHz - ctx.FrequencyControl.GetSdrRfCenter()) < 200;
  }
}
