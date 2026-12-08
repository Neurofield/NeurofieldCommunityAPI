# NeurofieldCommunityAPI

Neurofield Community API is the public version of the NeurofieldAPI which is used to control the Neurofield products. Detailed information about the products can be found on the [Neurofield Web Site](https://neurofield.org/).

This repository specifically contains the API for the [20 channel Q21 EEG Acquisition device](https://neurofield.org/neurofield-products#q21). Q21 is a USA FDA (Food and Drug Administration) approved, high resolution, DC coupled 20 channel simultaneus sampling amplifier with very low input noise and high Common Mode Rejection Ratio. 

<p float="middle">
  <img src="https://3989ac5bcbe1edfc864a-0a7f10f87519dba22d2dbc6233a731e5.ssl.cf2.rackcdn.com/neurofield/img-Q21_copy.jpg?raw=true" width="400"/>     
  &nbsp; &nbsp;
</p>

# Supported devices

| Model | Impedance measurement |
|---|---|
| Q20 Rev-A, Q20 Rev-B | no |
| Q21, Q21 Rev-A | no |
| Q21 Rev-K | yes |
| Q21 Rev-M | yes |

The device is connected to the computer through a PEAK PCAN-USB adapter (CAN bus, 500 kbit/s).

# Installation

### Steps

* Download and install the latest version of the PCAN drivers from [here](https://www.peak-system.com/PCAN-Basic.239.0.html?&L=1). 
 Make sure you install the PCAN-BASIC api as well as the drivers.
* Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). The projects target `net8.0`.
* Clone this repo
* Add a reference to the Q21API project in your application.

# Example Usage:

* Assume that you have the Q21 device connected over the PCAN-USB interface and turned on.
* Close every other program that uses the adapter (PCAN-View, Neurofield software). Only one program can open a PCAN-USB adapter at a time.
* The following code connects to the device and acquires 4 seconds of data from the device:

```C#
        try
        {
            // This constructor also connects to the device and takes about 0.7 second to complete.
            // It throws a PcanException if the adapter can not be opened or no EEG device answers.
            // "using" releases the CAN-USB interface at the end (same as calling api.Release()).
            using var api = new NeurofieldCommunityQ21API(PcanChannel.Usb01);

            Debug.WriteLine("Connected to device...");
            Debug.WriteLine("Device Type:" + api.EEGDeviceType);
            Debug.WriteLine("Device Serial Number:" + api.EEGDeviceSerial);
            Debug.WriteLine("Firmware:" + api.EEGDeviceFirmwareVersion);
            Debug.WriteLine(api.ImpedanceEnabled ? "Device has impedance measurement capability" : "This model can not measure channel impedance.");

            // Trigger the EEG device to start sending samples over the CAN interface.
            // The first sample arrives about 1 second later.
            api.StartReceivingEEG();

            const int timeLengthSec = 4; // get 4 seconds of data

            var samplingRate = (int) NeurofieldCommunityQ21API.NeurofieldSamplingRate;

            var nSamples = samplingRate * timeLengthSec;

            // nSamples x nChannels data array in micro volts
            var eegData = new double[nSamples, 20];

            for (var iSample = 0; iSample < nSamples; iSample++)
            {
                // Note: in a real application, you should call GetSingleSample
                // in a timer callback or in a separate task, background worker or a process
                // here, we are calling it in a for loop for demo

                // Receive single time data.
                // GetSingleSample function takes about ~4 milli-seconds to return since we are sampling at a 256 Hz rate.  
                var rawData = api.GetSingleSample(out var time);

                // Write to 4 second buffer
                for (var iChannel = 0; iChannel < 20; iChannel++)
                    eegData[iSample, iChannel] = rawData[iChannel];

                if (iSample % samplingRate == 0)
                    Debug.WriteLine("1 sec Data...");
            }

            // after EEG acquisition is complete, trigger the device to stop sending data
            api.AbortReceivingEEG();
        }
        catch (PcanException e)
        {
            // e.Message is written for the user, e.Problem tells the cause, e.TechnicalDetails holds the PCAN status text
            Debug.WriteLine(e.Problem + ": " + e.Message);
        }
```

Channel order of a sample: F7, T3, T4, T5, T6, Cz, Fz, Pz, F3, C4, C3, P4, P3, O2, O1, F8, F4, Fp1, Fp2, HR.

### Impedance (Q21 Rev-K and Rev-M)

```C#
        using var api = new NeurofieldCommunityQ21API(PcanChannel.Usb01);

        api.Switch2ImpedanceMeasurementMode();

        for (var i = 0; i < 20; i++)
        {
            double[] ohms = api.ReceiveSingleImpedanceSample(); // 20 channels
        }

        api.AbortReceivingEEG();
        api.Switch2EEGMeasurementMode();
```

# Finding the adapter and the device

```C#
        // The PCAN-USB adapters that can be opened now
        List<PcanChannel> channels = NeurofieldCommunityCANBUSApiBase.GetOnlinePcanInterfaces();

        if (channels.Count == 0)
        {
            // Tells why: driver missing, no adapter, or the adapter is held by another program
            PcanProblem why = NeurofieldCommunityCANBUSApiBase.DiagnoseNoDeviceFound();
            Debug.WriteLine(PcanException.UserMessage(why));
        }
```

* `GetOnlinePcanInterfaces()` does not list an adapter that is already open, by your program or by another one.
  `IsAnyPcanInterfaceUsedByAnotherProgram()` tells if another program holds one.
* The constructor opens the adapter, sends a query and collects the answers for 0.6 second.
  Every device answers with its type, serial number and firmware version.
* A device that was left streaming (your program crashed, or released the adapter without `AbortReceivingEEG()`) is
  found and stopped by the constructor. `StoppedStreamAtConnect` is true in that case.

# Errors

Problems with the adapter are reported with a `PcanException`. Its `Message` can be shown to the user as it is.

| `PcanException.Problem` | Meaning | What to do |
|---|---|---|
| `DriverMissing` | The PEAK driver / PCAN-Basic is not installed | Install the PCAN driver |
| `AdapterNotConnected` | No PCAN-USB adapter is plugged in | Plug in the adapter |
| `UsedByAnotherProgram` | Another program has the adapter open | Close PCAN-View, Neurofield software or the other copy of your program |
| `AdapterGone` | The adapter was unplugged while in use | Plug it back in, create a new API object |
| `DeviceNotAnswering` | The adapter works, no device answers | Switch the device on, check the cable. If it is on, switch it off and on again |

Errors while data is read:

| Exception | Meaning | What to do |
|---|---|---|
| `TimeoutException` ("PCAN Read Timeout") | No message from the device for 1.4 seconds: it was switched off, or it is not streaming | Check the device, then create a new API object and start again |
| `Exception` starting with "Bus error" | The adapter reported a CAN bus error and no data followed (device off, cable out) | Same as above |
| `PcanException` with `AdapterGone` | The adapter was unplugged | Plug it back in, create a new API object |

After any of these, call `Release()` (or dispose the object) and create a new `NeurofieldCommunityQ21API`.
The connection does not have to be repaired by hand: once the device is on and the adapter is plugged in, the next object connects.

# Good to know

* **One program per adapter.** A second program (or PCAN-View) can not open an adapter that is in use.
* **One object per adapter.** If you create a second `NeurofieldCommunityQ21API` on the same channel in the same program,
  the first one is released and throws `InvalidOperationException` when it is used again.
* **Always stop, then release.** Call `AbortReceivingEEG()` before `Release()`. A device that is not stopped keeps sending.
* **Read fast enough.** Call `GetSingleSample` at least 256 times per second, from a dedicated thread or task.
  If the program reads too slowly the adapter drops frames; the API skips the incomplete sample and goes on with the next one.
* **Do not send commands back to back.** `AbortReceivingEEG()` sends 3 stop messages 5 ms apart and waits 0.1 second.
  If you write your own code on top of `SendMessage`, leave a few milliseconds between commands.
* **If you read the CAN bus yourself:** a PCAN read status is a set of flags, and a read that does not return `OK`
  does not return a frame. Check the status first (see `ClassifyRead` in `NeurofieldCommunityCANBUSApiBase.cs`).
* **CAN ids:** 29 bit extended frames, `id = (device type << 16) | (serial << 8) | message type`.
  Bit 24 is set on the frames that a device sends.

# Tests

```
dotnet test --filter "TestCategory!=Hardware"
```

runs the tests that need no adapter.

```
dotnet test --filter "TestCategory=Hardware"
```

runs the tests on a real device: a Q21 that is switched on and connected to the first PCAN-USB adapter (`PcanChannel.Usb01`),
with no other program using the adapter. They take about one minute.
