using System.Net.Sockets;
using Serilog;
using VE3NEA;

namespace SkyRoof
{
  // What the user enters in the IC-9700 Setup dialog: the network settings of the radio, and whether it is used
  public class Ic9700Setup
  {
    public bool UseForRx { get; set; }
    public bool UseForTx { get; set; }
    public IcomNetworkSettings Network { get; }

    public Ic9700Setup(CatSettings settings)
    {
      UseForRx = IsUsed(settings.RxCat);
      UseForTx = IsUsed(settings.TxCat);
      Network = Utils.DeepClone(settings.Ic9700);
    }

    private static bool IsUsed(CatRadioSettings radio) => radio.Enabled && radio.Connection == CatConnection.Ic9700Network;

    // rigctld or skycatd is in use, and will not be after the changes are saved
    public bool ReplacesOther(CatSettings settings)
    {
      return UseForRx && settings.RxCat.Enabled && !IsUsed(settings.RxCat) ||
        UseForTx && settings.TxCat.Enabled && !IsUsed(settings.TxCat);
    }

    // null if there are no errors
    public string? GetError()
    {
      if (string.IsNullOrWhiteSpace(Network.Host)) return "Enter the address of the radio";
      if (string.IsNullOrWhiteSpace(Network.UserName)) return "Enter the user name";
      if (Network.Password == "") return "Enter the password";
      if (Network.ControlPort == 0 || Network.CivPort == 0 || Network.AudioPort == 0) return "The ports must be from 1 to 65535";
      return null;
    }

    public void SaveTo(CatSettings settings)
    {
      settings.Ic9700 = Network;
      SetUsed(settings.RxCat, UseForRx);
      SetUsed(settings.TxCat, UseForTx);
    }

    // rigctld and skycatd stay enabled if the IC-9700 is not used
    private static void SetUsed(CatRadioSettings radio, bool use)
    {
      if (use) radio.Connection = CatConnection.Ic9700Network;
      if (use || IsUsed(radio)) radio.Enabled = use;
    }

    // Connects to the radio, reads the frequency and disconnects, nothing is changed in the radio. Takes seconds,
    // called on a worker thread. The radio must not be in use by this program
    public (bool Ok, string Message) Test(CancellationToken token)
    {
      using var link = new IcomLink(Network, false, new IcomLog(false));

      try
      {
        link.Connect(token);
        var data = CivFrame.GetData(link.Exchange(CivFrame.Build(0x03)));
        string frequency = data.Length == 5 ? $" The radio is on {CivFrame.FromBcd(data) / 1e6:F4} MHz." : "";
        return (true, $"Connected.{frequency}");
      }
      catch (Exception ex) when (ex is IcomException or TimeoutException or SocketException)
      {
        return (false, ex.Message);
      }
      catch (OperationCanceledException) { return (false, "Canceled"); }
      catch (Exception ex)
      {
        Log.Error(ex, "IC-9700 network: the test has failed");
        return (false, $"Unable to connect: {ex.Message}");
      }
    }
  }
}
