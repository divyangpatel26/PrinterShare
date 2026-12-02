using System.Net;
using PrinterShare.Agent;
using PrinterShare.Agent.Printing;
using PrinterShare.Agent.Security;
using PrinterShare.Agent.Util;

// Cross-platform dev host: real HTTPS API + pairing + jobs, with MockPrintBackend writing PNGs.
// Usage: dotnet run --project src/PrinterShare.Agent.DevHost -- [--data DIR] [--port N] [--share-all] [--pair]
var argsList = args.ToList();
string Arg(string name, string fallback)
{
    var i = argsList.IndexOf(name);
    return i >= 0 && i + 1 < argsList.Count ? argsList[i + 1] : fallback;
}

var data = Path.GetFullPath(Arg("--data", Path.Combine(Path.GetTempPath(), "printershare-devhost")));
var output = Path.Combine(data, "mock-printouts");
var backend = new MockPrintBackend(output);
await using var host = new AgentHost(backend, new PassThroughProtector(), new AgentPaths(data));
if (int.TryParse(Arg("--port", ""), out var port)) host.Settings.Update(s => s.Port = port);
if (int.TryParse(Arg("--ipp-port", ""), out var ippPort)) host.Settings.Update(s => s.StandardIppPort = ippPort);
if (argsList.Contains("--share-all"))
    host.Settings.Update(s => s.SharedPrinters = backend.ListInstalledPrinters().Select(p => p.QueueName).ToList());
AgentLog.LineWritten += Console.WriteLine;

await host.StartAsync(IPAddress.Any);
if (host.State != AgentRunState.Running) { Console.Error.WriteLine("Failed: " + host.StateDetail); return 1; }

await host.StartAdminAsync(new PrinterShare.Agent.Admin.NoDesktopIntegration());
Console.WriteLine($"Agent window: {host.AdminUrl}");
Console.WriteLine($"Data dir:     {data}");
Console.WriteLine($"Mock output:  {output}");
Console.WriteLine($"Port:         {host.Settings.Current.Port}");
Console.WriteLine($"Fingerprint:  {host.CertificateFingerprint}");
Console.WriteLine($"Shared:       {string.Join(", ", host.Settings.Current.SharedPrinters)}");
foreach (var (ifn, addr) in AgentHost.LanAddresses()) Console.WriteLine($"Address:      {addr} ({ifn})");
void NewCode()
{
    var code = host.Pairing.StartPairing().Code;
    File.WriteAllText(Path.Combine(data, "pairing-code.txt"), code); // for scripted e2e tests only
    Console.WriteLine($"PAIRING CODE: {code}");
}
File.WriteAllText(Path.Combine(data, "fingerprint.txt"), host.CertificateFingerprint);
if (argsList.Contains("--pair")) NewCode();
// --auto-pair: open a new code whenever one is used (scripted tests that pair more than once).
if (argsList.Contains("--auto-pair"))
    host.Pairing.Changed += () => { if (host.Pairing.Active is null) NewCode(); };
Console.WriteLine("Commands: p = new pairing code, l = list paired Macs, r <clientId> = revoke, q = quit");
Console.WriteLine("READY");
if (argsList.Contains("--no-stdin"))
{
    // Exit cleanly on Ctrl+C / SIGTERM (ASP.NET Core otherwise swallows SIGTERM and waits for us).
    var stop = new TaskCompletionSource();
    using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(
        System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; stop.TrySetResult(); });
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(); };
    await stop.Task;
    return 0;
}

while (Console.ReadLine() is { } line)
{
    line = line.Trim();
    if (line == "q") break;
    if (line == "p") NewCode();
    else if (line == "l") foreach (var c in host.Clients.All) Console.WriteLine($"{c.ClientId}  {c.Name}  last seen {c.LastSeenAt}");
    else if (line.StartsWith("r ")) host.RevokeClient(line[2..].Trim());
}
return 0;
