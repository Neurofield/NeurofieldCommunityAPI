using System.Diagnostics;
using System.Runtime.CompilerServices;
using Peak.Can.Basic;

[assembly: InternalsVisibleTo("TestQ21API")]

namespace Q21API;

/// <summary>
/// What a read from the PCAN interface returned
/// </summary>
internal enum ReadResult
{
    /// <summary>The message is a frame from the bus</summary>
    Frame,
    /// <summary>Nothing is waiting in the receive queue</summary>
    Empty,
    /// <summary>The adapter reported a bus state (warning, passive). The message is not a frame</summary>
    BusError,
    /// <summary>
    /// Frames were lost (overrun): the CAN controller or the receive queue was read too late.
    /// The message is not a frame; the frames after it are fine, so reading goes on
    /// </summary>
    FramesLost
}

/// <summary>
/// Opens a PCAN-USB interface, finds the Neurofield devices on it and exchanges CAN messages with them.
///
/// Things to know:
/// - Only one program can open a PCAN-USB interface. A second one (PCAN-View, another copy of your program)
///   fails with a <see cref="PcanException"/> that says so.
/// - Keep one instance per interface and call <see cref="Release"/> (or Dispose) when done.
/// - A PCAN read status is a set of flags, and a read that does not return OK does not return a frame.
///   This class checks the status before it looks at the message; do the same if you read the bus yourself.
/// </summary>
public class NeurofieldCommunityCANBUSApiBase : IDisposable
{
    #region Private

    /// <summary>
    /// PcanChannel.None when this instance does not hold an interface
    /// </summary>
    private PcanChannel _canChannel;

    /// <summary>
    /// allow up to 8 usb PCAN interfaces!
    /// </summary>
    private static readonly PcanChannel[] HandlesArray = {
        PcanChannel.Usb01,
        PcanChannel.Usb02,
        PcanChannel.Usb03,
        PcanChannel.Usb04,
        PcanChannel.Usb05,
        PcanChannel.Usb06,
        PcanChannel.Usb07,
        PcanChannel.Usb08,
    };

    /// <summary>
    /// How long the answers to the query are collected
    /// </summary>
    private const int QueryReplyWindowMs = 600;

    /// <summary>
    /// How long a single message is waited for
    /// </summary>
    private const long ReplyTimeoutMs = 1400;

    /// <summary>
    /// Number of times a message is written when the transmit queue is full
    /// </summary>
    private const int WriteAttemptCount = 5;

    /// <summary>
    /// The interfaces this process has open, and the instance that opened each.
    /// PCAN reports an open interface as occupied, whoever holds it: only this list tells if it is ours.
    /// </summary>
    private static readonly Dictionary<PcanChannel, WeakReference<NeurofieldCommunityCANBUSApiBase>> OpenInstances = new();

    /// <summary>
    /// The devices that were sending A/D or impedance data while the query answers were collected:
    /// a crashed program or an interface released without an abort left them streaming.
    /// </summary>
    private readonly List<NeurofieldCommunityDevice> _streamingAtConnect = new();

    /// <summary>
    /// Help Function used to get an error as text
    /// </summary>
    /// <param name="error"></param>
    /// <returns></returns>
    private static string _getFormattedError(PcanStatus error)
    {
        try
        {
            var result = Api.GetErrorText(error, out string errorText);

            if (result != PcanStatus.OK)
                return $"[{((uint)error):X8}] {error}";

            return $"[{((uint)error):X8}] {error}: {errorText}";
        }
        catch (Exception)
        {
            // describing an error must never fail itself (e.g. the PCAN-Basic library is not installed)
            return $"[{((uint)error):X8}] {error}";
        }
    }

    /// <summary>
    /// Configures the PCAN-Trace file for a PCAN-Basic Channel
    /// </summary>
    private void _configureTraceFile()
    {
        //  Configure the maximum size of a trace file to 5 megabytes
        var stsResult = Api.SetValue(_canChannel, PcanParameter.TraceSize, 5);

        if (stsResult != PcanStatus.OK)
            throw new Exception(_getFormattedError(stsResult));

        // Configure the way how trace files are created:
        // * Standard name is used
        // * Existing file is overwritten,
        // * Only one file is created.
        stsResult = Api.SetValue(_canChannel, PcanParameter.TraceConfigure, ParameterValue.Trace.SingleFile | ParameterValue.Trace.OverrideExisting);

        if (stsResult != PcanStatus.OK)
            throw new Exception(_getFormattedError(stsResult));
    }

