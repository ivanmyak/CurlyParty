using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CurlyBot.DiscordBot.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace CurlyBot.Tests.Discord;

public sealed class YandexMusicResolverTests
{
    private const string PlaylistJson = """
    {
      "result": {
        "title": "Мой 2026",
        "trackCount": 4,
        "tracks": [
          {
            "track": {
              "id": "101",
              "title": "Первый",
              "durationMs": 120000,
              "available": true,
              "artists": [{ "name": "Артист А" }],
              "albums": [{ "id": 500 }]
            }
          },
          {
            "track": {
              "id": "102",
              "title": "Недоступный",
              "available": false
            }
          },
          {
            "track": null
          },
          {
            "track": {
              "realId": "103",
              "title": "Второй",
              "durationMs": "90000",
              "artists": [{ "name": "Артист Б" }, { "name": "Артист В" }],
              "albums": [{ "id": 501 }]
            }
          },
          {
            "track": {
              "id": 104,
              "title": "Третий",
              "durationMs": 45000,
              "artists": [{ "name": "Артист Г" }]
            }
          }
        ]
      }
    }
    """;

    private const string AlbumJson = """
    {
      "result": {
        "id": 500,
        "title": "Она",
        "artists": [{ "name": "БурБон" }],
        "volumes": [
          [
            {
              "id": 101,
              "title": "Первый",
              "durationMs": 200000,
              "artists": [{ "name": "БурБон" }],
              "albums": [{ "id": 500 }]
            }
          ],
          [
            {
              "id": 102,
              "title": "Второй",
              "durationMs": 300000,
              "artists": [{ "name": "БурБон" }],
              "albums": [{ "id": 500 }]
            }
          ]
        ]
      }
    }
    """;

    private const string TrackJson = """
    {
      "result": [
        {
          "id": "101",
          "realId": "101",
          "title": "Она",
          "durationMs": 234790,
          "artists": [{ "name": "БурБон" }],
          "albums": [{ "id": 32789283 }]
        }
      ]
    }
    """;

    [Fact]
    public void ParsePlaylistJson_ReturnsTracks_RespectsLimit_AndSkipsUnavailable()
    {
        var playlist = YandexMusicResolver.ParsePlaylistJson(PlaylistJson, 2);

        Assert.True(playlist.IsPlaylist);
        Assert.Equal("Мой 2026", playlist.Title);
        Assert.Equal(4, playlist.TotalCount);
        Assert.Equal(2, playlist.Tracks.Count);
        Assert.Equal("Первый", playlist.Tracks[0].Title);
        Assert.Equal("https://music.yandex.ru/album/500/track/101", playlist.Tracks[0].Url);
        Assert.Equal("Артист А", playlist.Tracks[0].Author);
        Assert.Equal(TimeSpan.FromSeconds(120), playlist.Tracks[0].Duration);
        Assert.Equal("Второй", playlist.Tracks[1].Title);
        Assert.Equal("Артист Б, Артист В", playlist.Tracks[1].Author);
    }

    [Fact]
    public void ParseAlbumJson_FlattensVolumes_AndUsesArtistInTitle()
    {
        var playlist = YandexMusicResolver.ParseAlbumJson(AlbumJson, 100);

        Assert.True(playlist.IsPlaylist);
        Assert.Equal("БурБон - Она", playlist.Title);
        Assert.Equal(2, playlist.TotalCount);
        Assert.Equal(2, playlist.Tracks.Count);
        Assert.Equal("https://music.yandex.ru/album/500/track/102", playlist.Tracks[1].Url);
    }

    [Fact]
    public void ParseTrackJson_ReturnsSingleTrack()
    {
        var playlist = YandexMusicResolver.ParseTrackJson(TrackJson);

        Assert.False(playlist.IsPlaylist);
        Assert.Equal("Она", playlist.Title);
        Assert.Equal(1, playlist.TotalCount);
        var track = Assert.Single(playlist.Tracks);
        Assert.Equal("https://music.yandex.ru/album/32789283/track/101", track.Url);
        Assert.Equal(TimeSpan.FromMilliseconds(234790), track.Duration);
    }

