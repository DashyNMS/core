using System.Net;
using System.Text;

namespace DesktopNMS.Core.Demo;

/// <summary>
/// Answers HTTP requests from <see cref="DemoResponder"/> in the same process
/// (#119), so an app's real <see cref="Api.LibreNmsTransport"/> and client run
/// a demo with no listener: <see cref="DemoResponder.Connection"/> carries one.
/// It never touches the network, whatever address a request names.
/// </summary>
public sealed class DemoMessageHandler(DemoResponder responder) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Most writes are forgotten, so their body isn't read: a failing stream can't turn
        // the demo's success into an error. A device's parents, device and port groups, port descriptions, maintenance and acknowledgements are kept, so those are.
        var path = request.RequestUri is { IsAbsoluteUri: true } uri ? uri.PathAndQuery : request.RequestUri?.OriginalString ?? "/";
        var route = path.Split('?')[0].TrimEnd('/');
        var kept = route.EndsWith("/parents", StringComparison.Ordinal) || route.EndsWith("/maintenance", StringComparison.Ordinal) || route.StartsWith("/api/v0/devicegroups", StringComparison.Ordinal) || route.StartsWith("/api/v0/port_groups", StringComparison.Ordinal) || (route.StartsWith("/api/v0/ports/", StringComparison.Ordinal) && route.EndsWith("/description", StringComparison.Ordinal)) || route.StartsWith("/api/v0/alerts/", StringComparison.Ordinal);
        var body = request.Content is { } content && kept
            ? await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var answer = responder.Respond(request.Method.Method, path, body);
        return new HttpResponseMessage((HttpStatusCode)answer.Status)
        {
            RequestMessage = request,
            Content = new StringContent(answer.Body, Encoding.UTF8, answer.ContentType),
        };
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        => SendAsync(request, cancellationToken).GetAwaiter().GetResult();
}
