using System.ComponentModel;

namespace SkyRoof
{
  public class RecorderSettings
  {
    public const string DEFAULT_RAW_CAPTURE_FOLDER = @"C:\Captures";

    [DisplayName("I/Q Captures Folder")]
    [Description("The folder where the Record I/Q button on the title bar saves the files. It is created if it does not exist")]
    [DefaultValue(DEFAULT_RAW_CAPTURE_FOLDER)]
    public string RawCaptureFolder { get; set; } = DEFAULT_RAW_CAPTURE_FOLDER;

    // the user may clear the setting
    internal string GetRawCaptureFolder()
    {
      return string.IsNullOrWhiteSpace(RawCaptureFolder) ? DEFAULT_RAW_CAPTURE_FOLDER : RawCaptureFolder.Trim();
    }

    public override string ToString() { return string.Empty; }
  }
}
