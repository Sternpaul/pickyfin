using System.Net;
using Pickyfin.Server;
using Pickyfin.Server.Jellyfin;
using Xunit;

/// <summary>A film watched somewhere else is marked as watched in Jellyfin, on the day given.</summary>
[Collection("ServerSettings")]
public class MarkWatchedTests
{
    private sealed class Fake : HttpMessageHandler
    {
        public List<string> Asked { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.Method + " " + request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    [Fact]
    public async Task MarksPlayedOnTheDayAndUnplayedAgain()
    {
        var s = ServerSettings.Current;
        var before = s.JellyfinUrl;
        s.JellyfinUrl = "http://jellyfin.test";
        try
        {
            var fake = new Fake();
            var client = new JellyfinClient(new HttpClient(fake));
            Guid user = Guid.NewGuid(), film = Guid.NewGuid();
            await client.MarkPlayedAsync(user, film, new DateTime(2024, 3, 9, 12, 0, 0, DateTimeKind.Utc));
            await client.MarkUnplayedAsync(user, film);
            Assert.Equal($"POST /UserPlayedItems/{film}?userId={user}&datePlayed=2024-03-09T12%3A00%3A00.000Z", fake.Asked[0]);
            Assert.Equal($"DELETE /UserPlayedItems/{film}?userId={user}", fake.Asked[1]);
        }
        finally { s.JellyfinUrl = before; }
    }
}
