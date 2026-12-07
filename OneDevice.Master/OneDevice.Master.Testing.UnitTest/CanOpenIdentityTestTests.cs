using System.Text;
using DeviceDescriptor.CanOpen;
using OneDevice.Master.CanOpen.Testing;
using OneDevice.Master.Testing;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>The CANopen identity test case against a simulated node with the sample EDS.</summary>
public class CanOpenIdentityTestTests
{
    private const int NodeId = 5;
    private static readonly string EdsPath = Path.Combine(AppContext.BaseDirectory, "TestData", "SampleSensor.eds");

    private static DeviceModel Model() =>
        DeviceModel.FromEds(EdsParser.Load(EdsPath), 0x1AB, 0x10203, "SampleSensor.eds");

    /// <summary>
    ///     A node that behaves like the sample EDS says: access rights are enforced with the CiA 301 abort codes.
    ///     Reduced to what the identity test needs (SDO upload and download), as a <see cref="ITestTarget" />.
    /// </summary>
    private sealed class SimNode
    {
        public readonly Dictionary<(int, int), byte[]> Objects = new()
        {
            [(0x1000, 0)] = [0x96, 0x01, 0x08, 0x00], [(0x1001, 0)] = [0x00],
            [(0x1008, 0)] = Encoding.Latin1.GetBytes("SI-1000"),
            [(0x1017, 0)] = [0xE8, 0x03], [(0x1018, 0)] = [0x04], [(0x1018, 1)] = [0xAB, 0x01, 0, 0],
            [(0x1018, 2)] = [0x03, 0x02, 0x01, 0], [(0x1018, 3)] = [0x01, 0, 0x02, 0],
            [(0x1018, 4)] = [0x4E, 0x61, 0xBC, 0],
            [(0x2000, 0)] = [0x0A, 0x00], [(0x2001, 0)] = [0xFF, 0xFF]
        };

        public readonly List<(int Index, int Sub, byte[] Data)> Writes = [];
        private readonly Descriptor _eds = EdsParser.Load(EdsPath);

        public ITestTarget Target() => new CanOpenTestTarget(NodeId,
            (index, sub, _) => Task.FromResult(Read(index, sub)),
            (index, sub, data, _) => Task.FromResult(Write(index, sub, data)));

        private static SdoAnswer Abort(uint code) => new(false, [], code, $"SDO abort 0x{code:X8}");

        private SdoAnswer Read(int index, int sub)
        {
            var entry = _eds.Find(index, sub);
            if (entry?.EdsAccess == EdsAccessType.WriteOnly) return Abort(CanOpenErrors.WriteOnly);
            if (Objects.TryGetValue((index, sub), out var data)) return new SdoAnswer(true, data);
            return Abort(_eds.Objects.Any(o => o.Index == index)
                ? CanOpenErrors.SubindexDoesNotExist
                : CanOpenErrors.ObjectDoesNotExist);
        }

        private SdoAnswer Write(int index, int sub, byte[] data)
        {
            Writes.Add((index, sub, data));
            var entry = _eds.Find(index, sub);
            if (entry == null) return Abort(CanOpenErrors.ObjectDoesNotExist);
            if (!entry.EdsAccess.CanWrite()) return Abort(CanOpenErrors.ReadOnly);
            Objects[(index, sub)] = data;
            return new SdoAnswer(true, []);
        }
    }

    private static Task<TestCaseResult> Run(SimNode node, DeviceModel? device = null) =>
        new CanOpenIdentityTest().RunAsync(new TestContext(node.Target(), device ?? Model()));

    [Fact]
    public async Task Identity_MatchesTheEds_AndFailsForAnotherDevice()
    {
        var node = new SimNode();
        Assert.Equal(TestVerdict.Passed, (await Run(node)).Verdict);

        node.Objects[(0x1018, 2)] = [9, 9, 9, 9];
        var result = await Run(node);
        Assert.Equal(TestVerdict.Failed, result.Verdict);
        Assert.Contains("0x09090909", result.Checks.Single(c => c.Verdict == TestVerdict.Failed).Detail);
    }

    [Fact]
    public async Task It_reads_the_identity_object_and_writes_nothing()
    {
        var node = new SimNode();

        var result = await Run(node);

        Assert.Equal("CANOPEN_TC_IDENT", result.Id);
        Assert.Equal(["Vendor-ID", "Product code", "Revision number"], result.Checks.Select(c => c.Check));
        Assert.All(result.Checks, c => Assert.Contains("0x1018", c.SentToSensor));
        Assert.Empty(node.Writes);
        Assert.False(((IDeviceTest)new CanOpenIdentityTest()).Writes);
    }

    /// <summary>The CANopen cases are only offered for an EDS-described node, the IO-Link ones only for a sensor.</summary>
    [Fact]
    public void It_applies_only_to_canopen()
    {
        Assert.True(new CanOpenIdentityTest().AppliesTo(Model()));
        Assert.False(new CanOpenIdentityTest()
            .AppliesTo(new DeviceModel(TestProtocols.IoLink, 1, 3147528, null, [])));
    }

    [Fact]
    public async Task Without_a_device_info_section_the_test_reports_an_error()
    {
        var device = Model() with { CanOpenDeviceInfo = null };

        var result = await Run(new SimNode(), device);

        Assert.Equal(TestVerdict.Failed, result.Verdict);
        Assert.Contains("[DeviceInfo]", result.Error);
        Assert.Empty(result.Checks);
    }

    [Fact]
    public async Task A_node_that_does_not_answer_fails_the_check()
    {
        var node = new SimNode();
        node.Objects.Remove((0x1018, 1));

        var result = await Run(node);

        Assert.Equal(TestVerdict.Failed, result.Checks[0].Verdict);
        Assert.Contains("0x06090011", result.Checks[0].ReceivedFromSensor);
        Assert.Contains("readable", result.Checks[0].Detail);
    }
}
