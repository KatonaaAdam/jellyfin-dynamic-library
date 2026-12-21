using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DynamicLibrary.Services;

/// <summary>
/// Plays addon streams through Jellyfin, so a client only ever needs to reach Jellyfin itself
/// (over the LAN or Tailscale alike) and never sees the addon URL, which holds the user's key.
/// </summary>
public class StreamProxyService
{
    public const string HttpClientName = "DynamicLibraryStream";

    private const string CachePrefix = "proxy_stream:";
    private const string LocalIpDomain = ".local-ip.medicmobile.org";

    // Must outlast a paused film
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(12);

    private static readonly PropertyInfo[] SourceProperties = typeof(MediaSourceInfo)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
        .ToArray();

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StreamProxyService> _logger;

    public StreamProxyService(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<StreamProxyService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Gives a copy of the source whose path is a Jellyfin URL for the same stream, built from the address
    /// the client used to reach Jellyfin.
    /// </summary>
    public MediaSourceInfo WithProxyPath(MediaSourceInfo source, HttpRequest request, string? apiKey)
    {
        var copy = new MediaSourceInfo();
        foreach (var property in SourceProperties)
        {
            property.SetValue(copy, property.GetValue(source));
        }

        var file = "stream." + (string.IsNullOrEmpty(source.Container) ? "mkv" : source.Container.Split(',')[0]);
        var url = $"{request.Scheme}://{request.Host}{request.PathBase}/DynamicLibrary/Play/{Register(source.Path)}/{file}";
        copy.Path = string.IsNullOrEmpty(apiKey) ? url : $"{url}?ApiKey={Uri.EscapeDataString(apiKey)}";
        return copy;
    }

    /// <summary>
    /// Gets the addon URL behind a token, or null when it is unknown or has expired.
    /// </summary>
    public string? Resolve(string token) =>
        _cache.TryGetValue<string>(CachePrefix + token, out var url) ? url : null;

    /// <summary>
    /// Gets a result that streams the addon URL to the client, passing range requests through for seeking.
    /// </summary>
    public IActionResult Result(string url) => new ProxyStreamResult(ForServer(url), this);

    /// <summary>
    /// Rewrites a stream URL that points at a LAN address of the configured stream addon to the address the
    /// plugin uses for that addon. StremHU Source writes its HOST_IP into stream URLs; when the machine's
    /// LAN IP changes, HOST_IP is out of date but the configured address (127-0-0-1) still works.
    /// </summary>
    public static string ForServer(string url)
    {
        var configured = DynamicLibraryPlugin.Instance?.Configuration.AIOStreamsUrl;
        if (string.IsNullOrEmpty(configured)
            || !Uri.TryCreate(url, UriKind.Absolute, out var stream)
            || !Uri.TryCreate(configured, UriKind.Absolute, out var addon)
            || stream.Scheme != addon.Scheme
            || stream.Port != addon.Port
            || string.Equals(stream.Host, addon.Host, StringComparison.OrdinalIgnoreCase)
            || !IsLanHost(stream.Host))
        {
            return url;
        }

        return new UriBuilder(stream) { Host = addon.Host }.Uri.AbsoluteUri;
    }

    private static bool IsLanHost(string host)
    {
        if (host.EndsWith(LocalIpDomain, StringComparison.OrdinalIgnoreCase))
        {
            host = host[..^LocalIpDomain.Length].Replace('-', '.');
        }

        if (!IPAddress.TryParse(host, out var ip))
        {
            return false;
        }

        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        var b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127));
    }

    private string Register(string url)
    {
        // Derived from the secret URL, so it cannot be guessed; the same URL always gets the same token
        var token = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..32].ToLowerInvariant();
        _cache.Set(CachePrefix + token, url, new MemoryCacheEntryOptions { SlidingExpiration = CacheDuration });
        return token;
    }

    private sealed class ProxyStreamResult : IActionResult
    {
        private static readonly string[] ContentHeaders = { "Content-Type", "Content-Length", "Content-Range", "Last-Modified" };
        private static readonly string[] Headers = { "Accept-Ranges", "ETag" };

        private readonly string _url;
        private readonly StreamProxyService _owner;

        public ProxyStreamResult(string url, StreamProxyService owner)
        {
            _url = url;
            _owner = owner;
        }

        public async Task ExecuteResultAsync(ActionContext context)
        {
            var http = context.HttpContext;
            var aborted = http.RequestAborted;
            using var request = new HttpRequestMessage(HttpMethod.Get, _url);
            foreach (var name in new[] { "Range", "If-Range" })
            {
                if (http.Request.Headers.TryGetValue(name, out var value))
                {
                    request.Headers.TryAddWithoutValidation(name, value.ToString());
                }
            }

            HttpResponseMessage upstream;
            try
            {
                upstream = await _owner._httpClientFactory.CreateClient(HttpClientName)
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, aborted);
            }
            catch (OperationCanceledException) when (aborted.IsCancellationRequested)
            {
                return;
            }
            catch (HttpRequestException ex)
            {
                _owner._logger.LogWarning("[DynamicLibrary] Stream proxy: the source did not answer: {Error}", ex.Message);
                http.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            using (upstream)
            {
                _owner._logger.LogInformation(
                    "[DynamicLibrary] Stream proxy: {Method} {Range} from {Client} -> {Status} {Type} {Length}",
                    http.Request.Method,
                    http.Request.Headers.Range.ToString() is { Length: > 0 } r ? r : "(no range)",
                    http.Connection.RemoteIpAddress,
                    (int)upstream.StatusCode,
                    upstream.Content.Headers.ContentType?.MediaType,
                    upstream.Content.Headers.ContentLength);
                http.Response.StatusCode = (int)upstream.StatusCode;
                foreach (var name in ContentHeaders)
                {
                    if (upstream.Content.Headers.TryGetValues(name, out var values))
                    {
                        http.Response.Headers[name] = values.ToArray();
                    }
                }

                foreach (var name in Headers)
                {
                    if (upstream.Headers.TryGetValues(name, out var values))
                    {
                        http.Response.Headers[name] = values.ToArray();
                    }
                }

                if (HttpMethods.IsHead(http.Request.Method) || !upstream.IsSuccessStatusCode)
                {
                    return;
                }

                try
                {
                    await using var body = await upstream.Content.ReadAsStreamAsync(aborted);
                    await body.CopyToAsync(http.Response.Body, 81920, aborted);
                }
                catch (Exception ex) when (aborted.IsCancellationRequested || ex is IOException)
                {
                    // The player stopped or seeked; it closes the connection and asks for a new range
                }
            }
        }
    }
}
