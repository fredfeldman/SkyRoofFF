using System.ComponentModel;

namespace SkyRoof
{
  // these namespaces have many names in common with System.Drawing, inside the braces they come first
  using System.Windows;
  using System.Windows.Controls;
  using UILibrary.Wpf.Controls;

  // Everything that is needed to use the IC-9700 via the network, in one place. The same settings are in the CAT section
  // of the Settings window
  internal partial class Ic9700SetupDialog : DialogWindow
  {
    private readonly Context? ctx;
    private readonly CatSettings Settings;
    private readonly Ic9700Setup Setup;
    private CancellationTokenSource? Testing;

    internal Ic9700SetupDialog(Context ctx) : this(ctx.Settings.Cat)
    {
      this.ctx = ctx;
    }

    internal Ic9700SetupDialog(CatSettings settings)
    {
      InitializeComponent();

      Settings = settings;
      Setup = new(settings);

      RxCheckBox.IsChecked = Setup.UseForRx;
      TxCheckBox.IsChecked = Setup.UseForTx;
      AudioCheckBox.IsChecked = Setup.Network.ReceiveAudio;
      HostTextBox.Text = Setup.Network.Host;
      UserTextBox.Text = Setup.Network.UserName;
      ControlPortTextBox.Text = Setup.Network.ControlPort.ToString();
      CivPortTextBox.Text = Setup.Network.CivPort.ToString();
      AudioPortTextBox.Text = Setup.Network.AudioPort.ToString();

      // the password is never shown
      if (Setup.Network.Password != "") Field.SetLabel(PasswordTextBox, "Password (saved, leave empty to keep it)");

      UpdateControls();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
      base.OnClosing(e);
      Testing?.Cancel();
    }




    //----------------------------------------------------------------------------------------------
    //                                        fields
    //----------------------------------------------------------------------------------------------
    private void ReadFields()
    {
      Setup.UseForRx = RxCheckBox.IsChecked == true;
      Setup.UseForTx = TxCheckBox.IsChecked == true;
      Setup.Network.ReceiveAudio = AudioCheckBox.IsChecked == true;
      Setup.Network.Host = HostTextBox.Text.Trim();
      Setup.Network.UserName = UserTextBox.Text.Trim();
      if (PasswordTextBox.Password != "") Setup.Network.Password = PasswordTextBox.Password;
      Setup.Network.ControlPort = ReadPort(ControlPortTextBox);
      Setup.Network.CivPort = ReadPort(CivPortTextBox);
      Setup.Network.AudioPort = ReadPort(AudioPortTextBox);
    }

    // 0 if the port is not valid
    private static ushort ReadPort(TextBox box) => ushort.TryParse(box.Text.Trim(), out ushort port) ? port : (ushort)0;

    private void UpdateControls()
    {
      ReadFields();
      AudioCheckBox.IsEnabled = Setup.UseForRx;
      ShowStatus(Setup.ReplacesOther(Settings) ? "The IC-9700 will be used instead of rigctld or skycatd" : "");
    }

    private void ShowStatus(string text, string brush = "Ui.Brush.TextSecondary")
    {
      StatusLabel.Text = text;
      StatusLabel.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    private bool Validate()
    {
      ReadFields();
      string? error = Setup.GetError();
      if (error == null) return true;

      if (error.Contains("ports")) PortsExpander.IsExpanded = true;
      ShowStatus(error, "Ui.Brush.Danger");
      return false;
    }




    //----------------------------------------------------------------------------------------------
    //                                        buttons
    //----------------------------------------------------------------------------------------------
    private void CheckBox_Click(object sender, RoutedEventArgs e) => UpdateControls();

    private async void TestBtn_Click(object sender, RoutedEventArgs e)
    {
      if (!Validate()) return;

      using var testing = new CancellationTokenSource();
      Testing = testing;
      EnableControls(false);
      ShowStatus("Connecting...");

      // the radio accepts one connection at a time
      ctx?.CatControl.SuspendNetwork();

      try
      {
        var (ok, message) = await Task.Run(() => Setup.Test(testing.Token));
        ShowStatus(message, ok ? "Ui.Brush.Success" : "Ui.Brush.Danger");
      }
      finally
      {
        Testing = null;
        ctx?.CatControl.ResumeNetwork();
        EnableControls(true);
      }
    }

    private void EnableControls(bool enable)
    {
      Fields.IsEnabled = enable;
      TestBtn.IsEnabled = enable;
      OkBtn.IsEnabled = enable;
    }

    private void OkBtn_Click(object sender, RoutedEventArgs e)
    {
      ReadFields();

      // the fields may stay empty if the radio is not used
      if ((Setup.UseForRx || Setup.UseForTx) && !Validate()) return;

      Setup.SaveTo(Settings);
      DialogResult = true;
      if (ctx == null) return;

      ctx.CatControl.ApplySettings();
      ctx.MainWindow.ShowCatStatus();
    }
  }
}
