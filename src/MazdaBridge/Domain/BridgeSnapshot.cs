namespace MazdaBridge.Domain;

internal sealed record ClimateCapabilities(double MinTemperatureCelsius, double MaxTemperatureCelsius,
    double TemperatureStepCelsius, bool SupportsDefrost);
internal sealed record ChargeLimitCapabilities(int MinPercent, int MaxPercent, int StepPercent);
internal sealed record VehicleCapabilities(string[] StateFields, string[] Commands,
    ClimateCapabilities? Climate = null, ChargeLimitCapabilities? ChargeLimits = null)
{
    internal static VehicleCapabilities None => new([], []);

    internal VehicleCapabilities WithObservation(VehicleState state)
    {
        var climate = Climate is { } bounds && state.IsClimateOn != null &&
            state.TargetTemperatureCelsius is { } target && target >= bounds.MinTemperatureCelsius && target <= bounds.MaxTemperatureCelsius
            ? bounds with { SupportsDefrost = bounds.SupportsDefrost && state.IsDefrostOn != null } : null;
        var limits = state.AcChargeLimitPercent != null ? ChargeLimits : null;
        var commands = Commands.Where(action => action switch
        {
            "lock" or "unlock" => state.IsLocked != null,
            "climate/start" or "climate/stop" => climate != null,
            "charge-limit" => limits != null,
            "charging/start" or "charging/stop" => state.IsCharging != null,
            "refresh" => true,
            _ => false
        }).ToArray();
        return this with { Commands = commands, Climate = climate, ChargeLimits = limits };
    }
}
internal sealed record VehicleMetadata(string VehicleId, string IdentityKey, string? Name, string? Model,
    VehicleCapabilities Capabilities)
{
    // A partial observation may revoke controls, but only discovery can grant
    // new ones. Remember that ceiling until the next discovery or auth loss.
    private VehicleCapabilities? Discovered { get; init; }

    internal VehicleMetadata Observe(VehicleState state, string[]? fields = null)
    {
        var supported = Discovered ?? Capabilities;
        var current = supported.WithObservation(state);
        return this with
        {
            Discovered = supported,
            Capabilities = current with { StateFields = fields ?? Capabilities.StateFields }
        };
    }

    internal VehicleMetadata Revoke() => this with
    {
        Discovered = null,
        Capabilities = new(Capabilities.StateFields, [])
    };
}
internal sealed record VehicleAvailability(bool? ApiReachable, string DataFreshness = "unknown");
internal sealed record BridgeSnapshot(IReadOnlyList<VehicleMetadata> Vehicles, IReadOnlyList<VehicleState> States);

internal sealed record VehicleState
{
    public required string VehicleId { get; init; }
    public required string IdentityKey { get; init; }
    public bool? IsOnline { get; init; }
    public int? BatteryPercent { get; init; }
    public int? AuxiliaryBatteryPercent { get; init; }
    public double? EstimatedRangeKm { get; init; }
    public double? FrontLeftTirePressureBar { get; init; }
    public double? FrontRightTirePressureBar { get; init; }
    public double? RearLeftTirePressureBar { get; init; }
    public double? RearRightTirePressureBar { get; init; }
    public bool? IsTirePressureLow { get; init; }
    public bool? IsCabinFanOn { get; init; }
    public int? CabinFanSpeedLevel { get; init; }
    public double? BatteryMinTemperatureCelsius { get; init; }
    public double? BatteryMaxTemperatureCelsius { get; init; }
    public double? BatteryEnergyKwh { get; init; }
    public bool? IsFrontLeftWindowOpen { get; init; }
    public bool? IsFrontRightWindowOpen { get; init; }
    public bool? IsRearLeftWindowOpen { get; init; }
    public bool? IsRearRightWindowOpen { get; init; }
    public bool? IsCharging { get; init; }
    public bool? IsPluggedIn { get; init; }
    public bool? IsLocked { get; init; }
    public bool? IsChargePortOpen { get; init; }
    public bool? IsSunroofOpen { get; init; }
    public double? ChargingPowerKw { get; init; }
    public double? RemainingChargeTimeMinutes { get; init; }
    public bool? IsFrontLeftDoorOpen { get; init; }
    public bool? IsFrontRightDoorOpen { get; init; }
    public bool? IsRearLeftDoorOpen { get; init; }
    public bool? IsRearRightDoorOpen { get; init; }
    public bool? IsTrunkOpen { get; init; }
    public bool? IsHoodOpen { get; init; }
    public int? AcChargeLimitPercent { get; init; }
    public bool? IsClimateOn { get; init; }
    public double? TargetTemperatureCelsius { get; init; }
    public bool? IsDefrostOn { get; init; }
    public double? CabinTemperatureCelsius { get; init; }
    public double? OutsideTemperatureCelsius { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public double? OdometerKm { get; init; }
    public DateTimeOffset? VehicleUpdatedAt { get; init; }
    public required DateTimeOffset BridgeUpdatedAt { get; init; }
}

internal sealed record VehicleCommand(string VehicleId, Guid CommandId, string Command,
    double? TemperatureCelsius = null, bool? Defrost = null, int? AcPercent = null);
internal sealed record CommandResult(Guid CommandId, string Command, string Status, string? Message = null);

// The adapter reports acceptance only after the upstream accepts it. Returning
// means verified completion; an optional state is an actual new observation.
internal delegate Task<VehicleState?> VehicleCommandHandler(VehicleCommand command,
    Func<Task> reportAccepted, CancellationToken cancellationToken);
