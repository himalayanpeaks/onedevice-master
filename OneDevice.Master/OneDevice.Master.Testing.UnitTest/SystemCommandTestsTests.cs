using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>Device reset, Application reset, Restore factory settings and Back-to-box against a simulated UB6000.</summary>
public class SystemCommandTestsTests
{
    private static DeviceParameter Var(string name, int index, int sub, DataType type, int bits, int offset = 0, string? def = null,
        bool excluded = false, AccessType access = AccessType.RW, string? min = null, string? max = null, string? valid = null) =>
        new(name, index, sub, access, type, bits, offset, min, max, def, valid, true) { ExcludedFromDataStorage = excluded };

    // 24 tag (no default), 60 switching points (defaults 400 / 6000), 97 beam width (default 2, values 0/2),
    // 192 install tag (excluded, no default), 36 DeviceStatus
    private static readonly DeviceParameter[] Iodd =
    [
        Var("ApplicationSpecificTag", 24, 0, DataType.CHAR, 256),
        Var("SSC01_Param", 60, 0, DataType.Record, 64),
        Var("SSC01_Param.SP1", 60, 1, DataType.INT, 32, offset: 32, def: "400", min: "350", max: "9000"),
        Var("SSC01_Param.SP2", 60, 2, DataType.INT, 32, offset: 0, def: "6000", min: "350", max: "9000"),
        Var("BeamWidth", 97, 0, DataType.UINT, 8, def: "2", valid: "0,2"),
        Var("InstallTag", 192, 0, DataType.CHAR, 256, excluded: true),
        Var("DeviceStatus", 36, 0, DataType.UINT, 8, access: AccessType.R)
    ];

    private static readonly byte[] UserSp = [0x00, 0x00, 0x1B, 0x6F, 0x00, 0x00, 0x03, 0x20];
    private static readonly byte[] DefaultSp = [0x00, 0x00, 0x01, 0x90, 0x00, 0x00, 0x17, 0x70];

    /// <summary>Behaves like a UB6000 that supports the given SystemCommands; reports events and Data Storage.</summary>
    private sealed class Sensor : ITestTarget, IDeviceEventSource, IMasterDataStorage
    {
        public readonly Dictionary<int, byte[]> Values = new()
        {
            [24] = "Your automation"u8.ToArray(), [60] = UserSp, [97] = [0x00], [192] = "***"u8.ToArray(), [36] = [0x00],
            [0] = Convert.FromHexString("0022211B11C300000130070800000000"), [3] = [0x00, 0x00]
        };

        public readonly List<DeviceEvent> Events = [];
        public readonly List<(int Index, int Sub, byte[] Data)> Writes = [];
        public bool Communicating = true;
        public bool DataStorage = true;
        public bool PowerCycleAfterFirstWait;
        private int _failedReads;
        public int ExtraStartups;
        private long _seq;

        public string Protocol => TestProtocols.IoLink;
        public int Port => 0;

        private void Event(DeviceEventKind kind, int code = 0, int mode = 0) =>
            Events.Add(new DeviceEvent(++_seq, DateTimeOffset.UtcNow, kind, code, mode, 1));

        private void Restart()
        {
            Event(DeviceEventKind.CommunicationLost);
            for (var i = 0; i <= ExtraStartups; i++) Event(DeviceEventKind.CommunicationStarted);
            Event(DeviceEventKind.Event, 0x4000, DeviceEvent.ModeAppears);
        }

        private void Defaults()
        {
            Values[60] = DefaultSp;
            Values[97] = [0x02];
        }

        public Task<AccessResult> ReadAsync(int index, int subindex, CancellationToken ct = default)
        {
            if (!Communicating)
            {
                if (PowerCycleAfterFirstWait && ++_failedReads > 1) // the user power-cycles after being asked
                {
                    Communicating = true;
                    Event(DeviceEventKind.CommunicationStarted);
                    Event(DeviceEventKind.Event, 0x4000, DeviceEvent.ModeAppears);
                }

                return Task.FromResult(AccessResult.Failed("No device"));
            }

            if (index == 3 && subindex == 2) return Ok([Values[3][1]]);
            return Ok(Values[index]);
        }

