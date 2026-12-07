using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.IoLink.Products;
using OneDevice.Master.IoLink.Products.JsonIntegration;
using Xunit;
using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Master.IoLink.UnitTest;

/// <summary>
///     JsonIntegrationMaster against a fake REST server. Responses follow the JSON shapes and error codes of the
///     IO-Link JSON Integration OpenAPI (JSON for IO-Link 2.0.0).
/// </summary>
public class JsonIntegrationMasterTests
{
    private sealed class AcceptAll : IValidator
    {
        public Regex ValidationRegex { get; } = new("(.*)");
        public bool Validate(string inputString) => true;
        public string GetExample() => "192.168.1.10";
    }

    /// <summary>Fake master: "METHOD path?query" -> (status, body). Unknown routes give a plain 404.</summary>
    private sealed class FakeMaster : HttpMessageHandler
    {
        public readonly Dictionary<string, Func<string?, (HttpStatusCode, string)>> Routes = new();
        public readonly List<(string Route, string? Body, string? Authorization)> Requests = new();

        /// <summary>Routes that never answer (master stopped responding): the request ends only when cancelled.</summary>
        public readonly HashSet<string> Hanging = new();

        public void On(string route, HttpStatusCode status, string body) => Routes[route] = _ => (status, body);
        public void On(string route, string body) => On(route, HttpStatusCode.OK, body);
        public void On(string route, Func<string> body) => Routes[route] = _ => (HttpStatusCode.OK, body());

        /// <summary>Answers with the bodies in turn; the last one repeats.</summary>
        public void OnSequence(string route, params string[] bodies)
        {
            var i = 0;
            Routes[route] = _ => (HttpStatusCode.OK, bodies[Math.Min(i++, bodies.Length - 1)]);
        }

        public int Count(string route)
        {
            lock (Requests) return Requests.Count(r => r.Route == route);
        }