    private static bool _isStreamMessage(Q21MessageTypes msgType)
    {
        if (msgType == Q21MessageTypes.SendAtoDData)
            return true;

        if (msgType >= Q21MessageTypes.SendAtoDDataMsg2 && msgType <= Q21MessageTypes.SendAtoDDataMsg10)
            return true;

        if (msgType >= Q21MessageTypes.ImpedanceCh1 && msgType <= Q21MessageTypes.ImpedanceCh20)
            return true;

        return false;
    }

    /// <summary>
    /// The 29 bit id of a Neurofield frame is (device type &lt;&lt; 16) | (serial &lt;&lt; 8) | message type.
    /// Bit 24 is set on every frame sent by a device and clear on the frames from the host.
    /// </summary>
    private static NeurofieldExtendedHeader _decodeNeurofieldExtendedHeader(uint id)
    {
        // Check module type
        var moduleType = (byte)((id & 0x00FF0000) >> 16);
        if (!Enum.IsDefined(typeof(NeurofieldCommunityDeviceType), moduleType))
            return null;

        // Check valid msg type from this module
        var msgType = (byte)id;
        if (!Enum.IsDefined(typeof(Q21MessageTypes), msgType))
            return null;

        return new NeurofieldExtendedHeader
        {
            Slave2Host  = (id & 0x1000000) != 0,
            MessageType = (Q21MessageTypes) msgType,
            ModuleType  = (NeurofieldCommunityDeviceType) moduleType,
            Serial      = (byte)((id & 0x0000FF00) >> 8)
        };

    }

    /// <summary>
    /// The statuses that report lost frames. The adapter reports them once and the stream goes on: a streaming
    /// device loses a few frames (about one sample) but that must not stop the acquisition.
    /// </summary>
    private const PcanStatus FramesLostStatus = PcanStatus.Overrun | PcanStatus.ReceiveQueueOverrun;

    /// <summary>
    /// Tells what an Api.Read call returned. The message is a frame only when this returns Frame:
    /// with any other status it is not a frame (it may be null, or hold default or stale values).
    /// Status codes are flags, so they are tested with masks, never with ==.
    /// </summary>
    /// <exception cref="PcanException">the adapter is not there any more</exception>
    /// <exception cref="Exception">bus-off, or an error that reading again does not fix</exception>
    internal static ReadResult ClassifyRead(PcanStatus status, PcanMessage msg)
    {
        if (status == PcanStatus.ReceiveQueueEmpty)
            return ReadResult.Empty;

        // Bus-off does not clear on its own: release the interface and open it again
        if ((status & PcanStatus.BusOff) != 0)
            throw new Exception("Bus error: the PCAN-USB interface is in bus-off state. Is the device on?");

        // The adapter reports a bus state change once, e.g. after an abort raised the error counters, and the
        // stream goes on. It is an error only if no message follows.
        if ((status & PcanStatus.AnyBusError) != 0)
            return ReadResult.BusError;

        // Only the lost-frame flags (with the caution or queue-empty flag) set: anything else, e.g. an illegal handle,
        // is handled below
        const PcanStatus framesLostCompanions = PcanStatus.Caution | PcanStatus.ReceiveQueueEmpty;
        if ((status & FramesLostStatus) != 0 && (status & ~(FramesLostStatus | framesLostCompanions)) == 0)
        {
            Debug.WriteLine("PCAN frames lost: " + status);
            return ReadResult.FramesLost;
        }

        if (status != PcanStatus.OK && status != PcanStatus.Caution)
        {
            if (PcanException.IsAdapterGone(status))
                throw new PcanException(PcanProblem.AdapterGone, _getFormattedError(status));

            throw new Exception("Could not read from the PCAN-USB interface: " + _getFormattedError(status));
        }

        // Status and error frames come from the adapter, not from a device
        if (msg == null || (msg.MsgType & (MessageType.Status | MessageType.Error)) != 0)
            return ReadResult.BusError;

        return ReadResult.Frame;
    }

    private void _checkOpen()
    {
        if (_canChannel == PcanChannel.None)
            throw new InvalidOperationException("The PCAN-USB interface of this object is released (or was taken over by a newer object on the same interface).");
    }