        public Task<AccessResult> WriteAsync(int index, int subindex, byte[] data, CancellationToken ct = default)
        {
            Writes.Add((index, subindex, data));
            if (!Communicating) return Task.FromResult(AccessResult.Failed("No device"));
            switch (index)
            {
                case 2:
                    switch (data[0])
                    {
                        case 0x80: Restart(); break;
                        case 0x81:
                            Defaults();
                            Event(DeviceEventKind.Event, DeviceEvent.DsUploadRequest, DeviceEvent.ModeSingleShot);
                            Values[3] = [0x00, 0x80];
                            break;
                        case 0x82:
                            Defaults();
                            Values[3] = [0x00, 0x00];
                            break;
                        case 0x83:
                            Defaults();
                            Values[3] = [0x00, 0x00];
                            Communicating = false;
                            Event(DeviceEventKind.CommunicationLost);
                            break;
                    }

                    return Ok([]);
                case 3:
                    Values[3] = [0x00, 0x00];
                    return Ok([]);
                default:
                    Values[index] = data;
                    return Ok([]);
            }
        }

        public Task<DeviceEvents> EventsAfterAsync(long after, CancellationToken ct = default) =>
            Task.FromResult(new DeviceEvents(true, _seq, Events.Where(e => e.Sequence > after).ToList()));

        public Task<bool> IsDataStorageEnabledAsync(CancellationToken ct = default) => Task.FromResult(DataStorage);

        public Task<AccessResult> SetDataStorageAsync(bool enabled, CancellationToken ct = default)
        {
            DataStorage = enabled;
            return Ok([]);
        }

        private static Task<AccessResult> Ok(byte[] data) => Task.FromResult(AccessResult.Ok(data));
    }

    private static DeviceModel Device(params int[] commands) =>
        new(TestProtocols.IoLink, 1, 3147528, new DeviceIdentity(1, 3147528, [], []), Iodd)
        {
            Communication = new DeviceCommunication("V1.1", 3300, true),
            Features = new DeviceFeatures(true, true, false),
            SystemCommands = commands
        };

    private static TestContext Context(ITestTarget target, params int[] commands) => new(target, Device(commands));

    [Fact]
    public async Task Application_reset_passes_and_restores_the_users_settings()
    {
        var sensor = new Sensor();

        var result = await new ApplicationResetTest { WaitAfterCommand = TimeSpan.Zero }.RunAsync(Context(sensor, 0x81, 0x83));

        Assert.True(result.Verdict == TestVerdict.Passed, string.Join("\n", result.Checks.Where(c => c.Verdict == TestVerdict.Failed)));
        Assert.Equal(UserSp, sensor.Values[60]);
        Assert.Equal([0x00], sensor.Values[97]);
        Assert.True(sensor.DataStorage);
        Assert.Contains(sensor.Writes, w => w is { Index: 3, Sub: 1 } && w.Data[0] == 0x04);
    }

    [Fact]
    public async Task Application_reset_without_restart_passes_step_f()
    {
        var sensor = new Sensor();
        var test = new ApplicationResetTest { WaitAfterCommand = TimeSpan.Zero };

        // the simulated Device keeps communicating on Application reset
        var result = await test.RunAsync(Context(sensor, 0x81));
        Assert.Equal(TestVerdict.Passed, result.Checks.Single(c => c.Check.StartsWith("f)")).Verdict);
    }

    [Fact]
    public async Task Device_reset_needs_exactly_one_startup()
    {
        var good = await new DeviceResetTest { RestartTime = TimeSpan.FromSeconds(3) }.RunAsync(Context(new Sensor(), 0x80));
        var twice = await new DeviceResetTest { RestartTime = TimeSpan.FromSeconds(3) }
            .RunAsync(Context(new Sensor { ExtraStartups = 1 }, 0x80));

        Assert.True(good.Verdict == TestVerdict.Passed, string.Join("\n", good.Checks.Where(c => c.Verdict == TestVerdict.Failed)));
        Assert.Equal(TestVerdict.Failed, twice.Checks.Single(c => c.Check.StartsWith("g)")).Verdict);
    }