        public string? LastBody(string route)
        {
            lock (Requests) return Requests.Last(r => r.Route == route).Body;
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var route = $"{request.Method} {request.RequestUri!.PathAndQuery}";
            var body = request.Content?.ReadAsStringAsync(cancellationToken).Result;
            lock (Requests) Requests.Add((route, body, request.Headers.Authorization?.ToString()));
            var (status, text) = Routes.TryGetValue(route, out var f)
                ? f(body)
                : (HttpStatusCode.NotFound, "");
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
    private sealed class TestableMaster(JsonIntegrationProfile? profile, HttpMessageHandler handler)
        : JsonIntegrationMaster(profile, handler)
    {
        public InternalDataHAL? Poll()
        {
            var before = new InternalDataHAL();
            var data = before;
            FetchDataForTunnel(ref data);
            return ReferenceEquals(data, before) ? null : data;
        }
    }

    private const string Api = "/iolink/v2/";
    private const string Port1 = Api + "masters/1/ports/1/";
    private const string Device1 = Api + "devices/master1port1/";
    private const string EventLog = Api + "gateway/events?bottom=32";

    private const string MasterIdent =
        "{\"vendorName\":\"ACME\",\"vendorId\":888,\"masterId\":42,\"masterType\":\"Master acc. V1.1\"," +
        "\"serialNumber\":\"A1B2\",\"productName\":\"IOLM-8\",\"hardwareRevision\":\"HW2\",\"firmwareRevision\":\"V2.4.1\"," +
        "\"applicationSpecificTag\":\"***\",\"locationTag\":\"***\",\"functionTag\":\"***\"}";

    private const string GatewayIdent =
        "{\"macAddress\":\"00:02:72:CE:A6:49\",\"serialNumber\":\"C134A746\",\"vendorName\":\"ACME\"," +
        "\"productName\":\"IOLM-8 Gateway\",\"hardwareRevision\":\"V3.45\",\"firmwareRevision\":\"V1.30.7\"}";

    private const string StatusOnline =
        "{\"statusInfo\":\"DEVICE_ONLINE\",\"iolinkRevision\":\"1.1\",\"transmissionRate\":\"COM2\"," +
        "\"masterCycleTime\":{\"value\":2.3,\"unit\":\"ms\"}}";

    private const string StatusStarting = "{\"statusInfo\":\"DEVICE_STARTING\"}";
    private const string StatusNoDevice = "{\"statusInfo\":\"NOT_AVAILABLE\"}";

    private const string DeviceIdent =
        "{\"vendorId\":26,\"deviceId\":8389226,\"iolinkRevision\":\"1.1\",\"vendorName\":\"SICK AG\",\"productName\":\"SLG-2\"}";

    private const string ConfigAuto =
        "{\"mode\":\"IOLINK_AUTOSTART\",\"validationAndBackup\":\"NO_DEVICE_CHECK\",\"iqConfiguration\":\"NOT_SUPPORTED\"," +
        "\"deviceAlias\":\"master1port1\"}";

    private static string IsduError(int code, string text) =>
        $"{{\"code\":311,\"message\":\"IO-Link parameter access error\",\"iolinkError\":{{\"code\":{code},\"message\":\"{text}\"}}}}";

    private static string ApiError(int code, string message) => $"{{\"code\":{code},\"message\":\"{message}\"}}";

    private static string Ev(string time, int port, int code, string mode = "APPEARS", string severity = "WARNING",
        string? alias = "master1port1", int master = 1) =>
        $"{{\"time\":\"{time}\",\"severity\":\"{severity}\",\"origin\":{{\"masterNumber\":{master},\"portNumber\":{port}" +
        (alias != null ? $",\"deviceAlias\":\"{alias}\"" : "") +
        $"}},\"message\":{{\"code\":{code},\"mode\":\"{mode}\",\"text\":\"event {code}\"}}}}";

    private static string Log(params string[] events) => "[" + string.Join(",", events) + "]";

    /// <summary>An opened master with 4 ports. <paramref name="eventLog" /> is the gateway event log (read on every poll).</summary>
    private static (TestableMaster master, FakeMaster fake) Connected(Func<string>? eventLog = null,
        JsonIntegrationProfile? profile = null, Action<TestableMaster>? configure = null)
    {
        var fake = new FakeMaster();
        fake.On($"GET {Api}masters/1/identification", MasterIdent);
        fake.On($"GET {Api}masters/1/capabilities", "{\"numberOfPorts\":4}");
        fake.On($"GET {EventLog}", eventLog ?? (() => "[]"));
        var master = new TestableMaster(profile, fake);
        configure?.Invoke(master);
        Assert.Equal(OneDevice.Module.Definition.ConnectionError.NoError, master.Open("192.168.1.10", new AcceptAll()));
        return (master, fake);
    }

    // ================================================================ profile

    [Fact]
    public void Profile_Default_IsThePlainSpec()
    {
        var p = JsonIntegrationProfile.Default;

        Assert.Equal("http", p.Scheme);
        Assert.Equal("/iolink/v2", p.BasePath);
        Assert.Equal(1, p.MasterNumber);
        Assert.Null(p.Ports.Count);
        Assert.Equal(1, p.Ports.First);
        Assert.Equal(JsonIntegrationAliasMode.Template, p.DeviceAlias.Mode);
        Assert.Equal(JsonIntegrationAuth.None, p.Auth.Type);
        Assert.Equal(JsonIntegrationProcessDataAccess.GetData, p.ProcessData.Read);
        Assert.Equal(JsonIntegrationEventSource.Gateway, p.Events.Source);
        Assert.Equal(50, p.Polling.ProcessDataMs);
        Assert.Equal(5000, p.Timeouts.RequestMs);
        Assert.False(p.Untested);
    }

    [Fact]
    public void Profile_BuiltInDefault_MatchesDefault()
    {
        Assert.Contains("default", JsonIntegrationProfile.BuiltInNames);
        Assert.Equal(JsonIntegrationProfile.Default, JsonIntegrationProfile.LoadBuiltIn("default"));
    }

    [Fact]
    public void Profile_BuiltInComtrol_IsMarkedUntested()
    {
        var p = JsonIntegrationProfile.LoadBuiltIn("comtrol");

        Assert.True(p.Untested);
        Assert.Equal(JsonIntegrationAuth.Basic, p.Auth.Type);
        Assert.Equal(JsonIntegrationAliasMode.Resolve, p.DeviceAlias.Mode);
        Assert.Equal(JsonIntegrationProcessDataAccess.Combined, p.ProcessData.Read);
    }

    [Fact]
    public void Profile_Parse_KeepsDefaultsForMissingFields()
    {
        var p = JsonIntegrationProfile.Parse(
            "// comment\n{\"basePath\":\"/iolink/v1\",\"ports\":{\"count\":8},\"auth\":{\"type\":\"token\"}," +
            "\"polling\":{\"processDataMs\":20},}");

        Assert.Equal("/iolink/v1", p.BasePath);
        Assert.Equal(8, p.Ports.Count);
        Assert.Equal(1, p.Ports.First);
        Assert.Equal(JsonIntegrationAuth.Token, p.Auth.Type);
        Assert.Equal(20, p.Polling.ProcessDataMs);
        Assert.Equal(200, p.Polling.EventsMs);
        Assert.Equal("http", p.Scheme);
    }

    [Theory]
    [InlineData("{\"basePth\":\"/x\"}", "basePth")] // unknown field (typo)
    [InlineData("{\"scheme\":\"ftp\"}", "scheme")]
    [InlineData("{\"ports\":{\"first\":2}}", "ports.first")]
    [InlineData("{\"deviceAlias\":{\"template\":\"dev\"}}", "deviceAlias.template")]
    [InlineData("{\"auth\":{\"type\":\"kerberos\"}}", "")]
    [InlineData("{\"events\":{\"window\":0}}", "events.window")]
    [InlineData("not json", "")]
    public void Profile_Parse_RejectsInvalidProfiles(string json, string field)
    {
        var ex = Assert.Throws<FormatException>(() => JsonIntegrationProfile.Parse(json));
        Assert.Contains(field, ex.Message);
    }

    [Fact]
    public void Profile_LoadBuiltIn_UnknownName_Throws()
        => Assert.Throws<ArgumentException>(() => JsonIntegrationProfile.LoadBuiltIn("nope"));

    // ================================================================ identification / connection

    [Fact]
    public void Open_ReadsIdentification_PortCount_AndUsesPortFromInitString()
    {
        var fake = new FakeMaster();
        fake.On("GET /iolink/v2/masters/1/identification", MasterIdent);
        fake.On("GET /iolink/v2/masters/1/capabilities", "{\"numberOfPorts\":8,\"maxPowerSupply\":{\"value\":4,\"unit\":\"A\"}}");
        fake.On($"GET {EventLog}", "[]");
        var master = new JsonIntegrationMaster(null, fake);

        var result = master.Open("192.168.1.10:8080", new AcceptAll());

        Assert.Equal(OneDevice.Module.Definition.ConnectionError.NoError, result);
        Assert.Equal(8, master.NumberOfChannels);
        Assert.Equal("ACME IOLM-8 V2.4.1", master.MasterDescription);
    }

    [Fact]
    public void Open_PortCountFallsBackToPortList_AndProfileCountWins()
    {
        var fake = new FakeMaster();
        fake.On("GET /iolink/v2/masters/1/identification", MasterIdent);
        fake.On("GET /iolink/v2/masters/1/ports",
            "[{\"portNumber\":1,\"statusInfo\":\"DEVICE_ONLINE\",\"deviceAlias\":\"master1port1\"}," +
            "{\"portNumber\":2,\"statusInfo\":\"NOT_AVAILABLE\",\"deviceAlias\":\"master1port2\"}]");
        fake.On($"GET {EventLog}", "[]");

        var fromList = new JsonIntegrationMaster(null, fake);
        fromList.Open("h", new AcceptAll());
        Assert.Equal(2, fromList.NumberOfChannels);

        var fixedCount = new JsonIntegrationMaster(JsonIntegrationProfile.Parse("{\"ports\":{\"count\":16}}"), fake);
        fixedCount.Open("h", new AcceptAll());
        Assert.Equal(16, fixedCount.NumberOfChannels);
    }

    [Fact]
    public void Open_V1BasePath_FromProfile()
    {
        var fake = new FakeMaster();
        fake.On("GET /iolink/v1/masters/1/identification", MasterIdent);
        var master = new JsonIntegrationMaster(JsonIntegrationProfile.Parse(
            "{\"basePath\":\"/iolink/v1\",\"ports\":{\"count\":2},\"endpoints\":{\"events\":false}}"), fake);

        Assert.Equal(OneDevice.Module.Definition.ConnectionError.NoError, master.Open("h", new AcceptAll()));
        Assert.All(fake.Requests, r => Assert.StartsWith("GET /iolink/v1/", r.Route));
    }

    [Fact]
    public void Open_Fails_WhenMasterDoesNotAnswer()
    {
        var master = new JsonIntegrationMaster(null, new FakeMaster()); // every route 404

        Assert.Equal(OneDevice.Module.Definition.ConnectionError.CommunicationError,
            master.Open("192.168.1.10", new AcceptAll()));
    }

    [Fact]
    public void Open_Fails_WhenNotAuthorized()
    {
        var fake = new FakeMaster();
        fake.On("GET /iolink/v2/masters/1/identification", HttpStatusCode.Unauthorized,
            ApiError(151, "Authentication information is missing or invalid"));
        var master = new JsonIntegrationMaster(null, fake);

        Assert.Equal(OneDevice.Module.Definition.ConnectionError.CommunicationError, master.Open("h", new AcceptAll()));
    }

    [Theory]
    [InlineData("basic", "Basic dXNlcjpwYXNz")] // user:pass
    [InlineData("token", "Bearer abc.def")]
    [InlineData("none", null)]
    public void Open_SendsTheProfilesAuthentication(string type, string? header)
    {
        var fake = new FakeMaster();
        fake.On("GET /iolink/v2/masters/1/identification", MasterIdent);
        var profile = JsonIntegrationProfile.Parse($"{{\"auth\":{{\"type\":\"{type}\"}},\"ports\":{{\"count\":2}}}}");
        var master = new JsonIntegrationMaster(profile, fake) { Username = "user", Password = "pass", Token = "abc.def" };

        master.Open("h", new AcceptAll());

        Assert.All(fake.Requests, r => Assert.Equal(header, r.Authorization));
    }

    [Fact]
    public void Open_UsesSchemeAndBasePathOfTheProfile()
    {
        var fake = new FakeMaster();
        fake.On("GET /api/iolink/v2/masters/2/identification", MasterIdent);
        var profile = JsonIntegrationProfile.Parse(
            "{\"scheme\":\"https\",\"basePath\":\"api/iolink/v2/\",\"masterNumber\":2,\"ports\":{\"count\":2}," +
            "\"endpoints\":{\"events\":false}}");
        Uri? uri = null;
        var capture = new CaptureUri(fake, u => uri = u);
        var master = new JsonIntegrationMaster(profile, capture);

        Assert.Equal(OneDevice.Module.Definition.ConnectionError.NoError, master.Open("10.0.0.5", new AcceptAll()));
        Assert.Equal("https://10.0.0.5/api/iolink/v2/masters/2/identification", uri!.ToString()); // port 443

        master.Open("10.0.0.5:8443", new AcceptAll());
        Assert.Equal("https://10.0.0.5:8443/api/iolink/v2/masters/2/identification", uri!.ToString());
    }

    private sealed class CaptureUri(HttpMessageHandler inner, Action<Uri> capture) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            capture(request.RequestUri!);
            return base.SendAsync(request, ct);
        }
    }

