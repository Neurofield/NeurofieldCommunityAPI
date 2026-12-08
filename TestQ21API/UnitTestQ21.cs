using System.Diagnostics;
using Peak.Can.Basic;
using Q21API;

namespace TestQ21API;

/// <summary>
/// These tests need a Q21 that is switched on and connected to the first PCAN-USB adapter.
/// Close every other program that uses the adapter (PCAN-View, Neurofield software) first.
/// Run them with:  dotnet test --filter TestCategory=Hardware
/// </summary>
[TestClass]
public class UnitTestQ21
{
    private const PcanChannel Channel = PcanChannel.Usb01;

    private static readonly int SamplingRate = (int) NeurofieldCommunityQ21API.NeurofieldSamplingRate;

    /// <summary>
    /// Reads the given number of samples and checks that they arrive at about 256 Hz
    /// </summary>
    private static void ReadSamples(NeurofieldCommunityQ21API api, int nSamples)
    {
        var watch = Stopwatch.StartNew();

        for (var iSample = 0; iSample < nSamples; iSample++)
        {
            var sample = api.GetSingleSample(out _);
            Assert.AreEqual(20, sample.Length);
        }

        // the device sends its first sample about 1 second after the start command
        var expectedMs = nSamples * 1000.0 / SamplingRate;
        Assert.IsTrue(watch.ElapsedMilliseconds < expectedMs * 1.5 + 1500, $"{nSamples} samples took {watch.ElapsedMilliseconds} ms");
    }

    [TestMethod]
    [TestCategory("Hardware")]
    public void TestEEGDataRead()
    {
        // This constructor also connects to the device and takes about 0.7 second to complete.
        // It throws a PcanException if the adapter can not be opened or no EEG device answers:
        // the message tells the user what to do.
        using var api = new NeurofieldCommunityQ21API(Channel);

        Debug.WriteLine("Connected to device...");
        Debug.WriteLine("Device Type:" + api.EEGDeviceType);
        Debug.WriteLine("Device Serial Number:" + api.EEGDeviceSerial);
        Debug.WriteLine("Firmware:" + api.EEGDeviceFirmwareVersion);
        Debug.WriteLine(api.ImpedanceEnabled ? "Device has impedance measurement capability" : "This model can not measure channel impedance.");

        // Trigger the EEG device to start sending samples over the CAN interface
        api.StartReceivingEEG();

        const int timeLengthSec = 4; // get 4 seconds of data

        var nSamples = SamplingRate * timeLengthSec;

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

            if (iSample % SamplingRate == 0)
                Debug.WriteLine("1 sec Data...");
        }

        // after EEG acquisition is complete, trigger the device to stop sending data.
        // The using statement releases the CAN-USB interface (same as calling api.Release()).
        api.AbortReceivingEEG();
    }

    /// <summary>
    /// Read a number of impedance values from Q21
    /// </summary>
    [TestMethod]
    [TestCategory("Hardware")]
    public void TestImpedanceDataRead()
    {
        using var api = new NeurofieldCommunityQ21API(Channel);

        if (!api.ImpedanceEnabled)
            Assert.Inconclusive("This model can not measure channel impedance.");

        api.Switch2ImpedanceMeasurementMode();

        const int nData = 20; // number of samples to read
        for (var iData = 0; iData < nData; iData++)
        {
            var impedance = api.ReceiveSingleImpedanceSample();
            Assert.AreEqual(20, impedance.Length);
        }

        // Send abort, then go back to the EEG mode
        api.AbortReceivingEEG();
        api.Switch2EEGMeasurementMode();
    }

    /// <summary>
    /// Record, stop, release, and again: every recording must deliver data
    /// </summary>
    [TestMethod]
    [TestCategory("Hardware")]
    public void TestConsecutiveRecordings()
    {
        for (var iCycle = 0; iCycle < 10; iCycle++)
        {
            using var api = new NeurofieldCommunityQ21API(Channel);

            Assert.IsFalse(api.StoppedStreamAtConnect, "cycle " + iCycle + ": the device was still streaming after the abort");

            // two recordings on the same connection
            for (var iRecording = 0; iRecording < 2; iRecording++)
            {
                api.StartReceivingEEG();
                ReadSamples(api, SamplingRate);
                api.AbortReceivingEEG();
            }
        }
    }

    /// <summary>
    /// A second object on the same interface takes it over from the first, e.g. after an error path that forgot Release()
    /// </summary>
    [TestMethod]
    [TestCategory("Hardware")]
    public void TestSecondInstanceOnSameChannel()
    {
        var first = new NeurofieldCommunityQ21API(Channel);

        // an open interface is not offered again
        CollectionAssert.DoesNotContain(NeurofieldCommunityCANBUSApiBase.GetOnlinePcanInterfaces(), Channel);
        Assert.IsFalse(NeurofieldCommunityCANBUSApiBase.IsAnyPcanInterfaceUsedByAnotherProgram());

        using var second = new NeurofieldCommunityQ21API(Channel);

        // the first one lost the interface
        Assert.ThrowsException<InvalidOperationException>(() => first.StartReceivingEEG());

        second.StartReceivingEEG();
        ReadSamples(second, SamplingRate);
        second.AbortReceivingEEG();

        first.Release(); // must not take the interface from the second one

        second.StartReceivingEEG();
        ReadSamples(second, SamplingRate / 2);
        second.AbortReceivingEEG();

        second.Release();
        CollectionAssert.Contains(NeurofieldCommunityCANBUSApiBase.GetOnlinePcanInterfaces(), Channel);
    }

    /// <summary>
    /// A device that was left streaming (a crash, a Release() without abort) is found and stopped at the next connect
    /// </summary>
    [TestMethod]
    [TestCategory("Hardware")]
    public void TestDeviceLeftStreaming()
    {
        var crashed = new NeurofieldCommunityQ21API(Channel);
        crashed.StartReceivingEEG();
        ReadSamples(crashed, SamplingRate / 2);
        crashed.Release(); // no abort: the device keeps sending

        using var api = new NeurofieldCommunityQ21API(Channel);

        Assert.IsTrue(api.StoppedStreamAtConnect);

        api.StartReceivingEEG();
        ReadSamples(api, SamplingRate);
        api.AbortReceivingEEG();
    }
}
