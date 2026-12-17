namespace CloudVault.Core.Google;

/// <summary>Spec 22: refuses any request whose host is not on the allow-list.</summary>
public sealed class AllowedHostsHandler : DelegatingHandler
{
    public static readonly string[] DefaultHosts =
        ["oauth2.googleapis.com", "accounts.google.com", "www.googleapis.com", "api.github.com", "github.com", "objects.githubusercontent.com"];

    private readonly HashSet<string> _hosts;

    public AllowedHostsHandler(HttpMessageHandler inner, IEnumerable<string>? hosts = null) : base(inner) =>
        _hosts = new HashSet<string>(hosts ?? DefaultHosts, StringComparer.OrdinalIgnoreCase);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var host = request.RequestUri?.Host;
        if (host is null || !_hosts.Contains(host) || request.RequestUri!.Scheme != Uri.UriSchemeHttps)
            throw new HttpRequestException($"Blocked request to host '{host}': not on the CloudVault allow-list.");
        if (FaultInjector.Active?.Intercept(request) is { } fake) return Task.FromResult(fake);
        return base.SendAsync(request, ct);
    }
}
