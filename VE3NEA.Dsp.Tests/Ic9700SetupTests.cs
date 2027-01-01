using FluentAssertions;
using SkyRoof;
using Xunit;

namespace VE3NEA.Dsp.Tests
{
  public class Ic9700SetupTests
  {
    private static CatSettings CreateSettings(bool rx, bool tx, CatConnection connection)
    {
      var settings = new CatSettings();
      (settings.RxCat.Enabled, settings.RxCat.Connection) = (rx, connection);
      (settings.TxCat.Enabled, settings.TxCat.Connection) = (tx, connection);
      return settings;
    }

    [Fact]
    public void Radio_IsEnabled()
    {
      var settings = CreateSettings(false, false, CatConnection.Rigctld);
      var setup = new Ic9700Setup(settings) { UseForRx = true, UseForTx = true };
      setup.Network.Host = "radio";
      settings.Ic9700.Host.Should().BeEmpty("the changes are not saved yet");
      setup.SaveTo(settings);

      settings.Ic9700.Host.Should().Be("radio");
      foreach (var radio in new[] { settings.RxCat, settings.TxCat })
      {
        radio.Enabled.Should().BeTrue();
        radio.Connection.Should().Be(CatConnection.Ic9700Network);
      }
    }

    [Fact]
    public void Radio_IsDisabled()
    {
      var settings = CreateSettings(true, true, CatConnection.Ic9700Network);
      var setup = new Ic9700Setup(settings);
      setup.UseForRx.Should().BeTrue();
      setup.UseForTx.Should().BeTrue();

      setup.UseForTx = false;
      setup.SaveTo(settings);
      settings.RxCat.Enabled.Should().BeTrue();
      settings.TxCat.Enabled.Should().BeFalse();
    }

    [Fact]
    public void Rigctld_IsKeptUnlessReplaced()
    {
      var settings = CreateSettings(true, true, CatConnection.Rigctld);
      var setup = new Ic9700Setup(settings);
      setup.UseForRx.Should().BeFalse();
      setup.ReplacesOther(settings).Should().BeFalse();

      setup.UseForTx = true;
      setup.ReplacesOther(settings).Should().BeTrue();
      setup.SaveTo(settings);

      settings.RxCat.Enabled.Should().BeTrue();
      settings.RxCat.Connection.Should().Be(CatConnection.Rigctld);
      settings.TxCat.Connection.Should().Be(CatConnection.Ic9700Network);
    }

    [Fact]
    public void Errors_AreFound()
    {
      var setup = new Ic9700Setup(new CatSettings());
      setup.GetError().Should().Contain("address");
      setup.Network.Host = "radio";
      setup.GetError().Should().Contain("user name");
      setup.Network.UserName = "user";
      setup.GetError().Should().Contain("password");
      setup.Network.Password = "secret";
      setup.GetError().Should().BeNull();
      setup.Network.CivPort = 0;
      setup.GetError().Should().Contain("ports");
    }

    [Fact]
    public void SavedPassword_IsKept()
    {
      var settings = new CatSettings();
      settings.Ic9700.Password = "secret";
      new Ic9700Setup(settings).SaveTo(settings);
      settings.Ic9700.Password.Should().Be("secret");
    }
  }




  // with a simulated radio on this computer
  public class Ic9700SetupConnectionTests : IDisposable
  {
    private readonly IcomFakeRadio Radio = new();
    private readonly Ic9700Setup Setup;

    public Ic9700SetupConnectionTests() => Setup = new(new CatSettings { Ic9700 = Radio.GetSettings() });

    public void Dispose() => Radio.Dispose();

    [Fact]
    public void Test_OnlyReads()
    {
      Radio.Tune(0, 435_600_000);
      Setup.Test(default).Should().Be((true, $"Connected. The radio is on {435.6:F4} MHz."));
      Radio.Commands.Should().Equal("03");
      Radio.TimesKeyed.Should().Be(0);
      Radio.Logouts.Should().Be(1);
      Radio.IsInUse.Should().BeFalse();
    }

    [Fact]
    public void Test_ReportsWrongPassword()
    {
      Setup.Network.Password = "other";
      var (ok, message) = Setup.Test(default);
      ok.Should().BeFalse();
      message.Should().Contain("password");
    }

    [Fact]
    public void Test_CanBeCanceled()
    {
      using var canceled = new CancellationTokenSource();
      canceled.Cancel();
      Setup.Test(canceled.Token).Ok.Should().BeFalse();
    }
  }
}
