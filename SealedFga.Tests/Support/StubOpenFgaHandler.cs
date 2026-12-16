using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using OpenFga.Sdk.Client;

namespace SealedFga.Tests.Support;

/// <summary>
///     An in-process OpenFGA stand-in: records every request body and answers from a per-path
///     responder, so tests can assert on what the service sends without a server.
/// </summary>
public sealed class StubOpenFgaHandler(Func<string, JsonNode?, (HttpStatusCode Status, string Body)> respond)
    : HttpMessageHandler {
    public const string StoreId = "01ARZ3NDEKTSV4RRFFQ69G5FAV";

    public List<(string Path, JsonNode? Body)> Requests { get; } = [];

    public OpenFgaClient Client(string? authorizationModelId = null) => new(
        new ClientConfiguration {
            ApiUrl = "http://openfga.invalid",
            StoreId = StoreId,
            AuthorizationModelId = authorizationModelId,
        },
        new HttpClient(this)
    );

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    ) {
        var raw = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var body = string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw);
        var path = request.RequestUri!.AbsolutePath;
        lock (Requests) {
            Requests.Add((path, body));
        }

        var (status, responseBody) = respond(path, body);
        return new HttpResponseMessage(status) {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
        };
    }
}
