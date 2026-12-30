using System.Globalization;
using System.Text.Json;
using MazdaBridge.Domain;
using MazdaBridge.Mqtt;

namespace MazdaBridge.Mazda;

internal static class Telemetry
{
    internal static JsonElement Field(this JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;
    internal static int? Int(this JsonElement value) =>
        decimal.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
        number is >= int.MinValue and <= int.MaxValue && decimal.Truncate(number) == number ? (int)number : null;
    private static double? Number(this JsonElement value, double min, double max = double.MaxValue) =>
        double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
        n >= min && n <= max ? n : null;
    private static bool? Flag(this JsonElement value) => value.Int() switch { 0 => false, 1 => true, _ => null };
    private static bool? At(this JsonElement list, int index) =>
        list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > index ? list[index].Flag() : null;

    internal static VehicleState Parse(JsonElement raw, string id, DateTimeOffset now)
    {
        var car = raw.Field("vehicleStatus");
        var charge = raw.Field("charge");
        var door = raw.Field("door");
        var doors = door.Field("doors");
        var windows = raw.Field("window").Field("windows");
        var hvac = raw.Field("hvac");
        var location = raw.Field("location");
        var lat = location.Field("latitude").Number(-90, 90);
        var lon = location.Field("longitude").Number(-180, 180);
        var validLocation = lat != null && lon != null && (lat != 0 || lon != 0);
        var code = charge.Field("chargeStatus").Int();
        var stamp = raw.Field("lastUpdatedAt").Number(1, 253402300799999);
        double? Pressure(string name) => raw.Field("tire").Field(name).Field("pressure").Number(1) / 100;
        double? Temp(string name) => hvac.Field(name).Number(-800, 900) is { } t && t != 0 ? t / 10 : null;
        return new()
        {
            VehicleId = id,
            IdentityKey = id,
            BridgeUpdatedAt = now,
            VehicleUpdatedAt = stamp is null ? null : DateTimeOffset.FromUnixTimeMilliseconds((long)stamp),
            BatteryPercent = car.Field("soc").Int() is >= 0 and <= 100 and int soc ? soc : null,
            EstimatedRangeKm = car.Field("drvMileage").Number(0),
            OdometerKm = car.Field("totalMileage").Number(0),
            IsOnline = car.Field("connectStatus").Flag(),
            IsCharging = code switch { 6 => true, 0 or 4 or 7 => false, _ => null },
            IsPluggedIn = code is 4 or 6 or 7 ? true : charge.Field("chargeConStatus").Flag(),
            RemainingChargeTimeMinutes = charge.Field("remainChargeTime").Number(0, 8190),
            AcChargeLimitPercent = charge.Field("maxSocPercent").Int() is >= 60 and <= 100 and int limit ? limit : null,
            IsLocked = (door.Field("driverLock").Flag(), door.Field("passengerLock").Flag()) switch
            {
                (false, false) => true,
                (true, _) or (_, true) => false,
                _ => null
            },
            IsFrontLeftDoorOpen = doors.At(0),
            IsFrontRightDoorOpen = doors.At(1),
            IsRearLeftDoorOpen = doors.At(2),
            IsRearRightDoorOpen = doors.At(3),
            IsFrontLeftWindowOpen = windows.At(2),
            IsFrontRightWindowOpen = windows.At(3),
            IsRearLeftWindowOpen = windows.At(0),
            IsRearRightWindowOpen = windows.At(1),
            IsTrunkOpen = door.Field("trunk").Flag(),
            IsHoodOpen = door.Field("hood").Flag(),
            IsClimateOn = hvac.Field("acStatus").Flag(),
            IsDefrostOn = hvac.Field("defrostStatus").Flag(),
            CabinTemperatureCelsius = Temp("insideTemp"),
            TargetTemperatureCelsius = Temp("remoteTemp"),
            FrontLeftTirePressureBar = Pressure("leftFront"),
            FrontRightTirePressureBar = Pressure("rightFront"),
            RearLeftTirePressureBar = Pressure("leftBack"),
            RearRightTirePressureBar = Pressure("rightBack"),
            Latitude = validLocation ? lat : null,
            Longitude = validLocation ? lon : null
        };
    }

    internal static VehicleMetadata Describe(VehicleState state, bool controls)
    {
        var fields = JsonSerializer.SerializeToElement(state, Contract.Json).EnumerateObject()
            .Where(p => p.Value.ValueKind != JsonValueKind.Null && p.Name is not ("vehicleId" or "identityKey" or "bridgeUpdatedAt"))
            .Select(p => p.Name).ToArray();
        if (fields.Length == 0) throw new CloudError("upstream_unavailable");
        var supported = controls
            ? new VehicleCapabilities(fields, ["refresh", "lock", "unlock", "climate/start", "climate/stop", "charge-limit"],
                new(16, 30, 0.5, true), new(60, 100, 1))
            : new VehicleCapabilities(fields, []);
        return new(state.VehicleId, state.IdentityKey, "Mazda", null, supported.WithObservation(state));
    }
}
