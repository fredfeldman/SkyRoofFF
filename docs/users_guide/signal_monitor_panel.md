# Signal Monitor Panel

The Signal Monitor looks for **all signals between 137 and 138 MHz**, no matter which satellite is selected. It measures
how the frequency of each signal changes, compares that with the Doppler shift of the satellites that are above the
horizon, and tells if the signal is known.

To open the panel, click on **View / Signal Monitor** in the main menu.

## Starting

1. Click on **Tune SDR**. The SDR is tuned to 137.5 MHz in the Terrestrial mode, the selected satellite is no longer
   tracked. This is not needed if the SDR receives the band already. The button does not work with a transverter.
2. Tick the **Monitor 137 - 138 MHz** box.

The monitor works all the time while the SDR receives the band, even if the panel is closed. If you select a satellite
on another band, the SDR is tuned there and the monitor waits. If only a part of the band is received, the frequencies
are shown next to the check box. The list is not saved when the program is closed.

## The Table

- **MHz** - the frequency as it is received, with the Doppler shift;
- **Level** - the level above the noise now, or the best one after the signal has ended;
- **Width** - the bandwidth of the signal;
- **Start**, **Duration**, **Now** - when the signal appeared, how long it was present, and if it is present now;
- **Hz/s** - how fast the frequency changes;
- **Shift, Hz** - how much the frequency has changed since the signal appeared, but not more than in 10 minutes;
- **Doppler** - what this change looks like:
  - **measuring** - it is too early to tell;
  - **satellite** - the frequency goes down, as that of a passing satellite;
  - **none** - the frequency does not change. This is a local signal or a geostationary satellite;
  - **drifting** - the frequency changes, but not as that of a satellite;
- **Signal** - what it is:
  - **satellite and transmitter** - the frequency is in the database, and the Doppler shift is that of the satellite;
  - **satellite and transmitter with a question mark** - the frequency is in the database, but the Doppler shift has not
    changed enough yet to be sure;
  - **probably a satellite, frequency not in the database** - the Doppler shift fits only this satellite, but it has no
    transmitter on this frequency in the database;
  - **unknown**.

Hover the mouse over a signal to see the frequency without the Doppler shift and other details.

## How Sure It Is

- It takes one or two minutes to tell a satellite from a local signal, and at least three minutes to find a satellite
  whose frequency is not in the database. Low passes take longer.
- When the frequency is not in the database, the satellite is found only by its orbit. Sometimes the name is wrong,
  especially if the satellite is not in the database at all, or if several satellites fly close together.
- Download the latest TLE and [calibrate](calibrating_ppm_correction.md) the SDR. With old orbits the Doppler shift does
  not fit, with a wrong calibration the transmitter is not found.
- When two satellites use the same frequency at the same time, they are seen as one signal.

## Settings

The settings are in the **Signal Monitor** section of the [Settings](settings_window.md) window:

- **Enabled** - same as the check box in the panel;
- **Minimum Signal, dB** - how strong a signal must be to be detected. Increase it if there are signals in the list that
  you do not see on the waterfall. The values below 3 are not used.
