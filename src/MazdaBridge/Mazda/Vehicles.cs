using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MazdaBridge.Domain;
using MazdaBridge.Mqtt;

namespace MazdaBridge.Mazda;

internal sealed partial class MazdaClient
{
    private volatile BridgeSnapshot latest = new([], []);
    internal BridgeSnapshot Latest => latest;

    internal async Task<BridgeSnapshot> Poll(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            JsonElement fleet = default;
            try { fleet = await Api("discovery", "cma-app-user/api/vehicle/vehicles", new { }, ct); }
            catch (CloudError e) when (e.Status == 404) { }
            var primaryEmpty = fleet.ValueKind == JsonValueKind.Array && fleet.GetArrayLength() == 0;
            if (primaryEmpty || fleet.ValueKind != JsonValueKind.Array)
            {
                fleet = await Api("discovery", "cma-app-user/api/car/vehicles", new { }, ct);
                // Only two successful empty lists authorize retiring the last vehicle.
                if (fleet.ValueKind != JsonValueKind.Array || (fleet.GetArrayLength() == 0 && !primaryEmpty))
                    throw new CloudError("upstream_unavailable");
            }
            List<VehicleState> states = [];
            List<VehicleMetadata> vehicles = [];
            foreach (var vehicle in fleet.EnumerateArray())
            {
                var remote = vehicle.Field("carId");
                if (remote.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) || string.IsNullOrWhiteSpace(remote.ToString()))
                    remote = vehicle.Field("vehicleId");
                if (remote.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) || string.IsNullOrWhiteSpace(remote.ToString()))
                    throw new CloudError("upstream_unavailable");
                var key = remote.ToString();
                if (session.Vehicles.TryAdd(key, Guid.NewGuid())) store.Save(session);
                var state = await ReadState(key, ct);
                vehicles.Add(Telemetry.Describe(state, Controls));
                states.Add(state);
            }
            if (vehicles.DistinctBy(v => v.VehicleId).Count() != vehicles.Count) throw new CloudError("upstream_unavailable");
            return latest = new(vehicles, states);
        }
        finally { gate.Release(); }
    }

    private async Task<VehicleState> ReadState(string vehicleId, CancellationToken ct)
    {
        var data = await Api("condition", "cma-app-car-condition/api/vehicle/condition/v2", new
        {
            vehicleId,
            vechileCriteria = new
            {
                seat = "1",
                tire = "1",
                charge = "1",
                vehicleStatus = "1",
                hvac = "1",
                departurePlan = "0",
                fuel = "0",
                window = "1",
                door = "1",
                airConditionPlan = "0",
                lamp = "1",
                warmCoolingBox = "0",
                welcome = "0",
                location = "1"
            }
        }, ct);
        return Telemetry.Parse(data, session.Vehicles[vehicleId].ToString("N"), time.GetUtcNow());
    }

    private const string Control = "cma-app-car-control/api/";
    internal async Task<VehicleState?> Execute(VehicleCommand command, Func<Task> accepted, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (!Controls) throw new InvalidOperationException();
            var vehicle = latest.Vehicles.SingleOrDefault(v => v.VehicleId == command.VehicleId)
                ?? throw new FormatException("Unknown vehicle");
            Contract.Validate(command, vehicle);
            var state = latest.States.Single(v => v.VehicleId == command.VehicleId);
            var vehicleId = session.Vehicles.Single(v => v.Value.ToString("N") == command.VehicleId).Key;
            switch (command.Command)
            {
                case "lock" or "unlock":
                    var attempts = await Api("passcode_status", Control + "security-code/get-status", new { }, ct);
                    if (attempts.Field("retryQuantity").Int() is not > 0) throw new CloudError("credentials_rejected");
                    var check = await Api("passcode", Control + "security-code/check-code", new { safeCode = WireCrypto.Encrypt(pin!) }, ct, false);
                    var rc = check.Field("rcToken").ToString();
                    if (string.IsNullOrEmpty(rc)) throw new CloudError("credentials_rejected");
                    await Submit(vehicleId, "control/doors", new() { ["command"] = "lock", ["open"] = command.Command == "unlock", ["rcToken"] = rc }, accepted, ct);
                    break;
                case "refresh":
                    await Submit(vehicleId, "control/condition-inquiry", new() { ["command"] = "COMMAND_GET_NEW_CONDITION" }, accepted, ct);
                    break;
                case "charge-limit":
                    await Submit(vehicleId, "charge/percentage", new() { ["command"] = "charge_max", ["chargePercentageMax"] = command.AcPercent!.Value }, accepted, ct);
                    break;
                case "climate/start" or "climate/stop":
                    var enabled = command.Command == "climate/start";
                    await Submit(vehicleId, "control/air-conditioner", new()
                    {
                        ["command"] = "air",
                        ["enabled"] = enabled,
                        ["runTime"] = 15,
                        ["targetTemp"] = (int)Math.Round((command.TemperatureCelsius ?? state.TargetTemperatureCelsius!.Value) * 10)
                    }, accepted, ct);
                    if (command.Defrost is bool defrost && defrost != state.IsDefrostOn && state.IsDefrostOn != null)
                        await Submit(vehicleId, "control/defrost", new() { ["command"] = "defrost", ["enabled"] = defrost }, () => Task.CompletedTask, ct);
                    break;
                default: throw new InvalidOperationException();
            }
            var observed = await ReadState(vehicleId, ct);
            latest = latest with
            {
                Vehicles = latest.Vehicles.Select(v => v.VehicleId == observed.VehicleId
                    ? v.Observe(observed) : v).ToArray(),
                States = latest.States.Select(x => x.VehicleId == observed.VehicleId ? observed : x).ToArray()
            };
            return observed;
        }
        finally { gate.Release(); }
    }

    private async Task Submit(string vehicleId, string path, Dictionary<string, object> fields, Func<Task> accepted, CancellationToken ct)
    {
        var serial = await Api("serial", Control + "serial-no/get", new { type = path == "charge/percentage" ? "2" : "1" }, ct);
        using var key = session.OpenKey();
        fields["vehicleId"] = vehicleId;
        fields["seriralNo"] = Encoding.UTF8.GetString(key.Decrypt(Convert.FromBase64String(serial.ToString()), RSAEncryptionPadding.Pkcs1)).Trim();
        fields["sign"] = WireCrypto.Sign(fields, key);
        var result = await Api("submit", Control + path, fields, ct, false);
        var commandId = result.Field("commandId").ToString();
        if (string.IsNullOrEmpty(commandId)) throw new CloudError("upstream_unavailable");
        await accepted();
        while (true)
        {
            var response = await Api("result", Control + "control/control-result", new { vehicleId, commandId }, ct);
            switch (response.Field("resultCode").Int())
            {
                case 0 or 1201 or 1015: return;
                case -100 or null: await Task.Delay(TimeSpan.FromSeconds(3), time, ct); break;
                default: throw new CloudError("upstream_unavailable");
            }
        }
    }
}
