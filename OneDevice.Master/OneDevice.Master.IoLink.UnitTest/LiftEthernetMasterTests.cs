using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.IoLink.Products;
using OneDevice.Master.IoLink.Products.LiftEthernet;
using Xunit;
using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Master.IoLink.UnitTest;

/// <summary>
///     LiftEthernetMaster against a fake REST server. Responses are the JSON shapes of the firmware
///     (iolink-ethernet-master, docs/rest-api.md), recorded with a P+F UB6000 on port 1.
/// </summary>
public class LiftEthernetMasterTests
{
    private sealed class AcceptAll : IValidator
    {
        public Regex ValidationRegex { get; } = new("(.*)");
        public bool Validate(string inputString) => true;
        public string GetExample() => "192.168.10.2";
    }

    /// <summary>Fake firmware: "METHOD path?query" -> (status, body). Unknown routes give 404.</summary>
    private sealed class FakeMaster : HttpMessageHandler
    {
        public readonly Dictionary<string, Func<string?, (HttpStatusCode, string)>> Routes = new();
        public readonly List<(string Route, string? Body)> Requests = new();

        /// <summary>Routes that never answer (master stopped responding): the request ends only when cancelled.</summary>
        public readonly HashSet<string> Hanging = new();

        public void On(string route, HttpStatusCode status, string body) => Routes[route] = _ => (status, body);
        public void On(string route, string body) => On(route, HttpStatusCode.OK, body);

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var route = $"{request.Method} {request.RequestUri!.PathAndQuery}";
            var body = request.Content?.ReadAsStringAsync(cancellationToken).Result;
            lock (Requests) Requests.Add((route, body));
            var (status, text) = Routes.TryGetValue(route, out var f)
                ? f(body)
                : (HttpStatusCode.NotFound, "{\"code\":404,\"message\":\"not found\"}");
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(text, Encoding.UTF8, "application/json")
            };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (Hanging.Contains($"{request.Method} {request.RequestUri!.PathAndQuery}"))
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return Send(request, cancellationToken);
        }
    }

    /// <summary>Exposes the announcer poll for the tests.</summary>
    private sealed class TestableMaster(HttpMessageHandler handler) : LiftEthernetMaster(handler)
    {
        public InternalDataHAL? Poll()
        {
            var before = new InternalDataHAL();
            var data = before;
            FetchDataForTunnel(ref data);
            return ReferenceEquals(data, before) ? null : data;
        }
    }

    private const string Api = "/iolink/v1/";

    private const string MasterIdent =
        "{\"vendorName\":\"Lift\",\"productName\":\"LiftEthernetMaster\",\"serialNumber\":\"313037343233510800330038\"," +
        "\"hardwareRevision\":\"NUCLEO-H753ZI + Pinetek PT-1201 (MAX14819)\",\"firmwareRevision\":\"0.2.0\"," +
        "\"ioLinkRevision\":\"1.1\",\"numberOfPorts\":2,\"portTypes\":[\"CLASS_A\",\"CLASS_A\"]}";

    private const string StatusOperate =
        "{\"portNumber\":1,\"statusInfo\":\"OPERATE\",\"ioLinkRevision\":\"1.1\",\"transmissionRate\":\"COM2\"," +
        "\"masterCycleTimeUs\":12400,\"vendorId\":1,\"deviceId\":3147528,\"pdInValid\":true,\"pdOutValid\":true}";

    private const string ConfigAuto =
        "{\"portNumber\":1,\"mode\":\"IOLINK_AUTOSTART\",\"validationAndBackup\":\"NO_CHECK\",\"cycleTimeUs\":0," +
        "\"vendorId\":0,\"deviceId\":0}";

    private static string Events(long last, params (long seq, int port, int code, int qualifier, string source)[] events)
    {
        var items = events.Select(e =>
            $"{{\"sequence\":{e.seq},\"timeMs\":1000,\"severity\":\"WARNING\",\"origin\":{{\"masterNumber\":1," +
            $"\"portNumber\":{e.port},\"deviceAlias\":\"master1port{e.port}\",\"source\":\"{e.source}\"}}," +
            $"\"message\":{{\"code\":{e.code},\"mode\":\"APPEARS\",\"type\":\"WARNING\",\"instance\":4," +
            $"\"qualifier\":{e.qualifier}}}}}");
        return $"{{\"lastSequence\":{last},\"events\":[{string.Join(",", items)}]}}";
    }

    private static (TestableMaster master, FakeMaster fake) Connected(long lastEventSequence = 0,
        Action<TestableMaster>? configure = null)
    {
        var fake = new FakeMaster();
        fake.On($"GET {Api}masters/1/identification", MasterIdent);
        fake.On($"GET {Api}events?since=2147483647&top=1", Events(lastEventSequence));
        var master = new TestableMaster(fake);
        configure?.Invoke(master);
        Assert.Equal(OneDevice.Module.Definition.ConnectionError.NoError, master.Open("192.168.10.2", new AcceptAll()));
        return (master, fake);
    }

    [Fact]
    public void Open_ReadsIdentification_AndUsesPortFromInitString()
    {
        var fake = new FakeMaster();
        fake.On($"GET {Api}masters/1/identification", MasterIdent);
        var master = new LiftEthernetMaster(fake, numberOfPorts: 8);

        var result = master.Open("192.168.10.2:8080", new AcceptAll());

        Assert.Equal(OneDevice.Module.Definition.ConnectionError.NoError, result);
        Assert.Equal(2, master.NumberOfChannels); // from the master, not the constructor
        Assert.Equal("Lift LiftEthernetMaster 0.2.0", master.MasterDescription);
    }

    [Fact]
    public void Open_Fails_WhenMasterDoesNotAnswer()
    {
        var fake = new FakeMaster(); // every route 404
        var master = new LiftEthernetMaster(fake);

        Assert.Equal(OneDevice.Module.Definition.ConnectionError.CommunicationError,
            master.Open("192.168.10.2", new AcceptAll()));
    }

    [Theory]
    [InlineData(t_eTargetMode.SM_MODE_RESET, "DEACTIVATED")]
    [InlineData(t_eTargetMode.SM_MODE_SIO_INPUT, "DIGITAL_INPUT")]
    [InlineData(t_eTargetMode.SM_MODE_SIO_OUTPUT, "DIGITAL_OUTPUT")]
    [InlineData(t_eTargetMode.SM_MODE_IOLINK_OPERATE, "IOLINK_AUTOSTART")]
    [InlineData(t_eTargetMode.SM_MODE_IOLINK_PREOP, "IOLINK_AUTOSTART")]
    public void SetMode_PostsPartialConfiguration(t_eTargetMode mode, string restMode)
    {
        var (master, fake) = Connected();
        master.SensorPortNumber = 1; // physical port 2
        fake.On($"POST {Api}masters/1/ports/2/configuration", ConfigAuto);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.SetMode(mode, 2000));

        var post = fake.Requests.Single(r => r.Route.StartsWith("POST"));
        Assert.Equal($"{{\"mode\":\"{restMode}\",\"cycleTimeUs\":2000}}", post.Body);
    }

    [Fact]
    public void SetMode_WithDataStorageDisabled_SwitchesValidationOff()
    {
        var (master, fake) = Connected();
        fake.On($"POST {Api}masters/1/ports/1/configuration", ConfigAuto);

        master.SetMode(t_eTargetMode.SM_MODE_IOLINK_OPERATE, t_ePortModeDetails.SM_MODE_FREE_RUNNING,
            t_eDsConfigureCommands.DS_CFG_DISABLED, t_eIoLinkVersion.VERSION_1_1);

        var post = fake.Requests.Single(r => r.Route.StartsWith("POST"));
        Assert.Contains("\"validationAndBackup\":\"NO_CHECK\"", post.Body);
    }

    [Fact]
    public void ConnectSensorWithMaster_WaitsForOperate()
    {
        var (master, fake) = Connected();
        master.OperateTimeout = TimeSpan.FromSeconds(3);
        fake.On($"POST {Api}masters/1/ports/1/configuration", ConfigAuto);
        var calls = 0;
        fake.Routes[$"GET {Api}masters/1/ports/1/status"] = _ => ++calls < 2
            ? (HttpStatusCode.OK, StatusOperate.Replace("\"OPERATE\"", "\"NO_DEVICE\""))
            : (HttpStatusCode.OK, StatusOperate);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ConnectSensorWithMaster());
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ConnectSensorWithMaster_ReportsMissingDevice()
    {
        var (master, fake) = Connected();
        master.OperateTimeout = TimeSpan.FromMilliseconds(300);
        fake.On($"POST {Api}masters/1/ports/1/configuration", ConfigAuto);
        fake.On($"GET {Api}masters/1/ports/1/status", StatusOperate.Replace("\"OPERATE\"", "\"NO_DEVICE\""));

        Assert.Equal(t_eInternal_Return_Codes.RETURN_DEVICE_NOT_AVAILABLE, master.ConnectSensorWithMaster());
    }

    [Fact]
    public void ConnectSensorWithMaster_EmptyPort_IsOk_OnceNoDeviceIsSettled()
    {
        var (master, fake) = Connected();
        master.OperateTimeout = TimeSpan.FromSeconds(5);
        master.NoDeviceSettleTime = TimeSpan.FromMilliseconds(300);
        fake.On($"POST {Api}masters/1/ports/1/configuration", ConfigAuto);
        fake.On($"GET {Api}masters/1/ports/1/status", StatusOperate.Replace("\"OPERATE\"", "\"NO_DEVICE\""));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ConnectSensorWithMaster());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");
    }

    [Fact]
    public void ReadRecord_WholeRecord()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Api}devices/master1port1/parameters/16/value",
            "{\"value\":[80,101,112,112,101,114,108,43,70,117,99,104,115]}");

        var err = master.ReadRecord(16, 0, out var data, out var length, out var errorCode, out var additional);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, err);
        Assert.Equal("Pepperl+Fuchs", Encoding.ASCII.GetString(data));
        Assert.Equal(13, length);
        Assert.Equal(0, errorCode);
        Assert.Equal(0, additional);
    }

    [Fact]
    public void ReadRecord_SubindexError_IsSplitIntoErrorAndAdditionalCode()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Api}devices/master1port1/parameters/16/subindices/1/value", HttpStatusCode.InternalServerError,
            "{\"code\":500,\"message\":\"IO-Link error\",\"iolinkError\":{\"code\":32786,\"message\":\"Subindex not available\"}}");

        var err = master.ReadRecord(16, 1, out var data, out _, out var errorCode, out var additional);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_DEVICE_ERROR, err);
        Assert.Empty(data);
        Assert.Equal(0x80, errorCode);
        Assert.Equal(0x12, additional); // Device falls back to reading the whole record on 0x80/0x12
    }

    [Fact]
    public void WriteRecord_PostsByteArray()
    {
        var (master, fake) = Connected();
        fake.On($"POST {Api}devices/master1port1/parameters/24/value", HttpStatusCode.NoContent, "");

        var err = master.WriteRecord(24, 0, [76, 105, 102, 116], out var errorCode, out _);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, err);
        Assert.Equal(0, errorCode);
        Assert.Equal("{\"value\":[76,105,102,116]}", fake.Requests.Last().Body);
    }

    [Fact]
    public void Timeout_And_NotOperate_AreMapped()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Api}devices/master1port1/parameters/16/value", HttpStatusCode.GatewayTimeout,
            "{\"code\":504,\"message\":\"IO-Link request timed out\"}");
        fake.On($"GET {Api}devices/master1port1/processdata/getdata/value", HttpStatusCode.Conflict,
            "{\"code\":409,\"message\":\"device not in OPERATE\"}");

        Assert.Equal(t_eInternal_Return_Codes.RETURN_UART_TIMEOUT, master.ReadRecord(16, 0, out _, out _, out _, out _));
        byte[] pd = [];
        Assert.Equal(t_eInternal_Return_Codes.RETURN_STATE_CONFLICT, master.ProcessDataReadInputs(ref pd, out _, out _));
    }

    [Fact]
    public void ProcessData_ReadInputs_And_WriteOutputs()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Api}devices/master1port1/processdata/getdata/value",
            "{\"iolink\":{\"valid\":true,\"value\":[127,252,253,3]}}");
        fake.On($"POST {Api}devices/master1port1/processdata/setdata/value", HttpStatusCode.NoContent, "");

        byte[] pdIn = [];
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ProcessDataReadInputs(ref pdIn, out var length, out var status));
        Assert.Equal(new byte[] { 0x7F, 0xFC, 0xFD, 0x03 }, pdIn);
        Assert.Equal(4u, length);
        Assert.Equal(0x89u, status); // StateKnown | PdValid | Connected

        byte[] pdOut = [1, 2, 3];
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ProcessDataWriteOutputs(ref pdOut, 2));
        Assert.Equal("{\"iolink\":{\"valid\":true,\"value\":[1,2]}}", fake.Requests.Last().Body);
    }

    [Fact]
    public void GetMode_MapsStatusAndConfiguration()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Api}masters/1/ports/1/status", StatusOperate);
        fake.On($"GET {Api}masters/1/ports/1/configuration", ConfigAuto);

        var err = master.GetMode(out var host, out var deviceId, out var vendorId, out _, out var mode,
            out var state, out var cycle, out var baud);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, err);
        Assert.Equal("192.168.10.2", host);
        Assert.Equal(new byte[] { 0x30, 0x07, 0x08 }, deviceId);
        Assert.Equal(new byte[] { 0x00, 0x01 }, vendorId);
        Assert.Equal((byte)t_eTargetMode.SM_MODE_IOLINK_OPERATE, mode);
        Assert.Equal(0xFF, state);
        Assert.Equal(0x4F, cycle); // 12.4 ms = 6.4 ms + 15 x 0.4 ms -> 0x40 | 15
        Assert.Equal(2, baud);
    }

    [Fact]
    public void Poll_PublishesProcessDataOnlyWhenItChanges()
    {
        var (master, fake) = Connected();
        var value = "[127,252,253,3]";
        fake.Routes[$"GET {Api}devices/master1port1/processdata/getdata/value"] =
            _ => (HttpStatusCode.OK, $"{{\"iolink\":{{\"valid\":true,\"value\":{value}}}}}");
        fake.On($"GET {Api}events?since=0&top=32", Events(0));

        var first = master.Poll();
        var unchanged = master.Poll();
        value = "[0,100,253,3]";
        var changed = master.Poll();

        Assert.NotNull(first);
        Assert.True(first!.ProcessDataChanged);
        Assert.True(first.IsProcessDataValid);
        Assert.Null(unchanged);
        Assert.Equal(new byte[] { 0, 100, 253, 3 }, changed!.ProcessData);
    }

    [Fact]
    public void Poll_DeliversEvents_ForOwnAndOtherPorts()
    {
        var (master, fake) = Connected(lastEventSequence: 3);
        master.EventPollDivider = 1;
        fake.On($"GET {Api}devices/master1port1/processdata/getdata/value",
            "{\"iolink\":{\"valid\":true,\"value\":[127,252,253,3]}}");
        // qualifier 0xE4 = 11 10 0 100: mode APPEARS (3), type WARNING (2), instance 4
        fake.On($"GET {Api}events?since=3&top=32",
            Events(5, (4, 2, 0x1800, 0x5C, "PORT"), (5, 1, 0x8C10, 0xE4, "DEVICE")));
        fake.On($"GET {Api}events?since=5&top=32", Events(5));

        var other = master.Poll(); // port 2 event, published on channel 1
        var own = master.Poll();   // port 1 event, with the process data

        Assert.NotNull(other);
        Assert.Equal(1, other!.ChannelNumber);
        Assert.Equal(0x1800, other.EventCode);
        Assert.Equal(1, other.LocalGenerated);
        Assert.False(other.ProcessDataChanged);

        Assert.NotNull(own);
        Assert.Equal(0, own!.ChannelNumber);
        Assert.Equal(0x8C10, own.EventCode);
        Assert.Equal(3, own.Mode);  // APPEARS
        Assert.Equal(2, own.Type);  // WARNING
        Assert.Equal(4, own.Instance);
        Assert.Equal(0, own.LocalGenerated);
        Assert.True(own.ProcessDataChanged); // first sample of this port
        Assert.Equal(new byte[] { 0x7F, 0xFC, 0xFD, 0x03 }, own.ProcessData);
    }

    [Fact]
    public void ReadEvent_PollsAndDequeues_AndSkipsEventsFromBeforeOpen()
    {
        var (master, fake) = Connected(lastEventSequence: 7);
        fake.On($"GET {Api}events?since=7&top=32", Events(8, (8, 1, 0x1800, 0x5C, "PORT")));
        fake.On($"GET {Api}events?since=8&top=32", Events(8));

        var err = master.ReadEvent(out var number, out var code, out _, out var mode, out _, out _, out var local, out _);
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, err);
        Assert.Equal(8, number);
        Assert.Equal(0x1800, code);
        Assert.Equal(1, mode); // SINGLESHOT (qualifier 0x5C: bits 7-6 = 01)
        Assert.Equal(1, local);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_NO_EVENT,
            master.ReadEvent(out _, out _, out _, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void Events_AfterMasterRestart_AreReadFromTheStart()
    {
        var (master, fake) = Connected(lastEventSequence: 50);
        fake.On($"GET {Api}events?since=50&top=32", Events(2)); // master rebooted: sequence restarted
        fake.On($"GET {Api}events?since=0&top=32", Events(2, (1, 1, 0xFF26, 0x5C, "PORT"), (2, 1, 0x1800, 0x5C, "PORT")));
        fake.On($"GET {Api}events?since=2&top=32", Events(2));

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK,
            master.ReadEvent(out var number, out var code, out _, out _, out _, out _, out _, out _));
        Assert.Equal(1, number);
        Assert.Equal(0xFF26, code);
    }

    // ---------------------------------------------------------------- IMasterHALAsync

    [Fact]
    public async Task OpenAsync_And_ReadRecordAsync()
    {
        var fake = new FakeMaster();
        fake.On($"GET {Api}masters/1/identification", MasterIdent);
        fake.On($"GET {Api}devices/master1port1/parameters/16/value",
            "{\"value\":[80,101,112,112,101,114,108,43,70,117,99,104,115]}");
        IMasterHALAsync master = new LiftEthernetMaster(fake);

        Assert.Equal(OneDevice.Module.Definition.ConnectionError.NoError,
            await master.OpenAsync("192.168.10.2", new AcceptAll()));
        var read = await master.ReadRecordAsync(16, 0);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, read.Status);
        Assert.Equal("Pepperl+Fuchs", Encoding.ASCII.GetString(read.Data));
        Assert.Equal(0, read.ErrorCode);
    }

    [Fact]
    public async Task ReadRecordAsync_IoLinkError_IsSplitIntoErrorAndAdditionalCode()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Api}devices/master1port1/parameters/16/subindices/1/value", HttpStatusCode.InternalServerError,
            "{\"code\":500,\"message\":\"IO-Link error\",\"iolinkError\":{\"code\":32786,\"message\":\"Subindex not available\"}}");

        var read = await master.ReadRecordAsync(16, 1);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_DEVICE_ERROR, read.Status);
        Assert.Empty(read.Data);
        Assert.Equal(0x80, read.ErrorCode);
        Assert.Equal(0x12, read.AdditionalCode);
    }

    [Fact]
    public async Task WriteRecordAsync_PostsByteArray()
    {
        var (master, fake) = Connected();
        fake.On($"POST {Api}devices/master1port1/parameters/24/value", HttpStatusCode.NoContent, "");

        var write = await master.WriteRecordAsync(24, 0, [76, 105, 102, 116]);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, write.Status);
        Assert.Equal("{\"value\":[76,105,102,116]}", fake.Requests.Last().Body);
    }

    [Fact]
    public async Task GetModeAsync_And_GetSensorStatusAsync_MatchTheSyncResults()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Api}masters/1/ports/1/status", StatusOperate);
        fake.On($"GET {Api}masters/1/ports/1/configuration", ConfigAuto);

        var mode = await master.GetModeAsync();
        var sync = master.GetMode(out _, out var deviceId, out var vendorId, out _, out var actual, out var state,
            out var cycle, out var baud);
        var status = await master.GetSensorStatusAsync();

        Assert.Equal(sync, mode.Status);
        Assert.Equal(deviceId, mode.DeviceId);
        Assert.Equal(vendorId, mode.VendorId);
        Assert.Equal(actual, mode.ActualMode);
        Assert.Equal(state, mode.SensorState);
        Assert.Equal(cycle, mode.MasterCycle);
        Assert.Equal(baud, mode.BaudRate);
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, status.Status);
        Assert.Equal(0x89u, status.SensorStatus); // StateKnown | PdValid | Connected
    }

    [Fact]
    public async Task ReadRecordAsync_Cancelled_AbortsARequestTheMasterNeverAnswers()
    {
        var (master, fake) = Connected(); // RestTimeout 5 s
        fake.Hanging.Add($"GET {Api}devices/master1port1/parameters/16/value");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.ReadRecordAsync(16, 0, cts.Token));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task ReadRecordAsync_HttpTimeout_IsAReturnCode_NotAnException()
    {
        var (master, fake) = Connected(configure: m => m.RestTimeout = TimeSpan.FromMilliseconds(200));
        fake.Hanging.Add($"GET {Api}devices/master1port1/parameters/16/value");

        var read = await master.ReadRecordAsync(16, 0);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_CONNECTION_LOST, read.Status);
    }

    [Fact]
    public async Task ConnectSensorWithMasterAsync_Cancelled_StopsWaitingForOperate()
    {
        var (master, fake) = Connected();
        master.OperateTimeout = TimeSpan.FromSeconds(10);
        master.NoDeviceSettleTime = TimeSpan.FromSeconds(10);
        fake.On($"POST {Api}masters/1/ports/1/configuration", ConfigAuto);
        fake.On($"GET {Api}masters/1/ports/1/status", StatusOperate.Replace("\"OPERATE\"", "\"NO_DEVICE\""));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            master.ConnectSensorWithMasterAsync(ct: cts.Token));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");
    }

    [Fact]
    public void NotSupportedFunctions_ReturnNotImplemented()
    {
        var (master, _) = Connected();
        Assert.Equal(t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED,
            master.SetCommand(t_eCommands.SM_COMMAND_RESTART));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED,
            master.ProcessDataStartLogging("x", 10));
    }
}
