using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using System.Net.NetworkInformation;
using QRCoder;

var ips = args.Length == 1 ? new[] { IPAddress.Parse(args[0]) } :
    NetworkInterface.GetAllNetworkInterfaces()
    .Where(n => !n.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase) && n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is
        NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)
    .OrderByDescending(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
    .Select(a => a.Address)
    .Where(a => a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is
        [10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _])
    .Distinct().ToArray();
if (ips.Length == 0) throw new InvalidOperationException("Подключите ПК к домашней сети.");
const int port = 48762;
using var key = RSA.Create(2048);
var request = new CertificateRequest("CN=BeastSpace", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var names = new SubjectAlternativeNameBuilder();
foreach (var ip in ips) names.AddIpAddress(ip);
request.CertificateExtensions.Add(names.Build());
using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(8));
using var tls = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.DefaultKeySet);
var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k => {
    k.Limits.MaxRequestBodySize = 65536;
    k.Listen(IPAddress.Loopback, port);
    foreach (var ip in ips) k.Listen(ip, port + 1, o => o.UseHttps(tls));
});
var app = builder.Build();
using var page = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("BeastSpace.Pad.pad.html")!);
var html = page.ReadToEnd();
var pin = RandomNumberGenerator.GetInt32(10000000, 100000000).ToString();
var cards = string.Concat(ips.Select(ip => {
    var url = $"https://{ip}:{port + 1}";
    var png = PngByteQRCodeHelper.GetQRCode(url, QRCodeGenerator.ECCLevel.M, 6);
    return $"<figure><img width='186' src='data:image/png;base64,{Convert.ToBase64String(png)}'><figcaption>{url}</figcaption></figure>";
}));
var pairing = $"Сканируй камерой iPad · Код {pin}<section style='display:flex;flex-wrap:wrap;justify-content:center'>{cards}</section><small>SHA-256 · {cert.GetCertHashString(HashAlgorithmName.SHA256)}</small>";
int attempts = 0;
string? offer = null, answer = null;
app.Use(async (ctx, next) => {
    ctx.Response.Headers.CacheControl = "no-store";
    ctx.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
    var host = !ctx.Request.IsHttps;
    if (host && ctx.Request.Host.Value != $"127.0.0.1:{port}") { ctx.Response.StatusCode = 403; return; }
    if (ctx.Request.Path != "/") {
        var auth = ctx.Request.Headers["X-Pad"].ToString();
        if (host ? auth != "local" : attempts >= 10 || auth != pin) {
            if (!host) Interlocked.Increment(ref attempts);
            ctx.Response.StatusCode = 403;
            return;
        }
    }
    await next();
});
app.MapGet("/", (HttpRequest r) => Results.Content(r.IsHttps ? html : html.Replace("<!--address-->", pairing), "text/html; charset=utf-8"));
app.MapGet("/read", (HttpRequest r) => Results.Text(r.IsHttps ? Volatile.Read(ref offer) : Volatile.Read(ref answer)));
app.MapPost("/send", async (HttpRequest r) => {
    using var reader = new StreamReader(r.Body);
    var data = await reader.ReadToEndAsync();
    return (r.IsHttps ? Interlocked.CompareExchange(ref answer, data, null) :
        Interlocked.CompareExchange(ref offer, data, null)) == null ? Results.Ok() : Results.Conflict();
});
await app.StartAsync();
Console.WriteLine($"ПК · http://127.0.0.1:{port}    Остановить · Ctrl+C");
Console.WriteLine("SHA-256 · " + cert.GetCertHashString(HashAlgorithmName.SHA256));
await app.WaitForShutdownAsync();