    [Fact]
    public async Task Restore_factory_settings_checks_defaults_and_restores()
    {
        var sensor = new Sensor();

        var result = await new RestoreFactorySettingsTest { WaitAfterCommand = TimeSpan.Zero }.RunAsync(Context(sensor, 0x82));

        Assert.True(result.Verdict == TestVerdict.Passed, string.Join("\n", result.Checks.Where(c => c.Verdict == TestVerdict.Failed)));
        Assert.Contains(result.Checks, c => c.Check.StartsWith("<parvalue_b> = defaultValue · Index 60") && c.Verdict == TestVerdict.Passed);
        Assert.DoesNotContain(result.Checks, c => c.Check.Contains("defaultValue · Index 192"));
        Assert.Equal(UserSp, sensor.Values[60]);
    }

    [Fact]
    public async Task Back_to_box_waits_for_the_power_cycle_then_checks_defaults()
    {
        var sensor = new Sensor { PowerCycleAfterFirstWait = true };

        var result = await new BackToBoxTest { WaitAfterCommand = TimeSpan.Zero }.RunAsync(Context(sensor, 0x81, 0x83));

        Assert.True(result.Verdict == TestVerdict.Passed, string.Join("\n", result.Checks.Where(c => c.Verdict == TestVerdict.Failed)));
        Assert.Contains(result.Checks, c => c.Verdict == TestVerdict.Info && c.Check.Contains("POWER-CYCLE"));
        Assert.Contains(sensor.Writes, w => w.Index == 2 && w.Data[0] == 0x03); // ParamDownloadStart (block parameterization)
        Assert.Equal(UserSp, sensor.Values[60]);
        Assert.NotNull(((IDeviceTest)new BackToBoxTest()).UserAction);
    }

    [Theory]
    [InlineData(0x80)]
    [InlineData(0x82)]
    public async Task Unsupported_commands_are_not_applicable(int command)
    {
        var sensor = new Sensor();
        IDeviceTest test = command == 0x80 ? new DeviceResetTest() : new RestoreFactorySettingsTest();

        var result = await test.RunAsync(Context(sensor, 0x81, 0x83, 0x41));

        Assert.Equal(TestVerdict.Skipped, result.Verdict);
        Assert.Empty(sensor.Writes);
    }

    [Fact]
    public async Task Without_port_events_the_test_is_not_applicable_and_sends_nothing()
    {
        var target = new FakeTarget();

        var result = await new DeviceResetTest().RunAsync(Context(target, 0x80));

        Assert.Equal(TestVerdict.Skipped, result.Verdict);
        Assert.Contains("IDeviceEventSource", result.Checks.Single().Detail);
        Assert.Empty(target.Writes);
    }

    [Fact]
    public void Only_back_to_box_needs_the_user_and_every_case_has_its_spec_id()
    {
        var tests = IoLinkTests.All();

        Assert.Equal(["SDCI_TC_0149", "SDCI_TC_0152", "SDCI_TC_0123", "SDCI_TC_0150", "SDCI_TC_0151", "SDCI_TC_0155",
            "SDCI_TC_0156", "SDCI_TC_0157", "SDCI_TC_0316", "SDCI_TC_0317", "SDCI_TC_0318", "OD_TC_NEG_LIMITS"], tests.Select(t => t.Id));
        Assert.Equal(["SDCI_TC_0318"], tests.Where(t => t.UserAction != null).Select(t => t.Id));
        Assert.Equal(["SDCI_TC_0149", "SDCI_TC_0150", "SDCI_TC_0151"], tests.Where(t => !t.Writes).Select(t => t.Id));
    }
}
