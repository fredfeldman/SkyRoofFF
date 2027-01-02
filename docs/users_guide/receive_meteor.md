# Receive Meteor Pictures

The Russian weather satellites **METEOR M2-3** and **METEOR M2-4** send pictures of the Earth all the time, in the
137 MHz band. The signal is called LRPT, Low Rate Picture Transmission. SkyRoof receives it with the SDR and shows
the pictures in the [Telemetry](telemetry_panel.md) panel while the satellite passes, no other program is needed.

> [!NOTE]
> This function has not yet been tested with a satellite.

## What You Need

- an SDR with a sampling rate of at least 180 kHz. The signal is 120 kHz wide;
- an antenna for 137 MHz. A V-dipole or a QFH antenna in an open place is enough. The signal has right-hand circular
  polarization.

## Receiving a Pass

1. Open the Telemetry panel from the **View / Telemetry** menu.

2. Select the satellite in the [Satellite Selector](satellite_selector.md), and its **LRPT** transmitter on
   137.900 or 137.100 MHz. The satellite uses only one of the frequencies, and this changes from time to time. The
   signal is easy to see on the [waterfall](waterfall_display.md): it looks like a wide band of noise with sharp edges.

3. Make sure that the SDR is running, and wait for the satellite. The pictures appear below the pass in the panel after
   the first data are received, and get longer until the end of the pass.

The satellites can also send at 80000 symbols per second. SkyRoof decodes only the rate of 72000. The database has a
transmitter for each of the rates, it does not matter which of the two you select.

## The Pictures

There is a picture for each channel of the scanner that the satellite sends, usually three of them:

| Channel | Wavelength, µm | Shows |
|---|---|---|
| 1 | 0.5-0.7 | visible light |
| 2 | 0.7-1.1 | near infrared, plants are bright |
| 3 | 1.6-1.8 | short wave infrared, clouds are bright and snow is dark |
| 4 | 3.5-4.1 | thermal infrared |
| 5 | 10.5-11.5 | thermal infrared |
| 6 | 11.5-12.5 | thermal infrared |

If channels 1 and 2 are received, there is also a **Color** picture. It is made of channels 3, 2, 1, or 2, 2, 1 if there
is no channel 3. The colors are not the natural ones.

North is always up. If the satellite flies to the north, the picture is turned by 180° and grows from the bottom to the
top. Black stripes are the parts of the picture that were lost because the signal was too weak. The pictures of the
channels 1 to 3 are dark when there is no sun.

The text next to the picture shows the signal to noise ratio, the frequency error and how many frames were damaged. The
error correction needs a signal to noise ratio of about 5 dB.

## Saved Pictures

At the end of the pass all pictures are saved automatically as PNG files in the **MeteorImages** subfolder of the
[data folder](data_folder.md), with a JSON file that holds the details of the reception. They are not saved if there are
fewer than 48 lines.

You can also right-click on the picture and select **Save As...**, **Copy** or **Open in Viewer**. The last command is
available after the picture has been saved.
