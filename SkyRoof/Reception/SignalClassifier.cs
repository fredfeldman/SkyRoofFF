namespace SkyRoof
{
  /// <summary>How the frequency of a signal changes</summary>
  public enum SignalMotion
  {
    /// <summary>Too early to tell</summary>
    Unknown,
    /// <summary>A local signal, or a geostationary satellite</summary>
    Steady,
    /// <summary>The frequency goes down, as that of a satellite</summary>
    Doppler,
    /// <summary>The frequency changes, but not as that of a satellite</summary>
    Drifting
  }

  public enum SignalIdentity
  {
    Unknown,
    /// <summary>There is a transmitter on this frequency, but the Doppler shift is not verified yet</summary>
    Possible,
    /// <summary>A transmitter from the database, its Doppler shift is the same</summary>
    Known,
    /// <summary>The Doppler shift is that of the satellite, but there is no such frequency in the database</summary>
    Unlisted
  }

  /// <param name="RateHz">The change of the frequency, Hz per second</param>
  /// <param name="ChangeHz">The change of the frequency since the signal has appeared</param>
  /// <param name="NominalHz">The frequency without the Doppler shift, if the satellite is found</param>
  /// <param name="ErrorHz">How much the signal deviates from the prediction</param>
  public record SignalAnalysis(SignalMotion Motion, SignalIdentity Identity, double? RateHz = null, double? ChangeHz = null,
    SatnogsDbSatellite? Satellite = null, SatnogsDbTransmitter? Transmitter = null, double? NominalHz = null, double? ErrorHz = null)
  {
    public static readonly SignalAnalysis None = new(SignalMotion.Unknown, SignalIdentity.Unknown);

    /// <summary>The Doppler shift has been compared with the prediction</summary>
    public bool IsVerified => Identity is SignalIdentity.Known or SignalIdentity.Unlisted;
  }

  /// <summary>Tells the satellites from the local signals by the Doppler shift, and finds which satellite it is</summary>
  public class SignalClassifier
  {
    /// <summary>Range rate divided by the speed of light, null if the satellite is below the horizon or has no orbit</summary>
    public delegate double? GetDopplerFactor(SatnogsDbSatellite satellite, DateTime utc);

    private const int BIN_SECONDS = 5;
    // ten minutes. The satellites use the same frequencies one after another
    private const int MAX_BINS = 120;
    private const int MIN_BINS = 4;
    // the error of the SDR and of the frequency in the database
    private const double MAX_OFFSET_HZ = 2500;
    // these are not the frequencies but the bands allocated to the satellite
    private const double MAX_TRANSMITTER_RANGE_HZ = 100_000;
    // the shift has to change this much, otherwise it says nothing
    private const double MIN_CHANGE_HZ = 300;
    private const double MAX_STEADY_CHANGE_HZ = 100;
    // the orbital elements may be a few days old
    private const double MAX_ERROR_HZ = 150;
    // a satellite at the height of 200 km, right overhead, at 138 MHz
    private const double MAX_RATE_HZ = 150;
    private static readonly TimeSpan MinSteadyTime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MinDopplerTime = TimeSpan.FromMinutes(1);
    // to find the satellite only by the Doppler shift
    private static readonly TimeSpan MinUnlistedTime = TimeSpan.FromMinutes(3);
    private const double MIN_UNLISTED_CHANGE_HZ = 2000;
    private const double MAX_UNLISTED_ERROR = 0.01;

    private readonly record struct Point(DateTime Utc, double Seconds, double Hz);
    private record Match(SatnogsDbSatellite Satellite, SatnogsDbTransmitter? Transmitter, double NominalHz, double ErrorHz, double PredictedChangeHz, bool IsVerified);

    private readonly GetDopplerFactor GetFactor;

    public SignalClassifier(GetDopplerFactor getFactor)
    {
      GetFactor = getFactor;
    }

    /// <param name="satellites">All satellites that may be above the horizon</param>
    public SignalAnalysis Analyze(TrackedSignal signal, IReadOnlyList<SatnogsDbSatellite> satellites)
    {
      var previous = signal.Analysis;
      var points = MakePoints(signal.Samples);
      if (points.Length == 0) return previous;

      var (rate, change, noise) = FitMotion(points);
      bool isMeasured = points.Length >= MIN_BINS;
      double? shownRate = isMeasured ? rate : null, shownChange = isMeasured ? change : null;

      // near the end of the pass there is not much of the signal left to compare
      if (previous.IsVerified) return previous with { RateHz = shownRate, ChangeHz = shownChange };

      var duration = points[^1].Utc - points[0].Utc;
      bool isSignificant = isMeasured && Math.Abs(change) >= MIN_CHANGE_HZ && Math.Abs(change) > 4 * noise;
      var motion = SignalMotion.Unknown;
      if (isSignificant && duration >= MinDopplerTime)
      {
        // the shift of a satellite always goes down. If it goes both ways, it was not measured well
        if (change < 0 && rate < 0 && change > -MAX_RATE_HZ * duration.TotalSeconds) motion = SignalMotion.Doppler;
        else if (change < 0 == rate < 0) motion = SignalMotion.Drifting;
      }
      else if (isMeasured && duration >= MinSteadyTime && Math.Abs(change) < Math.Max(MAX_STEADY_CHANGE_HZ, noise)) motion = SignalMotion.Steady;

      // from the database
      double tolerance = Math.Max(MAX_OFFSET_HZ, 0.05 * signal.BandwidthHz);
      var known = satellites.SelectMany(satellite => MatchTransmitters(satellite, points, noise, tolerance)).ToArray();

      // at the beginning of the pass the signal is too weak to measure its frequency well
      if (isMeasured && !known.Any(m => m.IsVerified) && points.Length >= 4 * MIN_BINS)
        known = known.Concat(satellites.SelectMany(satellite => MatchTransmitters(satellite, points[(points.Length / 2)..], noise, tolerance))
          .Where(m => m.IsVerified)).ToArray();

      var best = isMeasured ? known.Where(m => m.IsVerified).OrderBy(m => m.ErrorHz).ThenBy(DistanceHz).FirstOrDefault() : null;
      if (best != null) return MakeAnalysis(SignalMotion.Doppler, SignalIdentity.Known, best);

      // there is a satellite on this frequency, but the shift that it should have now is not there
      var possible = known.Where(m => !isMeasured || IsPossible(m)).OrderBy(DistanceHz).FirstOrDefault();

      if (motion == SignalMotion.Doppler)
      {
        // one of the others
        var matches = satellites.Select(satellite => MatchOrbit(satellite, points, noise)).OfType<Match>()
          .Where(m => m.IsVerified).OrderBy(m => m.ErrorHz).Take(2).ToArray();
        // dozens of satellites are above the horizon, and there is no frequency to confirm the choice. Only a long
        // curve that fits one of them, and no other, is good enough
        bool isCertain = matches.Length > 0 && duration >= MinUnlistedTime && Math.Abs(change) >= MIN_UNLISTED_CHANGE_HZ &&
          matches[0].ErrorHz < MAX_UNLISTED_ERROR * Math.Abs(change) &&
          (matches.Length == 1 || matches[1].ErrorHz > 3 * matches[0].ErrorHz);
        if (isCertain) return MakeAnalysis(motion, SignalIdentity.Unlisted, matches[0]);
      }

      if (possible != null && motion != SignalMotion.Drifting) return MakeAnalysis(motion, SignalIdentity.Possible, possible);
      return new(motion, SignalIdentity.Unknown, shownRate, shownChange);


      // the shift either has not changed enough to tell, or the satellite is geostationary
      bool IsPossible(Match match) => Math.Abs(match.PredictedChangeHz - change) < Math.Max(MIN_CHANGE_HZ / 2, 3 * noise);

      SignalAnalysis MakeAnalysis(SignalMotion motion, SignalIdentity identity, Match match) =>
        new(motion, identity, shownRate, shownChange, match.Satellite, match.Transmitter, match.NominalHz, match.ErrorHz);
    }

    private static double DistanceHz(Match match) => Math.Abs(match.NominalHz - match.Transmitter!.DownlinkLow);




    //----------------------------------------------------------------------------------------------
    //                                        frequency
    //----------------------------------------------------------------------------------------------
    // the frequency of a modulated signal is not the same every second
    private static Point[] MakePoints(IReadOnlyList<SignalSample> samples)
    {
      if (samples.Count == 0) return [];

      var end = samples[^1].Utc;
      var groups = samples.Where(s => (end - s.Utc).TotalSeconds < MAX_BINS * BIN_SECONDS)
        .GroupBy(s => (int)((end - s.Utc).TotalSeconds / BIN_SECONDS)).OrderByDescending(g => g.Key).Select(g => g.ToArray()).ToArray();
      var start = groups[0][0].Utc;

      return groups.Select(group =>
      {
        var utc = group[0].Utc + TimeSpan.FromSeconds(group.Average(s => (s.Utc - group[0].Utc).TotalSeconds));
        return new Point(utc, (utc - start).TotalSeconds, Median(group.Select(s => s.FrequencyHz)));
      }).ToArray();
    }

    // the last rate, the whole change, and how much one point deviates from a smooth curve
    private static (double Rate, double Change, double Noise) FitMotion(Point[] points)
    {
      if (points.Length < MIN_BINS) return (0, 0, double.PositiveInfinity);

      var x = points.Select(p => p.Seconds).ToArray();
      var y = points.Select(p => p.Hz - points[0].Hz).ToArray();

      // the shift of a pass is an S-shaped curve
      int order = Math.Min(3, points.Length / 4);
      var curve = MathNet.Numerics.Polynomial.Fit(x, y, Math.Max(1, order));
      double noise = 1.4826 * Median(x.Zip(y, (a, b) => Math.Abs(b - curve.Evaluate(a))));
      double change = curve.Evaluate(x[^1]) - curve.Evaluate(x[0]);

      // the last minute
      int count = Math.Max(MIN_BINS, points.Count(p => points[^1].Seconds - p.Seconds <= 60));
      double rate = MathNet.Numerics.Fit.Line(x[^count..], y[^count..]).Item2;
      return (rate, change, noise);
    }

    private static double Median(IEnumerable<double> values)
    {
      var sorted = values.Order().ToArray();
      int middle = sorted.Length / 2;
      return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }




    //----------------------------------------------------------------------------------------------
    //                                       satellites
    //----------------------------------------------------------------------------------------------
    private IEnumerable<Match> MatchTransmitters(SatnogsDbSatellite satellite, Point[] points, double noise, double tolerance)
    {
      // the shift is a few kHz, most of the satellites have nothing near this frequency
      var transmitters = satellite.Transmitters.Where(tx => tx.downlink_low != null &&
        (tx.downlink_high ?? tx.downlink_low) - tx.downlink_low <= MAX_TRANSMITTER_RANGE_HZ &&
        Math.Abs(tx.DownlinkLow - points[^1].Hz) < tolerance + 5e-5 * points[^1].Hz).ToArray();
      if (transmitters.Length == 0) yield break;

      var match = MatchOrbit(satellite, points, noise);
      if (match == null) yield break;

      foreach (var transmitter in transmitters.OrderByDescending(tx => tx.alive))
        if (Math.Abs(transmitter.DownlinkLow - match.NominalHz) <= tolerance)
          yield return match with { Transmitter = transmitter };
    }

    private Match? MatchOrbit(SatnogsDbSatellite satellite, Point[] points, double noise)
    {
      // below the horizon
      if (GetFactor(satellite, points[^1].Utc) == null || GetFactor(satellite, points[0].Utc) == null) return null;

      int step = (points.Length + 29) / 30;
      var nominal = new List<double>();
      var received = new List<double>();
      var shift = new List<double>();
      for (int i = (points.Length - 1) % step; i < points.Length; i += step)
      {
        double? factor = GetFactor(satellite, points[i].Utc);
        if (factor == null) return null;
        received.Add(points[i].Hz);
        nominal.Add(points[i].Hz / (1 - factor.Value));
        shift.Add(-points[i].Hz * factor.Value);
      }

      double nominalHz = Median(nominal);
      double error = Spread(nominal), steadyError = Spread(received);
      double predictedChange = shift[^1] - shift[0];

      bool isVerified = nominal.Count >= MIN_BINS && Math.Abs(predictedChange) >= MIN_CHANGE_HZ &&
        error < Math.Max(MAX_ERROR_HZ, 3 * noise) && error < 0.4 * steadyError;
      return new(satellite, null, nominalHz, error, predictedChange, isVerified);
    }

    private static double Spread(List<double> values)
    {
      double median = Median(values);
      // a few wrong points do not matter
      var squares = values.Select(v => (v - median) * (v - median)).Order().Take(Math.Max(1, values.Count * 9 / 10)).ToArray();
      return Math.Sqrt(squares.Average());
    }
  }
}
