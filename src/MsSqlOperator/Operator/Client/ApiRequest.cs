using System.Net;
using System.Text.Json;
using k8s;
using k8s.Autorest;

namespace MsSqlOperator.Operator.Client;

/// <summary>
/// A request sent to the API server without the generated methods of the client, for what they cannot
/// do: a server-side apply that keeps the raw response, a list or a watch read as JSON. The address, the
/// credentials and the connections are those of <see cref="IKubernetes"/>.
/// </summary>
internal static class ApiRequest
{
    /// <summary>For a request on one object, here and in the generated methods. Theirs is 100 s by default,
    /// ten health checks of an AG.</summary>
    public static readonly TimeSpan ObjectTimeout = TimeSpan.FromSeconds(15);

    public const string Json = "application/json";

    /// <summary>
    /// Returns as soon as the headers are read; the caller disposes the response. A status that is not a
    /// success throws the <see cref="HttpOperationException"/> the generated methods throw.
    /// </summary>
    public static async Task<HttpResponseMessage> SendAsync(IKubernetes client, HttpMethod method, string path,
        HttpContent? content, string accept, string operation, CancellationToken ct)
    {
        var typed = (Kubernetes)client;
        // HTTP/2, as the generated methods: the request shares their connection instead of opening its
        // own, which an idle minute closes.
        using var request = new HttpRequestMessage(method, new Uri(typed.BaseUri, path))
        {
            Version = HttpVersion.Version20,
            Content = content,
        };
        request.Headers.TryAddWithoutValidation("Accept", accept);
        if (typed.Credentials is not null)
            await typed.Credentials.ProcessHttpRequestAsync(request, ct).ConfigureAwait(false);

        var response = await typed.HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
            return response;

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpOperationException($"{operation} failed: {(int)response.StatusCode} {body}")
            {
                Response = new HttpResponseMessageWrapper(response, body),
            };
        }
    }

    /// <summary>
    /// The whole answer as JSON, read in UTF-8 as it arrives; the caller disposes the document. Past
    /// <paramref name="timeout"/>, it fails as a lost connection does: nothing else bounds these requests,
    /// and one that hung used to take its whole pass with it. A write cut short may have been applied.
    /// </summary>
    public static async Task<JsonDocument> ReadAsync(IKubernetes client, HttpMethod method, string path,
        HttpContent? content, string accept, string operation, TimeSpan timeout, CancellationToken ct)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(timeout);
        try
        {
            using var response = await SendAsync(client, method, path, content, accept, operation, bounded.Token).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(bounded.Token).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, default, bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException($"{operation}: no answer from the API server within {timeout.TotalSeconds:F0}s", e);
        }
    }
}
