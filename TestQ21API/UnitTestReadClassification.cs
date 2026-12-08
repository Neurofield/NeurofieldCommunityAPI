using Peak.Can.Basic;
using Q21API;

namespace TestQ21API;

/// <summary>
/// How the result of a PCAN read is classified. These tests need no adapter and no device.
/// </summary>
[TestClass]
public class UnitTestReadClassification
{
    private static PcanMessage Frame(MessageType type = MessageType.Extended)
    {
        // a query answer of a Q21 Rev-M with serial 1
        return new PcanMessage(0x01A60100, type, 8, new byte[8]);
    }

    [TestMethod]
    public void OkWithAFrameIsAFrame()
    {
        Assert.AreEqual(ReadResult.Frame, NeurofieldCommunityCANBUSApiBase.ClassifyRead(PcanStatus.OK, Frame()));
    }

    [TestMethod]
    public void EmptyQueueIsNotAFrame()
    {
        // the message of a failed read is not a frame, whatever it holds
        Assert.AreEqual(ReadResult.Empty, NeurofieldCommunityCANBUSApiBase.ClassifyRead(PcanStatus.ReceiveQueueEmpty, Frame()));
        Assert.AreEqual(ReadResult.Empty, NeurofieldCommunityCANBUSApiBase.ClassifyRead(PcanStatus.ReceiveQueueEmpty, null));
    }

    [TestMethod]
    public void BusWarningsAreSkipped()
    {
        foreach (var status in new[] { PcanStatus.BusLight, PcanStatus.BusHeavy, PcanStatus.BusPassive,
                     PcanStatus.BusHeavy | PcanStatus.ReceiveQueueEmpty })
            Assert.AreEqual(ReadResult.BusError, NeurofieldCommunityCANBUSApiBase.ClassifyRead(status, null), status.ToString());
    }

    [TestMethod]
    public void StatusAndErrorFramesOfTheAdapterAreSkipped()
    {
        Assert.AreEqual(ReadResult.BusError, NeurofieldCommunityCANBUSApiBase.ClassifyRead(PcanStatus.OK, Frame(MessageType.Status)));
        Assert.AreEqual(ReadResult.BusError, NeurofieldCommunityCANBUSApiBase.ClassifyRead(PcanStatus.OK, Frame(MessageType.Error)));
        Assert.AreEqual(ReadResult.BusError, NeurofieldCommunityCANBUSApiBase.ClassifyRead(PcanStatus.OK, null));
    }

    [TestMethod]
    public void LostFramesDoNotStopTheStream()
    {
        foreach (var status in new[] { PcanStatus.Overrun, PcanStatus.ReceiveQueueOverrun,
                     PcanStatus.Overrun | PcanStatus.ReceiveQueueOverrun, PcanStatus.Overrun | PcanStatus.ReceiveQueueEmpty })
            Assert.AreEqual(ReadResult.FramesLost, NeurofieldCommunityCANBUSApiBase.ClassifyRead(status, null), status.ToString());
    }

    [TestMethod]
    public void BusOffThrows()
    {
        var e = Assert.ThrowsException<Exception>(() => NeurofieldCommunityCANBUSApiBase.ClassifyRead(PcanStatus.BusOff, null));
        StringAssert.StartsWith(e.Message, "Bus error");

        Assert.ThrowsException<Exception>(() =>
            NeurofieldCommunityCANBUSApiBase.ClassifyRead(PcanStatus.BusOff | PcanStatus.ReceiveQueueEmpty, null));
    }

    [TestMethod]
    public void UnpluggedAdapterThrowsAdapterGone()
    {
        foreach (var status in new[] { PcanStatus.IllegalHardwareHandle, PcanStatus.IllegalNetHandle, PcanStatus.IllegalClientHandle })
        {
            var e = Assert.ThrowsException<PcanException>(() => NeurofieldCommunityCANBUSApiBase.ClassifyRead(status, null), status.ToString());
            Assert.AreEqual(PcanProblem.AdapterGone, e.Problem);
            Assert.IsNotNull(e.TechnicalDetails);
        }
    }

    [TestMethod]
    public void OtherErrorsThrow()
    {
        Assert.ThrowsException<Exception>(() => NeurofieldCommunityCANBUSApiBase.ClassifyRead(PcanStatus.Initialize, null));
        Assert.ThrowsException<Exception>(() => NeurofieldCommunityCANBUSApiBase.ClassifyRead(PcanStatus.InvalidParameter, null));
    }

    [TestMethod]
    public void ProblemFromStatus()
    {
        Assert.AreEqual(PcanProblem.DriverMissing, PcanException.ProblemFromStatus(PcanStatus.NoDriver, true));
        Assert.AreEqual(PcanProblem.UsedByAnotherProgram, PcanException.ProblemFromStatus(PcanStatus.Initialize, true));
        Assert.AreEqual(PcanProblem.UsedByAnotherProgram, PcanException.ProblemFromStatus(PcanStatus.HardwareInUse, true));
        Assert.AreEqual(PcanProblem.AdapterGone, PcanException.ProblemFromStatus(PcanStatus.IllegalHardwareHandle));
        Assert.AreEqual(PcanProblem.DeviceNotAnswering, PcanException.ProblemFromStatus(PcanStatus.BusHeavy));
        Assert.AreEqual(PcanProblem.ConnectionUnstable, PcanException.ProblemFromStatus(PcanStatus.Overrun));

        // the in-use codes share bits with the illegal handle codes: they must not be mixed up
        Assert.IsFalse(PcanException.IsAdapterGone(PcanStatus.HardwareInUse));
        Assert.IsFalse(PcanException.IsAdapterGone(PcanStatus.NetInUse));
    }
}