    private bool _isStreamFrame(PcanMessage msg, out NeurofieldCommunityDevice sender)
    {
        sender = null;

        if ((msg.MsgType & MessageType.Extended) == 0)
            return false;

        var header = _decodeNeurofieldExtendedHeader(msg.ID);

        if (header == null || !header.Slave2Host || !_isStreamMessage(header.MessageType))
            return false;

        sender = new NeurofieldCommunityDevice { Type = header.ModuleType, Serial = header.Serial };
        return true;
    }

    /// <returns>the device that answered, null if the frame is not an answer to the query</returns>
    private static NeurofieldCommunityDevice _processQueryAnswer(PcanMessage msgRx)
    {
        // Anything that is not a query answer is skipped: on a shared or busy bus (e.g. a device that still
        // streams) a stray frame must not abort the scan.
        if ((msgRx.MsgType & MessageType.Extended) == 0)
            return null;

        var header = _decodeNeurofieldExtendedHeader(msgRx.ID);

        if (header == null)
            return null;

        if (!header.Slave2Host)
            return null;

        if (header.MessageType != Q21MessageTypes.CANBusQuery)
            return null;

        var data = msgRx.Data;

        return new NeurofieldCommunityDevice
        {
            Type = header.ModuleType,
            Serial = header.Serial,
            FirmwareVersion = msgRx.Length >= 5 ? data[2] + "." + data[3] + "." + data[4] : null
        };

    }

    /// <returns>the next frame on the bus, null if none arrived within <see cref="ReplyTimeoutMs"/></returns>
    private PcanMessage _receiveSingleCANBUSMessage(out ulong timestamp)
    {
        // The wait is measured with the Stopwatch: Thread.Sleep(1) can last about 15 ms on Windows,
        // so counting sleeps would stretch the timeout to many seconds.
        long deadline = 0;
        var busError = false;
        timestamp = 0;

        while (true)
        {
            var stsResult = Api.Read(_canChannel, out var msgRx, out var timestamp1);

            var result = ClassifyRead(stsResult, msgRx);

            if (result == ReadResult.Frame)
            {
                timestamp = timestamp1;
                return msgRx;
            }

            if (result == ReadResult.BusError)
                busError = true;

            var now = Stopwatch.GetTimestamp();

            if (deadline == 0)
                deadline = now + ReplyTimeoutMs * Stopwatch.Frequency / 1000;
            else if (now >= deadline)
            {
                // An unplugged adapter just reads as an empty queue: its status tells that it is gone
                var adapterStatus = Api.GetStatus(_canChannel);
                if (PcanException.IsAdapterGone(adapterStatus))
                    throw new PcanException(PcanProblem.AdapterGone, _getFormattedError(adapterStatus));

                if (busError)
                    throw new Exception("Bus error: Is the device still on?");

                return null;
            }

            // No frame is waiting behind this one. After lost frames the next ones are already waiting: no sleep
            if (stsResult != PcanStatus.OK && result != ReadResult.FramesLost)
                Thread.Sleep(1);
        }
    }

    /// <returns>true if the adapter reported a bus warning: the frame is queued but not acknowledged yet</returns>
    private bool _write(NeurofieldCommunityDevice device, byte msgType, byte[] data)
    {
        _checkOpen();

        uint id=0;
        if (device != null) // if this is a query message, then device may be null
            id = ((uint)device.Type << 16) + ((uint)device.Serial << 8) + msgType;

        var msg = new PcanMessage(id, MessageType.Extended,8,data);

        const PcanStatus busWarnings = PcanStatus.BusLight | PcanStatus.BusHeavy | PcanStatus.BusPassive;

        for (var attempt = 1; ; attempt++)
        {
            var stsResult = Api.Write(_canChannel, msg);

            // A bus warning is not a failure: the frame is queued and goes out once the bus allows
            if ((stsResult & ~busWarnings) == 0)
                return stsResult != PcanStatus.OK;

            // Bus-off is not recovered here: re-initializing the interface in the middle of a send would stall the
            // caller and pull the interface from under the code that reads from it.
            if ((stsResult & PcanStatus.BusOff) != 0)
                throw new Exception("Bus error: could not send message over the PCAN-USB interface, it is in bus-off state. Is the device on?");

            if (PcanException.IsAdapterGone(stsResult))
                throw new PcanException(PcanProblem.AdapterGone, _getFormattedError(stsResult));

            var queueFull = stsResult == PcanStatus.TransmitBufferFull || stsResult == PcanStatus.TransmitQueueFull;

            if (!queueFull || attempt >= WriteAttemptCount)
                throw new Exception("Could not send message over the PCAN-USB interface. Error Code:" + stsResult);

            Thread.Sleep(5);
        }
    }

