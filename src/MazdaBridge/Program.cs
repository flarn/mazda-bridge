using MazdaBridge.Hosting;
using MazdaBridge.Mazda;
using MazdaBridge.Mqtt;

try
{
    if (args is not ([] or ["--login"] or ["--discover"])) return 2;
    var directory = Environment.GetEnvironmentVariable("MAZDA_SESSION_DIRECTORY") ?? "/data";
    if (!Path.IsPathFullyQualified(directory) || directory == "/") return 2;
    using var store = new PrivateStore(directory);
    using var auth = MazdaClient.Transport();
    using var api = MazdaClient.Transport();
    var clock = TimeProvider.System;
    var journal = new CommandJournal(directory);
    var controls = Enabled("MAZDA_CONTROL_ENABLED");
    try { await journal.LoadAsync(default); }
    catch (IOException) { controls = false; Console.Error.WriteLine("Journal unavailable. Controls disabled."); }
    var http = Enabled("MAZDA_ALLOW_HTTP_OTP_BOOTSTRAP");
    var email = BridgeOptions.Secret("MAZDA_EMAIL");
    var password = BridgeOptions.Secret("MAZDA_PASSWORD");
    var cloud = new MazdaClient(auth, api, store, clock, http, controls ? BridgeOptions.Secret("MAZDA_CONTROL_PASSCODE") : null,
        !http || (email != null && password != null), email, password);
    if (args is ["--login"])
    {
        await cloud.Bootstrap(ReadSecret("Email"), ReadSecret("Password"), default);
        if (cloud.Auth.State == "awaiting_otp") await cloud.Verify(ReadSecret("Code"), default);
        Console.WriteLine(cloud.Auth.State);
        return 0;
    }
    if (args is ["--discover"])
    {
        var snapshot = await cloud.Poll(default);
        Console.WriteLine(Contract.Serialize(snapshot.Vehicles.Select(v => v.Capabilities)));
        return 0;
    }
    var options = BridgeOptions.FromEnvironment();
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.Logging.AddSimpleConsole().AddFilter((category, level) =>
        category?.StartsWith("MazdaBridge.", StringComparison.Ordinal) == true && level >= LogLevel.Information);
    builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 4096);
    using var gate = new SemaphoreSlim(1, 1);
    builder.Services.AddSingleton(clock);
    builder.Services.AddSingleton(options);
    builder.Services.AddSingleton(cloud);
    builder.Services.AddSingleton(gate);
    builder.Services.AddSingleton(sp => new CommandProcessor(journal, clock, gate, sp.GetRequiredService<ILogger<CommandProcessor>>(),
        cloud.Controls ? cloud.Execute : null));
    builder.Services.AddSingleton(sp => new MqttBridge(options, sp.GetRequiredService<CommandProcessor>(),
        sp.GetRequiredService<ILogger<MqttBridge>>(), clock));
    builder.Services.AddSingleton<BridgeWorker>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<BridgeWorker>());
    var app = builder.Build();
    StatusPage.Map(app, app.Services.GetRequiredService<BridgeWorker>(), cloud);
    await app.RunAsync();
    return 0;
}
catch (CloudError e) { Console.Error.WriteLine(e.Code); return 1; }
catch (Exception e) { Console.Error.WriteLine($"Bridge stopped ({e.GetType().Name})"); return 1; }

static bool Enabled(string name) => bool.TryParse(Environment.GetEnvironmentVariable(name), out var enabled) && enabled;

static string ReadSecret(string prompt)
{
    if (Console.IsInputRedirected) return Console.ReadLine() ?? throw new EndOfStreamException();
    Console.Error.Write(prompt + "> ");
    var value = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(true);
        if (key.Key == ConsoleKey.Enter) { Console.Error.WriteLine(); return value.ToString(); }
        if (key.Key == ConsoleKey.Backspace && value.Length > 0) value.Length--;
        else if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
    }
}
