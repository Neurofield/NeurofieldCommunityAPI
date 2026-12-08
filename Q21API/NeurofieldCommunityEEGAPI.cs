using System.Diagnostics;
using Peak.Can.Basic;

namespace Q21API;

public abstract class NeurofieldCommunityEEGAPI : NeurofieldCommunityCANBUSApiBase 
{                
    #region Private/Protected

    /// <summary>
    /// Selected EEG device on this adapter.
    /// </summary>
    protected NeurofieldCommunityDevice SelectedEEGDevice;

    protected static readonly Q21MessageTypes[] ADDataRxSequence = {
        Q21MessageTypes.SendAtoDData,
        Q21MessageTypes.SendAtoDDataMsg2,
        Q21MessageTypes.SendAtoDDataMsg3,
        Q21MessageTypes.SendAtoDDataMsg4,
        Q21MessageTypes.SendAtoDDataMsg5,
        Q21MessageTypes.SendAtoDDataMsg6,
        Q21MessageTypes.SendAtoDDataMsg7,
        Q21MessageTypes.SendAtoDDataMsg8,
        Q21MessageTypes.SendAtoDDataMsg9,
        Q21MessageTypes.SendAtoDDataMsg10,
    };

    protected static readonly Q21MessageTypes[] ImpedanceDataRxSequence = {
        Q21MessageTypes.ImpedanceCh1,
        Q21MessageTypes.ImpedanceCh2,
        Q21MessageTypes.ImpedanceCh3,
            
        Q21MessageTypes.ImpedanceCh4,
        Q21MessageTypes.ImpedanceCh5,
        Q21MessageTypes.ImpedanceCh6,
            
        Q21MessageTypes.ImpedanceCh7,
        Q21MessageTypes.ImpedanceCh8,            
        Q21MessageTypes.ImpedanceCh9,
            
        Q21MessageTypes.ImpedanceCh10,
        Q21MessageTypes.ImpedanceCh11,
        Q21MessageTypes.ImpedanceCh12,
            
        Q21MessageTypes.ImpedanceCh13,
        Q21MessageTypes.ImpedanceCh14,

        Q21MessageTypes.ImpedanceCh15,
        Q21MessageTypes.ImpedanceCh16,

        Q21MessageTypes.ImpedanceCh17,
        Q21MessageTypes.ImpedanceCh18,

        Q21MessageTypes.ImpedanceCh19,
        Q21MessageTypes.ImpedanceCh20,
    };

    protected static void ExtractImpedanceDataFromMessage(PcanMessage msg, int stage, IList<Tuple<int,int>> data)
    {
        if (msg.Length != 8)
            throw new Exception("Unexpected number of data bytes");
            
        // cast to int with sign extension
        var offset  = (((sbyte)msg.Data[0]) << 24) + (msg.Data[1] << 16) + (msg.Data[2] << 8) + msg.Data[3];
        var voltage = (((sbyte)msg.Data[4]) << 24) + (msg.Data[5] << 16) + (msg.Data[6] << 8) + msg.Data[7];

        data[stage] = new Tuple<int, int>(offset, voltage);
    }

    protected static void ExtractAdDataFromMessage(PcanMessage msg, int stage, IList<int> data)
    {
        if (msg.Length != 6)
            throw new Exception("Unexpected number of data bytes");

        var i = stage * 2;

        // cast to int with sign extension
        data[i] = (((sbyte)msg.Data[0]) << 16) + (msg.Data[1] << 8) + msg.Data[2];
        data[i + 1] = (((sbyte)msg.Data[3]) << 16) | msg.Data[4] << 8 | msg.Data[5];
    }

    #endregion

    /// <inheritdoc />
    protected NeurofieldCommunityEEGAPI(PcanChannel pcanHandle) : base(pcanHandle)
    {
            
    }

    public void Switch2ImpedanceMeasurementMode()
    {
        if (!SelectedEEGDevice.ImpedanceCapable)
            throw new Exception("Only Q21 Rev-K and Rev-M support switching between EEG / impedance measurement modes.");
        
        var data = new byte[8];
        data[0] = 1;
        data[1] = 1;

        SendMessage(SelectedEEGDevice, 0x20, data);
    }

