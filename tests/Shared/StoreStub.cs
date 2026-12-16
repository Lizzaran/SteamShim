using System.Net;

internal sealed class StoreStub : HttpMessageHandler
{
    public readonly Queue<string> Replies = new();
    public readonly List<Uri> Requests = [];
    public HttpStatusCode Code = HttpStatusCode.OK;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Requests.Add(req.RequestUri!);
        return Task.FromResult(
            new HttpResponseMessage(Code) { Content = new StringContent(Replies.Dequeue()) }
        );
    }
}