    /// <summary>
    /// Releases the interface if an earlier instance in this process still holds it.
    /// </summary>
    /// <param name="canChannel"></param>
    /// <param name="onlyIfAbandoned">true: leave it if that instance is still alive (it may be recording)</param>
    /// <returns>false if a live instance holds the interface and it was left alone</returns>
    private static bool _releaseEarlierInstance(PcanChannel canChannel, bool onlyIfAbandoned)
    {
        lock (OpenInstances)
        {
            if (!OpenInstances.TryGetValue(canChannel, out var reference))
                return true;

            if (reference.TryGetTarget(out var earlier))
            {
                if (onlyIfAbandoned)
                    return false;

                earlier.Release();
            }
            else
            {
                // That instance was dropped without Release(): nothing else can give the interface back
                Api.Reset(canChannel);
                Api.Uninitialize(canChannel);
                OpenInstances.Remove(canChannel);
            }

            return true;
        }
    }

    #endregion

    /// <summary>
    /// Send a message to a device.
    /// A bus warning is not a failure: the frame is queued and goes out once the bus allows.
    /// </summary>
    /// <param name="device">if this is a query message, then device may be null</param>
    /// <param name="msgType"></param>
    /// <param name="data">8 data bytes</param>
    /// <exception cref="PcanException">the adapter was unplugged</exception>
    /// <exception cref="Exception">the message could not be queued. With bus-off ("Bus error: ...") release the
    /// interface and open it again.</exception>
    protected void SendMessage(NeurofieldCommunityDevice device, byte msgType, byte[] data)
    {
        _write(device, msgType, data);
    }

    /// <summary>
    /// All connected Neurofield CANBUS devices on this interface
    /// </summary>
    protected List<NeurofieldCommunityDevice> ConnectedDevices { get; private set; }

    /// <summary>
    /// True if the query found no device and the adapter reported a bus error: nothing acknowledged the query.
    /// The device is switched off or not cabled.
    /// </summary>
    protected bool NoDeviceAnswered { get; private set; }

    /// <summary>
    /// True if the device was found streaming when this interface was opened. Nobody reads that stream:
    /// stop it before using the device.
    /// </summary>
    protected bool WasStreamingAtConnect(NeurofieldCommunityDevice device)
    {
        return _streamingAtConnect.Exists(d => d.IsSame(device));
    }

