using System.Collections.ObjectModel;
using Serilog;
using VE3NEA.Clock;

namespace SkyRoof
{
  // these namespaces have many names in common with System.Drawing, inside the braces they come first
  using System.Windows;

  public partial class SignalMonitorPanel : WpfPanel
  {
    public class ItemData : TableItem
    {
      private string frequency = "", level = "", bandwidth = "", start = "", duration = "", active = "", rate = "", change = "", motion = "", source = "";
      private bool IsSdrCenter;

      public readonly TrackedSignal Signal;

      public string Frequency { get => frequency; private set => Set(ref frequency, value); }
      public string Level { get => level; private set => Set(ref level, value); }
      public string Bandwidth { get => bandwidth; private set => Set(ref bandwidth, value); }
      public string Start { get => start; private set => Set(ref start, value); }
      public string Duration { get => duration; private set => Set(ref duration, value); }
      public string Active { get => active; private set => Set(ref active, value); }
      public string Rate { get => rate; private set => Set(ref rate, value); }
      public string Change { get => change; private set => Set(ref change, value); }
      public string Motion { get => motion; private set => Set(ref motion, value); }
      public string Source { get => source; private set => Set(ref source, value); }

      public ItemData(TrackedSignal signal, bool isSdrCenter)
      {
        Signal = signal;
        Update(isSdrCenter);
      }

      public void Update(bool isSdrCenter)
      {
        // the SDR may be retuned after the signal has ended
        if (Signal.IsActive) IsSdrCenter = isSdrCenter;

        var analysis = Signal.Analysis;
        Frequency = $"{Signal.FrequencyHz / 1e6:F4}";
        Level = $"{(Signal.IsActive ? Signal.LevelDb : Signal.MaxLevelDb):F0} dB";
        Bandwidth = $"{Signal.BandwidthHz / 1e3:F1} kHz";
        Start = ClockWidget.Stamp(Signal.StartUtc, "HH:mm:ss");
        var time = Signal.LastUtc - Signal.StartUtc;
        Duration = $"{(int)time.TotalMinutes}:{time.Seconds:D2}";
        Active = Signal.IsActive ? "yes" : "";
        Rate = analysis.RateHz == null ? "" : $"{analysis.RateHz:F1}";
        Change = analysis.ChangeHz == null ? "" : $"{analysis.ChangeHz:F0}";
        Motion = analysis.Motion switch
        {
          SignalMotion.Steady => "none",
          SignalMotion.Doppler => "satellite",
          SignalMotion.Drifting => "drifting",
          _ => Signal.IsActive ? "measuring" : "not known"
        };
        Source = GetSource();
      }

      private string GetSource()
      {
        var analysis = Signal.Analysis;
        string satellite = analysis.Satellite?.name ?? "";
        string transmitter = $"{satellite}, {analysis.Transmitter?.description}";

        return analysis.Identity switch
        {
          SignalIdentity.Known => transmitter,
          SignalIdentity.Unlisted => $"Probably {satellite}, frequency not in the database",
          SignalIdentity.Possible => $"{transmitter}?",
          _ => analysis.Motion switch
          {
            SignalMotion.Steady => IsSdrCenter ? "Unknown, may come from the SDR itself" : "Unknown, local or geostationary",
            SignalMotion.Doppler => "Unknown satellite",
            SignalMotion.Drifting => "Unknown, not a satellite",
            _ => "Unknown"
          }
        };
      }

      public override string GetToolTipText()
      {
        var analysis = Signal.Analysis;
        string text = $"{Source}\n" +
          $"Frequency: {Frequency} MHz\n" +
          $"Best level: {Signal.MaxLevelDb:F1} dB above the noise\n" +
          $"First received: {ClockWidget.Stamp(Signal.StartUtc, "yyyy-MM-dd HH:mm:ss")}\n" +
          $"Last received: {ClockWidget.Stamp(Signal.LastUtc, "yyyy-MM-dd HH:mm:ss")}";

        if (analysis.Satellite != null)
        {
          text += $"\n\nNORAD: {analysis.Satellite.norad_cat_id}\nFrequency without the Doppler shift: {analysis.NominalHz / 1e6:F4} MHz";
          if (analysis.Transmitter != null)
            text += $"\nIn the database: {analysis.Transmitter.DownlinkLow / 1e6:F4} MHz  {analysis.Transmitter.mode}" + (analysis.Transmitter.alive ? "" : "  (not active)");
          text += analysis.IsVerified ? $"\nThe Doppler shift is that of the satellite, the error is {analysis.ErrorHz:F0} Hz"
            : "\nThe Doppler shift has not changed enough to be sure";
        }
        return text;
      }

      // for screen readers
      public override string ToString() => $"{Frequency} MHz, {Source}";
    }

    private readonly Context ctx;
    private readonly SignalMonitor Monitor;
    private readonly ObservableCollection<ItemData> Items = new();

    public SignalMonitorPanel(Context ctx)
    {
      Log.Information("Creating SignalMonitorPanel");
      this.ctx = ctx;
      Monitor = ctx.SignalMonitor;

      InitializeComponent();

      ctx.SignalMonitorPanel = this;
      ctx.Settings.Ui.RestoreColumnWidths("SignalMonitorPanel", Table);
      Table.ItemsSource = Items;
      Monitor.Changed += ShowSignals;
      ShowSignals();
    }

    protected override void OnClosing()
    {
      Log.Information("Closing SignalMonitorPanel");
      Monitor.Changed -= ShowSignals;
      ctx.SignalMonitorPanel = null;
      ctx.Settings.Ui.SaveColumnWidths("SignalMonitorPanel", Table);
    }

    // the latest on top
    private void ShowSignals()
    {
      var signals = Monitor.Signals.ToHashSet();
      for (int i = Items.Count - 1; i >= 0; i--)
        if (!signals.Remove(Items[i].Signal)) Items.RemoveAt(i);
        else Items[i].Update(Monitor.IsSdrCenter(Items[i].Signal));

      foreach (var signal in signals.OrderBy(s => s.StartUtc)) Items.Insert(0, new(signal, Monitor.IsSdrCenter(signal)));
      UpdateStatus();
    }

    // also called once a second, the SDR may be stopped or retuned
    internal void UpdateStatus()
    {
      EnabledCheckBox.IsChecked = ctx.Settings.SignalMonitor.Enabled;
      TuneBtn.IsEnabled = Monitor.CanTune;
      StatusText.Text = Monitor.GetStatus();
    }

    // UTC or local time
    internal void RefreshTimes() => ShowSignals();

    private void EnabledCheckBox_Click(object sender, RoutedEventArgs e)
    {
      ctx.Settings.SignalMonitor.Enabled = EnabledCheckBox.IsChecked == true;
      Monitor.Tick();
      UpdateStatus();
    }

    private void TuneBtn_Click(object sender, RoutedEventArgs e)
    {
      Monitor.TuneSdr();
      UpdateStatus();
    }

    private void ClearBtn_Click(object sender, RoutedEventArgs e)
    {
      Monitor.Clear();
    }
  }
}
