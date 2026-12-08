using Peak.Can.Basic;

namespace Q21API;

/// <summary>
/// What is wrong with the PCAN-USB connection, as far as the user can do something about it
/// </summary>
public enum PcanProblem
{
    /// <summary>The PEAK driver of the adapter is not installed</summary>
    DriverMissing,
    /// <summary>No adapter is plugged into the computer</summary>
    AdapterNotConnected,
    /// <summary>Another program holds the adapter (PCAN-View, a Neurofield program, a second copy of your program)</summary>
    UsedByAnotherProgram,
    /// <summary>The adapter was unplugged while it was in use</summary>
    AdapterGone,
    /// <summary>The adapter is fine but no device answers: switched off or not cabled</summary>
    DeviceNotAnswering,
    /// <summary>Bus warnings or overruns: cable or power</summary>
    ConnectionUnstable,
    /// <summary>The adapter could not be opened for a reason that is not one of the above</summary>
    CouldNotStart,
    Other
}

/// <summary>
/// A PCAN-USB problem. The message is written for the user, the PCAN status text is in <see cref="TechnicalDetails"/>.
/// </summary>
public class PcanException : Exception
{
    public PcanProblem Problem { get; }

    /// <summary>
    /// The PCAN status text, for support. May be null.
    /// </summary>
    public string TechnicalDetails { get; }

    /// <param name="problem"></param>
    /// <param name="technicalDetails">PCAN status text</param>
    /// <param name="prefix">what failed, put in front of the user message, e.g. "No EEG device found. "</param>
    public PcanException(PcanProblem problem, string technicalDetails = null, string prefix = null)
        : base(prefix + UserMessage(problem))
    {
        Problem = problem;
        TechnicalDetails = technicalDetails;
    }

    public static string UserMessage(PcanProblem problem)
    {
        return problem switch
        {
            PcanProblem.DriverMissing => "Please install the PCAN-USB adapter driver first.",
            PcanProblem.AdapterNotConnected => "The PCAN-USB adapter is not connected to the computer.",
            PcanProblem.UsedByAnotherProgram =>
                "The PCAN-USB adapter is being used by another program. Close PCAN-View and any other program that uses the adapter, then try again.",
            PcanProblem.AdapterGone => "The PCAN-USB adapter is no longer available. Unplug it, plug it back in and try again.",
            PcanProblem.DeviceNotAnswering =>
                "No reply from the device. Check that it is switched on and connected to the adapter. If it is on, switch it off and on again.",
            PcanProblem.ConnectionUnstable => "The connection to the device is unstable. Check the cable and power.",
            PcanProblem.CouldNotStart =>
                "The PCAN-USB adapter could not be started. Close PCAN-View or any other program that may be using it, then try again. " +
                "If that does not help, unplug the adapter, plug it back in and try again.",
            _ => "Something went wrong while talking to the PCAN-USB adapter."
        };
    }

    /// <summary>
    /// PCAN_ERROR_REGTEST: the driver test failed. This version of the PEAK .NET wrapper has no name for it.
    /// </summary>
    private const PcanStatus RegistrationTestFailed = (PcanStatus)0x100;

    /// <summary>
    /// True for the statuses that mean the adapter is not there (any more)
    /// </summary>
    public static bool IsAdapterGone(PcanStatus status)
    {
        // the illegal handle codes share bits with HardwareInUse / NetInUse, so compare the masked value
        var illegalHandle = status & PcanStatus.IllegalHandle;

        return illegalHandle == PcanStatus.IllegalHardwareHandle || illegalHandle == PcanStatus.IllegalNetHandle ||
               illegalHandle == PcanStatus.IllegalClientHandle;
    }

    /// <summary>
    /// The problem behind a PCAN status
    /// </summary>
    /// <param name="status"></param>
    /// <param name="atOpen">the status is the result of opening the interface</param>
    public static PcanProblem ProblemFromStatus(PcanStatus status, bool atOpen = false)
    {
        if ((status & (PcanStatus.NoDriver | RegistrationTestFailed)) != 0)
            return PcanProblem.DriverMissing;

        if (IsAdapterGone(status))
            return PcanProblem.AdapterGone;

        if ((status & (PcanStatus.HardwareInUse | PcanStatus.NetInUse)) != 0)
            return PcanProblem.UsedByAnotherProgram;

        // Only one process can open an interface: a second one gets this status from the open
        if (atOpen && (status & PcanStatus.Initialize) != 0)
            return PcanProblem.UsedByAnotherProgram;

        if ((status & (PcanStatus.BusOff | PcanStatus.BusHeavy | PcanStatus.BusPassive)) != 0)
            return PcanProblem.DeviceNotAnswering;

        if ((status & (PcanStatus.BusLight | PcanStatus.Overrun | PcanStatus.ReceiveQueueOverrun)) != 0)
            return PcanProblem.ConnectionUnstable;

        if ((status & (PcanStatus.Initialize | PcanStatus.Resource | PcanStatus.InvalidOperation)) != 0)
            return PcanProblem.CouldNotStart;

        return PcanProblem.Other;
    }
}