    /// <summary>
    /// Reads for the given time and tells if the device sends A/D or impedance data.
    /// Frames read meanwhile are discarded.
    /// </summary>
    protected bool IsStreaming(NeurofieldCommunityDevice device, int windowMs)
    {
        _checkOpen();

        var window = Stopwatch.StartNew();
        while (window.ElapsedMilliseconds < windowMs)
        {
            var stsResult = Api.Read(_canChannel, out var msgRx);

            if (ClassifyRead(stsResult, msgRx) != ReadResult.Frame)
            {
                if (stsResult != PcanStatus.OK)
                    Thread.Sleep(2);

                continue;
            }

            if (_isStreamFrame(msgRx, out var sender) && sender.IsSame(device))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Wait for and receive a message from a single device,
    /// while discarding other messages coming from other devices on the same interface
    /// </summary>
    /// <param name="device"></param>
    /// <param name="header"></param>
    /// <param name="timeStamp">reception time in microseconds</param>
    /// <returns>received message</returns>
    /// <exception cref="TimeoutException">no message from the device within 1.4 seconds ("PCAN Read Timeout")</exception>
    /// <exception cref="PcanException">the adapter was unplugged</exception>
    /// <exception cref="Exception">"Bus error: ..." if the adapter reported a bus error and no message followed</exception>
    protected PcanMessage ReceiveSingleMessageFromDevice(NeurofieldCommunityDevice device, out NeurofieldExtendedHeader header, out ulong timeStamp )
    {
        _checkOpen();

        timeStamp = 0;

        while (true)
        {
            var msgRx = _receiveSingleCANBUSMessage(out var timeStamp1);

            if (msgRx == null)
                throw new TimeoutException("PCAN Read Timeout");

            if ((msgRx.MsgType & MessageType.Extended) == 0) // not my message type
                continue;

            header = _decodeNeurofieldExtendedHeader(msgRx.ID);

            if (header == null) // Unknown Device
                continue;

            if (!header.Slave2Host || header.Serial != device.Serial || header.ModuleType != device.Type)
                continue; // not my device

            timeStamp = timeStamp1;
            return msgRx;
        }
    }

    /// <summary>
    /// Clears the receive AND the transmit queue.
    /// Do not call it between sending a command and reading its answer: it can drop a command that is not on the wire yet.
    /// </summary>
    protected void ResetBuffers()
    {
        // reset tx/rx buffers
        Api.Reset(_canChannel);
    }

    /// <summary>
    /// This constructor opens the interface and finds the devices connected to it.
    /// It takes about 0.7 second to complete.
    /// An interface without a device is not an error here: <see cref="ConnectedDevices"/> is empty then.
    /// </summary>
    /// <param name="canChannel"></param>
    /// <exception cref="PcanException">the interface could not be opened: its Problem and message say why
    /// (driver missing, used by another program, adapter unplugged, ...)</exception>
    public NeurofieldCommunityCANBUSApiBase(PcanChannel canChannel)
    {
        // An earlier instance that still holds this interface (e.g. not released after an error) would make
        // the open below fail. The caller asked for this interface, so the earlier instance gives it up.
        _releaseEarlierInstance(canChannel, false);

        // Check for a Plug&Play Handle
        PcanStatus status;
        uint buffer;
        try
        {
            status = Api.GetValue(canChannel, PcanParameter.ChannelCondition, out buffer);
        }
        catch (DllNotFoundException e)
        {
            throw new PcanException(PcanProblem.DriverMissing, e.Message);
        }

        if (status != PcanStatus.OK)
            throw new PcanException(DiagnoseNoDeviceFound(), _getFormattedError(status), $"The PCAN channel {canChannel} is not available. ");

        var condition = (ChannelCondition) buffer;

        // An occupied interface is tried as well: the open tells if another program really holds it
        if ((condition & (ChannelCondition.ChannelAvailable | ChannelCondition.ChannelOccupied)) == 0)
            throw new PcanException(DiagnoseNoDeviceFound(), null, $"The PCAN channel {canChannel} is not available. ");

        try
        {
            status = Api.Initialize(canChannel, Bitrate.Pcan500);

            if (status != PcanStatus.OK)
                throw new PcanException(PcanException.ProblemFromStatus(status, true), _getFormattedError(status));

            // found the interface, and it is ours
            _canChannel = canChannel;

            lock (OpenInstances)
                OpenInstances[canChannel] = new WeakReference<NeurofieldCommunityCANBUSApiBase>(this);

            _configureTraceFile(); // Prepares the PCAN-Basic's PCAN-Trace file

            // Send the Query message: id 0, 8 zero bytes. Every device answers with its type and serial in the id.
            // A bus warning here means that nothing acknowledged it.
            var busErrorSeen = _write(null, (byte)Q21MessageTypes.CANBusQuery, new byte[8]);

            // Get the answers of the connected Neurofield devices: read for a fixed window.
            // Bus states and frames that are not query answers are skipped, e.g. the data of a device that still streams.
            ConnectedDevices = new List<NeurofieldCommunityDevice>();

            var window = Stopwatch.StartNew();
            while (window.ElapsedMilliseconds < QueryReplyWindowMs)
            {
                status = Api.Read(_canChannel, out var msgRx);

                var result = ClassifyRead(status, msgRx);

                if (result != ReadResult.Frame)
                {
                    if (result == ReadResult.BusError)
                        busErrorSeen = true;

                    if (status != PcanStatus.OK) // no frame is waiting behind this one
                        Thread.Sleep(2);

                    continue;
                }

                if (_isStreamFrame(msgRx, out var streamingDevice))
                {
                    if (!_streamingAtConnect.Exists(d => d.IsSame(streamingDevice)))
                        _streamingAtConnect.Add(streamingDevice);

                    continue;
                }

                var dev = _processQueryAnswer(msgRx);

                if (dev != null && !ConnectedDevices.Exists(d => d.IsSame(dev)))
                    ConnectedDevices.Add(dev);
            }

            NoDeviceAnswered = busErrorSeen && ConnectedDevices.Count == 0;
        }
        catch (Exception)
        {
            Release();
            throw;
        }
    }

    /// <summary>
    /// Returns a list of PCAN interfaces that can be opened now.
    /// An interface that a live instance in this process holds is not in the list (it may be recording),
    /// nor is one that another program holds: see <see cref="IsAnyPcanInterfaceUsedByAnotherProgram"/>.
    /// </summary>
    /// <returns></returns>
    public static List<PcanChannel> GetOnlinePcanInterfaces()
    {
        var interfaces = new List<PcanChannel>();

        foreach (var item in HandlesArray)
        {
            // Checks for a Plug&Play Handle
            var stsResult = Api.GetValue(item,PcanParameter.ChannelCondition,out uint buffer);

            // continue if this handle is absent
            if (stsResult != PcanStatus.OK)
                continue;

            var condition = (ChannelCondition) buffer;

            if ((condition & ChannelCondition.ChannelAvailable) != ChannelCondition.ChannelAvailable)
            {
                // Occupied. It is still ours to open if an instance of this process holds it and was
                // dropped without Release(): give the interface back first.
                bool abandonedByUs;
                lock (OpenInstances)
                    abandonedByUs = OpenInstances.ContainsKey(item) && _releaseEarlierInstance(item, true);

                if (!abandonedByUs)
                    continue;
            }

            // found an interface
            interfaces.Add(item);
        }

        return interfaces;
    }

    /// <summary>
    /// Tells if a PCAN interface is plugged in but held by another program (PCAN-View, a Neurofield program,
    /// a second copy of your program). Such an interface is not in <see cref="GetOnlinePcanInterfaces"/>.
    /// </summary>
    public static bool IsAnyPcanInterfaceUsedByAnotherProgram()
    {
        foreach (var item in HandlesArray)
        {
            var stsResult = Api.GetValue(item, PcanParameter.ChannelCondition, out uint buffer);

            if (stsResult != PcanStatus.OK)
                continue;

            var condition = (ChannelCondition) buffer;

            if ((condition & ChannelCondition.ChannelOccupied) == 0)
                continue;

            if ((condition & ChannelCondition.ChannelAvailable) != 0) // PCAN-View connected through a net: still openable
                continue;

            lock (OpenInstances)
            {
                if (!OpenInstances.ContainsKey(item))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Tells why no device can be found: no adapter, missing driver, adapter held by another program,
    /// or the adapter is fine and the device does not answer (switched off, not cabled).
    /// </summary>
    public static PcanProblem DiagnoseNoDeviceFound()
    {
        try
        {
            var anyAdapter = false;

            foreach (var item in HandlesArray)
            {
                var stsResult = Api.GetValue(item, PcanParameter.ChannelCondition, out uint buffer);

                if (stsResult == PcanStatus.OK &&
                    ((ChannelCondition) buffer & (ChannelCondition.ChannelAvailable | ChannelCondition.ChannelOccupied)) != 0)
                    anyAdapter = true;
            }

            if (!anyAdapter)
            {
                // The PCAN-Basic library loads without the PEAK driver: only an open tells that the driver is missing
                var stsResult = Api.Initialize(PcanChannel.Usb01, Bitrate.Pcan500);

                if (stsResult == PcanStatus.OK)
                    Api.Uninitialize(PcanChannel.Usb01);

                return PcanException.ProblemFromStatus(stsResult, true) == PcanProblem.DriverMissing
                    ? PcanProblem.DriverMissing
                    : PcanProblem.AdapterNotConnected;
            }

            return IsAnyPcanInterfaceUsedByAnotherProgram() ? PcanProblem.UsedByAnotherProgram : PcanProblem.DeviceNotAnswering;
        }
        catch (DllNotFoundException)
        {
            return PcanProblem.DriverMissing;
        }
    }

    /// <summary>
    /// Gives the interface back, so that it can be opened again (by this or another program).
    /// </summary>
    public void Release()
    {
        lock (OpenInstances)
        {
            if (_canChannel == PcanChannel.None)
                return;

            Api.Reset(_canChannel);
            Api.Uninitialize(_canChannel);

            if (OpenInstances.TryGetValue(_canChannel, out var reference) &&
                reference.TryGetTarget(out var owner) && ReferenceEquals(owner, this))
                OpenInstances.Remove(_canChannel);

            _canChannel = PcanChannel.None;
        }
    }

    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }
}
