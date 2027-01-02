# SkyRoof FF

SkyRoof FF is a fork of [SkyRoof](https://github.com/VE3NEA/SkyRoof) by VE3NEA, based on version 1.60. See
[Changes in This Fork](#changes-in-this-fork) for the differences.

- [Download](https://github.com/fredfeldman/SkyRoofFF/releases)
- [User's Guide](docs/users_guide/README.md)
- [Report a problem](https://github.com/fredfeldman/SkyRoofFF/issues)

**Please do not report problems with SkyRoof FF to the author of the original.** If you are not sure whose
problem it is, report it here.

For the original project, please see:

- [SkyRoof Website](https://ve3nea.github.io/SkyRoof)
- [SkyRoof Discussion Group](https://groups.google.com/g/skyroof)

<center><br><br>

![SkyRoof](docs/images/skyroof_icon.png)

</center>

## Changes in This Fork

The website, the discussion group and the installers of the original project do not cover these changes.

**Separate from the original**

- SkyRoof FF has its own name, installer and [data folder](docs/users_guide/data_folder.md), both programs can be
  installed on the same computer. The settings, the QSO log and the satellite data of the original are copied when
  SkyRoof FF is started for the first time;
- the program checks for new versions of the fork, not of the original. The first two numbers of the version are
  those of the original, the third one is the release of the fork.

**User interface**

- the whole user interface is converted from Windows Forms to WPF, with the controls and the dark and light
  themes of [UILibrary](https://github.com/fredfeldman/UILibrary), see [the migration notes](docs/wpf-migration.md);
- the waterfall is a panel in the center of the window. Other panels can be docked there too, as tabs or above and
  below the waterfall. The side panels can be collapsed to the edge of the window;
- the window layout is saved in a new setting. The panels that were open in the original version are opened again,
  but their positions are not kept;
- easier keyboard entry in the QSO Entry panel: Enter saves the QSO, and the focus returns to the callsign;
- names for screen readers on the sliders, lists and fields.

**Radios**

- [network control of the IC-9700](docs/users_guide/setting_up_cat_control.md#ic-9700-via-the-network), without rigctld,
  skycatd or a USB cable, set up in one window. The audio received by the radio can be played too. Receiver control
  and audio are tested with a real radio, transmitting and the satellite mode only with a simulated one;
- [BladeRF support](docs/users_guide/setting_up_sdr.md), receive only;
- [AntSDR E200 support](docs/users_guide/setting_up_sdr.md#antsdr-e200), over the network, receive only;
- the HackRF gain is now set correctly above 65 dB.

**Telemetry**

- [Meteor pictures](docs/users_guide/receive_meteor.md). The LRPT signal of the Meteor weather satellites on 137 MHz is
  decoded in the Telemetry panel, and the pictures are saved as PNG files. Not yet tested with a satellite;
- [Orbcomm decoder](docs/users_guide/telemetry_panel.md#orbcomm) for the 137-138 MHz downlink. It shows the signal
  quality, the position reported by the satellite, the list of channels and the packet statistics. Tested with
  signals received from the satellites. The messages of the subscribers are only counted, never shown or saved;
- [signals that are not in the database](docs/users_guide/satellite_transmitters_panel.md#signals-that-are-not-in-the-database)
  can be added to a satellite, then they are tracked and decoded like the others;
- [reception log](docs/users_guide/reception_log_panel.md): when and which satellites were received, separate from
  the QSO log;
- [signal monitor](docs/users_guide/signal_monitor_panel.md): finds all signals between 137 and 138 MHz, and tells by
  the Doppler shift and the database what they are.

**Fixes**

- the waterfall scale could be up to 1.5 MHz off after the SDR was started;
- the waterfall stopped while a slider was being dragged, and showed old signals at wrong frequencies after
  the SDR was retuned;
- the SDR could stop when the spectrum analyzer was replaced, and a block of samples could be lost when
  the FT4 or telemetry decoder was;
- changing a control of the frequency widget in the Terrestrial or No Uplink state no longer resets the saved
  corrections of the satellite.

## Building The Solution

To build SkyRoof FF, open the solution in Visual Studio 2026 and click on Build in the menu.
