using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

public sealed class TransferRelayTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RelayRequiresAuthenticationRestrictsHostsAndReportsTheGoogleResult(bool accepted, bool redirect)
    {
        const string endpoint = "/api/v1/files/relay";
        const string token = "relay-test";
        const string source = "https://downloader.disk.yandex.ru/resource/file";
        const string storage = "https://mds.storage.yandex.net/resource/file";
        const string destination = "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=test-session";
        byte[] bytes = [1, 2, 3];
        var requests = new List<HttpMethod>();
        var stored = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var directory = Directory.CreateTempSubdirectory("oblakohub-relay-");

        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "credentials.json"),
                JsonSerializer.Serialize(new { TokenHash = hash }));

            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("OBLAKO_DATA", directory.FullName);
                builder.UseSetting("OBLAKO_RELAY_NEXTCLOUD", "https://nextcloud.example.test/nextcloud");
                builder.ConfigureServices(services => services.AddHttpClient("provider-transfer")
                    .ConfigurePrimaryHttpMessageHandler(() => new Endpoint(async (request, ct) =>
                    {
                        Assert.Null(request.Headers.Authorization);
                        requests.Add(request.Method);
                        if (request.Method == HttpMethod.Get)
                        {
                            if (redirect && request.RequestUri!.AbsoluteUri == source)
                            {
                                var response = new HttpResponseMessage(HttpStatusCode.Found);
                                response.Headers.Location = new Uri(storage);
                                return response;
                            }

                            Assert.Equal(redirect ? storage : source, request.RequestUri!.AbsoluteUri);
                            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                        }

                        Assert.Equal(HttpMethod.Put, request.Method);
                        Assert.Equal(destination, request.RequestUri!.AbsoluteUri);
                        Assert.Equal(bytes.Length, request.Content!.Headers.ContentLength);
                        stored.TrySetResult(await request.Content.ReadAsByteArrayAsync(ct));
                        return new HttpResponseMessage(accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest)
                        {
                            Content = JsonContent.Create(new { id = "google-file" })
                        };
                    })));
            });
            using var client = factory.CreateClient();
            var job = new { source, destination, size = bytes.Length };
            using var denied = await client.PostAsJsonAsync(endpoint, job);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var invalid = await client.PostAsJsonAsync(endpoint,
                new { source = "https://127.0.0.1/test", destination, size = bytes.Length });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Empty(requests);

            using var start = await client.PostAsJsonAsync(endpoint, job);
            Assert.Equal(HttpStatusCode.Accepted, start.StatusCode);
            var id = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            Assert.Equal(bytes, await stored.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            string? state;
            string? error;
            do
            {
                var response = await client.GetFromJsonAsync<JsonElement>($"{endpoint}/{id}", timeout.Token);
                state = response.GetProperty("state").GetString();
                error = response.GetProperty("error").GetString();
                if (state == "running")
                    await Task.Delay(20, timeout.Token);
            } while (state == "running");

            Assert.Equal(accepted ? "completed" : "failed", state);
            Assert.Equal(accepted ? null : "Google Drive не завершил загрузку (HTTP 400).", error);
            var expectedRequests = redirect
                ? new[] { HttpMethod.Get, HttpMethod.Get, HttpMethod.Put }
                : new[] { HttpMethod.Get, HttpMethod.Put };
            Assert.Equal(expectedRequests, requests);
            Assert.Empty(Directory.GetFiles(Path.Combine(directory.FullName, "files")));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("local", null)]
    [InlineData("local", 2L)]
    [InlineData("yandex", null)]
    [InlineData("google", null)]
    [InlineData("mail", null)]
    [InlineData("local", null, "mail")]
    [InlineData("yandex", null, "mail")]
    [InlineData("google", null, "mail")]
    [InlineData("local", null, "google")]
    [InlineData("yandex", null, "google")]
    [InlineData("mail", null, "google")]
    [InlineData("mail", null, "yandex")]
    [InlineData("local", null, "dropbox")]
    [InlineData("yandex", null, "dropbox")]
    [InlineData("google", null, "dropbox")]
    [InlineData("dropbox", null)]
    [InlineData("dropbox", null, "yandex")]
    [InlineData("dropbox", null, "google")]
    [MemberData(nameof(NewRoutes))]
    public async Task RelayCopiesBetweenProviders(string target, long? quota, string? sourceProvider = null)
    {
        const string endpoint = "/api/v1/files/relay";
        const string token = "relay-test";
        const string download = "https://downloader.disk.yandex.ru/resource/file";
        const string google = "https://www.googleapis.com/upload/drive/v3/files?upload_id=test-session";
        const string yandex = "https://uploader1d.dst.yandex.net/upload-target/example";
        const string dropboxDownload = "https://uc-test.dl.dropboxusercontent.com/cd/0/get/test/file";
        const string dropboxUpload = "https://content.dropboxapi.com/apitul/1/test";
        var basicCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes("mail@example.test:test-password"));
        byte[] bytes = [1, 2, 3];
        byte[]? sent = null;
        var directory = Directory.CreateTempSubdirectory("oblakohub-relay-");

        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "credentials.json"),
                JsonSerializer.Serialize(new { TokenHash = hash, QuotaBytes = quota }));
            var files = Directory.CreateDirectory(Path.Combine(directory.FullName, "files"));
            if (target != "local" && sourceProvider is null)
                await File.WriteAllBytesAsync(Path.Combine(files.FullName, "source.txt"), bytes);

            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("OBLAKO_DATA", directory.FullName);
                builder.UseSetting("OBLAKO_RELAY_NEXTCLOUD", "https://nextcloud.example.test/nextcloud");
                builder.ConfigureServices(services => services.AddHttpClient("provider-transfer")
                    .ConfigurePrimaryHttpMessageHandler(() => new Endpoint(async (request, ct) =>
                    {
                        if (request.Method == HttpMethod.Get)
                        {
                            Assert.Equal(HttpMethod.Get, request.Method);
                            var expectedSource = sourceProvider switch
                            {
                                "mail" => "https://webdav.cloud.mail.ru/Folder%20One/source.txt",
                                "google" => "https://www.googleapis.com/drive/v3/files/google-file?alt=media",
                                "dropbox" => dropboxDownload,
                                _ => DavUrl(sourceProvider, true) ?? download
                            };
                            Assert.Equal(expectedSource, request.RequestUri!.AbsoluteUri);
                            Assert.Equal(sourceProvider switch
                            {
                                "mail" => "Basic",
                                "google" => "Bearer",
                                _ when DavUrl(sourceProvider, true) is not null => "Basic",
                                _ => null
                            }, request.Headers.Authorization?.Scheme);
                            if (sourceProvider == "google")
                                Assert.Equal("google-token", request.Headers.Authorization!.Parameter);
                            if (sourceProvider == "mail")
                                Assert.Equal("mail@example.test:test-password",
                                    Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
                            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                        }

                        Assert.Equal(target == "dropbox" ? HttpMethod.Post : HttpMethod.Put, request.Method);
                        var expected = target switch
                        {
                            "google" => google,
                            "yandex" => yandex,
                            "dropbox" => dropboxUpload,
                            _ => DavUrl(target, false) ?? "https://webdav.cloud.mail.ru/Folder%20One/report.txt"
                        };
                        Assert.Equal(expected, request.RequestUri!.AbsoluteUri);
                        if (target == "mail" || DavUrl(target, false) is not null)
                        {
                            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
                            Assert.Equal("mail@example.test:test-password",
                                Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
                            Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
                        }
                        else
                            Assert.Null(request.Headers.Authorization);

                        sent = await request.Content!.ReadAsByteArrayAsync(ct);
                        return new HttpResponseMessage(HttpStatusCode.Created)
                        {
                            Content = target == "dropbox" ? JsonContent.Create(new Dictionary<string, string> { ["content-hash"] = "test-hash" }) : JsonContent.Create(new { id = "uploaded-file" })
                        };
                    })));
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var job = new
            {
                source = sourceProvider == "dropbox" ? dropboxDownload : sourceProvider == "yandex" || (target == "local" && sourceProvider is null) ? download : null,
                localSource = target != "local" && sourceProvider is null ? "source.txt" : null,
                mailSource = sourceProvider == "mail" ? new { email = "mail@example.test", password = "test-password", path = "Folder One/source.txt" } : null,
                googleSource = sourceProvider == "google" ? new { fileId = "google-file", accessToken = "google-token" } : null,
                localDestination = target == "local" ? "destination.txt" : null,
                destination = target == "google" ? google : target == "yandex" ? yandex : target == "dropbox" ? dropboxUpload : null,
                mail = target == "mail" ? new { email = "mail@example.test", password = "test-password", path = "Folder One/report.txt" } : null,
                davSource = DavUrl(sourceProvider, true) is { } sourceDav ? new { uri = sourceDav, basicCredentials } : null,
                davDestination = DavUrl(target, false) is { } targetDav ? new { uri = targetDav, basicCredentials } : null,
                size = bytes.Length
            };
            using var start = await client.PostAsJsonAsync(endpoint, job);
            Assert.Equal(HttpStatusCode.Accepted, start.StatusCode);
            var id = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            JsonElement state;
            do
            {
                state = await client.GetFromJsonAsync<JsonElement>($"{endpoint}/{id}", timeout.Token);
                if (state.GetProperty("state").GetString() != "running")
                    break;
                await Task.Delay(20, timeout.Token);
            } while (true);

            Assert.Equal(quota is null ? "completed" : "failed", state.GetProperty("state").GetString());
            if (target != "local")
            {
                Assert.Equal(bytes, sent);
                Assert.Equal(sourceProvider is null, File.Exists(Path.Combine(files.FullName, "source.txt")));
            }
            else if (quota is null)
                Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(files.FullName, "destination.txt")));
            else
                Assert.Empty(files.GetFiles());

            Assert.Empty(directory.GetFiles("*.upload"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void NextcloudRelayRequiresTheConfiguredHttpsRootAndRejectsUnsupportedRoutes()
    {
        const string basic = "dXNlcjpwYXNzd29yZA==";
        var root = TransferRelay.NextcloudDavRoot("https://cloud.example.test/nextcloud");
        var source = new DavAccess(new Uri("https://cloud.example.test/nextcloud/remote.php/dav/files/user/file.txt"), basic);
        var request = new RelayRequest(null, null, 3, LocalDestination: "file.txt", DavSource: source);

        Assert.True(TransferRelay.IsValid(request, root));
        Assert.False(TransferRelay.IsValid(request, null));
        Assert.False(TransferRelay.IsValid(request with { DavSource = source with
        {
            Uri = new Uri("https://other.example.test/nextcloud/remote.php/dav/files/user/file.txt")
        } }, root));
        Assert.False(TransferRelay.IsValid(request with
        {
            LocalDestination = null,
            DavDestination = new DavAccess(new Uri("https://ewebdav.pcloud.com/file.txt"), basic)
        }, root));
    }

    public static IEnumerable<object?[]> NewRoutes()
    {
        foreach (var (provider, peers) in new (string, string[])[]
        {
            ("dropbox", ["mail"]),
            ("koofr", ["local", "yandex", "google", "mail", "dropbox"]),
            ("pcloud", ["local", "yandex", "google", "mail", "dropbox", "koofr"]),
            ("nextcloud", ["local", "yandex", "google", "mail", "dropbox", "koofr"])
        })
        {
            foreach (var peer in peers)
            {
                yield return [peer, null, provider];
                yield return [provider, null, peer == "local" ? null : peer];
            }
        }
    }

    private static string? DavUrl(string? provider, bool isSource)
    {
        var root = provider switch
        {
            "koofr" => "https://app.koofr.net/dav/Koofr/",
            "pcloud" => "https://ewebdav.pcloud.com/",
            "nextcloud" => "https://nextcloud.example.test/nextcloud/remote.php/dav/files/user/",
            _ => null
        };
        return root is null ? null : root + (isSource ? "Folder%20One/source.txt" : "destination.txt");
    }

    private sealed class Endpoint(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