    [Fact]
    public void GetMasterInfo_ReadsGatewayIdentification()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Api}gateway/identification", GatewayIdent);

        var err = master.GetMasterInfo(out var version, out var major, out var minor, out var build);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, err);
        Assert.Equal("ACME IOLM-8 Gateway V1.30.7 (V3.45, S/N C134A746)", version);
        Assert.Equal((1, 30, 7), (major, minor, build));
    }

    [Fact]
    public void GetMasterInfo_FallsBackToMasterIdentification()
    {
        var (master, _) = Connected(); // no gateway/identification route: plain 404

        var err = master.GetMasterInfo(out var version, out var major, out var minor, out var build);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, err);
        Assert.Equal("ACME IOLM-8 V2.4.1 (HW2, S/N A1B2)", version);
        Assert.Equal((2, 4, 1), (major, minor, build));
    }

    // ================================================================ port mode and status

    [Theory]
    [InlineData(t_eTargetMode.SM_MODE_RESET, "DEACTIVATED")]
    [InlineData(t_eTargetMode.SM_MODE_SIO_INPUT, "DIGITAL_INPUT")]
    [InlineData(t_eTargetMode.SM_MODE_SIO_OUTPUT, "DIGITAL_OUTPUT")]
    [InlineData(t_eTargetMode.SM_MODE_IOLINK_OPERATE, "IOLINK_AUTOSTART")]
    [InlineData(t_eTargetMode.SM_MODE_IOLINK_PREOP, "IOLINK_AUTOSTART")]
    public void SetMode_PostsPartialConfiguration(t_eTargetMode mode, string restMode)
    {
        var (master, fake) = Connected();
        fake.On($"POST {Port1}configuration", HttpStatusCode.NoContent, "");

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.SetMode(mode));
        Assert.Equal($"{{\"mode\":\"{restMode}\"}}", fake.LastBody($"POST {Port1}configuration"));
    }

    [Fact]
    public void SetMode_WithCycleTimeAndDataStorageDisabled()
    {
        var (master, fake) = Connected(configure: m => m.SensorPortNumber = 2);
        var route = $"POST {Api}masters/1/ports/3/configuration";
        fake.On(route, HttpStatusCode.NoContent, "");

        var err = master.SetMode(t_eTargetMode.SM_MODE_IOLINK_OPERATE, 2300, t_eDsConfigureCommands.DS_CFG_DISABLED,
            t_eIoLinkVersion.VERSION_1_1, 0, 0);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, err);
        Assert.Equal("{\"mode\":\"IOLINK_AUTOSTART\",\"validationAndBackup\":\"NO_DEVICE_CHECK\"," +
                     "\"cycleTime\":{\"value\":2.3,\"unit\":\"ms\"}}", fake.LastBody(route));
    }

    [Fact]
    public void SetMode_Rejected_MapsTheErrorCode()
    {
        var (master, fake) = Connected();
        fake.On($"POST {Port1}configuration", HttpStatusCode.BadRequest, ApiError(104, "Action locked by another client"));

        Assert.Equal(t_eInternal_Return_Codes.RETURN_STATE_CONFLICT, master.SetMode(t_eTargetMode.SM_MODE_RESET));
    }

    [Fact]
    public void SetMode_NotImplemented_WhenProfileSaysConfigurationIsReadOnly()
    {
        var (master, fake) = Connected(profile: JsonIntegrationProfile.Parse(
            "{\"endpoints\":{\"portConfigurationWrite\":false}}"));

        Assert.Equal(t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED,
            master.SetMode(t_eTargetMode.SM_MODE_IOLINK_OPERATE));
        Assert.Equal(0, fake.Count($"POST {Port1}configuration"));
    }

    [Fact]
    public void ConnectSensorWithMaster_WaitsForDeviceOnline()
    {
        var (master, fake) = Connected();
        fake.On($"POST {Port1}configuration", HttpStatusCode.NoContent, "");
        fake.OnSequence($"GET {Port1}status", StatusStarting, StatusStarting, StatusOnline);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ConnectSensorWithMaster());
        Assert.Equal(3, fake.Count($"GET {Port1}status"));
    }

    [Fact]
    public void ConnectSensorWithMaster_EmptyPort_IsOk_OnceNoDeviceIsSettled()
    {
        var (master, fake) = Connected();
        master.NoDeviceSettleTime = TimeSpan.FromMilliseconds(300);
        fake.On($"POST {Port1}configuration", HttpStatusCode.NoContent, "");
        fake.On($"GET {Port1}status", StatusNoDevice);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ConnectSensorWithMaster());
    }

    [Fact]
    public void ConnectSensorWithMaster_IncorrectDevice_IsADeviceError_AfterTheTimeout()
    {
        var (master, fake) = Connected();
        master.OperateTimeout = TimeSpan.FromMilliseconds(300);
        fake.On($"POST {Port1}configuration", HttpStatusCode.NoContent, "");
        fake.On($"GET {Port1}status", "{\"statusInfo\":\"INCORRECT_DEVICE\",\"iolinkRevision\":\"1.1\"}");

        Assert.Equal(t_eInternal_Return_Codes.RETURN_DEVICE_ERROR, master.ConnectSensorWithMaster());
    }

    [Fact]
    public void GetMode_MapsStatusConfigurationAndDeviceIdentity()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Port1}status", StatusOnline);
        fake.On($"GET {Port1}configuration", ConfigAuto);
        fake.On($"GET {Device1}identification", DeviceIdent);

        var err = master.GetMode(out var host, out var deviceId, out var vendorId, out _, out var actualMode,
            out var sensorState, out var cycle, out var baud);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, err);
        Assert.Equal("192.168.1.10", host);
        Assert.Equal(new byte[] { 0x80, 0x02, 0x6A }, deviceId); // 8389226 = 0x80026A
        Assert.Equal(new byte[] { 0x00, 0x1A }, vendorId); // 26
        Assert.Equal((byte)t_eTargetMode.SM_MODE_IOLINK_OPERATE, actualMode);
        Assert.Equal(0xFF, sensorState);
        Assert.Equal(23, cycle); // 2.3 ms = 23 x 100 us
        Assert.Equal(2, baud);
    }

    [Theory]
    [InlineData("DEVICE_STARTING", 0x80)]
    [InlineData("INCORRECT_DEVICE", 0x40)]
    [InlineData("NOT_AVAILABLE", 0x00)]
    [InlineData("DIGITAL_INPUT_C/Q", 0x00)]
    public void GetMode_SensorStateOfOtherStatuses(string statusInfo, byte expected)
    {
        var (master, fake) = Connected();
        fake.On($"GET {Port1}status", $"{{\"statusInfo\":\"{statusInfo}\"}}");
        fake.On($"GET {Port1}configuration", ConfigAuto);

        master.GetMode(out _, out _, out _, out _, out _, out var sensorState, out _, out _);

        Assert.Equal(expected, sensorState);
        Assert.Equal(0, fake.Count($"GET {Device1}identification"));
    }

    [Fact]
    public void GetSensorStatus_OnlineWithValidProcessData()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Port1}status", StatusOnline);
        fake.On($"GET {Device1}processdata/getdata/value?format=byteArray",
            "{\"iolink\":{\"valid\":true,\"value\":[1,2]}}");

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK,
            master.GetSensorStatus(out bool connected, out var isEvent, out var pdValid, out var known));
        Assert.True(connected);
        Assert.False(isEvent);
        Assert.True(pdValid);
        Assert.True(known);
    }

    [Fact]
    public void GetSensorStatus_PortQualityInfo_IsUsedWhenReported()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Port1}status",
            "{\"statusInfo\":\"DEVICE_ONLINE\",\"portQualityInfo\":{\"pdInValid\":false,\"pdOutValid\":true}}");

        master.GetSensorStatus(out bool connected, out _, out var pdValid, out _);

        Assert.True(connected);
        Assert.False(pdValid);
        Assert.Equal(0, fake.Count($"GET {Device1}processdata/getdata/value?format=byteArray"));
    }

    // ================================================================ ISDU

    [Fact]
    public void ReadRecord_WholeRecord_ByIndex()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Device1}parameters/16/value?format=byteArray", "{\"value\":[65,67,77,69]}");

        var err = master.ReadRecord(16, 0, out var data, out var length, out var errorCode, out var additionalCode);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, err);
        Assert.Equal("ACME"u8.ToArray(), data);
        Assert.Equal(4, length);
        Assert.Equal((0, 0), (errorCode, additionalCode));
    }

    [Fact]
    public void ReadRecord_Subindex_UsesTheSubindexPath()
    {
        var (master, fake) = Connected(configure: m => m.SensorPortNumber = 1);
        fake.On($"GET {Api}devices/master1port2/parameters/60/subindices/2/value?format=byteArray", "{\"value\":[1,244]}");

        var err = master.ReadRecord(60, 2, out var data, out _, out _, out _);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, err);
        Assert.Equal(new byte[] { 1, 244 }, data);
    }

    [Fact]
    public void ReadRecord_IsduError_IsSplitIntoErrorAndAdditionalCode()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Device1}parameters/999/value?format=byteArray", HttpStatusCode.BadRequest,
            IsduError(0x8011, "Index not available"));

        var err = master.ReadRecord(999, 0, out var data, out _, out var errorCode, out var additionalCode);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_DEVICE_ERROR, err);
        Assert.Empty(data);
        Assert.Equal(0x80, errorCode);
        Assert.Equal(0x11, additionalCode);
    }

    [Fact]
    public void WriteRecord_PostsByteArray()
    {
        var (master, fake) = Connected();
        var route = $"POST {Device1}parameters/60/subindices/1/value";
        fake.On(route, HttpStatusCode.NoContent, "");

        var err = master.WriteRecord(60, 1, [0x01, 0xF4], out var errorCode, out var additionalCode);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, err);
        Assert.Equal("{\"value\":[1,244]}", fake.LastBody(route));
        Assert.Equal((0, 0), (errorCode, additionalCode));
    }

    [Fact]
    public void WriteRecord_IsduError_ValueOutOfRange()
    {
        var (master, fake) = Connected();
        fake.On($"POST {Device1}parameters/60/value", HttpStatusCode.BadRequest,
            IsduError(0x8030, "Parameter value out of range"));

        var err = master.WriteRecord(60, 0, [0xFF], out var errorCode, out var additionalCode);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_DEVICE_ERROR, err);
        Assert.Equal((0x80, 0x30), (errorCode, additionalCode));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, 308, t_eInternal_Return_Codes.RETURN_DEVICE_NOT_AVAILABLE)]
    [InlineData(HttpStatusCode.NotFound, 304, t_eInternal_Return_Codes.RETURN_DEVICE_NOT_AVAILABLE)]
    [InlineData(HttpStatusCode.BadRequest, 307, t_eInternal_Return_Codes.RETURN_STATE_CONFLICT)]
    [InlineData(HttpStatusCode.NotFound, 309, t_eInternal_Return_Codes.RETURN_WRONG_PARAMETER)]
    [InlineData(HttpStatusCode.NotFound, 103, t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED)]
    [InlineData(HttpStatusCode.InternalServerError, 102, t_eInternal_Return_Codes.RETURN_CONNECTION_LOST)]
    [InlineData(HttpStatusCode.Forbidden, 150, t_eInternal_Return_Codes.RETURN_CONNECTION_LOST)]
    [InlineData(HttpStatusCode.GatewayTimeout, 0, t_eInternal_Return_Codes.RETURN_UART_TIMEOUT)]
    public void ReadRecord_ApiErrors_AreMapped(HttpStatusCode status, int code, t_eInternal_Return_Codes expected)
    {
        var (master, fake) = Connected();
        fake.On($"GET {Device1}parameters/16/value?format=byteArray", status,
            code == 0 ? "" : ApiError(code, "error"));

        Assert.Equal(expected, master.ReadRecord(16, 0, out _, out _, out var errorCode, out _));
        Assert.Equal(0, errorCode);
    }

    [Fact]
    public async Task ReadRecordAsync_And_WriteRecordAsync()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Device1}parameters/16/value?format=byteArray", "{\"value\":[65]}");
        fake.On($"POST {Device1}parameters/2/value", HttpStatusCode.BadRequest, IsduError(0x8023, "Access denied"));

        var read = await master.ReadRecordAsync(16, 0);
        var write = await master.WriteRecordAsync(2, 0, [0x82]);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, read.Status);
        Assert.Equal(new byte[] { 65 }, read.Data);
        Assert.Equal(t_eInternal_Return_Codes.RETURN_DEVICE_ERROR, write.Status);
        Assert.Equal((0x80, 0x23), (write.ErrorCode, write.AdditionalCode));
    }

    [Fact]
    public void ResolveAliasMode_LooksTheAliasUpOnce()
    {
        var (master, fake) = Connected(profile: JsonIntegrationProfile.Parse("{\"deviceAlias\":{\"mode\":\"resolve\"}}"));
        fake.On($"GET {Api}devices",
            "[{\"deviceAlias\":\"Sensor_A\",\"masterNumber\":1,\"portNumber\":1}," +
            "{\"deviceAlias\":\"master1port2\",\"masterNumber\":1,\"portNumber\":2}]");
        fake.On($"GET {Api}devices/Sensor_A/parameters/16/value?format=byteArray", "{\"value\":[1]}");

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ReadRecord(16, 0, out _, out _, out _, out _));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ReadRecord(16, 0, out _, out _, out _, out _));
        Assert.Equal(1, fake.Count($"GET {Api}devices"));
    }

    // ================================================================ process data

    [Fact]
    public void ProcessData_ReadInputs_ReadOutputs_And_WriteOutputs()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Device1}processdata/getdata/value?format=byteArray",
            "{\"iolink\":{\"valid\":true,\"value\":[0,123]},\"cqValue\":true}");
        fake.On($"GET {Device1}processdata/setdata/value?format=byteArray", "{\"iolink\":{\"valid\":false,\"value\":[7]}}");
        fake.On($"POST {Device1}processdata/value", HttpStatusCode.NoContent, "");

        byte[] input = [];
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ProcessDataReadInputs(ref input, out var inLength, out var inStatus));
        Assert.Equal(new byte[] { 0, 123 }, input);
        Assert.Equal(2u, inLength);
        Assert.Equal(0x89u, inStatus); // state known | PD valid | connected

        byte[] output = [];
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ProcessDataReadOutputs(ref output, out var outLength, out var outStatus));
        Assert.Equal(new byte[] { 7 }, output);
        Assert.Equal(1u, outLength);
        Assert.Equal(0x80u, outStatus);

        byte[] write = [9, 8, 7];
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ProcessDataWriteOutputs(ref write, 2));
        Assert.Equal("{\"iolink\":{\"valid\":true,\"value\":[9,8]}}", fake.LastBody($"POST {Device1}processdata/value"));
    }

    [Fact]
    public void ProcessData_CombinedEndpoint_FromProfile()
    {
        var (master, fake) = Connected(profile: JsonIntegrationProfile.Parse("{\"processData\":{\"read\":\"combined\"}}"));
        fake.On($"GET {Device1}processdata/value?format=byteArray",
            "{\"getData\":{\"iolink\":{\"valid\":true,\"value\":[1,2,3]}},\"setData\":{\"iolink\":{\"valid\":true,\"value\":[4]}}}");

        byte[] input = [];
        byte[] output = [];
        master.ProcessDataReadInputs(ref input, out _, out _);
        master.ProcessDataReadOutputs(ref output, out _, out _);

        Assert.Equal(new byte[] { 1, 2, 3 }, input);
        Assert.Equal(new byte[] { 4 }, output);
    }

    [Fact]
    public void ProcessData_PortNotInIoLinkMode_IsEmpty()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Device1}processdata/getdata/value?format=byteArray", "{\"cqValue\":true,\"iqValue\":false}");

        byte[] input = [1];
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ProcessDataReadInputs(ref input, out var length, out var status));
        Assert.Empty(input);
        Assert.Equal(0u, length);
        Assert.Equal(0x80u, status);
    }

    [Fact]
    public void ProcessData_WriteToDeviceWithoutOutputs_IsMapped()
    {
        var (master, fake) = Connected();
        fake.On($"POST {Device1}processdata/value", HttpStatusCode.BadRequest,
            ApiError(503, "IO-Link Device has no output process data"));

        byte[] write = [1];
        Assert.Equal(t_eInternal_Return_Codes.RETURN_WRONG_PARAMETER, master.ProcessDataWriteOutputs(ref write, 1));
    }

    [Fact]
    public void Poll_PublishesProcessDataOnlyWhenItChanges()
    {
        var (master, fake) = Connected(configure: m => m.EventPollIntervalMs = 1000);
        fake.OnSequence($"GET {Device1}processdata/getdata/value?format=byteArray",
            "{\"iolink\":{\"valid\":true,\"value\":[1]}}",
            "{\"iolink\":{\"valid\":true,\"value\":[1]}}",
            "{\"iolink\":{\"valid\":true,\"value\":[2]}}");

        var first = master.Poll();
        var same = master.Poll();
        var changed = master.Poll();

        Assert.NotNull(first);
        Assert.Equal(new byte[] { 1 }, first.ProcessData);
        Assert.True(first.IsProcessDataValid);
        Assert.Null(same);
        Assert.NotNull(changed);
        Assert.Equal(new byte[] { 2 }, changed.ProcessData);
        Assert.False(changed.HasEvent);
    }

    // ================================================================ events

    [Fact]
    public void ReadEvent_SkipsEventsFromBeforeOpen_AndReportsNewOnes()
    {
        var log = Log(Ev("2026-12-07T10:00:00.000Z", 1, 0x8C10));
        var (master, _) = Connected(() => log);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_NO_EVENT, master.ReadEvent(out _, out _, out _, out _, out _,
            out _, out _, out _));

        log = Log(Ev("2026-12-07T10:00:00.000Z", 1, 0x8C10),
            Ev("2026-12-07T10:00:01.000Z", 1, 0x4210, "APPEARS", "ERROR"),
            Ev("2026-12-07T10:00:02.000Z", 1, 0x1800, "SINGLESHOT", "NOTICE", alias: null));

        var err = master.ReadEvent(out var number, out var code, out var instance, out var mode, out var type,
            out _, out var local, out var status);
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, err);
        Assert.Equal((ushort)0x4210, code);
        Assert.Equal(1, number);
        Assert.Equal(0, instance);
        Assert.Equal(3, mode); // appears
        Assert.Equal(3, type); // error
        Assert.Equal(0, local); // device event
        Assert.Equal(0x84u, status); // another event is waiting

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ReadEvent(out number, out code, out _, out mode,
            out type, out _, out local, out _));
        Assert.Equal((ushort)0x1800, code);
        Assert.Equal(2, number);
        Assert.Equal(1, mode); // single shot
        Assert.Equal(1, type); // notification
        Assert.Equal(1, local); // port event: no device in the origin

        Assert.Equal(t_eInternal_Return_Codes.RETURN_NO_EVENT, master.ReadEvent(out _, out _, out _, out _, out _,
            out _, out _, out _));
    }

    [Fact]
    public void Events_AreIdentifiedByTimeCodeModeAndOrigin_AndReportedOnce()
    {
        var a = Ev("P0DT1H2M3.000S", 1, 0x5110, "APPEARS");
        var log = Log(a);
        var (master, _) = Connected(() => log);

        // a again, the same code at another time and on another port (twice)
        log = Log(a, a, Ev("P0DT1H2M4.000S", 1, 0x5110),
            Ev("P0DT1H2M3.000S", 2, 0x5110, alias: "master1port2"), Ev("P0DT1H2M3.000S", 2, 0x5110, alias: "master1port2"));

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ReadEvent(out _, out var code, out _, out _, out _,
            out _, out _, out _));
        Assert.Equal((ushort)0x5110, code);
        Assert.Equal(t_eInternal_Return_Codes.RETURN_NO_EVENT, master.ReadEvent(out _, out _, out _, out _, out _,
            out _, out _, out _));

        master.SensorPortNumber = 1;
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ReadEvent(out _, out _, out _, out _, out _,
            out _, out _, out _));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_NO_EVENT, master.ReadEvent(out _, out _, out _, out _, out _,
            out _, out _, out _));

        // later reads: nothing new
        master.SensorPortNumber = 0;
        Assert.Equal(t_eInternal_Return_Codes.RETURN_NO_EVENT, master.ReadEvent(out _, out _, out _, out _, out _,
            out _, out _, out _));
        Assert.Equal(0, master.EventLossCount);
    }

    [Fact]
    public void Events_AppearsAndDisappearsAtTheSameTime_AreBothReported()
    {
        var log = "[]";
        var (master, _) = Connected(() => log);

        log = Log(Ev("2026-12-07T10:00:00.000Z", 1, 0x5110, "APPEARS"),
            Ev("2026-12-07T10:00:00.000Z", 1, 0x5110, "DISAPPEARS"));

        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ReadEvent(out _, out var code1, out _, out var mode1,
            out _, out _, out _, out _));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ReadEvent(out _, out var code2, out _, out var mode2,
            out _, out _, out _, out _));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_NO_EVENT, master.ReadEvent(out _, out _, out _, out _, out _,
            out _, out _, out _));
        Assert.Equal((0x5110, 0x5110), (code1, code2));
        Assert.Equal((3, 2), (mode1, mode2)); // appears, then disappears

        // read again: both already reported
        Assert.Equal(t_eInternal_Return_Codes.RETURN_NO_EVENT, master.ReadEvent(out _, out _, out _, out _, out _,
            out _, out _, out _));
    }

    [Fact]
    public void Events_WindowNewerThanLastSeenEvent_IsCountedAsPossibleLoss()
    {
        var log = Log(Ev("2026-12-07T10:00:00.000Z", 1, 0x1000), Ev("2026-12-07T10:00:01.000Z", 1, 0x1001));
        var (master, _) = Connected(() => log);

        // still overlapping: the window reaches back to the last seen event
        log = Log(Ev("2026-12-07T10:00:01.000Z", 1, 0x1001), Ev("2026-12-07T10:00:02.000Z", 1, 0x1002));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ReadEvent(out _, out var code, out _, out _, out _,
            out _, out _, out _));
        Assert.Equal((ushort)0x1002, code);
        Assert.Equal(0, master.EventLossCount);

        // the whole window is newer than 10:00:02: whatever came between is gone; the window itself is reported
        log = Log(Ev("2026-12-07T10:00:05.000Z", 1, 0x1005), Ev("2026-12-07T10:00:06.000Z", 1, 0x1006));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ReadEvent(out _, out code, out _, out _, out _,
            out _, out _, out _));
        Assert.Equal((ushort)0x1005, code);
        Assert.Equal(1, master.EventLossCount);
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ReadEvent(out _, out code, out _, out _, out _,
            out _, out _, out _));
        Assert.Equal((ushort)0x1006, code);
    }

    [Fact]
    public void Events_RelativeTimes_AreComparedForLossToo()
    {
        var log = Log(Ev("PT10S", 1, 0x2000));
        var (master, _) = Connected(() => log);

        log = Log(Ev("PT1M", 1, 0x2001));
        master.ReadEvent(out _, out _, out _, out _, out _, out _, out _, out _);

        Assert.Equal(1, master.EventLossCount);
    }

    [Fact]
    public void Events_EmptyLogBefore_IsNoLoss()
    {
        var log = "[]";
        var (master, _) = Connected(() => log);

        log = Log(Ev("2026-12-07T10:00:05.000Z", 1, 0x1005));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ReadEvent(out _, out _, out _, out _, out _,
            out _, out _, out _));
        Assert.Equal(0, master.EventLossCount);
    }

    [Fact]
    public void Events_OfOtherMastersAndGatewayEntries_AreIgnored()
    {
        var log = "[]";
        var (master, _) = Connected(() => log);

        log = "[" + Ev("t1", 1, 0x1111, master: 2) + "," +
              "{\"time\":\"t2\",\"severity\":\"INFO\",\"origin\":{\"gateway\":\"gw\"},\"message\":{\"text\":\"rebooted\"}}," +
              "{\"time\":\"t3\",\"severity\":\"INFO\",\"origin\":{\"masterNumber\":1},\"message\":{\"text\":\"master\"}}]";

        Assert.Equal(t_eInternal_Return_Codes.RETURN_NO_EVENT, master.ReadEvent(out _, out _, out _, out _, out _,
            out _, out _, out _));
    }

    [Fact]
    public void Poll_DeliversEvents_ForOwnAndOtherPorts()
    {
        var log = "[]";
        var (master, fake) = Connected(() => log, configure: m => m.EventPollIntervalMs = 1);
        fake.On($"GET {Device1}processdata/getdata/value?format=byteArray", "{\"iolink\":{\"valid\":true,\"value\":[5]}}");
        master.Poll(); // first process data

        log = Log(Ev("t1", 3, 0x8CA0, alias: "master1port3"), Ev("t2", 1, 0x4000));

        var other = master.Poll();
        var own = master.Poll();
        var nothing = master.Poll();

        Assert.NotNull(other);
        Assert.Equal(2, other.ChannelNumber); // port 3
        Assert.Equal((ushort)0x8CA0, other.EventCode);
        Assert.Empty(other.ProcessData);
        Assert.NotNull(own);
        Assert.Equal(0, own.ChannelNumber);
        Assert.Equal((ushort)0x4000, own.EventCode);
        Assert.Equal(new byte[] { 5 }, own.ProcessData);
        Assert.False(own.ProcessDataChanged);
        Assert.Null(nothing);
    }

    [Fact]
    public void Events_DeviceSource_PollsTheDeviceLogOfTheSelectedPort()
    {
        var profile = JsonIntegrationProfile.Parse("{\"events\":{\"source\":\"device\",\"window\":10}}");
        var (master, fake) = Connected(profile: profile);
        var route = $"GET {Device1}events?bottom=10";
        var log = "[]";
        fake.On(route, () => log);

        // the first read is the baseline
        Assert.Equal(t_eInternal_Return_Codes.RETURN_NO_EVENT, master.ReadEvent(out _, out _, out _, out _, out _,
            out _, out _, out _));
        log = Log(Ev("t1", 1, 0x7710));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_OK, master.ReadEvent(out _, out var code, out _, out _, out _,
            out _, out _, out _));
        Assert.Equal((ushort)0x7710, code);
        Assert.Equal(0, fake.Count($"GET {EventLog}"));
    }

    [Fact]
    public void Events_NotSupported_AreSwitchedOffAfterTheFirstAttempt()
    {
        var fake = new FakeMaster();
        fake.On($"GET {Api}masters/1/identification", MasterIdent);
        fake.On($"GET {Api}masters/1/capabilities", "{\"numberOfPorts\":4}");
        var master = new JsonIntegrationMaster(null, fake); // gateway/events: plain 404
        master.Open("h", new AcceptAll());

        master.ReadEvent(out _, out _, out _, out _, out _, out _, out _, out _);
        master.ReadEvent(out _, out _, out _, out _, out _, out _, out _, out _);

        Assert.Equal(1, fake.Count($"GET {EventLog}"));
    }

    [Fact]
    public void Events_Disabled_InProfile()
    {
        var (master, fake) = Connected(profile: JsonIntegrationProfile.Parse("{\"endpoints\":{\"events\":false}}"));

        Assert.Equal(t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED, master.ReadEvent(out _, out _, out _,
            out _, out _, out _, out _, out _));
        Assert.Equal(0, fake.Count($"GET {EventLog}"));
    }

    // ================================================================ timeouts and cancellation

    [Fact]
    public async Task ReadRecordAsync_HttpTimeout_IsAReturnCode_NotAnException()
    {
        var (master, fake) = Connected(configure: m => m.RestTimeout = TimeSpan.FromMilliseconds(200));
        fake.Hanging.Add($"GET {Device1}parameters/16/value?format=byteArray");

        var sw = Stopwatch.StartNew();
        var read = await master.ReadRecordAsync(16, 0);

        Assert.Equal(t_eInternal_Return_Codes.RETURN_CONNECTION_LOST, read.Status);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"took {sw.Elapsed}");
    }

    [Fact]
    public void RequestTimeout_ComesFromTheProfile()
    {
        var master = new JsonIntegrationMaster(JsonIntegrationProfile.Parse(
            "{\"timeouts\":{\"requestMs\":1234,\"operateMs\":4321},\"polling\":{\"processDataMs\":25,\"eventsMs\":100}}"), null);

        Assert.Equal(TimeSpan.FromMilliseconds(1234), master.RestTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(4321), master.OperateTimeout);
        Assert.Equal(25u, master.ProcessDataReadDelayMs);
        Assert.Equal(100u, master.EventPollIntervalMs);
    }

    [Fact]
    public async Task ReadRecordAsync_Cancelled_AbortsARequestTheMasterNeverAnswers()
    {
        var (master, fake) = Connected(); // RestTimeout 5 s
        fake.Hanging.Add($"GET {Device1}parameters/16/value?format=byteArray");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.ReadRecordAsync(16, 0, cts.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task WriteRecordAsync_Cancelled_WhileWaitingForAnotherRequest()
    {
        var (master, fake) = Connected();
        fake.Hanging.Add($"GET {Device1}parameters/16/value?format=byteArray");
        using var first = new CancellationTokenSource();
        var blocking = master.ReadRecordAsync(16, 0, first.Token); // holds the request gate
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.WriteRecordAsync(2, 0, [1], cts.Token));
        Assert.Equal(0, fake.Count($"POST {Device1}parameters/2/value"));

        first.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocking);
    }

    [Fact]
    public async Task ConnectSensorWithMasterAsync_Cancelled_StopsWaitingForDeviceOnline()
    {
        var (master, fake) = Connected();
        master.OperateTimeout = TimeSpan.FromSeconds(10);
        fake.On($"POST {Port1}configuration", HttpStatusCode.NoContent, "");
        fake.On($"GET {Port1}status", StatusStarting);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            master.ConnectSensorWithMasterAsync(t_eTargetMode.SM_MODE_IOLINK_OPERATE, cts.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task OpenAsync_Cancelled_ThrowsAndLeavesTheMasterClosed()
    {
        var fake = new FakeMaster();
        fake.Hanging.Add($"GET {Api}masters/1/identification");
        var master = new JsonIntegrationMaster(null, fake);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.OpenAsync("h", new AcceptAll(), cts.Token));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE, master.ReadRecord(16, 0, out _, out _, out _, out _));
    }

    [Fact]
    public async Task AsyncAndSyncPortQueries_Agree()
    {
        var (master, fake) = Connected();
        fake.On($"GET {Port1}status", StatusOnline);
        fake.On($"GET {Port1}configuration", ConfigAuto);
        fake.On($"GET {Device1}identification", DeviceIdent);
        fake.On($"GET {Device1}processdata/getdata/value?format=byteArray", "{\"iolink\":{\"valid\":true,\"value\":[1]}}");

        var mode = await master.GetModeAsync();
        var status = await master.GetSensorStatusAsync();
        master.GetSensorStatus(out uint syncStatus);
        master.GetMode(out _, out var deviceId, out _, out _, out _, out var sensorState, out _, out _);

        Assert.Equal(syncStatus, status.SensorStatus);
        Assert.Equal(deviceId, mode.DeviceId);
        Assert.Equal(sensorState, mode.SensorState);
    }

    // ================================================================ misc

    [Fact]
    public void NotSupportedFunctions_ReturnNotImplemented()
    {
        var (master, _) = Connected();

        Assert.Equal(t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED, master.SetCommand(default));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED, master.ProcessDataStartLogging("f", 1));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED, master.ProcessDataStopLogging());
    }

    [Fact]
    public void CallsBeforeOpen_ReturnUnknownHandle()
    {
        var master = new JsonIntegrationMaster();

        Assert.Equal(t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE, master.ReadRecord(16, 0, out _, out _, out _, out _));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE, master.SetMode(t_eTargetMode.SM_MODE_RESET));
        Assert.Equal(t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE, master.GetSensorStatus(out uint _));
    }
}
