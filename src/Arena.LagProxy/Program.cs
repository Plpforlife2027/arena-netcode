using System.Globalization;
using System.Net;
using Arena.LagProxy;

// Usage: Arena.LagProxy [--listen 9051] [--server 127.0.0.1:9050] [--ping 100] [--jitter 0] [--loss 0]
// Then point clients at the listen port instead of the server's.

int listen = 9051;
var server = new IPEndPoint(IPAddress.Loopback, 9050);
var settings = new LagSettings();

try
{
    for (int i = 0; i < args.Length; i++)
    {
        string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");

        switch (args[i])
        {
            case "--listen": listen = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--server": server = IPEndPoint.Parse(Next()); break;
            case "--ping": settings = settings with { PingMs = int.Parse(Next(), CultureInfo.InvariantCulture) }; break;
            case "--jitter": settings = settings with { JitterMs = int.Parse(Next(), CultureInfo.InvariantCulture) }; break;
            case "--loss": settings = settings with { LossPercent = double.Parse(Next(), CultureInfo.InvariantCulture) }; break;
            default: throw new ArgumentException($"Unknown argument '{args[i]}'");
        }
    }

    settings.Validate();
}
catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine("Usage: Arena.LagProxy [--listen 9051] [--server 127.0.0.1:9050] [--ping 100] [--jitter 0] [--loss 0]");
    return 1;
}

using var proxy = new UdpLagProxy(server, settings, listen);
proxy.Start();

Console.WriteLine($"Lag proxy on 127.0.0.1:{proxy.Port} -> {server}: +{settings.PingMs} ms ping, " +
                  $"±{settings.JitterMs} ms jitter, {settings.LossPercent}% loss each way. Press Ctrl+C to stop.");

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

while (!stop.IsCancellationRequested)
{
    try { await Task.Delay(TimeSpan.FromSeconds(10), stop.Token); }
    catch (OperationCanceledException) { break; }
    Console.WriteLine($"clients {proxy.ClientCount} | forwarded {proxy.PacketsForwarded} | dropped {proxy.PacketsDropped}");
}

return 0;
