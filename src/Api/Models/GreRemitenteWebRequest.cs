using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Ecommerce.Api.Models;

public sealed record GreRemitenteWebRequest
{
    public string? TransferCase { get; init; }
    public string? Serie { get; init; }
    public string? Number { get; init; }
    public string? DeliveryDate { get; init; }
    public string? EmissionTime { get; init; }
    public string? Reason { get; init; }
    public string? ReasonDescription { get; init; }
    public string? Recipient { get; init; }
    public string? RecipientDocument { get; init; }
    public string? RecipientSameAsSender { get; init; }
    public string? Departure { get; init; }
    public string? DepartureDepartment { get; init; }
    public string? DepartureProvince { get; init; }
    public string? DepartureDistrict { get; init; }
    public string? DepartureDetail { get; init; }
    public string? DepartureUbigeo { get; init; }
    public string? Arrival { get; init; }
    public string? ArrivalDepartment { get; init; }
    public string? ArrivalProvince { get; init; }
    public string? ArrivalDistrict { get; init; }
    public string? ArrivalDetail { get; init; }
    public string? ArrivalUbigeo { get; init; }
    public string? TransportMode { get; init; }
    public string? Transshipment { get; init; }
    public string? M1Vehicle { get; init; }
    public string? VehiclePlate { get; init; }
    public string? DriverDocument { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public decimal? GrossWeight { get; init; }
    public string? WeightUnit { get; init; }
    public IReadOnlyList<GreRemitenteWebItem?>? Items { get; init; }

    internal string? Validar()
    {
        if (!Coincide(Serie, @"\A[Tt][0-9]{3}\z") || !Coincide(Number, @"\A[0-9]{1,8}\z") ||
            !int.TryParse(Number, NumberStyles.None, CultureInfo.InvariantCulture, out var numero) || numero <= 0)
            return "Ingrese una serie T y un número de guía mayor a cero.";

        if (!DateOnly.TryParseExact(DeliveryDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            !TimeOnly.TryParseExact(EmissionTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return "Ingrese una fecha de traslado y una hora de emisión válidas.";

        if (TransferCase is not ("sameCompany" or "other") || Reason is not ("04" or "13") ||
            (Reason == "13" && string.IsNullOrWhiteSpace(ReasonDescription)) ||
            (TransferCase == "sameCompany" && (Reason != "13" || ReasonDescription?.Trim() != "TRASLADO DE MERCADERIA")))
            return "Revise el tipo, el motivo y la descripción del traslado.";

        if (RecipientSameAsSender is not ("SI" or "NO") || string.IsNullOrWhiteSpace(Recipient) ||
            !Coincide(RecipientDocument?.Trim(), @"\A(?:[0-9]{8}|[0-9]{11})\z"))
            return "Agregue un destinatario con nombre y DNI o RUC válido.";

        if (!PuntoCompleto(Departure, DepartureDetail, DepartureUbigeo, DepartureDepartment, DepartureProvince, DepartureDistrict) ||
            !PuntoCompleto(Arrival, ArrivalDetail, ArrivalUbigeo, ArrivalDepartment, ArrivalProvince, ArrivalDistrict))
            return "Agregue los puntos de partida y llegada completos.";

        if (TransportMode != "02" || Transshipment != "NO" || M1Vehicle is not ("SI" or "NO") ||
            (M1Vehicle == "NO" && (string.IsNullOrWhiteSpace(VehiclePlate) || !Coincide(DriverDocument?.Trim(), @"\A[0-9]{8}\z"))))
            return "Revise la modalidad, la placa y el DNI del conductor según el tipo de vehículo.";

        if (WeightUnit is not ("KGM" or "TNE") || GrossWeight is null or < 0.001m)
            return "Ingrese el peso bruto en kilogramos o toneladas.";

        if (Items is null || Items.Count == 0 || Items.Any(item => item is null ||
            string.IsNullOrWhiteSpace(item.Description) || string.IsNullOrWhiteSpace(item.Unit) ||
            item.Quantity is null or < 0.001m || item.ProductId is <= 0))
            return "Agregue bienes con descripción, unidad y cantidad mayor que cero.";

        return null;
    }

    private static bool PuntoCompleto(string? direccion, string? detalle, string? ubigeo, string? departamento, string? provincia, string? distrito)
        => !string.IsNullOrWhiteSpace(direccion) && !string.IsNullOrWhiteSpace(detalle) &&
           ubigeo is not null && Coincide(ubigeo, @"\A[0-9]{6}\z") &&
           ubigeo[..2] == departamento && ubigeo[..4] == provincia && ubigeo == distrito;

    internal static bool Coincide(string? valor, string formato) => valor is not null && Regex.IsMatch(valor, formato);
}

public sealed record GreRemitenteWebItem
{
    public long? ProductId { get; init; }
    public string? Description { get; init; }
    public string? Code { get; init; }
    public string? SunatCode { get; init; }
    public string? Gtin { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public decimal? Quantity { get; init; }
    public string? Unit { get; init; }
}