    public void Switch2EEGMeasurementMode()
    {
        if (!SelectedEEGDevice.ImpedanceCapable)
            throw new Exception("Only Q21 Rev-K and Rev-M support switching between EEG / impedance measurement modes.");
        
        var data = new byte[8];            
        SendMessage(SelectedEEGDevice, 0x20, data);
    }        

    /// <summary>
    /// Time the Q21 Rev-M needs after the clock source command. Without the wait it ignores the start command
    /// that follows (no data on the second recording).
    /// </summary>
    public const int ClockSourceSettleMs = 50;

    /// <summary>
    /// Q21 Rev-M only: tells the device to use its own A/D clock (stand-alone, no sync cable to a second device).
    /// Command 0xFE, first data byte 0.
    /// </summary>
    protected void SetStandAloneClockSource()
    {
        SendMessage(SelectedEEGDevice, 0xFE, new byte[8]);
        Thread.Sleep(ClockSourceSettleMs);
    }

    /// <summary>
    /// Triggers the device to start sending EEG samples (8 hours of them, or until the abort).
    /// Read them with ReceiveSingleEEGDataSample at least 256 times per second.
    /// </summary>
    public void StartReceivingEEG()
    {
        // A Rev-M can take its A/D clock from another device over a sync cable. Set it to stand-alone before every start.
        if (SelectedEEGDevice.Type == NeurofieldCommunityDeviceType.EEG21RevM)
            SetStandAloneClockSource();

        // ReSharper disable once ConvertToConstant.Local
        var nSamples = 256 * 60 * 60 * 8;

        var data = new byte[8];
        data[0] = (byte)(nSamples >> 24);
        data[1] = (byte)(nSamples >> 16);
        data[2] = (byte)(nSamples >> 8);
            
        // ReSharper disable once IntVariableOverflowInUncheckedContext
        data[3] = (byte) nSamples;
            
        SendMessage(SelectedEEGDevice, 0x03, data);
        
    }


    /// <summary>
    /// blinks the front led of the device three times by requesting 3x100 samples and waiting in between.
    /// </summary>
    public void Blink()
    {
        var nSamples = 100;

        var data = new byte[8];
        data[0] = (byte)(nSamples >> 24);
        data[1] = (byte)(nSamples >> 16);
        data[2] = (byte)(nSamples >> 8);
        data[3] = (byte)(nSamples);
            
        // request 100 samples ~ 400 ms
        SendMessage(SelectedEEGDevice, 0x03, data);
        for (var iSample = 0; iSample < nSamples; iSample++)
            ReceiveSingleEEGDataSample(out _);
            
        Thread.Sleep(400);
            
        SendMessage(SelectedEEGDevice, 0x03, data);
        for (var iSample = 0; iSample < nSamples; iSample++)
            ReceiveSingleEEGDataSample(out _);
            
        Thread.Sleep(400);
            
        SendMessage(SelectedEEGDevice, 0x03, data);
        for (var iSample = 0; iSample < nSamples; iSample++)
            ReceiveSingleEEGDataSample(out _);
    }

    /// <summary>
    /// Number of abort messages sent to stop the stream, in case one of them is missed
    /// </summary>
    public const int AbortMessageCount = 3;

    /// <summary>
    /// Time between the abort messages. Do not send them back to back.
    /// </summary>
    public const int AbortMessageSpacingMs = 5;

    /// <summary>
    /// Stops the EEG or impedance stream and clears the receive and transmit queues.
    /// Takes about 0.1 second. Always call it before <see cref="NeurofieldCommunityCANBUSApiBase.Release"/>:
    /// a device that is not stopped keeps sending.
    /// </summary>
    public void AbortReceivingEEG()
    {
        for (var i = 0; i < AbortMessageCount; i++)
        {
            if (i > 0)
                Thread.Sleep(AbortMessageSpacingMs);

            SendMessage(SelectedEEGDevice, 0xFF, new byte[8]);
        }

        Thread.Sleep(100);

        // reset tx/rx buffers
        ResetBuffers();
    }

    public NeurofieldCommunityDeviceType GetEEGDeviceType() => SelectedEEGDevice.Type;

    /// <summary>
    /// 
    /// </summary>
    /// <param name="time">msg reception time in microseconds</param>
    /// <returns></returns>
    public abstract int[] ReceiveSingleEEGDataSample(out ulong time);
}