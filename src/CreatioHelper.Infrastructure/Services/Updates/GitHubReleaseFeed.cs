using System.Text.Json;
using System.Text.Json.Nodes;

namespace CreatioHelper.Infrastructure.Services.Updates;

internal static class GitHubReleaseFeed
{
    // Published by update-feed.yml after release assets have finished uploading.
    private const string Url = "https://raw.githubusercontent.com/fejdraus/CreatioHelper/update-feed/releases.json";

    public static async Task<JsonArray> FetchAsync(HttpClient http, CancellationToken cancellationToken)
    {
        var json = await http.GetStringAsync(Url, cancellationToken).ConfigureAwait(false);
        return JsonNode.Parse(json) as JsonArray
            ?? throw new JsonException("Invalid update feed: expected a release array.");
    }
}
