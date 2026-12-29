using System.Text.Json.Serialization;

namespace OmniHub.Connectors.FanCourier.Http;

internal sealed record FanCourierLoginRequest(
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("password")] string Password);

internal sealed record FanCourierLoginResponse(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("data")] FanCourierLoginData? Data);

internal sealed record FanCourierLoginData(
    [property: JsonPropertyName("token")] string? Token,
    [property: JsonPropertyName("expiresAt")] string? ExpiresAt);

internal sealed record FanCourierCreateAwbRequest(
    [property: JsonPropertyName("clientId")] long ClientId,
    [property: JsonPropertyName("shipments")] IReadOnlyList<FanCourierShipmentItem> Shipments);

internal sealed record FanCourierShipmentItem(
    [property: JsonPropertyName("info")] FanCourierShipmentInfo Info,
    [property: JsonPropertyName("recipient")] FanCourierParty Recipient,
    [property: JsonPropertyName("sender")] FanCourierParty? Sender);

internal sealed record FanCourierShipmentInfo(
    [property: JsonPropertyName("service")] string Service,
    [property: JsonPropertyName("bank")] string? Bank,
    [property: JsonPropertyName("bankAccount")] string? BankAccount,
    [property: JsonPropertyName("packages")] FanCourierPackages Packages,
    [property: JsonPropertyName("weight")] decimal Weight,
    [property: JsonPropertyName("cod")] decimal? Cod,
    [property: JsonPropertyName("declaredValue")] decimal? DeclaredValue,
    [property: JsonPropertyName("payment")] string Payment,
    [property: JsonPropertyName("refund")] string? Refund,
    [property: JsonPropertyName("observation")] string Observation,
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("pickupPoint")] string? PickupPoint,
    [property: JsonPropertyName("dimensions")] FanCourierDimensions? Dimensions);

internal sealed record FanCourierPackages(
    [property: JsonPropertyName("parcel")] int Parcel,
    [property: JsonPropertyName("envelope")] int Envelope);

internal sealed record FanCourierDimensions(
    [property: JsonPropertyName("length")] decimal Length,
    [property: JsonPropertyName("width")] decimal Width,
    [property: JsonPropertyName("height")] decimal Height);

internal sealed record FanCourierParty(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("contactPerson")] string? ContactPerson,
    [property: JsonPropertyName("phone")] string Phone,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("address")] FanCourierAddress Address);

internal sealed record FanCourierAddress(
    [property: JsonPropertyName("county")] string County,
    [property: JsonPropertyName("locality")] string Locality,
    [property: JsonPropertyName("street")] string Street,
    [property: JsonPropertyName("zipCode")] string ZipCode);

internal sealed record FanCourierCreateAwbResponse(
    [property: JsonPropertyName("response")] IReadOnlyList<FanCourierAwbItemResult>? Response);

internal sealed record FanCourierAwbItemResult(
    [property: JsonPropertyName("awbNumber")] long? AwbNumber,
    [property: JsonPropertyName("cost")] decimal? Cost,
    [property: JsonPropertyName("errors")] Dictionary<string, IReadOnlyList<string>>? Errors);

internal sealed record FanCourierReportResponse(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("data")] IReadOnlyList<FanCourierReportRow>? Data);

internal sealed record FanCourierReportRow(
    [property: JsonPropertyName("info")] FanCourierReportInfo? Info);

internal sealed record FanCourierReportInfo(
    [property: JsonPropertyName("awbNumber")] long? AwbNumber,
    [property: JsonPropertyName("observation")] string? Observation);

internal sealed record FanCourierDeleteResponse(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("message")] string? Message);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FanCourierLoginRequest))]
[JsonSerializable(typeof(FanCourierLoginResponse))]
[JsonSerializable(typeof(FanCourierCreateAwbRequest))]
[JsonSerializable(typeof(FanCourierCreateAwbResponse))]
[JsonSerializable(typeof(FanCourierReportResponse))]
[JsonSerializable(typeof(FanCourierDeleteResponse))]
internal sealed partial class FanCourierJsonContext : JsonSerializerContext;