    [Fact]
    public async Task ResolveAsync_PlaylistUuid_UsesPlaylistEndpoint_AndSendsToken()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal("/playlist/ps.37d1129e-85eb-4c2e-94b3-dc8d3db8c66f", request.RequestUri?.AbsolutePath);
            Assert.Equal("OAuth", request.Headers.Authorization?.Scheme);
            Assert.Equal("test-token", request.Headers.Authorization?.Parameter);
            return JsonResponse(PlaylistJson);
        });
        var resolver = CreateResolver(handler, "test-token");

        var playlist = await resolver.ResolveAsync(
            "https://music.yandex.ru/playlists/ps.37d1129e-85eb-4c2e-94b3-dc8d3db8c66f?utm_source=desktop");

        Assert.Equal("Мой 2026", playlist.Title);
        Assert.Equal(3, playlist.Tracks.Count);
    }

    [Fact]
    public async Task ResolveAsync_ClassicUserPlaylist_UsesUsersEndpoint()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal("/users/ya.playlist/playlists/1036", request.RequestUri?.AbsolutePath);
            return JsonResponse(PlaylistJson);
        });
        var resolver = CreateResolver(handler);

        var playlist = await resolver.ResolveAsync(
            "https://music.yandex.ru/users/ya.playlist/playlists/1036");

        Assert.Equal("Мой 2026", playlist.Title);
    }

    [Fact]
    public async Task ResolveAsync_Album_UsesWithTracksEndpoint()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal("/albums/500/with-tracks", request.RequestUri?.AbsolutePath);
            return JsonResponse(AlbumJson);
        });
        var resolver = CreateResolver(handler);

        var playlist = await resolver.ResolveAsync("https://music.yandex.ru/album/500");

        Assert.Equal("БурБон - Она", playlist.Title);
        Assert.Equal(2, playlist.Tracks.Count);
    }

    [Fact]
    public async Task ResolveAsync_TrackInAlbum_UsesTracksEndpoint()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal("/tracks/101", request.RequestUri?.AbsolutePath);
            return JsonResponse(TrackJson);
        });
        var resolver = CreateResolver(handler);

        var playlist = await resolver.ResolveAsync(
            "https://music.yandex.ru/album/32789283/track/101");

        Assert.False(playlist.IsPlaylist);
        Assert.Equal("Она", Assert.Single(playlist.Tracks).Title);
    }

    [Fact]
    public async Task ResolveAsync_UnsupportedYandexPath_Throws()
    {
        var handler = new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("HTTP not expected"));
        var resolver = CreateResolver(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            resolver.ResolveAsync("https://music.yandex.ru/artist/123"));

        Assert.Contains("Не удалось распознать", ex.Message);
    }

    [Fact]
    public async Task ResolveStreamUrlAsync_SelectsBestVariant_AndBuildsSignedUrl()
    {
        const string downloadInfoJson = """
        {
          "result": [
            {
              "codec": "mp3",
              "bitrateInKbps": 128,
              "preview": true,
              "downloadInfoUrl": "https://api.music.yandex.net/get-mp3/preview"
            },
            {
              "codec": "mp3",
              "bitrateInKbps": 192,
              "preview": false,
              "downloadInfoUrl": "https://api.music.yandex.net/get-mp3/full"
            },
            {
              "codec": "mp3",
              "bitrateInKbps": 128,
              "preview": false,
              "downloadInfoUrl": "https://api.music.yandex.net/get-mp3/low"
            }
          ]
        }
        """;
        const string downloadXml = """
        <download-info>
          <host>storage.example</host>
          <path>/p</path>
          <ts>1</ts>
          <s>s</s>
        </download-info>
        """;
        var handler = new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath;
            if (path == "/tracks/42/download-info")
                return JsonResponse(downloadInfoJson);
            if (path == "/get-mp3/full")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(downloadXml, Encoding.UTF8, "application/xml")
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var resolver = CreateResolver(handler, "token");

        var streamUrl = await resolver.ResolveStreamUrlAsync(
            "https://music.yandex.ru/album/1/track/42");

        Assert.Equal(
            "https://storage.example/get-mp3/c143d1ecbb824cbb9cf6e653df9bd8a3/1/p?track-id=42",
            streamUrl);
        Assert.Equal(
            new[]
            {
                "https://api.music.yandex.net/tracks/42/download-info",
                "https://api.music.yandex.net/get-mp3/full"
            },
            handler.Requests.Select(r => r.Uri.AbsoluteUri).ToArray());
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("OAuth", request.Authorization?.Scheme);
            Assert.Equal("token", request.Authorization?.Parameter);
        });
    }

    [Fact]
    public void BuildStreamUrlFromXml_ThrowsOnIncompleteXml()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            YandexMusicResolver.BuildStreamUrlFromXml("<download-info><host>h</host></download-info>", "1"));
        Assert.Contains("неполные параметры", ex.Message);
    }

    [Theory]
    [InlineData("https://music.yandex.ru/album/1/track/42", true, "42")]
    [InlineData("https://music.yandex.com/track/42?utm_source=x", true, "42")]
    [InlineData("https://music.yandex.ru/album/1", false, "")]
    [InlineData("https://www.youtube.com/watch?v=abc", false, "")]
    [InlineData("not a url", false, "")]
    public void TryGetTrackId_DetectsTrackLinks(string url, bool expected, string expectedId)
    {
        Assert.Equal(expected, YandexMusicResolver.TryGetTrackId(url, out var trackId));
        Assert.Equal(expectedId, trackId);
    }

    private static YandexMusicResolver CreateResolver(
        HttpMessageHandler handler,
        string? token = null)
    {
        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.music.yandex.net")
        };
        return new YandexMusicResolver(
            client,
            token,
            100,
            30,
            NullLogger<YandexMusicResolver>.Instance);
    }

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        public List<(Uri Uri, AuthenticationHeaderValue? Authorization)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!, request.Headers.Authorization));
            return Task.FromResult(responder(request));
        }
    }
}
