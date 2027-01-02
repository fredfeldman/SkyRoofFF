using System.ComponentModel;

namespace SkyRoof
{
  public class SignalMonitorSettings
  {
    [DisplayName("Enabled")]
    [Description("Look for signals all the time while the SDR receives the band. Same as the check box in the Signal Monitor panel")]
    [DefaultValue(false)]
    public bool Enabled { get; set; }

    [DisplayName("Minimum Signal, dB")]
    [Description("The lowest level above the noise at which a signal is detected. Increase it if noise gets into the list")]
    [DefaultValue(5d)]
    public double MinSignalDb { get; set; } = 5;

    public override string ToString() { return string.Empty; }
  }
}
