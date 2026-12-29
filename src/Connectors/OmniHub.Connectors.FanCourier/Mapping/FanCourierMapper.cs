using System.Globalization;
using OmniHub.Connectors.FanCourier.Http;
using OmniHub.Connectors.Sdk;

namespace OmniHub.Connectors.FanCourier.Mapping;

internal static class FanCourierMapper
{
    public const string CarrierCode = "fancourier";

    public static string BuildObservationTag(string idempotencyKey) => $"[OH:{idempotencyKey}]";

    public static FanCourierCreateAwbRequest ToCreateAwbRequest(
        CanonicalShipmentRequest request,
        ChannelAccountConfig account,
        long clientId,
        string idempotencyKey)
    {
        var hasCod = request.CashOnDeliveryAmount > 0m;
        var hasPickupPoint = !string.IsNullOrWhiteSpace(request.PickupPointId) ||
                             string.Equals(request.ServiceCode, "FANBOX", StringComparison.OrdinalIgnoreCase);

        var service = (hasPickupPoint, hasCod, request.ServiceCode.ToUpperInvariant()) switch
        {
            (true, true, _) => "FANbox Cont Colector",
            (true, false, _) => "FANbox",
            (false, true, _) => "Cont Colector",
            (false, false, "CONT_COLECTOR") => "Cont Colector",
            _ => "Standard",
        };

        var iban = FirstNonEmpty(
            request.SenderOverride?.Iban,
            GetSecretOrSetting(account, "iban"));

        var tag = BuildObservationTag(idempotencyKey);
        var observation = string.IsNullOrWhiteSpace(request.Notes)
            ? tag
            : $"{request.Notes.Trim()} {tag}";

        FanCourierDimensions? dimensions = request is { LengthCm: > 0, WidthCm: > 0, HeightCm: > 0 }
            ? new FanCourierDimensions(request.LengthCm.Value, request.WidthCm.Value, request.HeightCm.Value)
            : null;

        var info = new FanCourierShipmentInfo(
            Service: service,
            Bank: null,
            BankAccount: hasCod ? iban : null,
            Packages: new FanCourierPackages(Parcel: Math.Max(1, request.ParcelCount), Envelope: 0),
            Weight: Math.Max(0.1m, request.WeightKg),
            Cod: hasCod ? request.CashOnDeliveryAmount : null,
            DeclaredValue: null,
            Payment: "sender",
            Refund: null,
            Observation: observation,
            Content: request.Contents,
            PickupPoint: request.PickupPointId,
            Dimensions: dimensions);

        var recipient = new FanCourierParty(
            Name: request.RecipientName,
            ContactPerson: request.RecipientName,
            Phone: FirstNonEmpty(request.RecipientPhone, "0700000000")!,
            Email: request.RecipientEmail,
            Address: new FanCourierAddress(
                County: FirstNonEmpty(request.County, request.City)!,
                Locality: request.City,
                Street: request.Street,
                ZipCode: request.PostalCode));

        var senderName = FirstNonEmpty(request.SenderOverride?.Name, GetSetting(account, "senderName"));
        FanCourierParty? sender = string.IsNullOrWhiteSpace(senderName)
            ? null
            : new FanCourierParty(
                Name: senderName,
                ContactPerson: FirstNonEmpty(request.SenderOverride?.ContactPerson, senderName),
                Phone: FirstNonEmpty(request.SenderOverride?.Phone, GetSetting(account, "senderPhone"), "0700000000")!,
                Email: FirstNonEmpty(request.SenderOverride?.Email, GetSetting(account, "senderEmail")),
                Address: new FanCourierAddress(
                    County: FirstNonEmpty(request.SenderOverride?.County, GetSetting(account, "senderCounty"), "Bucuresti")!,
                    Locality: FirstNonEmpty(request.SenderOverride?.City, GetSetting(account, "senderCity"), "Bucuresti")!,
                    Street: FirstNonEmpty(request.SenderOverride?.Street, GetSetting(account, "senderStreet"), "Unspecified")!,
                    ZipCode: FirstNonEmpty(request.SenderOverride?.PostalCode, GetSetting(account, "senderPostalCode"), "010011")!));

        return new FanCourierCreateAwbRequest(
            ClientId: clientId,
            Shipments: [new FanCourierShipmentItem(info, recipient, sender)]);
    }

    public static bool TryResolveClientId(ChannelAccountConfig account, out long clientId)
    {
        clientId = 0;
        var raw = GetSetting(account, "clientId");
        return !string.IsNullOrWhiteSpace(raw) &&
               long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out clientId) &&
               clientId > 0;
    }

    public static string? GetSetting(ChannelAccountConfig account, string key) =>
        account.Settings is not null && account.Settings.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)
            ? val.Trim()
            : null;

    public static string? GetSecretOrSetting(ChannelAccountConfig account, string key)
    {
        if (account.Secrets is not null && account.Secrets.TryGetValue(key, out var sec) && !string.IsNullOrWhiteSpace(sec))
        {
            return sec.Trim();
        }

        return GetSetting(account, key);
    }

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim();
}
