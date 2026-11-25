namespace Meminerva.Tests.Fixtures;

/// <summary>Captures request bodies and returns canned responses, so providers are testable offline.</summary>
public sealed class FakeHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    public List<string> RequestBodies { get; } = new();
    public List<Uri?> RequestUris { get; } = new();
    public List<System.Net.Http.Headers.HttpRequestHeaders> RequestHeaders { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestUris.Add(request.RequestUri);
        RequestHeaders.Add(request.Headers);
        if (request.Content is not null)
            RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
        return _responder(request);
    }
}
