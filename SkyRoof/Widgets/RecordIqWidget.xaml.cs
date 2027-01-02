using System.Diagnostics;
using MathNet.Numerics;
using Serilog;
using VE3NEA;

namespace SkyRoof
{
  // these namespaces have many names in common with System.Drawing, inside the braces they come first
  using System.Windows;
  using System.Windows.Controls;
  using System.Windows.Media;
  using System.Windows.Threading;

  // the button and the timer on the title bar, records the full bandwidth of the SDR
  public partial class RecordIqWidget : UserControl
  {
    private const int SAVED_MESSAGE_SECONDS = 5;

    public Context ctx = null!;
    private readonly DispatcherTimer timer = new();
    private readonly DispatcherTimer messageTimer = new();
    private volatile RawSignalRecorder? recorder;

    public RecordIqWidget()
    {
      InitializeComponent();

      timer.Interval = TimeSpan.FromMilliseconds(500);
      timer.Tick += (s, e) => ShowProgress();

      messageTimer.Interval = TimeSpan.FromSeconds(SAVED_MESSAGE_SECONDS);
      messageTimer.Tick += (s, e) => ShowMessage(null);
    }




    //----------------------------------------------------------------------------------------------
    //                                        commands
    //----------------------------------------------------------------------------------------------
    private void RecordBtn_Click(object sender, RoutedEventArgs e)
    {
      if (recorder == null) Start();
      else Stop();
    }

    private void OpenFolderMNU_Click(object sender, RoutedEventArgs e)
    {
      try
      {
        string folder = Directory.CreateDirectory(ctx.Settings.Recorder.GetRawCaptureFolder()).FullName;
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose();
      }
      catch (Exception ex)
      {
        Log.Error(ex, "Unable to open the captures folder");
        ShowMessage(ex.Message);
      }
    }




    //----------------------------------------------------------------------------------------------
    //                                        record
    //----------------------------------------------------------------------------------------------
    private void Start()
    {
      if (ctx.Sdr == null || !ctx.Sdr.IsRunning())
      {
        ShowMessage("The SDR is not running");
        return;
      }

      try
      {
        var info = ctx.Sdr.Info;
        string? satelliteName = ctx.SatelliteSelector.SelectedSatellite?.name;
        string fileName = RawSignalRecorder.BuildFileName(DateTime.UtcNow, ctx.FrequencyControl.GetSdrRfCenter(), info.SampleRate);
        string description = FormattableString.Invariant($"Made by {Utils.GetVersionString()}. {info.Name}, filter {info.HardwareBandwidth / 1e6:0.###} MHz");
        if (ctx.Sdr.CanChangeGain) description += FormattableString.Invariant($", gain {info.Gain:0.#} dB");
        if (satelliteName != null) description += $", satellite {satelliteName}";
        string folder = ctx.Settings.Recorder.GetRawCaptureFolder();
        Directory.CreateDirectory(folder);
        var newRecorder = new RawSignalRecorder(Path.Combine(folder, fileName), info.SampleRate, info.Name, description);
        newRecorder.Finished += Recorder_Finished;
        recorder = newRecorder;
        Log.Information($"I/Q recording started: {newRecorder.BaseFileName}, {info.SampleRate} S/s");
      }
      catch (Exception ex)
      {
        Log.Error(ex, "Error starting I/Q recording");
        ShowMessage(ex.Message);
        return;
      }

      RecordBtn.Background = Brushes.LightCoral;
      RecordBtn.Foreground = Brushes.Black; // fixed: on a light color
      RecordLabel.Text = "Stop";
      ShowMessage("");
      ShowProgress();
      timer.Start();
    }

    // also called when the SDR is stopped, it may come back with another sampling rate
    internal void Stop()
    {
      if (recorder == null) return;

      // enabled again when all data are in the file
      RecordBtn.IsEnabled = false;
      recorder.Stop();
    }

    // called in the writer thread
    private void Recorder_Finished(object? sender, EventArgs e)
    {
      Dispatcher.BeginInvoke(() => EndRecording((RawSignalRecorder)sender!));
    }

    private void EndRecording(RawSignalRecorder finished)
    {
      // the program is closing
      if (finished != recorder) return;

      recorder = null;
      timer.Stop();
      finished.Dispose();
      LogResult(finished);

      RecordBtn.ClearValue(BackgroundProperty);
      RecordBtn.ClearValue(ForegroundProperty);
      RecordBtn.IsEnabled = true;
      RecordLabel.Text = "Record I/Q";

      // an error stays on the screen until the next recording
      if (finished.Error != null) ShowMessage($"Recording stopped: {finished.Error}");
      else
      {
        ShowMessage($"Saved {FormatProgress(finished)}");
        messageTimer.Start();
      }
      StatusLabel.ToolTip = finished.BaseFileName + RawSignalRecorder.DATA_EXTENSION;
    }

    // waits until the data are saved
    internal void Close()
    {
      timer.Stop();
      messageTimer.Stop();
      if (recorder is not { } current) return;

      recorder = null;
      current.Dispose();
      LogResult(current);
    }

    // all samples from the SDR, before any processing. Called in the SDR thread
    internal void AddSamples(DataEventArgs<Complex32> e)
    {
      recorder?.AddSamples(e, ctx.FrequencyControl.GetSdrRfCenter());
    }

    private static void LogResult(RawSignalRecorder recorder)
    {
      Log.Information($"I/Q recording ended: {recorder.SamplesWritten} samples saved, {recorder.SamplesDropped} dropped");
    }




    //----------------------------------------------------------------------------------------------
    //                                        display
    //----------------------------------------------------------------------------------------------
    private void ShowProgress()
    {
      if (recorder is not { } current) return;
      StatusLabel.Text = FormatProgress(current);
      StatusLabel.ToolTip = current.BaseFileName + RawSignalRecorder.DATA_EXTENSION;
    }

    private static string FormatProgress(RawSignalRecorder recorder)
    {
      var duration = recorder.Duration;
      string text = duration.TotalHours < 1 ? $"{duration:mm\\:ss}" : $"{(int)duration.TotalHours}:{duration:mm\\:ss}";
      double megabytes = recorder.BytesWritten / 1e6;
      text += megabytes < 1000 ? $"   {megabytes:0} MB" : $"   {megabytes / 1000:0.0} GB";
      if (recorder.SamplesDropped > 0) text += "   disk too slow, data lost";
      return text;
    }

    // null hides the text
    private void ShowMessage(string? text)
    {
      messageTimer.Stop();
      StatusLabel.Text = text ?? "";
      StatusLabel.ToolTip = null;
      StatusLabel.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }
  }
}
