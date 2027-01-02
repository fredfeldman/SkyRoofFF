namespace SkyRoof
{
  public record struct SignalSample(DateTime Utc, double FrequencyHz, double LevelDb);

  /// <summary>One signal, from the time when it has appeared</summary>
  public class TrackedSignal
  {
    // half an hour, longer than a pass of a low orbit satellite
    private const int MAX_SAMPLES = 1800;

    private readonly List<SignalSample> samples = new();

    public IReadOnlyList<SignalSample> Samples => samples;
    public DateTime StartUtc { get; }
    public DateTime LastUtc { get; private set; }
    public double FrequencyHz { get; private set; }
    public double BandwidthHz { get; private set; }
    public double LevelDb { get; private set; }
    public double MaxLevelDb { get; private set; }
    public bool IsActive { get; internal set; } = true;
    /// <summary>It has been present long enough to be shown</summary>
    public bool IsReported { get; internal set; }
    public SignalAnalysis Analysis { get; set; } = SignalAnalysis.None;

    public TrackedSignal(DateTime utc, BandSignal signal)
    {
      StartUtc = utc;
      MaxLevelDb = signal.LevelDb;
      BandwidthHz = signal.BandwidthHz;
      Add(utc, signal);
    }

    public void Add(DateTime utc, BandSignal signal)
    {
      LastUtc = utc;
      FrequencyHz = signal.FrequencyHz;
      LevelDb = signal.LevelDb;
      MaxLevelDb = Math.Max(MaxLevelDb, signal.LevelDb);
      // it is different every second in a modulated signal
      BandwidthHz += 0.1 * (signal.BandwidthHz - BandwidthHz);

      samples.Add(new(utc, signal.FrequencyHz, signal.LevelDb));
      if (samples.Count > MAX_SAMPLES) samples.RemoveAt(0);
    }
  }




  /// <summary>Follows the signals from one second to another while their frequencies change</summary>
  public class SignalTracker
  {
    private const int MIN_SAMPLES = 5;
    private static readonly TimeSpan ReportWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(30);
    private const double MIN_GATE_HZ = 1500;
    // the signals that are present now and then, such as the local interference, continue the same entry
    private const double REVIVAL_HZ = 500;
    private const int MAX_SIGNALS = 500;

    private readonly List<TrackedSignal> signals = new();

    public IEnumerable<TrackedSignal> Signals => signals.Where(s => s.IsReported);

    public void Clear() => signals.Clear();

    public void Add(DateTime utc, IEnumerable<BandSignal> found)
    {
      var free = found.OrderByDescending(s => s.LevelDb).ToList();
      var active = signals.Where(s => s.IsActive).ToList();

      // the closest pairs first
      var pairs = active.SelectMany(signal => free.Select(item => (signal, item, distance: Math.Abs(item.FrequencyHz - signal.FrequencyHz))))
        .Where(pair => pair.distance <= GetGate(pair.signal)).OrderBy(pair => pair.distance).ToArray();
      var updated = new HashSet<TrackedSignal>();
      foreach (var (signal, item, _) in pairs)
      {
        if (updated.Contains(signal) || !free.Contains(item)) continue;
        signal.Add(utc, item);
        updated.Add(signal);
        free.Remove(item);
      }

      foreach (var item in free)
      {
        // a part of a wide signal that has faded in the middle
        if (updated.Concat(active).Any(s => s.BandwidthHz > 5000 && Math.Abs(item.FrequencyHz - s.FrequencyHz) < s.BandwidthHz / 2)) continue;

        var previous = signals.LastOrDefault(s => !s.IsActive && s.Analysis.Motion == SignalMotion.Steady &&
          Math.Abs(s.FrequencyHz - item.FrequencyHz) < REVIVAL_HZ);
        if (previous != null)
        {
          previous.IsActive = true;
          previous.Add(utc, item);
        }
        else
          signals.Add(new(utc, item));
      }

      Update(utc);
    }

    private static double GetGate(TrackedSignal signal) => Math.Max(MIN_GATE_HZ, 0.3 * signal.BandwidthHz);

    private void Update(DateTime utc)
    {
      foreach (var signal in signals.Where(s => s.IsActive))
      {
        if (utc - signal.LastUtc > MaxGap) signal.IsActive = false;
        else if (!signal.IsReported)
          signal.IsReported = signal.Samples.Count(s => utc - s.Utc <= ReportWindow) >= MIN_SAMPLES;
      }

      // noise and clicks
      signals.RemoveAll(s => !s.IsActive && !s.IsReported);

      while (signals.Count > MAX_SIGNALS)
      {
        int index = signals.FindIndex(s => !s.IsActive);
        if (index < 0) break;
        signals.RemoveAt(index);
      }
    }
  }
}
