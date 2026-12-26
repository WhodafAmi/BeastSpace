using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using var route = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
route.Connect("192.0.2.1", 80); // выбор интерфейса без отправки пакетов
var ip = args.Length == 1 ? IPAddress.Parse(args[0]) : ((IPEndPoint)route.LocalEndPoint!).Address;
using var key = RSA.Create(2048);
var request = new CertificateRequest("CN=BeastSpace", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var names = new SubjectAlternativeNameBuilder();
names.AddIpAddress(ip);
request.CertificateExtensions.Add(names.Build());
using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(8));
using var tls = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.DefaultKeySet);
var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k => {
    k.Limits.MaxRequestBodySize = 65536;
    k.Listen(IPAddress.Loopback, 48760);
    k.Listen(ip, 48761, o => o.UseHttps(tls));
});
var app = builder.Build();
using var page = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("BeastSpace.Pad.pad.html")!);
var html = page.ReadToEnd();
var pin = RandomNumberGenerator.GetInt32(10000000, 100000000).ToString();
int attempts = 0;
string? offer = null, answer = null;
app.Use(async (ctx, next) => {
    ctx.Response.Headers.CacheControl = "no-store";
    ctx.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
    var host = !ctx.Request.IsHttps;
    if (host && ctx.Request.Host.Value != "127.0.0.1:48760") { ctx.Response.StatusCode = 403; return; }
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
app.MapGet("/", (HttpRequest r) => Results.Content(r.IsHttps ? html : html.Replace("<!--address-->", $"iPad · https://{ip}:48761 · Код {pin}"), "text/html; charset=utf-8"));
app.MapGet("/read", (HttpRequest r) => Results.Text(r.IsHttps ? Volatile.Read(ref offer) : Volatile.Read(ref answer)));
app.MapPost("/send", async (HttpRequest r) => {
    using var reader = new StreamReader(r.Body);
    var data = await reader.ReadToEndAsync();
    return (r.IsHttps ? Interlocked.CompareExchange(ref answer, data, null) :
        Interlocked.CompareExchange(ref offer, data, null)) == null ? Results.Ok() : Results.Conflict();
});
await app.StartAsync();
Console.WriteLine("ПК · http://127.0.0.1:48760    Остановить · Ctrl+C");
Console.WriteLine("SHA-256 · " + cert.GetCertHashString(HashAlgorithmName.SHA256));
await app.WaitForShutdownAsync();
