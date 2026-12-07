using System.Text;
using OneDevice.Master.Testing;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     SDCI_TC_0149 TCD_IODD_PARV_IDENT – "Device matches the associated IODD"
///     (IO-Link Test Specification 10.032 V1.1.4, 7.3.1, Table 168).
///     <para>
///         a) Read VendorID, DeviceID (Direct Parameter Page 1) and ProductID from the Device.
///         b) Read DeviceIdentity/@vendorId, @deviceId and DeviceVariant/@productId from the IODD.
///         c) Read the DeviceVariantCollection from the IODD.
///     </para>
///     Evaluation: 1) the IDs match the IODD's DeviceIdentity; 2) the ProductID is listed in the DeviceVariantCollection.
/// </summary>
public sealed class IoddIdentificationTest : IDeviceTest
{
    /// <summary>ISDU index 0x0013: ProductID (StringT).</summary>
    public const int ProductIdIndex = 0x0013;

    public string Id => "SDCI_TC_0149";
    public string Name => "TCD_IODD_PARV_IDENT";
    public string Purpose => "Device matches the associated IODD";
    public string Reference => "IO-Link Test Specification 10.032 V1.1.4, 7.3.1, Table 168";

    public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new List<TestCheck>();

        void Add(TestCheck check)
        {
            checks.Add(check);
            progress?.Report(check);
        }

        var iodd = context.Device.Identity;

        // a) Direct Parameter Page 1: VendorID at bytes 7–8, DeviceID at bytes 9–11 (big endian).
        var dpp1Request = Request(DirectParameterPage1.Index, 0, "Direct Parameter Page 1");
        var dpp1 = await context.Target.ReadAsync(DirectParameterPage1.Index, 0, ct).ConfigureAwait(false);
        var (page, dpp1Problem) = DirectParameterPage1.From(dpp1);
        var vendorId = page?.VendorId;
        var deviceId = page?.DeviceId;

        // 1) VendorID
        Add(dpp1Problem != null
            ? Fail("VendorID", dpp1Request, dpp1Problem, ExpectedVendor(iodd), "The sensor's VendorID could not be read.")
            : Compare("VendorID", dpp1Request,
                $"{Hex(dpp1.Data)} → bytes 7–8 = {Id16(vendorId!.Value)}",
                ExpectedVendor(iodd), iodd == null ? null : vendorId == iodd.VendorId, iodd));

        // 1) DeviceID (also accepted: one of the IODD's additionalDeviceIds)
        Add(dpp1Problem != null
            ? Fail("DeviceID", dpp1Request, dpp1Problem, ExpectedDevice(iodd), "The sensor's DeviceID could not be read.")
            : Compare("DeviceID", dpp1Request,
                $"{Hex(dpp1.Data)} → bytes 9–11 = {Id24(deviceId!.Value)}",
                ExpectedDevice(iodd),
                iodd == null ? null : deviceId == iodd.DeviceId || iodd.AdditionalDeviceIds.Contains(deviceId.Value),
                iodd));

        // a) ProductID
        var productRequest = Request(ProductIdIndex, 0, "ProductID");
        var product = await context.Target.ReadAsync(ProductIdIndex, 0, ct).ConfigureAwait(false);
        var productId = product.Success ? DecodeString(product.Data) : null;
        var productReceived = product.Success ? $"{Hex(product.Data)} → \"{productId}\"" : Failure(product);
        var listed = productId != null && iodd != null
            ? iodd.Variants.FirstOrDefault(v => string.Equals(v.ProductId.Trim(), productId, StringComparison.Ordinal))
            : null;

        // 1) ProductID matches DeviceVariant/@productId
        Add(!product.Success
            ? Fail("ProductID", productRequest, productReceived, ExpectedProduct(iodd), "The sensor's ProductID could not be read.")
            : string.IsNullOrEmpty(productId)
                ? Fail("ProductID", productRequest, productReceived, ExpectedProduct(iodd), "The sensor returned an empty ProductID.")
                : Compare("ProductID", productRequest, productReceived, ExpectedProduct(iodd),
                    iodd == null ? null : listed != null, iodd));

        // 2) ProductID listed in DeviceVariantCollection
        const string variantCheck = "ProductID listed in DeviceVariantCollection";
        var variantRequest = "– (IODD only: DeviceVariantCollection searched for the ProductID read above)";
        var variantExpected = iodd == null
            ? "IODD has no DeviceIdentity"
            : iodd.Variants.Count == 0
                ? "yes – but the IODD's DeviceVariantCollection is empty"
                : $"yes – DeviceVariantCollection: {string.Join(", ", iodd.Variants.Select(v => $"\"{v.ProductId}\""))}";
        if (iodd == null)
            Add(Fail(variantCheck, variantRequest, productId == null ? "–" : "not checked", variantExpected,
                "The IODD has no DeviceIdentity."));
        else if (productId == null || productId.Length == 0)
            Add(Fail(variantCheck, variantRequest, "–", variantExpected, "No ProductID was read from the sensor."));
        else if (listed != null)
            Add(new TestCheck(variantCheck, variantRequest,
                $"yes – \"{listed.ProductId}\"{(listed.Name != null ? $" ({listed.Name})" : "")}", variantExpected,
                TestVerdict.Passed));
        else
            Add(Fail(variantCheck, variantRequest, $"no – \"{productId}\" not found", variantExpected,
                "The sensor's ProductID is not a variant of this IODD."));

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks);
    }

    private static TestCheck Compare(string check, string sent, string received, string expected, bool? match,
        DeviceIdentity? iodd)
    {
        if (iodd == null) return Fail(check, sent, received, expected, "The IODD has no DeviceIdentity to compare with.");
        return match == true
            ? new TestCheck(check, sent, received, expected, TestVerdict.Passed)
            : Fail(check, sent, received, expected, $"The sensor's {check} does not match the IODD.");
    }

    private static TestCheck Fail(string check, string sent, string received, string expected, string detail) =>
        new(check, sent, received, expected, TestVerdict.Failed, detail);

    private static string ExpectedVendor(DeviceIdentity? iodd) =>
        iodd == null ? "IODD has no DeviceIdentity" : $"IODD DeviceIdentity/@vendorId = {Id16(iodd.VendorId)}";

    private static string ExpectedDevice(DeviceIdentity? iodd)
    {
        if (iodd == null) return "IODD has no DeviceIdentity";
        var text = $"IODD DeviceIdentity/@deviceId = {Id24(iodd.DeviceId)}";
        return iodd.AdditionalDeviceIds.Count == 0
            ? text
            : $"{text} or @additionalDeviceIds {string.Join(", ", iodd.AdditionalDeviceIds)}";
    }

    private static string ExpectedProduct(DeviceIdentity? iodd) =>
        iodd == null
            ? "IODD has no DeviceIdentity"
            : iodd.Variants.Count == 0
                ? "IODD DeviceVariant/@productId – none defined"
                : $"IODD DeviceVariant/@productId = {string.Join(" or ", iodd.Variants.Select(v => $"\"{v.ProductId}\""))}";

    private static string Request(int index, int subindex, string what) => TestText.Request(index, subindex, what);
    private static string Failure(AccessResult r) => TestText.Failure(r);

    private static string Id16(int v) => $"{v} (0x{v:X4})";
    private static string Id24(int v) => $"{v} (0x{v:X6})";

    private static string Hex(byte[] data) => TestText.Hex(data);

    /// <summary>StringT: UTF-8 (or US-ASCII), padded with NUL or spaces.</summary>
    internal static string DecodeString(byte[] data) => Encoding.UTF8.GetString(data).TrimEnd('\0', ' ').Trim();
}
